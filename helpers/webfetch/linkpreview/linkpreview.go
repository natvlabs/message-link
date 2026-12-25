// Package linkpreview reads what a linked page says about itself, its title, description and sharing picture, for the card
// a helper draws under a message whose service sent none.
package linkpreview

import (
	"bytes"
	"context"
	"errors"
	"image"
	_ "image/gif"
	"image/jpeg"
	"image/png"
	"io"
	"mime"
	"net/http"
	"net/url"
	"regexp"
	"strconv"
	"strings"

	"golang.org/x/image/webp"
	"golang.org/x/net/html"

	"messagelink.local/webfetch"
)

const (
	htmlLimit = 1 << 20
	// PictureLimit is the largest picture Picture gives, in bytes.
	PictureLimit = 5 << 20
	// A WebP picture is decoded in full to be drawn again as JPEG or PNG, so it gets a tighter bound than a picture that is
	// passed on as it came: 16 million pixels is 64 MiB decoded. Pictures published for sharing are around 1200 by 630.
	webpPixelLimit = 16_000_000
)

// Content-free, like webfetch's. Callers must not log net/http's errors, which can include the message's URL, or any
// metadata returned by the website.
var (
	errResponse = errors.New("preview response is unsupported or too large")
	errMissing  = errors.New("preview picture is unavailable")
)

// Preview is a page's card. Width and Height are the picture's as the page gives them, or 0.
type Preview struct {
	Title string
	// What the page says about itself, for the line under the title in the card.
	Description   string
	ImageURL      string
	Width, Height int64
}

var addresses = regexp.MustCompile(`https?://[^\s<>"'` + "`" + `]+`)

// FirstAddress is the one link a message gets a card for: the first real web address in its text. The punctuation after
// one, and the brackets closed after it that it never opened, belong to the sentence around it, as the app reads them
// (MessageText.WrittenAddress).
func FirstAddress(text string) string {
	for _, match := range addresses.FindAllString(text, -1) {
		match = match[:addressEnd(match)]
		// Credentials in an address would be sent to the website; such a link is never fetched.
		if parsed, err := url.Parse(match); err == nil && parsed.User == nil && parsed.Host != "" {
			return match
		}
	}
	return ""
}

func addressEnd(address string) int {
	unopened := map[byte]int{}
	for _, pair := range []string{"()", "[]", "{}"} {
		unopened[pair[1]] = strings.Count(address, pair[1:]) - strings.Count(address, pair[:1])
	}
	end := len(address)
	for ; end > 0; end-- {
		last := address[end-1]
		if strings.IndexByte(".,;:!?", last) >= 0 {
			continue
		}
		if unopened[last] <= 0 {
			break
		}
		unopened[last]--
	}
	return end
}

// Fetcher asks for pages and pictures, never through a Google or Messenger session.
type Fetcher struct{ client *http.Client }

// New gives a fetcher over the guarded network, or over a test's transport when there is one.
func New(transport http.RoundTripper) *Fetcher {
	return &Fetcher{client: webfetch.PreviewClient(transport)}
}

// A page longer than limit is cut at limit when prefix is set, and refused otherwise. The tags a preview reads sit in the
// head, and some pages are far longer than any head: a YouTube watch page measured about 1.4 MB, with its og:image near
// 770 KB, so refusing it whole would lose every YouTube card. A picture is never cut.
func get(ctx context.Context, client *http.Client, rawURL, accept string, limit int64, prefix bool) ([]byte, *http.Response, error) {
	u, err := webfetch.PublicURL(rawURL)
	if err != nil {
		return nil, nil, err
	}
	req, err := http.NewRequestWithContext(ctx, http.MethodGet, u.String(), nil)
	if err != nil {
		return nil, nil, webfetch.ErrRequest
	}
	req.Header.Set("User-Agent", "Messages-LinkPreview/1.0")
	req.Header.Set("Accept", accept)
	resp, err := client.Do(req)
	if err != nil {
		return nil, nil, webfetch.ErrRequest
	}
	defer resp.Body.Close()
	if resp.StatusCode < 200 || resp.StatusCode >= 300 || (!prefix && resp.ContentLength > limit) {
		return nil, nil, errResponse
	}
	body, err := io.ReadAll(io.LimitReader(resp.Body, limit+1))
	if err != nil {
		return nil, nil, errResponse
	}
	if int64(len(body)) > limit {
		if !prefix {
			return nil, nil, errResponse
		}
		body = body[:limit]
	}
	return body, resp, nil
}

// Page reads a linked page. A page without a usable picture is an error, as it makes no card.
func (f *Fetcher) Page(ctx context.Context, rawURL string) (*Preview, error) {
	return page(ctx, f.client, rawURL)
}

// PageWithin is Page for an address that may only be answered by some hosts: neither it nor a redirect is asked for
// where within says no.
func (f *Fetcher) PageWithin(ctx context.Context, rawURL string, within func(*url.URL) bool) (*Preview, error) {
	if address, err := url.Parse(rawURL); err != nil || !within(address) {
		return nil, webfetch.ErrDestination
	}
	held := *f.client
	held.CheckRedirect = func(next *http.Request, via []*http.Request) error {
		if !within(next.URL) {
			return webfetch.ErrDestination
		}
		return f.client.CheckRedirect(next, via)
	}
	return page(ctx, &held, rawURL)
}

func page(ctx context.Context, client *http.Client, rawURL string) (*Preview, error) {
	body, resp, err := get(ctx, client, rawURL, "text/html, application/xhtml+xml", htmlLimit, true)
	if err != nil {
		return nil, err
	}
	contentType := resp.Header.Get("Content-Type")
	if contentType == "" {
		contentType = http.DetectContentType(body)
	}
	mediaType, _, err := mime.ParseMediaType(contentType)
	if err != nil || (mediaType != "text/html" && mediaType != "application/xhtml+xml") {
		return nil, errResponse
	}
	return parse(body, resp.Request.URL)
}

// Picture downloads a page's picture as JPEG, PNG or GIF, and names its type.
func (f *Fetcher) Picture(ctx context.Context, rawURL string) ([]byte, string, error) {
	// WebP last: a site that has the same picture as JPEG sends that, and only a WebP-only one needs converting.
	body, _, err := get(ctx, f.client, rawURL, "image/jpeg, image/png, image/gif, image/webp;q=0.8", PictureLimit, false)
	if err != nil {
		return nil, "", err
	}
	config, format, err := image.DecodeConfig(bytes.NewReader(body))
	if err != nil || config.Width < 1 || config.Height < 1 || config.Width > 16384 || config.Height > 16384 || int64(config.Width)*int64(config.Height) > 40_000_000 {
		return nil, "", errResponse
	}
	switch format {
	case "jpeg", "png", "gif":
		return body, "image/" + format, nil
	case "webp":
		return webpAsJPEGOrPNG(body, config)
	default:
		return nil, "", errResponse
	}
}

type cardImage struct {
	url, secureURL string
	width, height  int64
}

// Open Graph's structured properties belong to the preceding og:image. Keep
// candidates distinct so dimensions and secure URLs cannot leak between images.
func parse(body []byte, base *url.URL) (*Preview, error) {
	tokenizer := html.NewTokenizer(bytes.NewReader(body))
	var pictures []cardImage
	currentImage := -1
	var title, twitterTitle, twitterImage string
	var description, twitterDescription, metaDescription string
	for {
		kind := tokenizer.Next()
		if kind == html.ErrorToken {
			if tokenizer.Err() != io.EOF {
				return nil, errResponse
			}
			break
		}
		if kind != html.StartTagToken && kind != html.SelfClosingTagToken && kind != html.EndTagToken {
			continue
		}
		token := tokenizer.Token()
		if (kind == html.EndTagToken && token.Data == "head") || token.Data == "body" {
			break
		}
		if kind == html.EndTagToken || token.Data != "meta" {
			continue
		}
		var property, name, content string
		for _, attr := range token.Attr {
			switch attr.Key {
			case "property":
				property = strings.ToLower(strings.TrimSpace(attr.Val))
			case "name":
				name = strings.ToLower(strings.TrimSpace(attr.Val))
			case "content":
				content = strings.TrimSpace(attr.Val)
			}
		}
		if property == "" {
			property = name
		}
		switch property {
		case "og:title":
			if title == "" {
				title = tidy(content)
			}
		case "twitter:title":
			if twitterTitle == "" {
				twitterTitle = tidy(content)
			}
		case "og:description":
			if description == "" {
				description = tidy(content)
			}
		case "twitter:description":
			if twitterDescription == "" {
				twitterDescription = tidy(content)
			}
		case "description":
			if metaDescription == "" {
				metaDescription = tidy(content)
			}
		case "twitter:image", "twitter:image:src":
			if twitterImage == "" {
				twitterImage = content
			}
		case "og:image", "og:image:url":
			currentImage = -1
			if len(pictures) < 32 {
				pictures = append(pictures, cardImage{url: content})
				currentImage = len(pictures) - 1
			}
		case "og:image:secure_url", "og:image:width", "og:image:height":
			if currentImage < 0 {
				continue
			}
			last := &pictures[currentImage]
			switch property {
			case "og:image:secure_url":
				last.secureURL = content
			case "og:image:width":
				last.width = dimension(content)
			case "og:image:height":
				last.height = dimension(content)
			}
		}
	}
	if title == "" {
		title = twitterTitle
	}
	for _, fallback := range []string{twitterDescription, metaDescription} {
		if description == "" {
			description = fallback
		}
	}
	if title == "Google Maps" || title == "" {
		if place := googleMapsPlace(base); place != "" {
			title = place
			if description == "Find local businesses, view maps and get driving directions in Google Maps." {
				description = ""
			}
		}
	}
	pictures = append(pictures, cardImage{url: twitterImage})
	for _, picture := range pictures {
		for _, candidate := range []string{picture.secureURL, picture.url} {
			if candidate == "" {
				continue
			}
			u, err := url.Parse(candidate)
			if err != nil {
				continue
			}
			u, err = webfetch.PublicURL(base.ResolveReference(u).String())
			if err == nil {
				return &Preview{Title: title, Description: description, ImageURL: u.String(), Width: picture.width, Height: picture.height}, nil
			}
		}
	}
	return nil, errMissing
}

// A Maps short link can redirect to a named place even when the page only
// advertises "Google Maps". Split before decoding so an escaped slash stays in the name.
func googleMapsPlace(base *url.URL) string {
	switch strings.ToLower(base.Hostname()) {
	case "www.google.com", "google.com", "maps.google.com":
	default:
		return ""
	}
	path, ok := strings.CutPrefix(base.EscapedPath(), "/maps/place/")
	if !ok {
		return ""
	}
	segment, _, _ := strings.Cut(path, "/")
	name, err := url.QueryUnescape(segment)
	if err != nil || strings.HasPrefix(name, "@") || strings.HasPrefix(name, "data=") {
		return ""
	}
	return tidy(name)
}

func tidy(value string) string {
	runes := []rune(strings.Join(strings.Fields(value), " "))
	if len(runes) > 500 {
		runes = runes[:500]
	}
	return string(runes)
}

func dimension(value string) int64 {
	n, err := strconv.ParseInt(value, 10, 64)
	if err != nil || n < 1 || n > 16384 {
		return 0
	}
	return n
}

// Many sites publish their sharing picture only as WebP.
// The app is handed JPEG, PNG or GIF whatever codecs Windows has, so a WebP is decoded here
// and drawn again: JPEG when it is opaque, PNG when it has transparency, which JPEG would turn black. An animated WebP
// does not decode and stays refused.
func webpAsJPEGOrPNG(body []byte, config image.Config) ([]byte, string, error) {
	if int64(config.Width)*int64(config.Height) > webpPixelLimit {
		return nil, "", errResponse
	}
	picture, err := webp.Decode(bytes.NewReader(body))
	if err != nil {
		return nil, "", errResponse
	}
	var out bytes.Buffer
	if opaque, ok := picture.(interface{ Opaque() bool }); ok && !opaque.Opaque() {
		if png.Encode(&out, picture) != nil || out.Len() > PictureLimit {
			return nil, "", errResponse
		}
		return out.Bytes(), "image/png", nil
	}
	if jpeg.Encode(&out, picture, &jpeg.Options{Quality: 88}) != nil || out.Len() > PictureLimit {
		return nil, "", errResponse
	}
	return out.Bytes(), "image/jpeg", nil
}
