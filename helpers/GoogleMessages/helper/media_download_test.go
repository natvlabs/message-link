package main

import (
	"bytes"
	"context"
	"encoding/json"
	"io"
	"net/http"
	"testing"

	"github.com/rs/zerolog"
	"go.mau.fi/mautrix-gmessages/pkg/libgm"
	"go.mau.fi/mautrix-gmessages/pkg/libgm/crypto"
	"go.mau.fi/mautrix-gmessages/pkg/libgm/gmproto"
	"go.mau.fi/util/exhttp"
)

// Answers a download with invented encrypted bytes, with their length as Google gives it or without one.
type mediaServer struct {
	body   []byte
	length int64
}

func (m mediaServer) RoundTrip(req *http.Request) (*http.Response, error) {
	return &http.Response{StatusCode: http.StatusOK, Header: http.Header{}, ContentLength: m.length,
		Body: io.NopCloser(bytes.NewReader(m.body)), Request: req}, nil
}

// Reads one attachment to its end through ui.mediaRead, downloaded and decrypted by the library.
func readAttachment(t *testing.T, key, body []byte, length int64) ([]byte, string) {
	t.Helper()
	a := &adapter{client: libgm.NewClient(libgm.NewAuthData(), nil, zerolog.Nop(), exhttp.ClientSettings{
		TransportOverride: func(exhttp.ClientSettings) http.RoundTripper { return mediaServer{body, length} }})}
	view := a.viewMessage(&gmproto.Message{MessageID: "synthetic-message", MessageInfo: []*gmproto.MessageInfo{{
		Data: &gmproto.MessageInfo_MediaContent{MediaContent: &gmproto.MediaContent{MediaID: "synthetic-media", DecryptionKey: key, MimeType: "image/png"}}}}})
	var read []byte
	for {
		params, _ := json.Marshal(map[string]any{"id": view.Media[0].ID, "offset": len(read)})
		result, code := a.callContext(context.Background(), request{Method: "ui.mediaRead", Params: params})
		if code != "" {
			return nil, code
		}
		answer := result.(map[string]any)
		if answer["pending"] == true {
			continue
		}
		read = append(read, answer["data"].([]byte)...)
		if answer["next"].(int) >= answer["total"].(int) {
			return read, ""
		}
	}
}

// An attachment arrives whole whether or not Google gives its length, over one encrypted chunk or several.
func TestAttachmentsDownloadWithAndWithoutALength(t *testing.T) {
	key := bytes.Repeat([]byte{7}, 32)
	helper, err := crypto.NewAESGCMHelper(key)
	if err != nil {
		t.Fatal(err)
	}
	for _, size := range []int{1, 32*1024 - 28, 32 * 1024, 700_000} {
		want := bytes.Repeat([]byte("invented"), size/8+1)[:size]
		body, err := helper.EncryptData(want)
		if err != nil {
			t.Fatal(err)
		}
		for _, length := range []int64{int64(len(body)), -1} {
			if got, code := readAttachment(t, key, body, length); code != "" || !bytes.Equal(got, want) {
				t.Fatalf("%d bytes with length %d: read %d bytes, code %q", size, length, len(got), code)
			}
		}
	}
}

// Bytes that are not an encrypted attachment fail that one read. Byte 63 as the chunk size used to end the helper.
func TestADamagedAttachmentFailsOnlyItsOwnRead(t *testing.T) {
	for _, body := range [][]byte{{0}, {1, 15, 0, 0}, {0, 0, 0, 0}, {0, 4, 0, 0}, {0, 63, 0, 0}, {0, 64, 0, 0}, {0, 255, 0, 0}, append([]byte{0, 15}, make([]byte, 100)...)} {
		for _, length := range []int64{int64(len(body)), -1} {
			if got, code := readAttachment(t, bytes.Repeat([]byte{7}, 32), body, length); code == "" || got != nil {
				t.Fatalf("header %v with length %d read as %d bytes, code %q", body[:min(4, len(body))], length, len(got), code)
			}
		}
	}
}
