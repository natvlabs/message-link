package localdoor

import (
	"bytes"
	"context"
	"errors"
	"io"
	"net"
	"os"
	"strconv"
	"testing"
	"time"
)

var testSecret = bytes.Repeat([]byte{7}, SecretLength)

// serverID is the test server's stable node id, in Tailscale's shape.
const serverID = "nS3rver1CNTRL"

// echo stands in for the server: it sends back what it reads, then closes its side once the other side has.
func echo(t *testing.T) (addr string) {
	t.Helper()
	l, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { l.Close() })
	go func() {
		for {
			c, err := l.Accept()
			if err != nil {
				return
			}
			go func() {
				io.Copy(c, c)
				c.Close()
			}()
		}
	}()
	return l.Addr().String()
}

// testDoor opens a door whose node is a plain dialer: "messages-server" (stable id serverID) is the echo, anything else is
// not on the tailnet.
func testDoor(t *testing.T, server string) (*Door, *[]string) {
	t.Helper()
	var asked []string
	d, err := Listen(testSecret, func(ctx context.Context, name, id string, port uint16) (net.Conn, byte) {
		target := name
		if id != "" {
			target += "/" + id
		}
		asked = append(asked, net.JoinHostPort(target, itoa(port)))
		switch {
		case name == "messages-server" && (id == "" || id == serverID):
			c, err := (&net.Dialer{}).DialContext(ctx, "tcp", server)
			if err != nil {
				return nil, NoConnection
			}
			return c, Open
		case name == "messages-server":
			return nil, OtherDevice
		case name == "signed-out":
			return nil, SignedOut
		case name == "silent":
			return nil, Open
		}
		return nil, NoDevice
	})
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { d.Close() })
	return d, &asked
}

func itoa(p uint16) string { return strconv.Itoa(int(p)) }

func dialDoor(t *testing.T, d *Door, preamble []byte) net.Conn {
	t.Helper()
	c, err := net.Dial("tcp", net.JoinHostPort("127.0.0.1", itoa(uint16(d.Port()))))
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { c.Close() })
	c.SetDeadline(time.Now().Add(10 * time.Second))
	if _, err := c.Write(preamble); err != nil {
		t.Fatal(err)
	}
	return c
}

func preambleFor(secret []byte, target string) []byte {
	return append(append(append([]byte(nil), secret...), byte(len(target))), target...)
}

func TestDoorPassesTheConnectionOn(t *testing.T) {
	d, asked := testDoor(t, echo(t))
	c := dialDoor(t, d, preambleFor(testSecret, "messages-server:8787"))
	answer := make([]byte, 1)
	if _, err := io.ReadFull(c, answer); err != nil || answer[0] != Open {
		t.Fatalf("answer = %v, %v", answer, err)
	}
	if _, err := c.Write([]byte("hello through the tunnel")); err != nil {
		t.Fatal(err)
	}
	// A half-close passes on: the server sees the end, finishes, and the rest comes back.
	c.(*net.TCPConn).CloseWrite()
	back, err := io.ReadAll(c)
	if err != nil || string(back) != "hello through the tunnel" {
		t.Fatalf("back = %q, %v", back, err)
	}
	if len(*asked) != 1 || (*asked)[0] != "messages-server:8787" {
		t.Errorf("asked = %v", *asked)
	}
}

// Once the app knows the server's stable node id it names it after the name, and the door asks the node for that device.
func TestDoorPassesTheServersIdOn(t *testing.T) {
	d, asked := testDoor(t, echo(t))
	c := dialDoor(t, d, preambleFor(testSecret, "messages-server/"+serverID+":8787"))
	answer := make([]byte, 1)
	if _, err := io.ReadFull(c, answer); err != nil || answer[0] != Open {
		t.Fatalf("answer = %v, %v", answer, err)
	}
	if len(*asked) != 1 || (*asked)[0] != "messages-server/"+serverID+":8787" {
		t.Errorf("asked = %v", *asked)
	}
	// An address with the id, as the app writes an IPv6 one.
	c = dialDoor(t, d, preambleFor(testSecret, "[fd7a:115c:a1e0::1/"+serverID+"]:8787"))
	if back, _ := io.ReadAll(c); !bytes.Equal(back, []byte{NoDevice}) {
		t.Errorf("answer = %v", back)
	}
	if len(*asked) != 2 || (*asked)[1] != "[fd7a:115c:a1e0::1/"+serverID+"]:8787" {
		t.Errorf("asked = %v", *asked)
	}
}

// Without the secret the door says nothing at all and never asks the node for anything.
func TestDoorRefusesAWrongSecret(t *testing.T) {
	d, asked := testDoor(t, echo(t))
	wrong := bytes.Repeat([]byte{8}, SecretLength)
	c := dialDoor(t, d, preambleFor(wrong, "messages-server:8787"))
	if n, err := c.Read(make([]byte, 1)); n != 0 || err == nil {
		t.Fatalf("read %d bytes, %v", n, err)
	}
	if len(*asked) != 0 {
		t.Errorf("asked = %v", *asked)
	}
}

func TestDoorAnswersWhyItCouldNotConnect(t *testing.T) {
	d, _ := testDoor(t, echo(t))
	for target, want := range map[string]byte{"elsewhere:8787": NoDevice, "signed-out:8787": SignedOut,
		// Nothing opened, though the node said open.
		"silent:1":                           NoConnection,
		"messages-server/nAn0therCNTRL:8787": OtherDevice} {
		c := dialDoor(t, d, preambleFor(testSecret, target))
		back, _ := io.ReadAll(c)
		if !bytes.Equal(back, []byte{want}) {
			t.Errorf("%s: answer = %v, want %d", target, back, want)
		}
	}
}

func TestDoorRefusesABadTarget(t *testing.T) {
	d, asked := testDoor(t, echo(t))
	for _, target := range []string{"messages-server", "messages-server:0", "messages-server:70000", ":8787", "/" + serverID + ":8787",
		"messages-server/:8787", "messages-server/n:1:8787", "messages-server/n 1:8787", "messages-server/n/1:8787", "messages-server/n@1:8787"} {
		c := dialDoor(t, d, preambleFor(testSecret, target))
		if back, _ := io.ReadAll(c); len(back) != 0 {
			t.Errorf("%q: answer = %v", target, back)
		}
	}
	if len(*asked) != 0 {
		t.Errorf("asked = %v", *asked)
	}
}

// A connection that never says who it is is closed after preambleWait, and does not hold a place.
func TestDoorClosesASilentConnection(t *testing.T) {
	d, _ := testDoor(t, echo(t))
	c := dialDoor(t, d, testSecret[:10])
	start := time.Now()
	if n, err := c.Read(make([]byte, 1)); n != 0 || err == nil {
		t.Fatalf("read %d bytes, %v", n, err)
	}
	if waited := time.Since(start); waited > 3*time.Second {
		t.Errorf("closed after %v", waited)
	}
}

func TestDoorBoundsItsConnections(t *testing.T) {
	d, _ := testDoor(t, echo(t))
	// Silent connections, as any program on the machine can open, fill only the places for those still to say who they are, and the one that has
	// waited longest gives its place to the next: however many there are, a client gets through at once.
	silent := make([]net.Conn, maxWaiting+1)
	for i := range silent {
		silent[i] = dialDoor(t, d, nil)
	}
	start := time.Now()
	if n, err := silent[0].Read(make([]byte, 1)); n != 0 || err == nil {
		t.Fatalf("read %d bytes, %v", n, err)
	}
	if waited := time.Since(start); waited > time.Second {
		t.Errorf("the oldest was closed after %v", waited)
	}
	silent[1].SetReadDeadline(time.Now().Add(100 * time.Millisecond))
	if _, err := silent[1].Read(make([]byte, 1)); !errors.Is(err, os.ErrDeadlineExceeded) {
		t.Errorf("a connection was closed with a place for it: %v", err)
	}
	// The client's own fill the places passed on, with the silent ones still waiting, and one more is told the door is busy.
	for i := 0; i < maxConnections; i++ {
		c := dialDoor(t, d, preambleFor(testSecret, "messages-server:8787"))
		if answer := make([]byte, 1); func() bool { _, err := io.ReadFull(c, answer); return err != nil || answer[0] != Open }() {
			t.Fatalf("connection %d was not let through", i)
		}
	}
	busy := dialDoor(t, d, preambleFor(testSecret, "messages-server:8787"))
	if back, _ := io.ReadAll(busy); !bytes.Equal(back, []byte{Busy}) {
		t.Errorf("answer = %v, want busy", back)
	}
}

// A client that gave the right secret is no longer one of those still to say who they are: silent connections that come after it can't take its
// place while its target is on the way.
func TestDoorKeepsAClientThatGaveTheSecret(t *testing.T) {
	d, _ := testDoor(t, echo(t))
	whole := preambleFor(testSecret, "messages-server:8787")
	c := dialDoor(t, d, whole[:SecretLength])
	for until := time.Now().Add(time.Second); d.waiting.count() > 0 && time.Now().Before(until); {
		time.Sleep(time.Millisecond)
	}
	for i := 0; i <= maxWaiting; i++ {
		dialDoor(t, d, nil)
	}
	if _, err := c.Write(whole[SecretLength:]); err != nil {
		t.Fatal(err)
	}
	answer := make([]byte, 1)
	if _, err := io.ReadFull(c, answer); err != nil || answer[0] != Open {
		t.Fatalf("answer = %v, %v", answer, err)
	}
}

// The secret doesn't buy more time: the target has to arrive within the same preambleWait, and the place goes back when it doesn't.
func TestDoorClosesAClientWithoutATarget(t *testing.T) {
	d, asked := testDoor(t, echo(t))
	start := time.Now()
	for i := 0; i < maxConnections; i++ {
		c := dialDoor(t, d, testSecret)
		defer func() {
			if n, err := c.Read(make([]byte, 1)); n != 0 || err == nil {
				t.Errorf("read %d bytes, %v", n, err)
			}
			if waited := time.Since(start); waited > 3*time.Second {
				t.Errorf("closed after %v", waited)
			}
		}()
	}
	time.Sleep(preambleWait + 200*time.Millisecond)
	if len(d.slots) != 0 || len(*asked) != 0 {
		t.Errorf("%d places held, asked = %v", len(d.slots), *asked)
	}
}

func (w *waiting) count() int {
	w.mu.Lock()
	defer w.mu.Unlock()
	return len(w.conns)
}

func TestDoorWantsAWholeSecret(t *testing.T) {
	if _, err := Listen(testSecret[:16], nil); err == nil {
		t.Error("a short secret was taken")
	}
}
