package linkpreview

import (
	"bytes"
	"context"
	"errors"
	"image"
	"image/color"
	"image/png"
	"io"
	"net/http"
	"net/url"
	"strings"
	"testing"
	"time"

	"messagelink.local/webfetch"
)

type testTransport func(*http.Request) (*http.Response, error)

func (f testTransport) RoundTrip(req *http.Request) (*http.Response, error) { return f(req) }

func testResponse(req *http.Request, status int, mime, body string) *http.Response {
	return &http.Response{
		StatusCode: status, Header: http.Header{"Content-Type": {mime}},
		Body: io.NopCloser(strings.NewReader(body)), Request: req,
	}
}

// The app draws the same ends (Fixtures/link-end-cases.json in the contract harness).
func TestFirstAddress(t *testing.T) {
	for _, tc := range []struct{ text, want string }{
		{"look at https://example.test/article?ref=share&item=5", "https://example.test/article?ref=share&item=5"},
		{"See https://example.test/a. and https://example.test/b", "https://example.test/a"},
		{"ends in a question https://example.test/x?", "https://example.test/x"},
		{"No address in this synthetic message", ""},
		{"mailto:synthetic@example.test", ""},
		{"ftp://example.test/file", ""},
		{"file:///synthetic/local.jpg", ""},
		{"https://user:pass@example.test/x", ""},
		{"https://user:pass@example.test/x https://example.test/y", "https://example.test/y"},
		// Brackets that close the sentence rather than the address, before its punctuation or after it.
		{"(see https://example.test/a)", "https://example.test/a"},
		{"A shared link: (https://example.test/a).", "https://example.test/a"},
		{"(https://example.test/wiki/Thing_(disambiguation))", "https://example.test/wiki/Thing_(disambiguation)"},
		{"(See https://example.test/a.)", "https://example.test/a"},
		{"(Is it https://example.test/a?)", "https://example.test/a"},
		{"[(https://example.test/a)]", "https://example.test/a"},
		{"([https://example.test/a])", "https://example.test/a"},
		{"{See https://example.test/a.}", "https://example.test/a"},
		{"(See https://example.test/a(b).)", "https://example.test/a(b)"},
		{"https://example.test/a((b)", "https://example.test/a((b)"},
		{"[See https://[::1].]", "https://[::1]"},
	} {
		if got := FirstAddress(tc.text); got != tc.want {
			t.Errorf("%q gave %q, wanted %q", tc.text, got, tc.want)
		}
	}
	started := time.Now()
	if got := FirstAddress("https://example.test/a" + strings.Repeat(".)", 200_000)); got != "https://example.test/a" {
		t.Errorf("a long ending gave %d characters", len(got))
	}
	if took := time.Since(started); took > time.Second {
		t.Errorf("a long ending took %v", took)
	}
}

func TestGoogleMapsPlace(t *testing.T) {
	calls := 0
	fetcher := New(testTransport(func(req *http.Request) (*http.Response, error) {
		calls++
		if calls == 1 {
			response := testResponse(req, http.StatusFound, "text/html", "")
			response.Header.Set("Location", "https://www.google.com/maps/place/Caf%C3%A9+A%2FB+%26+C%2B%2B/@1,2,17z/data=!3m1")
			return response, nil
		}
		return testResponse(req, 200, "text/html", `<meta content="Google Maps" property="og:title">
			<meta content="Find local businesses, view maps and get driving directions in Google Maps." property="og:description">
			<meta content="https://public.example/map.jpg" property="og:image">`), nil
	}))
	got, err := fetcher.Page(context.Background(), "https://maps.app.goo.gl/example")
	if err != nil {
		t.Fatal(err)
	}
	if calls != 2 || got.Title != "Café A/B & C++" || got.Description != "" || got.ImageURL != "https://public.example/map.jpg" {
		t.Fatalf("unexpected place preview: %#v calls=%d", got, calls)
	}
}

func TestGoogleMapsPreservesPageDetails(t *testing.T) {
	for _, tc := range []struct{ link, title, want string }{
		{"https://www.google.com/maps/place/Park", "Park · Museum", "Park · Museum"},
		{"https://www.google.com/maps/@1,2,17z", "Google Maps", "Google Maps"},
		{"https://www.google.com/maps/place//data=!3m1", "Google Maps", "Google Maps"},
		{"https://www.google.com.example/maps/place/Park", "Google Maps", "Google Maps"},
		{"https://maps.google.com/maps/place/Park", "", "Park"},
	} {
		base, _ := url.Parse(tc.link)
		got, err := parse([]byte(`<meta property="og:title" content="`+tc.title+`">
			<meta property="og:description" content="Museum">
			<meta property="og:image" content="/photo.jpg">`), base)
		if err != nil || got.Title != tc.want || got.Description != "Museum" {
			t.Errorf("%s: got %#v, %v", tc.link, got, err)
		}
	}
}

func TestReadsOpenGraphAndResolvesAtFinalURL(t *testing.T) {
	var calls int
	fetcher := New(testTransport(func(req *http.Request) (*http.Response, error) {
		calls++
		for _, header := range []string{"Cookie", "Authorization", "Proxy-Authorization", "Referer"} {
			if req.Header.Get(header) != "" {
				t.Fatalf("unexpected credential or referrer header: %s", header)
			}
		}
		if calls == 1 {
			if req.URL.Fragment != "" {
				t.Fatal("fragment must not be sent")
			}
			response := testResponse(req, http.StatusFound, "text/html", "")
			response.Header.Set("Location", "https://public.example/final/page")
			response.Header.Set("Set-Cookie", "synthetic_cookie=should_not_be_sent")
			return response, nil
		}
		return testResponse(req, 200, "text/html; charset=UTF-8", `<html><head>
		<meta property="og:title" content="A &amp; B">
		<meta property="og:image" content="old.jpg">
		<meta property="og:image:secure_url" content="../cover.jpg?x=1&amp;y=2">
		<meta property="og:image:width" content="320">
		<meta property="og:image:height" content="480">
		<meta name="twitter:image" content="/ignored.jpg">
		</head><body><meta property="og:image" content="/body.jpg"></body></html>`), nil
	}))
	preview, err := fetcher.Page(context.Background(), "https://public.example/start?synthetic_secret=1#local")
	if err != nil {
		t.Fatal(err)
	}
	if calls != 2 || preview.Title != "A & B" || preview.ImageURL != "https://public.example/cover.jpg?x=1&y=2" || preview.Width != 320 || preview.Height != 480 {
		t.Fatalf("unexpected synthetic metadata: %#v calls=%d", preview, calls)
	}
}

func TestOpenGraphCandidatesAndTwitterFallback(t *testing.T) {
	base, _ := url.Parse("https://public.example/directory/page")
	tests := []struct {
		name, html, want string
		width, height    int64
	}{
		{"twitter", `<meta name="twitter:image" content="//images.example/card.png">`, "https://images.example/card.png", 0, 0},
		{"public fallback", `<meta property="og:image" content="http://127.0.0.1/a"><meta property="og:image:width" content="99"><meta property="og:image" content="/cover.jpg"><meta property="og:image:height" content="200">`, "https://public.example/cover.jpg", 0, 200},
		{"first image wins", `<meta property="og:image" content="/first.jpg"><meta property="og:image:width" content="300"><meta property="og:image" content="/second.jpg"><meta property="og:image:width" content="600">`, "https://public.example/first.jpg", 300, 0},
		{"invalid secure fallback", `<meta property="og:image" content="/cover.jpg"><meta property="og:image:secure_url" content="https://user:pass@images.example/private">`, "https://public.example/cover.jpg", 0, 0},
		{"invalid dimensions", `<meta PROPERTY="OG:IMAGE" CONTENT="/cover.jpg"><meta property="og:image:width" content="99999999"><meta property="og:image:height" content="-1">`, "https://public.example/cover.jpg", 0, 0},
	}
	for _, test := range tests {
		t.Run(test.name, func(t *testing.T) {
			result, err := parse([]byte(test.html), base)
			if err != nil || result.ImageURL != test.want || result.Width != test.width || result.Height != test.height {
				t.Fatalf("unexpected synthetic result: %#v, %v", result, err)
			}
		})
	}
	for _, body := range []string{
		`<title>Ordinary text</title><link rel="icon" href="/avatar.png">`,
		`<meta property="og:image" content="file:///private.png">`,
		`<meta property="og:image" content="http://169.254.169.254/private">`,
		`<body><meta property="og:image" content="https://public.example/body.jpg">`,
	} {
		if _, err := parse([]byte(body), base); !errors.Is(err, errMissing) {
			t.Fatalf("no usable metadata should produce missing preview: %v", err)
		}
	}
}

func TestRejectsNonpublicURLsBeforeTransport(t *testing.T) {
	fetcher := New(testTransport(func(*http.Request) (*http.Response, error) {
		t.Fatal("blocked destination reached transport")
		return nil, nil
	}))
	for _, value := range []string{
		"file:///etc/hosts", "data:image/png;base64,eA==", "javascript:alert(1)",
		"https://user:password@public.example/a", "https://localhost/a", "https://localhost./a",
		"https://machine/a", "http://thing.local/a", "http://thing.localhost/a", "https://thing.internal/a",
		"http://127.0.0.1/a", "http://10.0.0.1/a", "http://169.254.169.254/a", "http://100.64.0.1/a",
		"http://192.168.1.2/a", "http://172.16.0.1/a", "http://0.0.0.0/a", "http://224.0.0.1/a",
		"http://192.0.2.1/a", "http://198.18.0.1/a", "http://240.0.0.1/a", "http://[::1]/a",
		"http://[::ffff:127.0.0.1]/a", "http://[fc00::1]/a", "http://[fe80::1%25zone]/a",
		"http://[2001:db8::1]/a", "http://[2002:7f00:1::]/a", "https://public.example:0/a",
		"https://public.example:65536/a", "https://public.example:bad/a",
		"https://public.example:8443/a", "http://public.example:22/a", "https://public.example:80/a", "http://public.example:443/a",
		"https://public.example/" + strings.Repeat("x", 8192),
	} {
		if _, err := fetcher.Page(context.Background(), value); !errors.Is(err, webfetch.ErrDestination) {
			t.Errorf("expected destination rejection for synthetic URL %q, got %v", value, err)
		}
	}
}

func TestRedirectsCannotReachPrivateOrCredentialledDestinations(t *testing.T) {
	for _, destination := range []string{"http://127.0.0.1/", "http://[::1]/", "https://user:pass@public.example/", "file:///private"} {
		calls := 0
		fetcher := New(testTransport(func(req *http.Request) (*http.Response, error) {
			calls++
			response := testResponse(req, http.StatusFound, "text/html", "")
			response.Header.Set("Location", destination)
			return response, nil
		}))
		if _, err := fetcher.Page(context.Background(), "https://public.example/"); err == nil || calls != 1 {
			t.Fatalf("redirect was followed: calls=%d, err=%v", calls, err)
		}
	}
	calls := 0
	fetcher := New(testTransport(func(req *http.Request) (*http.Response, error) {
		calls++
		response := testResponse(req, http.StatusFound, "text/html", "")
		response.Header.Set("Location", "/again")
		return response, nil
	}))
	if _, err := fetcher.Page(context.Background(), "https://public.example/"); err == nil || calls != 6 {
		t.Fatalf("redirect cap should allow five hops: calls=%d err=%v", calls, err)
	}
}

func TestBoundsPageResponseAndSanitizesErrors(t *testing.T) {
	for _, test := range []struct {
		name, body, mime string
		status           int
		length           int64
	}{
		{"unsupported content", "synthetic binary", "application/pdf", 200, -1},
		{"status failure", "", "text/html", 403, -1},
	} {
		t.Run(test.name, func(t *testing.T) {
			fetcher := New(testTransport(func(req *http.Request) (*http.Response, error) {
				response := testResponse(req, test.status, test.mime, test.body)
				response.ContentLength = test.length
				return response, nil
			}))
			if _, err := fetcher.Page(context.Background(), "https://public.example/"); !errors.Is(err, errResponse) {
				t.Fatal(err)
			}
		})
	}
	// A page longer than the limit is read up to it, never past it, whether or not it declared its length: a large page
	// with nothing in its first MiB is missing a preview, not refused.
	for _, length := range []int64{-1, htmlLimit + 1} {
		fetcher := New(testTransport(func(req *http.Request) (*http.Response, error) {
			response := testResponse(req, 200, "text/html", strings.Repeat("x", htmlLimit+1))
			response.ContentLength = length
			return response, nil
		}))
		if _, err := fetcher.Page(context.Background(), "https://public.example/"); !errors.Is(err, errMissing) {
			t.Fatalf("length %d: %v", length, err)
		}
	}
	fetcher := New(testTransport(func(req *http.Request) (*http.Response, error) {
		return nil, errors.New("synthetic-secret: " + req.URL.String())
	}))
	_, err := fetcher.Page(context.Background(), "https://public.example/private?synthetic_secret=1")
	if err == nil || strings.Contains(err.Error(), "synthetic") || strings.Contains(err.Error(), "public.example") {
		t.Fatalf("fetch errors must omit all URLs and transport details: %v", err)
	}
}

// The measured shape of a YouTube watch page: about 1.4 MB, its og:image near 770 KB. The first MiB is read;
// a tag past it is not.
func TestReadsTheStartOfALongPage(t *testing.T) {
	page := func(at int) string {
		head := `<html><head><meta property="og:title" content="Long">`
		tag := `<meta property="og:image" content="/cover.jpg">`
		return head + strings.Repeat(" ", at-len(head)) + tag + strings.Repeat("x", 1_400_000-at)
	}
	read := func(body string) (*Preview, error) {
		fetcher := New(testTransport(func(req *http.Request) (*http.Response, error) {
			return testResponse(req, 200, "text/html", body), nil
		}))
		return fetcher.Page(context.Background(), "https://public.example/watch")
	}
	preview, err := read(page(770_000))
	if err != nil || preview.ImageURL != "https://public.example/cover.jpg" {
		t.Fatalf("a tag inside the first MiB was not read: %#v %v", preview, err)
	}
	if _, err := read(page(htmlLimit + 10)); !errors.Is(err, errMissing) {
		t.Fatalf("a tag past the limit was read: %v", err)
	}
}

func TestPictureValidatesBytesAndCapsDimensions(t *testing.T) {
	img := image.NewRGBA(image.Rect(0, 0, 2, 3))
	img.Set(0, 0, color.RGBA{R: 255, A: 255})
	var encoded bytes.Buffer
	if err := png.Encode(&encoded, img); err != nil {
		t.Fatal(err)
	}
	fetcher := New(testTransport(func(req *http.Request) (*http.Response, error) {
		// MIME comes from the image bytes, not a possibly incorrect server header.
		return testResponse(req, 200, "application/octet-stream", encoded.String()), nil
	}))
	data, mime, err := fetcher.Picture(context.Background(), "https://images.example/cover")
	if err != nil || mime != "image/png" || !bytes.Equal(data, encoded.Bytes()) {
		t.Fatalf("valid picture failed: mime=%s err=%v", mime, err)
	}
	for _, body := range []string{
		`<svg xmlns="http://www.w3.org/2000/svg"></svg>`,
		`<html>synthetic sign-in response</html>`,
		"\x89PNG\r\n\x1a\n", // Truncated signature is not a valid picture header.
		strings.Repeat("x", PictureLimit+1),
		// GIF header advertises 65535 x 65535 pixels, before any decoding allocation.
		"GIF89a\xff\xff\xff\xff\x00\x00\x00",
	} {
		fetcher := New(testTransport(func(req *http.Request) (*http.Response, error) {
			return testResponse(req, 200, "image/png", body), nil
		}))
		if _, _, err := fetcher.Picture(context.Background(), "https://images.example/cover"); !errors.Is(err, errResponse) {
			t.Fatalf("invalid image body was accepted: %v", err)
		}
	}
}

// The card shows what a page says about itself: Open Graph first, then Twitter's tag, then the plain meta description.
func TestReadsTheDescription(t *testing.T) {
	base, _ := url.Parse("https://example.com/")
	for body, want := range map[string]string{
		`<meta property="og:description" content="From Open Graph"><meta name="description" content="Plain"><meta property="og:image" content="https://example.com/a.jpg">`: "From Open Graph",
		`<meta name="twitter:description" content="From Twitter"><meta name="description" content="Plain"><meta property="og:image" content="https://example.com/a.jpg">`:   "From Twitter",
		`<meta name="description" content="  Plain   words  "><meta property="og:image" content="https://example.com/a.jpg">`:                                               "Plain words",
	} {
		result, err := parse([]byte("<html><head>"+body+"</head></html>"), base)
		if err != nil || result.Description != want {
			t.Fatalf("description came out as %+v (%v), wanted %q", result, err, want)
		}
	}
}

// A page held to some hosts is not followed off them, by its own address or a redirect.
func TestPageWithinStaysOnItsHosts(t *testing.T) {
	for _, tc := range []struct {
		start, redirect string
		want            []string
		ok              bool
	}{
		{"https://post.example/a", "", []string{"post.example"}, true},
		{"https://post.example/a", "https://post.example/b", []string{"post.example", "post.example"}, true},
		{"https://post.example/a", "https://stranger.example/b", []string{"post.example"}, false},
		{"https://post.example/a", "https://10.0.0.7/b", []string{"post.example"}, false},
		{"https://stranger.example/a", "", nil, false},
	} {
		var asked []string
		fetcher := New(testTransport(func(req *http.Request) (*http.Response, error) {
			asked = append(asked, req.URL.Hostname())
			if len(asked) == 1 && tc.redirect != "" {
				response := testResponse(req, http.StatusFound, "text/html", "")
				response.Header.Set("Location", tc.redirect)
				return response, nil
			}
			return testResponse(req, 200, "text/html", `<meta property="og:image" content="https://public.example/a.jpg">`), nil
		}))
		preview, err := fetcher.PageWithin(context.Background(), tc.start, func(address *url.URL) bool {
			return address.Hostname() == "post.example" || address.Hostname() == "10.0.0.7"
		})
		if (err == nil && preview != nil) != tc.ok || strings.Join(asked, " ") != strings.Join(tc.want, " ") {
			t.Errorf("%s to %q: asked %v, %v", tc.start, tc.redirect, asked, err)
		}
	}
}
