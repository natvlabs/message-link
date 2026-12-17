package webfetch

import (
	"errors"
	"io"
	"net/http"
	"strings"
	"testing"
)

type fakeNetwork func(*http.Request) *http.Response

func (f fakeNetwork) RoundTrip(r *http.Request) (*http.Response, error) {
	answer := f(r)
	answer.Request = r
	if answer.Body == nil {
		answer.Body = io.NopCloser(strings.NewReader(""))
	}
	return answer, nil
}

func redirect(to string) *http.Response {
	return &http.Response{StatusCode: http.StatusFound, Header: http.Header{"Location": {to}}}
}

// Only a scheme's own port is asked, by either client: another port of a public host is a service no link should reach.
func TestAddressesFitToRequest(t *testing.T) {
	for address, want := range map[string]struct{ preview, media bool }{
		"https://public.example/a.gif":      {true, true},
		"https://public.example:443/a.gif":  {true, true},
		"HTTPS://public.example/a.gif":      {true, true},
		"http://public.example/a.gif":       {true, false},
		"http://public.example:80/a.gif":    {true, false},
		"https://public.example:8443/a.gif": {},
		"https://public.example:22/a.gif":   {},
		"https://public.example:80/a.gif":   {},
		"http://public.example:443/a.gif":   {},
		"https://user@public.example/a.gif": {},
		"https://10.0.0.7/a.gif":            {},
		"https://169.254.169.254/a.gif":     {},
		"https://printer.local/a.gif":       {},
		"file:///a.gif":                     {},
	} {
		parsed, err := http.NewRequest(http.MethodGet, address, nil)
		if err != nil {
			t.Fatal(err)
		}
		_, refused := PublicURL(address)
		if (refused == nil) != want.preview || PublicMediaURL(parsed.URL) != want.media {
			t.Errorf("%s: preview %v media %v", address, refused == nil, PublicMediaURL(parsed.URL))
		}
	}
	if PublicMediaURL(nil) {
		t.Error("no address was fit to request")
	}
}

// A redirect is held to the same rules as the address it came from, and can't be told where it came from.
func TestRedirectsAreHeldToTheSameRules(t *testing.T) {
	for _, test := range []struct {
		name, to string
		client   func(http.RoundTripper) *http.Client
		want     error
		requests int
	}{
		{"preview to a private address", "http://127.0.0.1/", PreviewClient, ErrDestination, 1},
		{"preview to another port", "https://public.example:8443/", PreviewClient, ErrDestination, 1},
		{"preview to http", "http://public.example/end", PreviewClient, nil, 2},
		{"preview in a loop", "/again", PreviewClient, ErrRequest, 6},
		{"media to a private address", "https://10.0.0.7/", MediaClient, ErrDestination, 1},
		{"media to another port", "https://public.example:8443/", MediaClient, ErrDestination, 1},
		{"media to http", "http://public.example/end", MediaClient, ErrDestination, 1},
		{"media to https", "https://public.example/end", MediaClient, nil, 2},
		{"media in a loop", "/again", MediaClient, ErrRequest, 6},
	} {
		t.Run(test.name, func(t *testing.T) {
			requests := 0
			client := test.client(fakeNetwork(func(r *http.Request) *http.Response {
				requests++
				for _, header := range []string{"Referer", "Cookie", "Authorization", "Proxy-Authorization"} {
					if requests > 1 && r.Header.Get(header) != "" {
						t.Errorf("the redirected request carried %s", header)
					}
				}
				if r.URL.Path == "/end" {
					return &http.Response{StatusCode: http.StatusOK}
				}
				return redirect(test.to)
			}))
			request, _ := http.NewRequest(http.MethodGet, "https://public.example/start?synthetic=1", nil)
			request.Header.Set("Authorization", "synthetic")
			request.Header.Set("Cookie", "synthetic=1")
			answer, err := client.Do(request)
			if answer != nil {
				answer.Body.Close()
			}
			if !errors.Is(err, test.want) || requests != test.requests {
				t.Fatalf("%v after %d requests", err, requests)
			}
		})
	}
}

// What the helpers use when they give no transport of their own: the guarded dialer, no proxy, no cookies and a limit.
func TestClientsUseTheGuardedNetwork(t *testing.T) {
	for name, client := range map[string]*http.Client{"preview": PreviewClient(nil), "media": MediaClient(nil)} {
		transport, ok := client.Transport.(*http.Transport)
		if !ok || transport.Proxy != nil || transport.DialContext == nil || client.Jar != nil || client.Timeout == 0 {
			t.Errorf("the %s client is not the guarded one", name)
			continue
		}
		for _, address := range []string{"10.0.0.7:443", "localhost:443", "[::1]:443"} {
			if conn, err := transport.DialContext(t.Context(), "tcp", address); !errors.Is(err, ErrDestination) {
				t.Errorf("the %s client dialed %s: %v %v", name, address, conn, err)
			}
		}
	}
}
