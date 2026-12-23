package tailnet

import (
	"net/netip"
	"testing"

	"tailscale.com/ipn/ipnstate"
	"tailscale.com/tailcfg"
	"tailscale.com/types/key"
)

// serverID is the test server's stable node id, in Tailscale's shape.
const serverID = "nS3rver1CNTRL"

func TestChoose(t *testing.T) {
	peer := func(dns, host string, ip string, user int64, online bool) *ipnstate.PeerStatus {
		return &ipnstate.PeerStatus{DNSName: dns, HostName: host, TailscaleIPs: []netip.Addr{netip.MustParseAddr(ip)},
			UserID: tailcfg.UserID(user), Online: online, PublicKey: key.NewNode().Public()}
	}
	old := peer("messages-server.tail1234.ts.net.", "messages-server", "100.64.0.9", 1, false)
	current := peer("messages-server-1.tail1234.ts.net.", "messages-server", "100.64.0.10", 1, true)
	pc := peer("desk.tail1234.ts.net.", "DESK", "100.64.0.21", 1, true)
	stranger := peer("messages-server-2.tail1234.ts.net.", "messages-server", "100.64.0.30", 2, true)
	peers := map[string]*ipnstate.PeerStatus{"a": old, "b": current, "c": pc, "d": stranger}
	cases := []struct {
		target string
		want   *ipnstate.PeerStatus
	}{
		// The device holding the name, even offline (its nightly update): never another that only asked for it.
		{"messages-server", old},
		{"messages-server-1", current},
		{"MESSAGES-SERVER-1.tail1234.ts.net.", current},
		{"desk", pc},
		{"100.64.0.21", pc},
		{"100.64.0.99", nil},
		{"laptop", nil},
		{"", nil},
	}
	for _, c := range cases {
		if got := choose(peers, c.target, 1); got != c.want {
			t.Errorf("%q: got %v", c.target, got)
		}
	}
	// Among devices that only asked for the name, the phone's own user's comes before a stranger's shared in, every time.
	delete(peers, "a")
	for i := 0; i < 20; i++ {
		if got := choose(peers, "messages-server", 1); got != current {
			t.Fatalf("after the old one left: got %v", got)
		}
	}
	// Between equals, the lower address, whatever order the map gives.
	twin := peer("messages-server-4.tail1234.ts.net.", "messages-server", "100.64.0.5", 1, true)
	peers["e"] = twin
	for i := 0; i < 20; i++ {
		if got := choose(peers, "messages-server", 1); got != twin {
			t.Fatalf("between equals: got %v", got)
		}
	}
}

func testPeer(id, dns, host, ip string, user int64, online bool) *ipnstate.PeerStatus {
	return &ipnstate.PeerStatus{ID: tailcfg.StableNodeID(id), DNSName: dns, HostName: host, TailscaleIPs: []netip.Addr{netip.MustParseAddr(ip)},
		UserID: tailcfg.UserID(user), Online: online, PublicKey: key.NewNode().Public()}
}

// The server the app joined is its stable id: found whatever it is called now, and never stood in for by another device
// that answers to its name.
func TestIdentify(t *testing.T) {
	server := testPeer(serverID, "messages-server.tail1234.ts.net.", "messages-server", "100.64.0.9", 1, true)
	pc := testPeer("nDeskCNTRL", "desk.tail1234.ts.net.", "DESK", "100.64.0.21", 1, true)
	peers := map[string]*ipnstate.PeerStatus{"a": server, "b": pc}
	if got, other := identify(peers, serverID, "messages-server", 1); got != server || other {
		t.Errorf("by its id: %v, %v", got, other)
	}
	// Renamed in the admin console: still the server.
	server.DNSName, server.HostName = "unraid.tail1234.ts.net.", "unraid"
	if got, other := identify(peers, serverID, "messages-server", 1); got != server || other {
		t.Errorf("renamed: %v, %v", got, other)
	}
	// Its Tailscale state reset: a new node holds the name, and the one with the id is gone. Refused, with why.
	delete(peers, "a")
	peers["c"] = testPeer("nN3wNodeCNTRL", "messages-server.tail1234.ts.net.", "messages-server", "100.64.0.10", 1, true)
	if got, other := identify(peers, serverID, "messages-server", 1); got != nil || !other {
		t.Errorf("another device on the name: %v, %v", got, other)
	}
	// Someone else's device, shared in, that asked for the name: the same.
	delete(peers, "c")
	peers["d"] = testPeer("nStrangerCNTRL", "messages-server-2.tail1234.ts.net.", "messages-server", "100.64.0.30", 2, true)
	if got, other := identify(peers, serverID, "messages-server", 1); got != nil || !other {
		t.Errorf("a stranger on the name: %v, %v", got, other)
	}
	// Nothing answers to the name either (the list may not have come yet): no device, and nothing refused.
	delete(peers, "d")
	if got, other := identify(peers, serverID, "messages-server", 1); got != nil || other {
		t.Errorf("nothing on the name: %v, %v", got, other)
	}
	if got, other := identify(peers, "", "desk", 1); got != nil || other {
		t.Errorf("no id: %v, %v", got, other)
	}
}

// Find the server again passes over the device the app kept only while it is offline and another answers to the name.
func TestPick(t *testing.T) {
	old := testPeer(serverID, "messages-server.tail1234.ts.net.", "messages-server", "100.64.0.9", 1, false)
	renewed := testPeer("nN3wNodeCNTRL", "messages-server-1.tail1234.ts.net.", "messages-server", "100.64.0.10", 1, true)
	peers := map[string]*ipnstate.PeerStatus{"a": old, "b": renewed}
	// The old node keeps the exact name, offline: choose alone gives it back every time.
	if got := pick(peers, "messages-server", 1, ""); got != old {
		t.Errorf("without avoid: %v", got)
	}
	if got := pick(peers, "messages-server", 1, serverID); got != renewed {
		t.Errorf("passing over the old node: %v", got)
	}
	// The kept device online (the person asked during a moment's failure): it is chosen as before.
	old.Online = true
	if got := pick(peers, "messages-server", 1, serverID); got != old {
		t.Errorf("kept device online: %v", got)
	}
	// Offline and the only one on the name: it is the answer, not nothing.
	old.Online = false
	delete(peers, "b")
	if got := pick(peers, "messages-server", 1, serverID); got != old {
		t.Errorf("only the kept device: %v", got)
	}
}

func TestParseInterfaces(t *testing.T) {
	list := "wlan0\t30\t1500\tumb\t192.168.1.20/24,fe80::1/64\nlo\t1\t65536\tul\t127.0.0.1/8\nbad line"
	got := parseInterfaces(list)
	if len(got) != 2 || got[0].Name != "wlan0" || got[0].MTU != 1500 || len(got[0].AltAddrs) != 2 || !got[1].IsLoopback() || !got[0].IsUp() {
		t.Fatalf("got %+v", got)
	}
	if got := parseInterfaces("rmnet0\t5\t1400\tup\t"); len(got) != 1 || got[0].AltAddrs == nil {
		t.Errorf("an interface without addresses: %+v", got)
	}
}
