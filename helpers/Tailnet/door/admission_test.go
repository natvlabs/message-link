package main

import (
	"bufio"
	"context"
	"errors"
	"net"
	"net/netip"
	"os"
	"strings"
	"testing"
	"time"
)

// The server is told with each connection whether it was let in as the owner's: by a tagged node, which lets in anyone's devices, it never is. The
// connection ends once the node becomes the owner's, and the next one is the owner's.
func TestChangedNodeEndsItsConnections(t *testing.T) {
	tailnet, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	defer tailnet.Close()
	server, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	defer server.Close()
	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()
	d := &door{dial: func() (net.Conn, error) { return net.Dial("tcp", server.Addr().String()) }}
	d.who = func(context.Context, netip.AddrPort) (identity, error) { return identity{user: 7}, nil }
	go d.serve(ctx, tailnet, d.dial, &d.open, maxConnections)
	connect := func() (device net.Conn, line string) {
		device, err := net.Dial("tcp", tailnet.Addr().String())
		if err != nil {
			t.Fatal(err)
		}
		t.Cleanup(func() { device.Close() })
		relayed, err := server.Accept()
		if err != nil {
			t.Fatal(err)
		}
		t.Cleanup(func() { relayed.Close() })
		line, err = bufio.NewReader(relayed).ReadString('\n')
		if err != nil {
			t.Fatal(err)
		}
		return device, line
	}
	d.admitAs(identity{tagged: true})
	device, line := connect()
	if strings.Contains(line, "owner") {
		t.Fatalf("a tagged node named a device the owner's: %q", line)
	}
	// The same node again ends nothing.
	kept := d.self.Load()
	d.admitAs(identity{tagged: true})
	if d.self.Load() != kept || kept.lasts.Err() != nil {
		t.Fatal("an unchanged node ended its connections")
	}
	d.admitAs(identity{user: 7})
	device.SetReadDeadline(time.Now().Add(5 * time.Second))
	if n, err := device.Read(make([]byte, 1)); n != 0 || err == nil || errors.Is(err, os.ErrDeadlineExceeded) {
		t.Fatalf("the connection outlived the node that let it in: %d %v", n, err)
	}
	if _, line := connect(); !strings.HasSuffix(line, " owner\r\n") {
		t.Fatalf("the owner's node did not name the owner's device: %q", line)
	}
}
