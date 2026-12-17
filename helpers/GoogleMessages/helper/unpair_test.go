package main

import (
	"context"
	"io"
	"net/http"
	"reflect"
	"strings"
	"sync"
	"testing"

	"github.com/google/uuid"
	"github.com/rs/zerolog"
	"go.mau.fi/mautrix-gmessages/pkg/libgm"
	"go.mau.fi/mautrix-gmessages/pkg/libgm/gmproto"
	"go.mau.fi/util/exhttp"
	"go.mau.fi/util/pblite"
	"google.golang.org/protobuf/proto"
)

func TestUnpairWithoutPairing(t *testing.T) {
	a := &adapter{}
	if result, code := a.unpair(context.Background()); result != nil || code != "pairing_required" {
		t.Fatalf("unpair without a client = %v, %q", result, code)
	}
	if _, code := a.callContext(context.Background(), request{Method: "unpair"}); code != "pairing_required" {
		t.Fatalf("unpair is not dispatched: %q", code)
	}
}

// Stands in for Google's relay: answers every request with one status and says in words what each asked for.
type unpairRelay struct {
	t      *testing.T
	status int
	mu     sync.Mutex
	asked  []string
}

func (r *unpairRelay) RoundTrip(req *http.Request) (*http.Response, error) {
	body, err := io.ReadAll(req.Body)
	if err != nil {
		return nil, err
	}
	asked := req.URL.String()
	switch {
	case strings.HasSuffix(req.URL.Path, "/RevokeRelayPairing"):
		var revoke gmproto.RevokeRelayPairingRequest
		if err := proto.Unmarshal(body, &revoke); err != nil {
			r.t.Errorf("unreadable revoke: %v", err)
		}
		asked = "relay revokes " + revoke.GetBrowser().GetSourceID() + " with " + string(revoke.GetAuthMessage().GetTachyonAuthToken())
	case strings.HasSuffix(req.URL.Path, "/SendMessage"):
		var message gmproto.OutgoingRPCMessage
		var data gmproto.OutgoingRPCData
		if err := pblite.Unmarshal(body, &message); err != nil {
			r.t.Errorf("unreadable message to the phone: %v", err)
		} else if err := proto.Unmarshal(message.GetData().GetMessageData(), &data); err != nil {
			r.t.Errorf("unreadable action: %v", err)
		}
		asked = "phone is sent " + data.GetAction().String()
	}
	r.mu.Lock()
	defer r.mu.Unlock()
	r.asked = append(r.asked, asked)
	return &http.Response{StatusCode: r.status, Header: http.Header{"Content-Type": {libgm.ContentTypePBLite}},
		Body: io.NopCloser(strings.NewReader("[]")), Request: req}, nil
}

// Removing Google Messages asks the side that made the pairing: the relay for a QR pairing, whether or not the session
// holds cookies, and the phone for a Google-account one. Either request goes out once.
func TestUnpairAsksTheSideThatMadeThePairing(t *testing.T) {
	const relay, phone = "relay revokes synthetic-browser with synthetic-token", "phone is sent UNPAIR_GAIA_PAIRING"
	account := func(auth *libgm.AuthData) {
		auth.DestRegID = uuid.MustParse("11111111-2222-3333-4444-555555555555")
		auth.PairingID = uuid.MustParse("66666666-7777-8888-9999-000000000000")
		auth.SetCookies(map[string]string{"SID": "synthetic"})
	}
	for _, c := range []struct {
		name    string
		session func(*libgm.AuthData)
		status  int
		asked   []string
		code    string
	}{
		{"a QR pairing", func(*libgm.AuthData) {}, http.StatusOK, []string{relay}, ""},
		{"a QR pairing that holds cookies", func(auth *libgm.AuthData) { auth.SetCookies(map[string]string{"SID": "synthetic"}) }, http.StatusOK, []string{relay}, ""},
		{"a QR pairing Google refuses", func(*libgm.AuthData) {}, http.StatusUnauthorized, []string{relay}, "unpair_failed"},
		{"a Google-account pairing", account, http.StatusOK, []string{phone}, ""},
		{"a Google-account pairing while Google fails", account, http.StatusServiceUnavailable, []string{phone}, "unpair_failed"},
		{"a Google-account session that never paired", func(auth *libgm.AuthData) { account(auth); auth.PairingID = uuid.Nil }, http.StatusOK, nil, ""},
	} {
		t.Run(c.name, func(t *testing.T) {
			auth := libgm.NewAuthData()
			auth.Browser = &gmproto.Device{UserID: 1, SourceID: "synthetic-browser"}
			auth.Mobile = &gmproto.Device{UserID: 2, SourceID: "synthetic-phone"}
			auth.TachyonAuthToken = []byte("synthetic-token")
			c.session(auth)
			google := &unpairRelay{t: t, status: c.status}
			a := &adapter{client: libgm.NewClient(auth, nil, zerolog.Nop(),
				exhttp.ClientSettings{TransportOverride: func(exhttp.ClientSettings) http.RoundTripper { return google }})}
			result, code := a.callContext(context.Background(), request{Method: "unpair"})
			if code != c.code || (code == "") != reflect.DeepEqual(result, map[string]bool{"unpaired": true}) {
				t.Fatalf("answered %v %q, want code %q", result, code, c.code)
			}
			if !reflect.DeepEqual(google.asked, c.asked) {
				t.Fatalf("Google was asked %q, want %q", google.asked, c.asked)
			}
		})
	}
}
