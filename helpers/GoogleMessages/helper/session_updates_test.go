package main

import (
	"bytes"
	"context"
	"encoding/json"
	"io"
	"maps"
	"net/http"
	"slices"
	"strconv"
	"sync"
	"testing"

	"github.com/rs/zerolog"
	"go.mau.fi/mautrix-gmessages/pkg/libgm"
	"go.mau.fi/mautrix-gmessages/pkg/libgm/gmproto"
	"go.mau.fi/util/exhttp"
)

// The session handed back by snapshot is the JSON the live session encoded to before, taken under the cookie lock while
// the library goes on writing the cookie map as its answers arrive.
func TestSnapshotIsTheSameSessionTakenUnderTheLock(t *testing.T) {
	auth := libgm.NewAuthData()
	auth.SetCookies(map[string]string{"SID": "s", "__Secure-1PSIDTS": "t"})
	auth.Browser = &gmproto.Device{UserID: 1, SourceID: "synthetic-browser"}
	auth.Mobile = &gmproto.Device{UserID: 2, SourceID: "synthetic-mobile"}
	auth.DestRegID[0] = 1
	a := &adapter{out: &output{encoder: json.NewEncoder(&bytes.Buffer{})}}
	a.client = libgm.NewClient(auth, nil, zerolog.Nop(), exhttp.SensibleClientSettings)
	var before, after bytes.Buffer
	if err := json.NewEncoder(&before).Encode(response{ID: 1, Result: auth}); err != nil {
		t.Fatal(err)
	}
	stop := make(chan struct{})
	var library sync.WaitGroup
	library.Add(1)
	go func() {
		// What AuthData.UpdateCookiesFromResponse does with every answer's Set-Cookie.
		defer library.Done()
		for i := 0; ; i++ {
			select {
			case <-stop:
				return
			default:
			}
			auth.CookiesLock.Lock()
			auth.Cookies["NID"+strconv.Itoa(i%8)] = "n"
			auth.CookiesLock.Unlock()
		}
	}()
	for range 200 {
		result, code := a.callContext(context.Background(), request{Method: "snapshot"})
		if code != "" {
			t.Fatalf("snapshot answered %q", code)
		}
		// As the dispatcher writes the answer, while the library writes on.
		if err := json.NewEncoder(io.Discard).Encode(response{ID: 1, Result: result}); err != nil {
			t.Fatal(err)
		}
	}
	close(stop)
	library.Wait()
	auth.CookiesLock.Lock()
	for i := range 8 {
		delete(auth.Cookies, "NID"+strconv.Itoa(i))
	}
	auth.CookiesLock.Unlock()
	result, code := a.callContext(context.Background(), request{Method: "snapshot"})
	if code != "" {
		t.Fatalf("snapshot answered %q", code)
	}
	if err := json.NewEncoder(&after).Encode(response{ID: 1, Result: result}); err != nil {
		t.Fatal(err)
	}
	if before.String() != after.String() {
		t.Fatalf("the session changed shape:\n%s\n%s", before.String(), after.String())
	}
}

// A renewal whose configuration page names no account was not taken by Google at all; another account is the wrong one.
func TestRenewalTellsARefusedSignInFromTheWrongAccount(t *testing.T) {
	for _, c := range []struct {
		expected, email, code string
	}{
		{"person@example.com", "", signInRefused},
		{"", "", signInRefused},
		{"person@example.com", "other@example.com", "wrong_account"},
		{"", "person@example.com", "wrong_account"},
		{"person@example.com", "person@example.com", ""},
	} {
		if got := renewedAccountCode(c.expected, c.email); got != c.code {
			t.Fatalf("%q against %q: %q, want %q", c.email, c.expected, got, c.code)
		}
	}
}

// Google can answer with a page that signs the account out, or send a request on to one. The next requests carry what
// it set, but the session the app saves keeps the last good sign-in, so a restart does not begin signed out.
func TestAnswersThatEndTheSignInAreNotSaved(t *testing.T) {
	saved := func(a *adapter) map[string]string {
		result, code := a.callContext(context.Background(), request{Method: "snapshot"})
		if code != "" {
			t.Fatalf("snapshot answered %q", code)
		}
		var session struct {
			Cookies map[string]string `json:"cookies"`
		}
		if err := json.Unmarshal(result.(json.RawMessage), &session); err != nil {
			t.Fatal(err)
		}
		return session.Cookies
	}
	answer := func(redirected bool, cookies ...string) *http.Response {
		resp := &http.Response{StatusCode: http.StatusOK, Header: http.Header{"Set-Cookie": cookies}, Request: &http.Request{}}
		if redirected {
			resp.Request.Response = &http.Response{StatusCode: http.StatusFound}
		}
		return resp
	}
	start := map[string]string{"SID": "s", "HSID": "h", "OSID": "o", "SSID": "ss", "APISID": "a", "SAPISID": "sa", "NID": "n"}
	for name, ended := range map[string]*http.Response{
		"removed":    answer(false, "SID=; Max-Age=0", "NID=signed-out"),
		"redirected": answer(true, "NID=signed-out"),
	} {
		t.Run(name, func(t *testing.T) {
			a, _ := watchAdapter(t, maps.Clone(start))
			a.client.AuthData.Browser = &gmproto.Device{SourceID: "synthetic-browser"}
			a.client.AuthData.UpdateCookiesFromResponse(ended)
			if got := saved(a); !maps.Equal(got, start) {
				t.Fatalf("the saved session took what the answer set: %v", slices.Sorted(maps.Keys(got)))
			}
			// An ordinary answer afterwards is saved, still without the refused one's changes.
			a.client.AuthData.UpdateCookiesFromResponse(answer(false, "SIDCC=c"))
			want := maps.Clone(start)
			want["SIDCC"] = "c"
			if got := saved(a); !maps.Equal(got, want) {
				t.Fatalf("the saved session after an ordinary answer: %v", slices.Sorted(maps.Keys(got)))
			}
		})
	}
	// A cookie Google deletes is gone, not kept empty and sent back as "NAME=".
	a, _ := watchAdapter(t, maps.Clone(start))
	a.client.AuthData.Browser = &gmproto.Device{SourceID: "synthetic-browser"}
	a.client.AuthData.UpdateCookiesFromResponse(answer(false, "NID=; Max-Age=0"))
	if _, kept := saved(a)["NID"]; kept {
		t.Fatal("a deleted cookie was kept")
	}
}

// The watch looks at what is saved. A redirected answer's value isn't saved until an ordinary answer sets it too, and
// that second answer changes nothing in what the requests carry.
func TestAValueConfirmedAfterARedirectIsSaved(t *testing.T) {
	a, written := watchAdapter(t, map[string]string{"SID": "s", "NID": "old"})
	auth := a.client.AuthData
	auth.Browser = &gmproto.Device{SourceID: "synthetic-browser"}
	a.lookAtCookies(auth)
	answer := &http.Response{StatusCode: http.StatusOK, Header: http.Header{"Set-Cookie": {"NID=new"}},
		Request: &http.Request{Response: &http.Response{StatusCode: http.StatusFound}}}
	auth.UpdateCookiesFromResponse(answer)
	a.watchCookies()
	if written.Len() != 0 {
		t.Fatal("a refused answer's change was handed over to be saved")
	}
	answer.Request = &http.Request{}
	auth.UpdateCookiesFromResponse(answer)
	a.watchCookies()
	if !bytes.Contains(written.Bytes(), []byte(`"event":"session"`)) {
		t.Fatal("a value an ordinary answer confirmed was not handed over to be saved")
	}
}

// A renewal's check hands back the cookies the library would save, not what a redirected answer set on them.
func TestARenewalTakesOnlyWhatWouldBeSaved(t *testing.T) {
	auth := libgm.NewAuthData()
	start := map[string]string{"SID": "s", "NID": "old"}
	auth.SetCookies(maps.Clone(start))
	auth.UpdateCookiesFromResponse(&http.Response{StatusCode: http.StatusOK, Header: http.Header{"Set-Cookie": {"NID=new", "SID=; Max-Age=0"}},
		Request: &http.Request{}})
	if got := auth.SavedCookies(); !maps.Equal(got, start) {
		t.Fatalf("the check handed back %v", slices.Sorted(maps.Keys(got)))
	}
}
