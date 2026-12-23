package main

import (
	"context"
	"encoding/hex"
	"net"
	"net/netip"
	"strings"

	"messagelink.local/localdoor"
	"tailscale.com/ipn/ipnstate"
)

// The dial door is how the server's own connections reach one of the owner's devices on the tailnet: the Hermes backend's, to a Hermes on another
// computer. This node is in userspace, so the server has no route to a tailnet address of its own. It connects to a local door (localdoor) instead,
// with the secret it gave on this process's input ("dial <hex>", commands), and the door connects through the node. Only the owner's own untagged
// devices are reached, by the rule that admits devices to the server (admit), and none from a tagged node, which can't tell whose a device is; so the
// server can't use it to reach anything else.

// dialSecret reads the secret of a "dial <hex>" line, or says it isn't one.
func dialSecret(line string) ([]byte, bool) {
	text, ok := strings.CutPrefix(line, "dial ")
	if !ok || len(text) != 2*localdoor.SecretLength {
		return nil, false
	}
	secret, err := hex.DecodeString(text)
	return secret, err == nil
}

// findPeer is the device host names among the node's peers: by one of its tailnet addresses, or by its name (its MagicDNS name, whole or its first label,
// or the name it gave itself), with the address to connect to.
func findPeer(status *ipnstate.Status, host string) (*ipnstate.PeerStatus, netip.Addr, bool) {
	if addr, err := netip.ParseAddr(host); err == nil {
		addr = addr.Unmap()
		for _, peer := range status.Peer {
			if peer == nil {
				continue
			}
			for _, ip := range peer.TailscaleIPs {
				if ip == addr {
					return peer, addr, true
				}
			}
		}
		return nil, netip.Addr{}, false
	}
	name := strings.ToLower(strings.TrimSuffix(host, "."))
	for _, peer := range status.Peer {
		if peer == nil || len(peer.TailscaleIPs) == 0 {
			continue
		}
		dns := strings.ToLower(strings.TrimSuffix(peer.DNSName, "."))
		first := strings.SplitN(dns, ".", 2)[0]
		if dns == name || first == name || strings.EqualFold(peer.HostName, name) {
			addr := peer.TailscaleIPs[0]
			if v4 := firstV4(peer.TailscaleIPs); v4 != "" {
				addr = netip.MustParseAddr(v4)
			}
			return peer, addr, true
		}
	}
	return nil, netip.Addr{}, false
}

// dialTarget is the address to connect to for host, or the answer and, for a device refused, the log word why. A device that isn't the owner's is
// answered as no device at all.
func dialTarget(self *identity, status *ipnstate.Status, host string) (netip.Addr, byte, string) {
	if status.BackendState == "NeedsLogin" {
		return netip.Addr{}, localdoor.SignedOut, ""
	}
	if self == nil || status.BackendState != "Running" {
		return netip.Addr{}, localdoor.Off, ""
	}
	// A tagged node can't tell the owner's devices from anyone's (admit lets every untagged one in), so it reaches none: the way out is for the owner's.
	if self.tagged {
		return netip.Addr{}, localdoor.NoDevice, "tagged_self"
	}
	peer, addr, found := findPeer(status, host)
	if !found {
		return netip.Addr{}, localdoor.NoDevice, "no_device"
	}
	if allowed, why := admit(*self, identity{user: int64(peer.UserID), tagged: peer.Tags != nil && peer.Tags.Len() > 0}); !allowed {
		return netip.Addr{}, localdoor.NoDevice, why
	}
	return addr, localdoor.Open, ""
}

// dialPeer connects to port on the owner's device host, through the node. The server never asks for a device by its id.
func (d *door) dialPeer(ctx context.Context, host, id string, port uint16) (net.Conn, byte) {
	if id != "" {
		return nil, localdoor.NoDevice
	}
	status, err := d.status(ctx, true)
	if err != nil {
		return nil, localdoor.Off
	}
	// Who this node is, from the status just read rather than the watch's last look: a node tagged since then must reach nobody now.
	var self *identity
	if status.Self != nil {
		self = &identity{user: int64(status.Self.UserID), tagged: status.Self.Tags != nil && status.Self.Tags.Len() > 0}
	}
	addr, answer, why := dialTarget(self, status, host)
	if why != "" {
		d.dialRefused.note("tailnet dial refused reason=" + why)
	}
	if answer != localdoor.Open {
		return nil, answer
	}
	conn, err := d.through(ctx, "tcp", netip.AddrPortFrom(addr, port).String())
	if err != nil {
		d.dialFailures.note("tailnet dial failed reason=connect")
		return nil, localdoor.NoConnection
	}
	d.dialed.Add(1)
	return conn, localdoor.Open
}
