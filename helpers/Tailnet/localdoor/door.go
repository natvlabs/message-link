// Package localdoor is a tailnet node's door on 127.0.0.1: how this machine's own connections reach a device on the tailnet through the node,
// which is in userspace, so the machine has no route of its own. The phone's app and the PC's helper use it (android/tailnet), and so does the
// server's door for its Hermes connections (helpers/Tailnet/door). TailnetDial.cs and the phone's PhoneTailnet are the clients.
//
// Any program on the machine can connect to 127.0.0.1, so a connection must open with the secret made for this run of the door. Without it the
// door says nothing and closes, and no other program reaches the tailnet through Message Link.
//
// A connection opens with the secret (SecretLength bytes), one byte giving the length of the target, and the target ("name:port", a device on the
// tailnet; or "name/id:port", only the device whose stable node id is id). The door answers one byte: Open, and from then on it passes bytes both
// ways, or one of the other answers, and closes.
package localdoor

import (
	"context"
	"crypto/subtle"
	"errors"
	"io"
	"net"
	"strconv"
	"strings"
	"sync"
	"time"
)

const (
	SecretLength = 32
	// maxConnections bounds the connections passed on at once. A client holds one or a few.
	maxConnections = 16
	// maxWaiting bounds the connections still to give the secret. Any program can open one, so they never take one of the places above: only a
	// connection that gave the secret does.
	maxWaiting = 32
)

// The answers, as TailnetAnswer names them.
const (
	Open byte = iota
	// Off: the node is not started.
	Off
	// SignedOut: the node needs signing in to Tailscale (first use, or its key expired).
	SignedOut
	// NoDevice: no device of that name on the tailnet.
	NoDevice
	// NoConnection: the device is there, but the connection to its port did not open.
	NoConnection
	// Busy: every place is taken.
	Busy
	// OtherDevice: the device with the id asked for is not on the tailnet, and another answers to its name.
	OtherDevice
)

const (
	// preambleWait is how long a connection may take to give the secret and its target.
	preambleWait = 2 * time.Second
	// connectWait bounds finding the device and opening the connection through the node, inside the 9.5 s a client waits for the answer: a device
	// that does not answer is then said as such rather than as a timeout.
	connectWait = 8 * time.Second
)

// Connect opens a connection through the node to port on the device called name, only the one whose stable node id is id when there is one. It
// returns the connection, or nil and the answer.
type Connect func(ctx context.Context, name, id string, port uint16) (net.Conn, byte)

type Door struct {
	secret   []byte
	listener net.Listener
	connect  Connect
	slots    chan struct{}
	waiting  waiting
}

// Listen opens a door on a port of its own on 127.0.0.1.
func Listen(secret []byte, connect Connect) (*Door, error) {
	if len(secret) != SecretLength {
		return nil, errors.New("the secret must be 32 bytes")
	}
	listener, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		return nil, err
	}
	d := &Door{secret: append([]byte(nil), secret...), listener: listener, connect: connect, slots: make(chan struct{}, maxConnections)}
	go d.serve()
	return d, nil
}

// Port is the door's port on 127.0.0.1.
func (d *Door) Port() int { return d.listener.Addr().(*net.TCPAddr).Port }

// OpensWith says whether secret is the door's.
func (d *Door) OpensWith(secret []byte) bool {
	return subtle.ConstantTimeCompare(d.secret, secret) == 1
}

// Close takes no more connections. Those passed on stay.
func (d *Door) Close() error { return d.listener.Close() }

func (d *Door) serve() {
	for {
		c, err := d.listener.Accept()
		if err != nil {
			if errors.Is(err, net.ErrClosed) {
				return
			}
			time.Sleep(50 * time.Millisecond)
			continue
		}
		d.waiting.add(c)
		go d.pass(c)
	}
}

// waiting holds the connections still to give the secret, the oldest first.
type waiting struct {
	mu    sync.Mutex
	conns []net.Conn
}

// add takes c in. When every place is taken the oldest gives up its own: a client sends its secret as soon as it connects, so the connection that
// has waited longest is the one least likely to. Once the secret has been read, no other connection can take a client's place. Until then enough
// newer ones can.
func (w *waiting) add(c net.Conn) {
	w.mu.Lock()
	defer w.mu.Unlock()
	if len(w.conns) == maxWaiting {
		w.conns[0].Close()
		w.conns = append(w.conns[:0], w.conns[1:]...)
	}
	w.conns = append(w.conns, c)
}

// done takes c out. False when it had already given up its place, and is closed.
func (w *waiting) done(c net.Conn) bool {
	w.mu.Lock()
	defer w.mu.Unlock()
	for i, held := range w.conns {
		if held == c {
			w.conns = append(w.conns[:i], w.conns[i+1:]...)
			return true
		}
	}
	return false
}

func (d *Door) pass(c net.Conn) {
	c.SetDeadline(time.Now().Add(preambleWait))
	known := d.secretFrom(c)
	if !d.waiting.done(c) || !known {
		c.Close()
		return
	}
	// The place is taken before the target has come, so those that gave the secret are bounded too. One without a place still sends its target
	// before it hears so: closing with that unread would lose the answer.
	busy := false
	select {
	case d.slots <- struct{}{}:
		defer func() { <-d.slots }()
	default:
		busy = true
	}
	name, id, port, ok := targetFrom(c)
	if !ok {
		c.Close()
		return
	}
	c.SetDeadline(time.Time{})
	if busy {
		c.Write([]byte{Busy})
		c.Close()
		return
	}
	ctx, cancel := context.WithTimeout(context.Background(), connectWait)
	far, answer := d.connect(ctx, name, id, port)
	cancel()
	if far == nil {
		if answer == Open {
			answer = NoConnection
		}
		c.Write([]byte{answer})
		c.Close()
		return
	}
	if _, err := c.Write([]byte{Open}); err != nil {
		c.Close()
		far.Close()
		return
	}
	Splice(c, far)
}

// secretFrom says whether c opens with the door's secret. A wrong one is told nothing.
func (d *Door) secretFrom(c net.Conn) bool {
	given := make([]byte, SecretLength)
	_, err := io.ReadFull(c, given)
	return err == nil && d.OpensWith(given)
}

// targetFrom reads the target that follows the secret.
func targetFrom(c net.Conn) (name, id string, port uint16, ok bool) {
	length := make([]byte, 1)
	if _, err := io.ReadFull(c, length); err != nil || length[0] == 0 {
		return "", "", 0, false
	}
	target := make([]byte, length[0])
	if _, err := io.ReadFull(c, target); err != nil {
		return "", "", 0, false
	}
	host, portText, err := net.SplitHostPort(string(target))
	if err != nil {
		return "", "", 0, false
	}
	name, id, withID := strings.Cut(host, "/")
	if name == "" || withID && !nodeID(id) {
		return "", "", 0, false
	}
	p, err := strconv.ParseUint(portText, 10, 16)
	if err != nil || p == 0 {
		return "", "", 0, false
	}
	return name, id, uint16(p), true
}

// nodeID says whether id can be a stable node id: Tailscale's are letters and digits (n...CNTRL), and nothing that could be read as part of an
// address is let through.
func nodeID(id string) bool {
	if len(id) == 0 || len(id) > 64 {
		return false
	}
	for _, c := range id {
		if !(c >= 'a' && c <= 'z' || c >= 'A' && c <= 'Z' || c >= '0' && c <= '9' || c == '-' || c == '_' || c == '.') {
			return false
		}
	}
	return true
}

// Splice copies both ways until either side is done, passing a half-close on, then gives the other direction a few seconds to finish (a
// WebSocket's closing frames) before both are closed.
func Splice(a, b net.Conn) {
	done := make(chan struct{}, 2)
	copyHalf := func(to, from net.Conn) {
		io.Copy(to, from)
		if half, ok := to.(interface{ CloseWrite() error }); ok {
			half.CloseWrite()
		}
		done <- struct{}{}
	}
	go copyHalf(a, b)
	go copyHalf(b, a)
	<-done
	select {
	case <-done:
	case <-time.After(5 * time.Second):
	}
	a.Close()
	b.Close()
}
