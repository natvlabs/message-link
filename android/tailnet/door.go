package tailnet

import (
	"context"
	"errors"
	"net"
	"net/netip"
	"sync"

	"messagelink.local/localdoor"
	"tailscale.com/ipn/ipnstate"
)

// The local door is how the app's own connections reach a device on the tailnet. OkHttp speaks TLS to the server itself,
// pinned to the server's certificate as on the PC, over a plain socket to this door on 127.0.0.1, which passes the bytes
// on through the node (localdoor). The app waits for the node's list of devices before it connects (PhoneTailnet.open),
// so the door's own wait is the connection itself.

var (
	doorMu sync.Mutex
	open   *localdoor.Door
)

// OpenDoor opens the local door, once per run of the app, and returns its port on 127.0.0.1. Connections must open with
// secret, which the app makes for each run and never stores.
func OpenDoor(secret []byte) (int, error) {
	doorMu.Lock()
	defer doorMu.Unlock()
	if open != nil {
		if !open.OpensWith(secret) {
			return 0, errors.New("the door is already open with another secret")
		}
		return open.Port(), nil
	}
	d, err := localdoor.Listen(secret, throughNode)
	if err != nil {
		return 0, err
	}
	open = d
	return d.Port(), nil
}

// throughNode finds the server on the tailnet (the device whose stable node id is id when the app gives one, and
// otherwise the device called name) and connects to its port through the node.
func throughNode(ctx context.Context, name, id string, port uint16) (net.Conn, byte) {
	s := node()
	if s == nil {
		return nil, localdoor.Off
	}
	if st := read(ctx, s); st.State == "NeedsLogin" {
		return nil, localdoor.SignedOut
	}
	var peer *ipnstate.PeerStatus
	var err error
	if id != "" {
		var other bool
		peer, _, other, err = lookupNode(ctx, s, id, name)
		if other {
			return nil, localdoor.OtherDevice
		}
	} else {
		peer, _, err = lookup(ctx, s, name, "")
	}
	if err != nil {
		return nil, localdoor.NoDevice
	}
	conn, err := s.Dial(ctx, "tcp", netip.AddrPortFrom(firstIP(peer.TailscaleIPs), port).String())
	if err != nil {
		return nil, localdoor.NoConnection
	}
	return conn, localdoor.Open
}
