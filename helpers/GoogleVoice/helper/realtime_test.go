package main

import (
	"bytes"
	"context"
	"encoding/json"
	"fmt"
	"io"
	"net/http"
	"strconv"
	"strings"
	"sync"
	"testing"
	"testing/synctest"
	"time"
	"unicode/utf16"

	"go.mau.fi/mautrix-gvoice/pkg/libgv/gvproto"
	"go.mau.fi/util/pblite"
)

// Google's realtime channel with invented answers. Each channel created takes the next of sessions (the last one repeats),
// and each long poll the next of polls; with none left a poll waits, as a quiet account's does.
type fakeChannel struct {
	t        *testing.T
	sessions []string
	polls    [][][]byte

	mu      sync.Mutex
	created []time.Time
	asked   []askedPoll
}

type askedPoll struct{ session, after string }

const goodSession = `[[0,["c","synthetic-session","",8,12,30000]]]`

func (f *fakeChannel) RoundTrip(req *http.Request) (*http.Response, error) {
	answer := func(mime string, body io.Reader) (*http.Response, error) {
		return &http.Response{StatusCode: http.StatusOK, Header: http.Header{"Content-Type": {mime}}, Body: io.NopCloser(body), Request: req}, nil
	}
	f.mu.Lock()
	defer f.mu.Unlock()
	switch {
	case strings.HasSuffix(req.URL.Path, "/chooseServer"):
		return answer("application/json+protobuf", strings.NewReader(`["synthetic-server"]`))
	case strings.HasSuffix(req.URL.Path, "/channel") && req.Method == http.MethodPost:
		session := f.sessions[min(len(f.created), len(f.sessions)-1)]
		f.created = append(f.created, time.Now())
		return answer("text/plain", bytes.NewReader(chunkOf(session)))
	case strings.HasSuffix(req.URL.Path, "/channel"):
		f.asked = append(f.asked, askedPoll{req.URL.Query().Get("SID"), req.URL.Query().Get("AID")})
		if len(f.polls) == 0 {
			return answer("text/plain", quietPoll{req.Context()})
		}
		reads := f.polls[0]
		f.polls = f.polls[1:]
		return answer("text/plain", &scriptedReads{t: f.t, reads: reads})
	}
	f.t.Errorf("unexpected request %s %s", req.Method, req.URL.Path)
	return nil, io.ErrUnexpectedEOF
}

type quietPoll struct{ ctx context.Context }

func (q quietPoll) Read([]byte) (int, error) { <-q.ctx.Done(); return 0, q.ctx.Err() }

// A poll's answer as the network hands it over: one element a read, then its end.
type scriptedReads struct {
	t     *testing.T
	reads [][]byte
}

func (s *scriptedReads) Read(p []byte) (int, error) {
	if len(p) == 0 {
		s.t.Error("read into a full buffer, which would never make progress")
		return 0, io.ErrShortBuffer
	}
	if len(s.reads) == 0 {
		return 0, io.EOF
	}
	n := copy(p, s.reads[0])
	if s.reads[0] = s.reads[0][n:]; len(s.reads[0]) == 0 {
		s.reads = s.reads[1:]
	}
	return n, nil
}

// One chunk as Google frames it: its length in UTF-16 units, a newline, then the text.
func chunkOf(text string) []byte {
	return fmt.Appendf(nil, "%d\n%s", len(utf16.Encode([]rune(text))), text)
}

// A chunk holding one numbered event that carries some text.
func eventChunk(t *testing.T, number uint64, text string) []byte {
	t.Helper()
	entry, err := pblite.Marshal(&gvproto.WebChannelEvent{ArrayID: number, DataWrapper: []*gvproto.WebChannelEventDataWrapper{{
		Data: []*gvproto.WebChannelEventData{{EventSource: "1", Event: &gvproto.Event{Sub1: &gvproto.EventSub1{Unknown1: text}}}}}}})
	if err != nil {
		t.Fatal(err)
	}
	return chunkOf("[" + string(entry) + "]")
}

// Runs the helper's realtime against the fake channel for a while on a fake clock, and returns what it told the app.
func realtimeFor(t *testing.T, channel *fakeChannel, duration time.Duration) []string {
	t.Helper()
	channel.t = t
	previous := http.DefaultTransport
	http.DefaultTransport = channel
	defer func() { http.DefaultTransport = previous }()
	sink := &capture{}
	synctest.Test(t, func(t *testing.T) {
		a := newAdapter(&output{encoder: json.NewEncoder(sink)})
		a.listThreads = func(context.Context) (*gvproto.RespListThreads, error) { return &gvproto.RespListThreads{}, nil }
		a.installClient(newSessionClient(map[string]string{"SID": "synthetic"}, ""))
		a.startRealtime()
		time.Sleep(duration)
		a.stop()
		synctest.Wait()
	})
	return sink.lines
}

func said(lines []string, text string) int {
	count := 0
	for _, line := range lines {
		if strings.Contains(line, text) {
			count++
		}
	}
	return count
}

// Every event is taken, in order, however the network cuts the answer up. The next poll says which event was the last
// one read, so an event lost or misread shows there, and so does a poll given up part way.
func TestRealtimeReadsEveryEventHoweverTheAnswerIsCut(t *testing.T) {
	first, second, third := eventChunk(t, 1, "one"), eventChunk(t, 2, "two"), eventChunk(t, 3, "three")
	wide := eventChunk(t, 1, "invented 🐈 and \U00010000")
	cat := bytes.Index(wide, []byte("🐈"))
	long := eventChunk(t, 1, strings.Repeat("invented ", 12000))
	joined := bytes.Join([][]byte{first, second, third}, nil)
	cases := []struct {
		name  string
		reads [][]byte
		last  uint64
	}{
		{"one chunk a read", [][]byte{first, second, third}, 3},
		{"several chunks in one read", [][]byte{joined}, 3},
		{"a chunk over two reads", [][]byte{first[:20], first[20:], second}, 2},
		{"a chunk over many reads", [][]byte{first[:20], first[20:25], first[25:], second}, 2},
		{"a byte a read", bytes.SplitAfter(joined, nil), 3},
		{"the next length cut off", [][]byte{bytes.Join([][]byte{first, second[:1]}, nil), second[1:], third}, 3},
		{"characters outside the basic plane", [][]byte{bytes.Join([][]byte{wide, second}, nil)}, 2},
		{"cut beside such a character", [][]byte{wide[:cat], wide[cat:], second}, 2},
		{"a chunk longer than the buffer", [][]byte{long, second}, 2},
		{"a long chunk and the next in uneven reads", [][]byte{long[:33000], bytes.Join([][]byte{long[33000:], second, third[:4]}, nil), third[4:]}, 3},
	}
	for _, c := range cases {
		t.Run(c.name, func(t *testing.T) {
			channel := &fakeChannel{sessions: []string{goodSession}, polls: [][][]byte{c.reads}}
			lines := realtimeFor(t, channel, time.Minute)
			want := []askedPoll{{"synthetic-session", "0"}, {"synthetic-session", strconv.FormatUint(c.last, 10)}}
			if fmt.Sprint(channel.asked) != fmt.Sprint(want) || len(channel.created) != 1 {
				t.Fatalf("polls asked %v over %d channels, want %v over 1", channel.asked, len(channel.created), want)
			}
			if said(lines, `"event":"connected"`) != 1 || said(lines, `"event":"disconnected"`) != 0 {
				t.Fatalf("told the app %v", lines)
			}
		})
	}
}

// A chunk of negative length is refused: nothing after it is taken as an event, and the next poll asks again from the last
// event read, on the same channel.
func TestRealtimeRefusesANegativeChunkLength(t *testing.T) {
	bad := append([]byte("-5\n"), bytes.SplitN(eventChunk(t, 2, "two"), []byte("\n"), 2)[1]...)
	channel := &fakeChannel{sessions: []string{goodSession}, polls: [][][]byte{{eventChunk(t, 1, "one"), bad}, {eventChunk(t, 2, "two")}}}
	lines := realtimeFor(t, channel, time.Minute)
	want := []askedPoll{{"synthetic-session", "0"}, {"synthetic-session", "1"}, {"synthetic-session", "2"}}
	if fmt.Sprint(channel.asked) != fmt.Sprint(want) || len(channel.created) != 1 {
		t.Fatalf("polls asked %v over %d channels, want %v over 1", channel.asked, len(channel.created), want)
	}
	if said(lines, `"event":"auth"`) != 0 || said(lines, `"event":"disconnected"`) != 0 {
		t.Fatalf("told the app %v", lines)
	}
}

// Google answering a new channel with no session ID is a passing failure: the helper says it is disconnected, waits its
// usual minute and tries again. It never polls without a session, and never says the sign-in ended.
func TestAChannelWithNoSessionIDIsTriedAgainAfterAMinute(t *testing.T) {
	for name, answer := range map[string]string{"no session": `[[0]]`, "an empty ID": `[[0,["c","","",8,12,30000]]]`, "an empty answer": `[]`} {
		t.Run(name, func(t *testing.T) {
			channel := &fakeChannel{sessions: []string{answer, goodSession}}
			lines := realtimeFor(t, channel, 5*time.Minute)
			if len(channel.created) != 2 || channel.created[1].Sub(channel.created[0]) != time.Minute {
				t.Fatalf("channels created at %v, want two a minute apart", channel.created)
			}
			if fmt.Sprint(channel.asked) != fmt.Sprint([]askedPoll{{"synthetic-session", "0"}}) {
				t.Fatalf("polls asked %v", channel.asked)
			}
			if said(lines, `"final":false`) != 1 || said(lines, `"final":true`) != 0 || said(lines, `"event":"connected"`) != 1 || said(lines, `"event":"auth"`) != 0 {
				t.Fatalf("told the app %v", lines)
			}
		})
	}
}

// The same answer every time ends where any repeated failure does: a minute between tries, then the final disconnect.
func TestChannelsWithNoSessionIDEndInTheFinalDisconnect(t *testing.T) {
	channel := &fakeChannel{sessions: []string{`[[0]]`}}
	lines := realtimeFor(t, channel, time.Hour)
	if len(channel.created) != maxTransientRetries+1 || channel.created[maxTransientRetries].Sub(channel.created[0]) != maxTransientRetries*time.Minute {
		t.Fatalf("channels created at %v", channel.created)
	}
	if len(channel.asked) != 0 || said(lines, `"final":false`) != maxTransientRetries || said(lines, `"final":true`) != 1 || said(lines, `"event":"auth"`) != 0 {
		t.Fatalf("polls asked %v, told the app %v", channel.asked, lines)
	}
}

// Google also asks a running channel to reconnect. A replacement with no session ID waits the same minute.
func TestAReplacementChannelWithNoSessionIDWaitsAMinute(t *testing.T) {
	channel := &fakeChannel{sessions: []string{goodSession, `[[0]]`, goodSession}, polls: [][][]byte{{chunkOf(`[[1,[[null,[true]]]]]`)}}}
	lines := realtimeFor(t, channel, 5*time.Minute)
	if len(channel.created) != 3 || channel.created[2].Sub(channel.created[1]) != time.Minute {
		t.Fatalf("channels created at %v, want the third a minute after the second", channel.created)
	}
	if len(channel.asked) != 2 || said(lines, `"final":false`) != 1 || said(lines, `"event":"auth"`) != 0 {
		t.Fatalf("polls asked %v, told the app %v", channel.asked, lines)
	}
}
