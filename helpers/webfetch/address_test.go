package webfetch

import (
	"context"
	"errors"
	"net"
	"net/netip"
	"strings"
	"testing"
	"time"
)

func noHostNetworks() []netip.Prefix { return nil }

func TestDialPinsCheckedDNSResult(t *testing.T) {
	lookupCalls, dialCalls := 0, 0
	lookup := func(ctx context.Context, network, host string) ([]netip.Addr, error) {
		lookupCalls++
		if host != "public.example" || network != "ip" {
			t.Fatal("unexpected resolver input")
		}
		return []netip.Addr{netip.MustParseAddr("8.8.8.8")}, nil
	}
	dial := func(ctx context.Context, network, address string) (net.Conn, error) {
		dialCalls++
		if address != "8.8.8.8:443" {
			t.Fatal("transport must dial checked IP, never resolve hostname again")
		}
		return nil, errors.New("offline synthetic connection failure")
	}
	_, err := publicDial(lookup, noHostNetworks, dial, time.Minute)(context.Background(), "tcp", "public.example:443")
	if !errors.Is(err, ErrRequest) || lookupCalls != 1 || dialCalls != 1 {
		t.Fatalf("DNS check/dial mismatch: %v %d %d", err, lookupCalls, dialCalls)
	}
	for _, ips := range [][]netip.Addr{
		{netip.MustParseAddr("127.0.0.1")},
		{netip.MustParseAddr("8.8.8.8"), netip.MustParseAddr("10.1.1.1")},
		{netip.MustParseAddr("::ffff:192.168.1.1")},
	} {
		lookup := func(context.Context, string, string) ([]netip.Addr, error) { return ips, nil }
		blockedDial := func(context.Context, string, string) (net.Conn, error) {
			t.Fatal("nonpublic DNS result reached dial")
			return nil, nil
		}
		if _, err := publicDial(lookup, noHostNetworks, blockedDial, time.Minute)(context.Background(), "tcp", "public.example:443"); !errors.Is(err, ErrDestination) {
			t.Fatal(err)
		}
	}
	if !publicIP(netip.MustParseAddr("2606:4700:4700::1111")) || !publicIP(netip.MustParseAddr("8.8.8.8")) {
		t.Fatal("public IPv4 and IPv6 must be accepted")
	}
	canceled, cancel := context.WithCancel(context.Background())
	cancel()
	beforeLookups, beforeDials := lookupCalls, dialCalls
	if _, err := publicDial(lookup, noHostNetworks, dial, time.Minute)(canceled, "tcp", "public.example:443"); !errors.Is(err, ErrRequest) || lookupCalls != beforeLookups || dialCalls != beforeDials {
		t.Fatal("canceled work must not start DNS or dial")
	}
}

// An address that doesn't answer isn't the end of it: the next one the name has is tried.
func TestDialTriesEachAddress(t *testing.T) {
	lookup := func(context.Context, string, string) ([]netip.Addr, error) {
		return []netip.Addr{netip.MustParseAddr("2606:4700:4700::1111"), netip.MustParseAddr("8.8.8.8")}, nil
	}
	near, far := net.Pipe()
	defer near.Close()
	defer far.Close()
	dial := func(_ context.Context, _, address string) (net.Conn, error) {
		if address != "8.8.8.8:443" {
			return nil, context.DeadlineExceeded
		}
		return near, nil
	}
	if conn, err := publicDial(lookup, noHostNetworks, dial, time.Minute)(t.Context(), "tcp", "public.example:443"); err != nil || conn != near {
		t.Fatalf("the second address was not used: %v", err)
	}
}

// The caller can tell a host that ran out of time from one that failed, and neither says which host it was.
func TestDialSaysWhenTimeRanOut(t *testing.T) {
	address := []netip.Addr{netip.MustParseAddr("8.8.8.8")}
	for _, test := range []struct {
		name         string
		lookup, dial error
		timedOut     bool
	}{
		{"connection timed out", nil, context.DeadlineExceeded, true},
		{"connection refused", nil, errors.New("synthetic refusal"), false},
		{"name lookup timed out", context.DeadlineExceeded, nil, true},
		{"no such name", errors.New("synthetic lookup"), nil, false},
	} {
		lookup := func(context.Context, string, string) ([]netip.Addr, error) { return address, test.lookup }
		dial := func(_ context.Context, network, to string) (net.Conn, error) {
			return nil, &net.OpError{Op: "dial", Net: network, Addr: &net.TCPAddr{IP: net.ParseIP("8.8.8.8"), Port: 443}, Err: test.dial}
		}
		_, err := publicDial(lookup, noHostNetworks, dial, time.Minute)(t.Context(), "tcp", "public.example:443")
		if !errors.Is(err, ErrRequest) || errors.Is(err, context.DeadlineExceeded) != test.timedOut ||
			strings.Contains(err.Error(), "8.8.8.8") || strings.Contains(err.Error(), "public.example") {
			t.Errorf("%s: %v", test.name, err)
		}
	}
}

// A global IPv6 address passes every range check and can still be a neighbor on this computer's own network. A name
// that resolves into one of this computer's networks, or such an address written in the link, is never dialed.
func TestDialRefusesThisComputersNetworks(t *testing.T) {
	local := func() []netip.Prefix { return []netip.Prefix{netip.MustParsePrefix("2600:1f18:1:2::/64")} }
	lookup := func(context.Context, string, string) ([]netip.Addr, error) {
		return []netip.Addr{netip.MustParseAddr("2600:1f18:1:2::1")}, nil
	}
	dialed := 0
	dial := func(context.Context, string, string) (net.Conn, error) {
		dialed++
		return nil, errors.New("offline synthetic connection failure")
	}
	for _, address := range []string{"neighbor.example:443", "[2600:1f18:1:2::1]:443"} {
		if _, err := publicDial(lookup, local, dial, time.Minute)(context.Background(), "tcp", address); !errors.Is(err, ErrDestination) {
			t.Fatalf("%s on this computer's network: %v", address, err)
		}
	}
	if dialed != 0 {
		t.Fatal("an address on this computer's network was dialed")
	}
	// The same address elsewhere is dialed as before.
	elsewhere := func(context.Context, string, string) ([]netip.Addr, error) {
		return []netip.Addr{netip.MustParseAddr("2606:4700:4700::1111")}, nil
	}
	if _, err := publicDial(elsewhere, local, dial, time.Minute)(context.Background(), "tcp", "public.example:443"); !errors.Is(err, ErrRequest) || dialed != 1 {
		t.Fatalf("a public address off this computer's networks: %v, dialed %d", err, dialed)
	}
}

// An interface address given as /128 still has its neighbors in its /64; IPv4 addresses in IPv6 form keep their own
// network length; a length of zero is not taken as a network.
func TestHostNetworkPrefixesFromInterfaceAddresses(t *testing.T) {
	prefixes := hostNetworkPrefixes([]net.Addr{
		&net.IPNet{IP: net.ParseIP("2600:1f18:1:2::5"), Mask: net.CIDRMask(128, 128)},
		&net.IPNet{IP: net.ParseIP("203.0.113.7"), Mask: net.CIDRMask(24, 32)},
		&net.IPNet{IP: net.ParseIP("198.51.100.9"), Mask: net.CIDRMask(120, 128)},
		&net.IPNet{IP: net.ParseIP("2001:db8::1"), Mask: net.CIDRMask(0, 128)},
		&net.IPAddr{IP: net.ParseIP("192.0.2.1")},
	})
	want := []string{"2600:1f18:1:2::5/128", "2600:1f18:1:2::/64", "203.0.113.0/24", "198.51.100.0/24"}
	if len(prefixes) != len(want) {
		t.Fatalf("prefixes %v, want %v", prefixes, want)
	}
	for i, prefix := range prefixes {
		if prefix.String() != want[i] {
			t.Fatalf("prefixes %v, want %v", prefixes, want)
		}
	}
	if !onHostNetwork(netip.MustParseAddr("2600:1f18:1:2::1"), prefixes) || !onHostNetwork(netip.MustParseAddr("::ffff:203.0.113.200"), prefixes) ||
		onHostNetwork(netip.MustParseAddr("2600:1f18:1:3::1"), prefixes) {
		t.Fatal("membership of this computer's networks")
	}
}

func TestHostNetworksAreReadAtMostOnceAMinute(t *testing.T) {
	now := time.Now()
	reads := 0
	networks := hostNetworks(func() []netip.Prefix {
		reads++
		return []netip.Prefix{netip.MustParsePrefix("2600:1f18:1:2::/64")}
	}, func() time.Time { return now })
	networks()
	now = now.Add(59 * time.Second)
	if len(networks()) != 1 || reads != 1 {
		t.Fatalf("read %d times within a minute", reads)
	}
	now = now.Add(time.Second)
	if networks(); reads != 2 {
		t.Fatalf("read %d times after a minute", reads)
	}
}
