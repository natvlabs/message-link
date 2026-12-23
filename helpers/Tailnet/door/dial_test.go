package main

import (
	"context"
	"net/netip"
	"strings"
	"testing"

	"messagelink.local/localdoor"
	"tailscale.com/ipn/ipnstate"
	"tailscale.com/tailcfg"
	"tailscale.com/types/key"
	"tailscale.com/types/views"
)

func TestDialSecret(t *testing.T) {
	good := strings.Repeat("ab", localdoor.SecretLength)
	if secret, ok := dialSecret("dial " + good); !ok || len(secret) != localdoor.SecretLength || secret[0] != 0xab {
		t.Fatalf("dialSecret(good) = %x, %v", secret, ok)
	}
	for _, line := range []string{"dial", "dial ", "dial " + good[2:], "dial " + good + "00", "dial " + strings.Repeat("zz", localdoor.SecretLength), "DIAL " + good, " dial " + good} {
		if _, ok := dialSecret(line); ok {
			t.Errorf("dialSecret(%.12q) was taken", line)
		}
	}
}

func TestDialPeerTakesNoNodeID(t *testing.T) {
	if conn, answer := (&door{}).dialPeer(context.Background(), "hermes-vm", "nS3rver1CNTRL", 8642); conn != nil || answer != localdoor.NoDevice {
		t.Fatalf("answer %d, connection %v", answer, conn)
	}
}

func peer(name, dns string, user tailcfg.UserID, tags []string, ips ...string) *ipnstate.PeerStatus {
	p := &ipnstate.PeerStatus{HostName: name, DNSName: dns, UserID: user}
	for _, ip := range ips {
		p.TailscaleIPs = append(p.TailscaleIPs, netip.MustParseAddr(ip))
	}
	if tags != nil {
		v := views.SliceOf(tags)
		p.Tags = &v
	}
	return p
}

func TestDialTarget(t *testing.T) {
	var k1, k2, k3, k4 key.NodePublic
	k1 = key.NewNode().Public()
	k2 = key.NewNode().Public()
	k3 = key.NewNode().Public()
	k4 = key.NewNode().Public()
	status := &ipnstate.Status{BackendState: "Running", Peer: map[key.NodePublic]*ipnstate.PeerStatus{
		k1: peer("Hermes-VM", "hermes-vm.tail1234.ts.net.", 1, nil, "100.64.0.5", "fd7a:115c:a1e0::5"),
		k2: peer("laptop", "laptop.tail1234.ts.net.", 2, nil, "100.64.0.6"),
		k3: peer("svc", "svc.tail1234.ts.net.", 0, []string{"tag:server"}, "100.64.0.7"),
		k4: peer("v6only", "v6only.tail1234.ts.net.", 1, nil, "fd7a:115c:a1e0::8"),
	}}
	owner := &identity{user: 1}
	cases := []struct {
		host   string
		self   *identity
		addr   string
		answer byte
		why    string
	}{
		{"100.64.0.5", owner, "100.64.0.5", localdoor.Open, ""},
		{"fd7a:115c:a1e0::5", owner, "fd7a:115c:a1e0::5", localdoor.Open, ""},
		{"::ffff:100.64.0.5", owner, "100.64.0.5", localdoor.Open, ""},
		{"hermes-vm", owner, "100.64.0.5", localdoor.Open, ""},
		{"hermes-vm.tail1234.ts.net", owner, "100.64.0.5", localdoor.Open, ""},
		{"HERMES-VM.tail1234.ts.net.", owner, "100.64.0.5", localdoor.Open, ""},
		{"v6only", owner, "fd7a:115c:a1e0::8", localdoor.Open, ""},
		// Another person's device, and a tagged one: never reached, and said as no device.
		{"100.64.0.6", owner, "", localdoor.NoDevice, "other_user"},
		{"laptop", owner, "", localdoor.NoDevice, "other_user"},
		{"svc", owner, "", localdoor.NoDevice, "tagged"},
		{"100.64.0.99", owner, "", localdoor.NoDevice, "no_device"},
		{"elsewhere.example.com", owner, "", localdoor.NoDevice, "no_device"},
		// A tagged door can tell nobody apart, so it reaches nobody, the owner's own devices included.
		{"laptop", &identity{tagged: true}, "", localdoor.NoDevice, "tagged_self"},
		{"hermes-vm", &identity{tagged: true}, "", localdoor.NoDevice, "tagged_self"},
		{"hermes-vm", nil, "", localdoor.Off, ""},
	}
	for _, c := range cases {
		addr, answer, why := dialTarget(c.self, status, c.host)
		if answer != c.answer || why != c.why || (c.addr != "" && addr != netip.MustParseAddr(c.addr)) {
			t.Errorf("dialTarget(%q) = %v, %d, %q; want %s, %d, %q", c.host, addr, answer, why, c.addr, c.answer, c.why)
		}
	}
	signedOut := &ipnstate.Status{BackendState: "NeedsLogin"}
	if _, answer, _ := dialTarget(owner, signedOut, "hermes-vm"); answer != localdoor.SignedOut {
		t.Errorf("signed out: answer %d", answer)
	}
	starting := &ipnstate.Status{BackendState: "Starting", Peer: status.Peer}
	if _, answer, _ := dialTarget(owner, starting, "hermes-vm"); answer != localdoor.Off {
		t.Errorf("starting: answer %d", answer)
	}
}
