package main

import (
	"context"
	"errors"
	"fmt"
	"io"
	"net/http"
	"net/url"
	"strings"
	"time"

	"go.mau.fi/mautrix-meta/pkg/messagix/httpclient"
	"go.mau.fi/mautrix-meta/pkg/messagix/useragent"

	"messagelink.local/webfetch"
)

// A download through the session carries every cookie and x-csrftoken, x-ig-www-claim and x-fb-lsd beside them, so it
// is made only to Meta's own hosts, and a redirect keeps the session only as far as the same hosts: Go drops the
// cookie on a redirect to another domain but forwards every other header. Anything else Instagram names — a GIF on
// Giphy, say — is fetched anonymously instead, as upstream fetches all media: no cookie, no session header, and only to
// a public address. Matches the Messenger helper.
var mediaHosts = []string{"fbcdn.net", "fbsbx.com", "cdninstagram.com", "facebook.com", "instagram.com", "messenger.com", "whatsapp.net"}

// Content-free on purpose: nothing about the address or the response is in them.
var (
	errMediaRefused  = errors.New("media address refused")
	errMediaTooLarge = errors.New("media is larger than the limit")
)

func metaMediaURL(address *url.URL) bool {
	if address == nil || !strings.EqualFold(address.Scheme, "https") {
		return false
	}
	host := strings.TrimSuffix(strings.ToLower(address.Hostname()), ".")
	for _, allowed := range mediaHosts {
		// On a dot boundary, so evilfbcdn.net is not fbcdn.net.
		if host == allowed || strings.HasSuffix(host, "."+allowed) {
			return true
		}
	}
	return false
}

// Whether an address is fetched through the session.
func sessionMedia(source string) bool {
	address, err := url.Parse(source)
	return err == nil && metaMediaURL(address)
}

// The anonymous fetch. Tests give a download their own.
var anonymousMedia = webfetch.MediaClient(nil)

// Refused here rather than failed there: reading the conversation again would only name the same address or file.
func refusedMedia(err error) bool {
	return errors.Is(err, errMediaRefused) || errors.Is(err, webfetch.ErrDestination) || errors.Is(err, errMediaTooLarge)
}

// What a download takes of the session: its client, and the headers it signs with. Copied during the call's turn in the
// queue, because a call running beside the download may be replacing the page settings the headers are built from, and
// those are not guarded.
type mediaSession struct {
	client  http.Client
	headers http.Header
}

func signMedia(session *httpclient.HTTPClient) mediaSession {
	return mediaSession{*session.HTTP, session.BuildHeaders(true, false)}
}

// One download, held to mediaLimit before anything is buffered: a declared length above it is refused unread, and a
// body is read no further than one byte past it. Upstream's request loop read the whole body first and compared
// afterwards. A Meta address goes through the session, with upstream's retries kept as they were: a connection that
// failed or a 5xx is asked again after the same backoff. Any other https address, or a Meta address redirecting off
// Meta, is fetched once through anonymous; the bool says which happened. Plain http is refused.
func fetchMedia(ctx context.Context, session mediaSession, anonymous *http.Client, source string) (*http.Response, []byte, bool, error) {
	address, err := url.Parse(source)
	if err != nil {
		return nil, nil, false, errMediaRefused
	}
	if !metaMediaURL(address) {
		if !webfetch.PublicMediaURL(address) {
			return nil, nil, false, errMediaRefused
		}
		resp, body, err := fetchAnonymously(ctx, anonymous, address)
		return resp, body, true, err
	}
	client := session.client
	follow := client.CheckRedirect
	client.CheckRedirect = func(next *http.Request, via []*http.Request) error {
		if !metaMediaURL(next.URL) {
			// The session stops here; the rest is asked for anonymously, below.
			return http.ErrUseLastResponse
		}
		if follow != nil {
			return follow(next, via)
		}
		if len(via) >= 10 {
			return httpclient.ErrTooManyRedirects
		}
		return nil
	}
	for attempt := 1; ; attempt++ {
		request, err := http.NewRequestWithContext(ctx, http.MethodGet, source, nil)
		if err != nil {
			return nil, nil, false, errMediaRefused
		}
		request.Header = session.headers.Clone()
		resp, body, err := fetchBounded(&client, request)
		if err == nil && resp.StatusCode >= http.StatusMultipleChoices && resp.Header.Get("Location") != "" {
			next, invalid := resp.Location()
			if invalid != nil || !webfetch.PublicMediaURL(next) {
				return resp, nil, false, errMediaRefused
			}
			resp, body, err = fetchAnonymously(ctx, anonymous, next)
			return resp, body, true, err
		}
		if err == nil || attempt > httpclient.MaxHTTPRetries || ctx.Err() != nil || refusedMedia(err) ||
			httpclient.IsPermanentRequestError(err) || (resp != nil && resp.StatusCode < http.StatusInternalServerError) {
			return resp, body, false, err
		}
		select {
		case <-time.After(time.Duration(attempt) * 3 * time.Second):
		case <-ctx.Done():
			return resp, nil, false, ctx.Err()
		}
	}
}

// A fresh request carrying nothing but an ordinary User-Agent.
func fetchAnonymously(ctx context.Context, client *http.Client, address *url.URL) (*http.Response, []byte, error) {
	if !webfetch.PublicMediaURL(address) {
		return nil, nil, errMediaRefused
	}
	request, err := http.NewRequestWithContext(ctx, http.MethodGet, address.String(), nil)
	if err != nil {
		return nil, nil, errMediaRefused
	}
	request.Header.Set("User-Agent", useragent.UserAgent)
	return fetchBounded(client, request)
}

// A redirect the client was told to stop at comes back as it is, unread, for the caller to follow.
func fetchBounded(client *http.Client, request *http.Request) (*http.Response, []byte, error) {
	resp, err := client.Do(request)
	if resp != nil {
		defer resp.Body.Close()
	}
	if err != nil {
		return resp, nil, err
	}
	if resp.StatusCode >= http.StatusBadRequest {
		return resp, nil, fmt.Errorf("%w %d", httpclient.ErrUnexpectedError, resp.StatusCode)
	}
	if resp.StatusCode >= http.StatusMultipleChoices {
		return resp, nil, nil
	}
	if resp.ContentLength > mediaLimit {
		return resp, nil, errMediaTooLarge
	}
	body, err := io.ReadAll(io.LimitReader(resp.Body, mediaLimit+1))
	if err != nil {
		return resp, nil, err
	}
	if len(body) > mediaLimit {
		return resp, nil, errMediaTooLarge
	}
	return resp, body, nil
}
