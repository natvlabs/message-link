// Package webfetch requests addresses that came from a message: a page someone linked, a picture a service named. Such
// an address is a stranger's choice, so a request goes only to a public host on its scheme's own port, carries nothing
// of the account's (no cookie, credential, referrer or proxy), and holds each redirect to the same rules. The helpers
// share this copy so that the rules can't differ between services.
package webfetch

import (
	"errors"
	"net"
	"net/http"
	"net/url"
	"time"
)

// Content-free on purpose, like every error from here: net/http's own can name the address.
var (
	// The address, a redirect or what the name resolves to isn't public, so asking again changes nothing.
	ErrDestination = errors.New("web destination is not public")
	ErrRequest     = errors.New("web request failed")
)

const maxRedirects = 5

// PreviewClient fetches a linked page and its picture, over https or http. A nil transport is the guarded network;
// tests give their own.
func PreviewClient(transport http.RoundTripper) *http.Client {
	if transport == nil {
		transport = guardedTransport(4*time.Second, 5*time.Second)
	}
	return client(transport, 8*time.Second, func(address *url.URL) bool {
		_, err := PublicURL(address.String())
		return err == nil
	})
}

// MediaClient downloads a file a service named on somebody else's host, over https only. It waits longer than
// PreviewClient, since the file can be a whole video. A nil transport is the guarded network; tests give their own.
func MediaClient(transport http.RoundTripper) *http.Client {
	if transport == nil {
		transport = guardedTransport(10*time.Second, 20*time.Second)
	}
	return client(transport, time.Minute, PublicMediaURL)
}

func client(transport http.RoundTripper, limit time.Duration, allowed func(*url.URL) bool) *http.Client {
	return &http.Client{Transport: transport, Timeout: limit,
		CheckRedirect: func(next *http.Request, via []*http.Request) error {
			if len(via) > maxRedirects {
				return ErrRequest
			}
			if !allowed(next.URL) {
				return ErrDestination
			}
			// The page that redirected isn't named to the next one. Nothing here sets the others.
			for _, header := range []string{"Referer", "Authorization", "Proxy-Authorization", "Cookie"} {
				next.Header.Del(header)
			}
			return nil
		}}
}

// connect bounds each address tried and the TLS handshake, answer the wait for the response's headers.
func guardedTransport(connect, answer time.Duration) *http.Transport {
	dialer := &net.Dialer{Timeout: connect}
	return &http.Transport{
		// Proxy is left nil, so no environment setting can route the request elsewhere or add credentials to it.
		DialContext:            publicDial(net.DefaultResolver.LookupNetIP, hostNetworks(readHostNetworks, time.Now), dialer.DialContext, 2*connect),
		TLSHandshakeTimeout:    connect,
		ResponseHeaderTimeout:  answer,
		MaxResponseHeaderBytes: 64 << 10,
		MaxIdleConns:           4,
		MaxIdleConnsPerHost:    2,
		IdleConnTimeout:        30 * time.Second,
	}
}
