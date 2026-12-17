package webfetch

import (
	"context"
	"errors"
	"fmt"
	"net"
	"net/netip"
	"net/url"
	"strings"
	"sync"
	"time"
)

const urlLimit = 8192

// PublicURL reads an address fit to request: http or https, a public host, the scheme's own port, no credentials and
// not overlong. The fragment is dropped, since a site is never sent one.
func PublicURL(raw string) (*url.URL, error) {
	if len(raw) > urlLimit {
		return nil, ErrDestination
	}
	u, err := url.Parse(strings.TrimSpace(raw))
	if err != nil || u.User != nil || u.Opaque != "" || (u.Scheme != "http" && u.Scheme != "https") || !publicHost(u.Hostname()) {
		return nil, ErrDestination
	}
	// Another port of a public host can be a mail server or an admin page, which a stranger's link must not reach.
	if port := u.Port(); port != "" && !(u.Scheme == "https" && port == "443") && !(u.Scheme == "http" && port == "80") {
		return nil, ErrDestination
	}
	u.Fragment = ""
	return u, nil
}

// PublicMediaURL says whether MediaClient may download an address: PublicURL's rules, and https.
func PublicMediaURL(address *url.URL) bool {
	if address == nil {
		return false
	}
	u, err := PublicURL(address.String())
	return err == nil && u.Scheme == "https"
}

func publicHost(host string) bool {
	host = strings.ToLower(strings.TrimSuffix(host, "."))
	if ip, err := netip.ParseAddr(host); err == nil {
		return publicIP(ip)
	}
	// Single-label names and these local suffixes must not reach the resolver, where search domains and mDNS give them
	// a private meaning.
	if !strings.Contains(host, ".") || strings.ContainsAny(host, "%\\") {
		return false
	}
	for _, suffix := range []string{".localhost", ".local", ".internal", ".home", ".lan"} {
		if strings.HasSuffix(host, suffix) {
			return false
		}
	}
	return true
}

// What Go's own private, loopback and link-local tests let through and is still not the public internet.
var excludedNetworks = []netip.Prefix{
	netip.MustParsePrefix("0.0.0.0/8"),
	netip.MustParsePrefix("100.64.0.0/10"),
	netip.MustParsePrefix("192.0.0.0/24"),
	netip.MustParsePrefix("192.0.2.0/24"),
	netip.MustParsePrefix("192.88.99.0/24"),
	netip.MustParsePrefix("198.18.0.0/15"),
	netip.MustParsePrefix("198.51.100.0/24"),
	netip.MustParsePrefix("203.0.113.0/24"),
	netip.MustParsePrefix("240.0.0.0/4"),
	netip.MustParsePrefix("2001::/23"), // Special-purpose/transition addresses.
	netip.MustParsePrefix("2001:db8::/32"),
	netip.MustParsePrefix("2002::/16"), // 6to4 can embed an otherwise blocked IPv4 address.
	netip.MustParsePrefix("3fff::/20"),
}

var globalIPv6 = netip.MustParsePrefix("2000::/3")

// The cloud metadata address is link-local, so it is refused with the rest.
func publicIP(ip netip.Addr) bool {
	ip = ip.Unmap()
	if !ip.IsValid() || ip.Zone() != "" || !ip.IsGlobalUnicast() || ip.IsPrivate() || ip.IsLoopback() || ip.IsLinkLocalUnicast() {
		return false
	}
	if ip.Is6() && !globalIPv6.Contains(ip) {
		return false
	}
	for _, prefix := range excludedNetworks {
		if prefix.Contains(ip) {
			return false
		}
	}
	return true
}

type lookupFunc func(context.Context, string, string) ([]netip.Addr, error)
type dialFunc func(context.Context, string, string) (net.Conn, error)

// Resolves the name itself, refuses the lot if any answer is not public or is on one of this computer's own networks,
// and dials a checked address, so what is checked is what is dialed. TLS and Host still use the name. limit bounds it
// all, because net/http lets a dial run on after the request that wanted it has gone.
func publicDial(lookup lookupFunc, local func() []netip.Prefix, dial dialFunc, limit time.Duration) dialFunc {
	return func(ctx context.Context, network, address string) (net.Conn, error) {
		ctx, cancel := context.WithTimeout(ctx, limit)
		defer cancel()
		if ctx.Err() != nil {
			return nil, ErrRequest
		}
		host, port, err := net.SplitHostPort(address)
		if err != nil || !publicHost(host) {
			return nil, ErrDestination
		}
		var addresses []netip.Addr
		if ip, err := netip.ParseAddr(host); err == nil {
			addresses = []netip.Addr{ip}
		} else if addresses, err = lookup(ctx, "ip", host); err != nil || len(addresses) == 0 {
			return nil, requestError(err)
		}
		networks := local()
		for _, ip := range addresses {
			if !publicIP(ip) || onHostNetwork(ip, networks) {
				return nil, ErrDestination
			}
		}
		var failed error
		for _, ip := range addresses {
			conn, err := dial(ctx, network, net.JoinHostPort(ip.String(), port))
			if err == nil {
				return conn, nil
			}
			failed = err
			if ctx.Err() != nil {
				break
			}
		}
		return nil, requestError(failed)
	}
}

// Says no more than that a request failed, and whether it ran out of time: a host that didn't answer is no sign that
// the address expired, so the Instagram helper doesn't read its list again over one.
func requestError(err error) error {
	if errors.Is(err, context.DeadlineExceeded) {
		return fmt.Errorf("%w: %w", ErrRequest, context.DeadlineExceeded)
	}
	return ErrRequest
}

// A global IPv6 address is public by its range and can still be a neighbor on one of this computer's own networks: a
// router, a NAS or a printer, as much as 192.168.1.1 is.
func onHostNetwork(ip netip.Addr, networks []netip.Prefix) bool {
	ip = ip.Unmap()
	for _, network := range networks {
		if network.Contains(ip) {
			return true
		}
	}
	return false
}

// The networks of this computer's interface addresses, and for a global IPv6 address also the /64 it sits in: an
// address given as /128 (DHCPv6, a temporary address) still has its neighbors in that /64.
func hostNetworkPrefixes(addresses []net.Addr) []netip.Prefix {
	prefixes := []netip.Prefix{}
	for _, address := range addresses {
		network, ok := address.(*net.IPNet)
		if !ok {
			continue
		}
		ip, ok := netip.AddrFromSlice(network.IP)
		if !ok {
			continue
		}
		ones, bits := network.Mask.Size()
		if ip.Is4In6() {
			ip = ip.Unmap()
			if bits == 128 {
				ones -= 96
			}
		}
		// A length of zero (or a mask that is not one) says nothing about which addresses are neighbors, and taken as a
		// network it would refuse every address there is.
		if bits == 0 || ones <= 0 {
			continue
		}
		prefix, err := ip.Prefix(ones)
		if err != nil {
			continue
		}
		prefixes = append(prefixes, prefix)
		if ip.Is6() && ip.IsGlobalUnicast() && ones > 64 {
			if wide, err := ip.Prefix(64); err == nil {
				prefixes = append(prefixes, wide)
			}
		}
	}
	return prefixes
}

// What the interfaces say now. If they cannot be read, the other checks still stand.
func readHostNetworks() []netip.Prefix {
	addresses, err := net.InterfaceAddrs()
	if err != nil {
		return nil
	}
	return hostNetworkPrefixes(addresses)
}

// This computer's networks, read at most once a minute: the addresses change rarely (a new network, a renewed temporary
// IPv6 address).
func hostNetworks(read func() []netip.Prefix, now func() time.Time) func() []netip.Prefix {
	var mu sync.Mutex
	var held []netip.Prefix
	var readAt time.Time
	return func() []netip.Prefix {
		mu.Lock()
		defer mu.Unlock()
		if at := now(); readAt.IsZero() || at.Sub(readAt) >= time.Minute || at.Before(readAt) {
			held, readAt = read(), at
		}
		return held
	}
}
