package main

import (
	"context"
	"encoding/json"
	"io"
	"net/http"
	"slices"
	"strconv"
	"strings"
	"sync"
	"sync/atomic"
	"testing"
	"testing/synctest"
	"time"

	"go.mau.fi/mautrix-meta/pkg/instameow"
	"go.mau.fi/mautrix-meta/pkg/instameow/slidetypes"
)

// Stands in for Instagram and its media servers under upstream's own client, so the cookies, claim and page settings a
// send changes are the ones a download carries. A download of /held/<name> waits until it is let go or given up on;
// /broken always answers 503, and /expired 403.
type busyWire struct {
	mu       sync.Mutex
	begun    time.Time
	asked    []string        // every request, by media path or graph name
	when     []time.Duration // and when each was made
	tokens   []string        // and the csrf token it carried
	let      map[string]chan struct{}
	now, top int // downloads running, and the most there ever were
	// What a send is answered with first, and whether it has been.
	reloadFirst bool
	thread      *slidetypes.ThreadInfo
	// How long a request of this name takes to be answered, and what an upload is answered with.
	takes  map[string]time.Duration
	upload string
}

func (w *busyWire) gate(name string) chan struct{} {
	w.mu.Lock()
	defer w.mu.Unlock()
	if w.let[name] == nil {
		w.let[name] = make(chan struct{})
	}
	return w.let[name]
}

func (w *busyWire) RoundTrip(r *http.Request) (*http.Response, error) {
	if r.Body != nil {
		_ = r.Body.Close()
	}
	// As the real transport does: a request whose time has already run out is never made.
	if err := r.Context().Err(); err != nil {
		return nil, err
	}
	name := r.Header.Get("x-fb-friendly-name")
	media := strings.HasSuffix(r.URL.Hostname(), ".cdninstagram.com")
	if name == "" {
		name = r.URL.Path
	}
	w.mu.Lock()
	w.asked = append(w.asked, name)
	w.when = append(w.when, time.Since(w.begun))
	w.tokens = append(w.tokens, r.Header.Get("x-csrftoken"))
	reload := name == "IGDirectTextSendMutation" && w.reloadFirst
	if reload {
		w.reloadFirst = false
	}
	if media {
		w.now++
		w.top = max(w.top, w.now)
	}
	w.mu.Unlock()
	if media {
		defer func() {
			w.mu.Lock()
			w.now--
			w.mu.Unlock()
		}()
	}
	answer := func(status int, body string) (*http.Response, error) {
		// Every answer changes the session, as Instagram's do.
		header := http.Header{"Set-Cookie": {"csrftoken=synthetic-" + name}, "X-Ig-Set-Www-Claim": {"synthetic-" + name}}
		return &http.Response{StatusCode: status, Header: header, Body: io.NopCloser(strings.NewReader(body)), ContentLength: -1, Request: r}, nil
	}
	if takes := w.takes[name]; takes > 0 {
		select {
		case <-time.After(takes):
		case <-r.Context().Done():
			return nil, r.Context().Err()
		}
	}
	switch {
	case strings.HasPrefix(name, "/held/"):
		select {
		case <-w.gate(name):
			return answer(http.StatusOK, "bytes of "+name)
		case <-r.Context().Done():
			return nil, r.Context().Err()
		}
	case name == "/broken":
		return answer(http.StatusServiceUnavailable, "")
	case name == "/expired":
		return answer(http.StatusForbidden, "")
	case reload:
		return answer(http.StatusOK, `{"error":1357004}`)
	case name == "IGDirectTextSendMutation":
		return answer(http.StatusOK, `{"data":{"xig_direct_text_send_with_slide_messaging_response":{"message_id":"sent","id":"sent","timestamp_ms":"4000"}}}`)
	case name == uploadPath:
		return answer(http.StatusOK, w.upload)
	case name == "IGDirectMediaSendMutation":
		return answer(http.StatusOK, `{"data":{"xig_direct_media_send_with_slide_messaging_response":{"message_id":"sent","id":"sent","timestamp_ms":"4000"}}}`)
	case name == "useCreateOpenGroupThreadOffMsysMutation":
		return answer(http.StatusOK, `{"data":{"xig_ig_direct_create_thread":{"id":"group"}}}`)
	case name == "IGDEditThreadNameDialogOffMsysMutation":
		return answer(http.StatusOK, `{"data":{}}`)
	case name == "IGDThreadDetailQuery":
		raw, _ := json.Marshal(map[string]any{"data": slidetypes.ThreadInfoResponse{ThreadInfo: slidetypes.WrappedThreadInfo{AsIGDirectThread: w.thread}}})
		return answer(http.StatusOK, string(raw))
	}
	return answer(http.StatusNotFound, "")
}

func (w *busyWire) requests() []string {
	w.mu.Lock()
	defer w.mu.Unlock()
	return slices.Clone(w.asked)
}

// The helper as the app runs it, on pipes: every picture named here is one a conversation read named.
type busyHelper struct {
	*liveDispatch
	a    *readOnlyAdapter
	wire *busyWire
}

// Inside a synctest bubble, so the waits between a download's attempts pass at once and are still measured.
func startBusyHelper(t *testing.T, canMutate bool) *busyHelper {
	t.Helper()
	a, _ := writeFixture(t)
	a.canMutate = canMutate
	thread := a.client.(*fakeWriteClient).details["direct"]
	values := fakeCookies()
	values["ds_user_id"] = "123"
	jar, code := readCookies(values)
	if code != "" {
		t.Fatal(code)
	}
	client := newAppClient(jar, func(context.Context, slidetypes.ClientEvent) error { return nil }, func() {}).(*instameow.Client)
	wire := &busyWire{begun: time.Now(), let: map[string]chan struct{}{}, thread: thread}
	client.GetHTTP().SetTransportOverride(wire)
	a.client, a.jar, a.media = client, jar, newMediaStore()
	for _, name := range []string{"one", "two", "three"} {
		a.media.remember(name, "https://scontent.cdninstagram.com/held/"+name)
	}
	a.media.remember("broken", "https://scontent.cdninstagram.com/broken")
	a.media.remember("avatar:expired", "https://scontent.cdninstagram.com/expired")
	d := startDispatch(t, a.call, nil, func() { a.requests.cancelled.Add(1) })
	t.Cleanup(func() { d.in.Close() })
	return &busyHelper{d, a, wire}
}

// The next answer, however long it takes.
func (h *busyHelper) answer() response {
	h.t.Helper()
	select {
	case reply, ok := <-h.replies:
		if !ok {
			h.t.Fatal("the dispatcher stopped answering")
		}
		return reply
	case <-time.After(time.Hour):
		h.t.Fatal("no answer")
	}
	return response{}
}

// Nothing more is answered or asked for, however long it is left.
func (h *busyHelper) quiet() {
	h.t.Helper()
	before := len(h.wire.requests())
	select {
	case reply := <-h.replies:
		h.t.Fatalf("an answer nobody was owed: %+v", reply)
	case <-time.After(time.Hour):
	}
	if after := h.wire.requests(); len(after) != before {
		h.t.Fatalf("asked for more while nothing was wanted: %v", after[before:])
	}
}

func (h *busyHelper) wantMedia(reply response, id int, name string) {
	h.t.Helper()
	result, _ := reply.Result.(map[string]any)
	data, _ := result["data"].(string)
	var bytes []byte
	_ = json.Unmarshal([]byte(`"`+data+`"`), &bytes)
	if reply.ID != id || reply.Error != "" || string(bytes) != "bytes of /held/"+name {
		h.t.Fatalf("expected request %d answered with %s, got %+v", id, name, reply)
	}
}

func (h *busyHelper) wantAsked(want ...string) {
	h.t.Helper()
	if got := h.wire.requests(); !slices.Equal(got, want) {
		h.t.Fatalf("Instagram was asked for\n%v\nwhere\n%v\nwas expected", got, want)
	}
}

// A send and a conversation are answered while a large download is still running, and a send's answer, which changes the
// cookies, the claim and here the page settings too, leaves the download alone. Run with -race, this is what shows that
// a download reads nothing of the session while another call changes it.
func TestASendAndAConversationDoNotWaitForADownload(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		h := startBusyHelper(t, true)
		h.wire.reloadFirst = true
		h.send(`{"id":1,"method":"ui.mediaRead","params":{"id":"one","offset":0}}`)
		h.send(`{"id":2,"method":"ui.sendText","params":{"chatId":"direct","text":"hello"}}`)
		h.send(`{"id":3,"method":"ui.messages","params":{"chatId":"direct"}}`)
		h.send(`{"id":4,"method":"ui.sendText","params":{"chatId":"direct","text":"again"}}`)
		// The page Instagram asked to have read again is not there, so the first send says it failed.
		if reply := h.answer(); reply.ID != 2 || reply.Error != "connection_failed" {
			t.Fatalf("a send waited for the download: %+v", reply)
		}
		if reply := h.answer(); reply.ID != 3 || reply.Error != "" {
			t.Fatalf("a conversation waited for the download: %+v", reply)
		}
		if reply := h.answer(); reply.ID != 4 || reply.Error != "" {
			t.Fatalf("a second send waited for the download: %+v", reply)
		}
		close(h.wire.gate("/held/one"))
		h.wantMedia(h.answer(), 1, "one")
		h.end()
	})
}

// A download that fails is tried again beside a send, on the headers of its own turn: each send changes the session's
// token and has the page settings replaced, and one that waited or is tried again reads neither while that happens.
func TestADownloadTriedAgainRunsBesideASend(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		h := startBusyHelper(t, true)
		h.send(`{"id":1,"method":"ui.mediaRead","params":{"id":"broken","offset":0}}`)
		h.send(`{"id":100,"method":"ui.mediaRead","params":{"id":"one","offset":0}}`)
		for id := 2; id < 12; id++ {
			time.Sleep(4 * time.Second)
			h.wire.mu.Lock()
			h.wire.reloadFirst = true
			h.wire.mu.Unlock()
			line, _ := json.Marshal(request{ID: id, Method: "ui.sendText", Params: json.RawMessage(`{"chatId":"direct","text":"hello"}`)})
			h.send(string(line))
			if reply := h.answer(); reply.ID != id {
				t.Fatalf("a send waited for the download's next attempt: %+v", reply)
			}
		}
		if reply := h.answer(); reply.ID != 1 || reply.Error != "media_unavailable" {
			t.Fatalf("a download that never succeeded answered %+v", reply)
		}
		close(h.wire.gate("/held/one"))
		h.wantMedia(h.answer(), 100, "one")
		sendTokens := map[string]bool{}
		for i, name := range h.wire.requests() {
			if token := h.wire.tokens[i]; name == "IGDirectTextSendMutation" {
				sendTokens[token] = true
			} else if strings.HasPrefix(name, "/broken") || strings.HasPrefix(name, "/held/") {
				if token != "synthetic-secret" {
					t.Fatalf("request %d, for %s, read the session while a send was changing it: %q", i, name, token)
				}
			}
		}
		if len(sendTokens) < 2 {
			t.Fatal("the sends never changed the session, so nothing was shown")
		}
		h.end()
	})
}

// However many pictures are asked for, one is downloaded at a time, in the order asked, and reads of the same one share
// its download. What is already held is answered without waiting for the one running.
func TestOneDownloadRunsAtATimeAndIsShared(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		h := startBusyHelper(t, true)
		for _, line := range []string{
			`{"id":1,"method":"ui.mediaRead","params":{"id":"one","offset":0}}`,
			`{"id":2,"method":"ui.mediaRead","params":{"id":"two","offset":0}}`,
			`{"id":3,"method":"ui.mediaRead","params":{"id":"one","offset":0}}`,
			`{"id":4,"method":"ui.mediaRead","params":{"id":"three","offset":0}}`,
		} {
			h.send(line)
		}
		synctest.Wait()
		h.wantAsked("/held/one")
		close(h.wire.gate("/held/one"))
		h.wantMedia(h.answer(), 1, "one")
		synctest.Wait()
		h.wantAsked("/held/one", "/held/two")
		h.send(`{"id":5,"method":"ui.mediaRead","params":{"id":"one","offset":0}}`)
		h.wantMedia(h.answer(), 5, "one")
		close(h.wire.gate("/held/two"))
		close(h.wire.gate("/held/three"))
		h.wantMedia(h.answer(), 2, "two")
		h.wantMedia(h.answer(), 3, "one")
		h.wantMedia(h.answer(), 4, "three")
		h.wantAsked("/held/one", "/held/two", "/held/three")
		if h.wire.top != 1 {
			t.Fatalf("%d downloads ran at once", h.wire.top)
		}
		if counts := h.a.requests.counts(); counts.Media != 3 || counts.Failures != 0 {
			t.Fatalf("three downloads were counted as %+v", counts)
		}
		h.end()
	})
}

// What a failed download costs: six attempts with the same waits between them where the media server keeps failing, one
// where it refuses, and a second reader of the same picture asks again only once the first has failed. A failed avatar
// makes the list read again once, and not again when the list was read after the avatar was asked for.
func TestAFailedDownloadAsksNoMoreThanItDid(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		h := startBusyHelper(t, true)
		h.send(`{"id":1,"method":"ui.mediaRead","params":{"id":"broken","offset":0}}`)
		h.send(`{"id":2,"method":"ui.mediaRead","params":{"id":"broken","offset":0}}`)
		for id := 1; id <= 2; id++ {
			if reply := h.answer(); reply.ID != id || reply.Error != "media_unavailable" {
				t.Fatalf("read %d of a failing picture answered %+v", id, reply)
			}
		}
		h.wantAsked(slices.Repeat([]string{"/broken"}, 12)...)
		var want []time.Duration
		for _, first := range []time.Duration{0, 45} {
			for _, after := range []time.Duration{0, 3, 9, 18, 30, 45} {
				want = append(want, (first+after)*time.Second)
			}
		}
		if !slices.Equal(h.wire.when, want) {
			t.Fatalf("attempts were made at %v, not %v", h.wire.when, want)
		}
		if counts := h.a.requests.counts(); counts.Media != 2 || counts.Failures != 2 {
			t.Fatalf("two failed reads were counted as %+v", counts)
		}
		h.a.chats.merge(nil)
		h.send(`{"id":3,"method":"ui.mediaRead","params":{"id":"avatar:expired","offset":0}}`)
		if reply := h.answer(); reply.ID != 3 || reply.Error != "media_unavailable" {
			t.Fatalf("an expired avatar answered %+v", reply)
		}
		if asked := len(h.wire.requests()); asked != 13 {
			t.Fatalf("an expired address was asked for %d times", asked-12)
		}
		if h.a.chats.fresh() {
			t.Fatal("an expired avatar left the list as it was")
		}
		h.end()
	})
}

// The list read while an avatar waited or downloaded already has its newer address, so the failure does not read the
// list again. In the queue, the one list read behind two failing avatars answered for both.
func TestAListReadDuringAFailingAvatarIsNotRepeated(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		h := startBusyHelper(t, true)
		h.a.media.remember("avatar:held", "https://scontent.cdninstagram.com/held/avatar")
		h.send(`{"id":1,"method":"ui.mediaRead","params":{"id":"one","offset":0}}`)
		h.send(`{"id":2,"method":"ui.mediaRead","params":{"id":"avatar:expired","offset":0}}`)
		time.Sleep(time.Second)
		h.a.chats.merge(nil)
		close(h.wire.gate("/held/one"))
		h.wantMedia(h.answer(), 1, "one")
		if reply := h.answer(); reply.ID != 2 || reply.Error != "media_unavailable" {
			t.Fatalf("an expired avatar answered %+v", reply)
		}
		if !h.a.chats.fresh() {
			t.Fatal("a list read after the avatar was asked for was thrown away")
		}
		h.end()
	})
}

// A picture asked for while the read that names it is still running waits for that read, as it always has: after a
// restart the app asks for avatars before the first list is in.
func TestAPictureWaitsForTheReadThatNamesIt(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		h := startBusyHelper(t, true)
		h.end()
		reading := make(chan struct{})
		d := startDispatch(t, func(ctx context.Context, r request) (any, string) {
			if r.Method == "ui.chats" {
				<-reading
				h.a.media.remember("late", "https://scontent.cdninstagram.com/held/late")
				return true, ""
			}
			return h.a.call(ctx, r)
		}, nil, nil)
		h.liveDispatch = d
		close(h.wire.gate("/held/late"))
		d.send(`{"id":1,"method":"ui.chats"}`)
		d.send(`{"id":2,"method":"ui.mediaRead","params":{"id":"late","offset":0}}`)
		synctest.Wait()
		close(reading)
		if reply := h.answer(); reply.ID != 1 {
			t.Fatalf("a picture was answered before the read that names it: %+v", reply)
		}
		h.wantMedia(h.answer(), 2, "late")
		h.end()
	})
}

// The app stops waiting for a picture: one downloading is given up, one waiting is never asked for, and the next takes
// its place. Each is answered once, and none counts as Instagram failing.
func TestACancelledDownloadMakesWayForTheNext(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		h := startBusyHelper(t, true)
		h.send(`{"id":1,"method":"ui.mediaRead","params":{"id":"one","offset":0}}`)
		h.send(`{"id":2,"method":"ui.mediaRead","params":{"id":"two","offset":0}}`)
		h.send(`{"id":3,"method":"ui.mediaRead","params":{"id":"three","offset":0}}`)
		synctest.Wait()
		h.send(`{"cancel":2}`)
		h.send(`{"cancel":1}`)
		for id := 1; id <= 2; id++ {
			if reply := h.answer(); reply.ID != id || reply.Error != "request_cancelled" {
				t.Fatalf("cancelled picture %d answered %+v", id, reply)
			}
		}
		close(h.wire.gate("/held/three"))
		h.wantMedia(h.answer(), 3, "three")
		h.wantAsked("/held/one", "/held/three")
		if counts := h.a.requests.counts(); counts.Cancelled != 2 || counts.Failures != 0 {
			t.Fatalf("two cancelled pictures were counted as %+v", counts)
		}
		h.end()
	})
}

// Signing out ends the session's downloads: the one running or waiting to try again, and those behind it, none of which
// may ask for anything with the session given up. Closing the helper does the same. In both modes, since the
// diagnostics' reads are these.
func TestSignOutAndShutdownEndDownloads(t *testing.T) {
	for _, mode := range []struct {
		name      string
		canMutate bool
	}{{"app", true}, {"read-only", false}} {
		for _, picture := range []string{"one", "broken"} {
			t.Run(mode.name+" sign-out "+picture, func(t *testing.T) {
				synctest.Test(t, func(t *testing.T) {
					h := startBusyHelper(t, mode.canMutate)
					h.send(`{"id":1,"method":"ui.mediaRead","params":{"id":"` + picture + `","offset":0}}`)
					h.send(`{"id":2,"method":"ui.mediaRead","params":{"id":"two","offset":0}}`)
					synctest.Wait()
					h.send(`{"id":3,"method":"disconnect"}`)
					codes := map[int]string{}
					for range 3 {
						reply := h.answer()
						codes[reply.ID] = reply.Error
					}
					if len(codes) != 3 || codes[1] != "request_cancelled" || codes[2] != "request_cancelled" || codes[3] != "" {
						t.Fatalf("signing out answered %v", codes)
					}
					h.quiet()
					if asked := h.wire.requests(); len(asked) != 1 {
						t.Fatalf("a download outlived its session: %v", asked)
					}
					h.end()
				})
			})
			t.Run(mode.name+" shutdown "+picture, func(t *testing.T) {
				synctest.Test(t, func(t *testing.T) {
					h := startBusyHelper(t, mode.canMutate)
					h.send(`{"id":1,"method":"ui.mediaRead","params":{"id":"` + picture + `","offset":0}}`)
					h.send(`{"id":2,"method":"ui.mediaRead","params":{"id":"two","offset":0}}`)
					synctest.Wait()
					if took := h.end(); took != 0 {
						t.Fatalf("closing waited %v for a download", took)
					}
					for id := 1; id <= 2; id++ {
						if reply := h.answer(); reply.ID != id || reply.Error != "request_cancelled" {
							t.Fatalf("picture %d was answered %+v at the end of input", id, reply)
						}
					}
					if asked := h.wire.requests(); len(asked) != 1 {
						t.Fatalf("a download began after the end of input: %v", asked)
					}
				})
			})
		}
	}
}

// A download that goes wrong in the helper itself is answered, and what comes after it still runs.
func TestADownloadThatPanicsIsAnswered(t *testing.T) {
	var ran atomic.Int32
	d := startDispatch(t, func(_ context.Context, r request) (any, string) {
		return download(func(context.Context) (any, string) {
			if ran.Add(1) == 1 {
				panic("synthetic-private-error")
			}
			return true, ""
		}), ""
	}, nil, nil)
	d.send(`{"id":1,"method":"ui.mediaRead"}`)
	d.send(`{"id":2,"method":"ui.mediaRead"}`)
	if first, second := d.next(), d.next(); first.ID != 1 || first.Error != "internal_error" || second.ID != 2 || second.Error != "" {
		t.Fatalf("a panicking download answered %+v, then %+v", first, second)
	}
	d.end()
}

// How long the app waits for an answer before it takes the helper for dead and ends it (HelperRequests.TimeoutFor).
const appPatience = 135 * time.Second

// A conversation of pictures while Instagram's media server fails or answers nothing. Every picture is answered while
// the app still waits, the time each spent behind the others counted as its own, so the app never ends a helper that
// works. None costs more attempts or sooner ones, and one whose turn never came asks for nothing.
func TestPicturesBehindSlowOnesAreAnsweredInTime(t *testing.T) {
	for _, slow := range []struct {
		name     string
		pictures []string
		answers  []string
		asked    []string
		when     []time.Duration
	}{
		{"failing", []string{"one", "broken", "broken", "broken", "two"},
			[]string{"", "media_unavailable", "media_unavailable", "media_unavailable", "request_cancelled"},
			append([]string{"/held/one"}, slices.Repeat([]string{"/broken"}, 16)...),
			[]time.Duration{0, 1, 4, 10, 19, 31, 46, 46, 49, 55, 64, 76, 91, 91, 94, 100, 109}},
		{"silent", []string{"two", "three", "broken"},
			[]string{"media_unavailable", "request_cancelled", "request_cancelled"},
			[]string{"/held/two"}, []time.Duration{0}},
	} {
		t.Run(slow.name, func(t *testing.T) {
			synctest.Test(t, func(t *testing.T) {
				h := startBusyHelper(t, true)
				for at, picture := range slow.pictures {
					h.send(`{"id":` + strconv.Itoa(at+1) + `,"method":"ui.mediaRead","params":{"id":"` + picture + `","offset":0}}`)
				}
				time.AfterFunc(time.Second, func() { close(h.wire.gate("/held/one")) })
				for at, want := range slow.answers {
					reply := h.answer()
					if took := time.Since(h.wire.begun); took >= appPatience {
						t.Fatalf("picture %d was answered after %v, when the app had ended the helper", at+1, took)
					}
					if reply.ID != at+1 || reply.Error != want {
						t.Fatalf("picture %d was answered %+v, not %q", at+1, reply, want)
					}
				}
				h.wantAsked(slow.asked...)
				for at, want := range slow.when {
					if h.wire.when[at] != want*time.Second {
						t.Fatalf("attempts were made at %v, not at %v s", h.wire.when, slow.when)
					}
				}
				h.quiet()
				h.end()
			})
		})
	}
}
