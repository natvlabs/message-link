package messagix

import (
	"cmp"
	"context"
	"encoding/json"
	"io"
	"net/http"
	"net/http/httptest"
	"strings"
	"testing"
	"time"

	"github.com/coder/websocket"
	"github.com/rs/zerolog"

	"go.mau.fi/mautrix-meta/pkg/messagix/cookies"
	"go.mau.fi/mautrix-meta/pkg/messagix/dgw"
	"go.mau.fi/mautrix-meta/pkg/messagix/table"
	"go.mau.fi/mautrix-meta/pkg/messagix/types"
)

// Stands in for Meta: answers the mailbox snapshot over HTTP and holds its answer to the database 1 resubscribe
// until the test sends one. Closing answer drops the connection instead.
type fakeMailbox struct {
	client       *Client
	snapshot     [][]any
	resubscribed chan struct{}
	answer       chan struct{}
	events       chan *table.LSTable
	hints        int
	echoes       int
	reads        chan MailboxReadEvent
	status       int // What the snapshot request is answered with. 0 is OK.
}

func i64(value string) []any { return []any{19, value} }

func lightspeedPayload(calls ...[]any) string {
	steps := []any{1}
	for _, call := range calls {
		steps = append(steps, append([]any{5}, call...))
	}
	payload, _ := json.Marshal(map[string]any{"step": steps})
	return string(payload)
}

func mailboxTransaction(current, next string) []any {
	return []any{"executeFirstBlockForSyncTransactionV4", i64("1"), i64("1"), current, next, i64("1"), i64("1"), false, i64("0"), true, i64("1")}
}

func movedThread(key, activity string) []any {
	return []any{"deleteThenInsertThread", i64(activity), i64("0"), "", "", "", false, i64("0"), i64(key)}
}

func readReceipt(key, person, upTo string) []any {
	return []any{"updateReadReceipt", i64(upTo), i64(key), i64(person), i64(upTo)}
}

type roundTrip func(*http.Request) (*http.Response, error)

func (f roundTrip) RoundTrip(r *http.Request) (*http.Response, error) { return f(r) }

func startFakeMailbox(t *testing.T) *fakeMailbox {
	t.Helper()
	fake := &fakeMailbox{snapshot: [][]any{movedThread("4", "9000")}, resubscribed: make(chan struct{}, 1), answer: make(chan struct{}), events: make(chan *table.LSTable, 10), reads: make(chan MailboxReadEvent, 10)}
	server := httptest.NewServer(http.HandlerFunc(fake.serveSocket))
	t.Cleanup(server.Close)

	jar := &cookies.Cookies{Platform: types.Facebook}
	jar.UpdateValues(map[cookies.MetaCookieName]string{cookies.FBCookieXS: "session", cookies.FBCookieCUser: "5"})
	client := NewClient(jar, zerolog.Nop(), &Config{})
	client.syncManager = client.newSyncManager()
	client.http.SetTransportOverride(roundTrip(func(*http.Request) (*http.Response, error) {
		body, _ := json.Marshal(map[string]any{"data": map[string]any{"viewer": map[string]any{"lightspeed_web_request": map[string]any{
			"dependencies": []any{
				map[string]any{"name": "executeFirstBlockForSyncTransactionV4", "value": map[string]any{"__dr": "LSExecuteFirstBlockForSyncTransactionV4"}},
				map[string]any{"name": "deleteThenInsertThread", "value": map[string]any{"__dr": "LSDeleteThenInsertThread"}},
				map[string]any{"name": "updateReadReceipt", "value": map[string]any{"__dr": "LSUpdateReadReceipt"}},
			},
			"payload": lightspeedPayload(append([][]any{mailboxTransaction("before", "snapshot")}, fake.snapshot...)...),
		}}}})
		return &http.Response{StatusCode: cmp.Or(fake.status, http.StatusOK), Header: http.Header{}, Body: io.NopCloser(strings.NewReader(string(body)))}, nil
	}))
	client.eventHandler = func(_ context.Context, evt any) {
		if tbl, ok := evt.(*table.LSTable); ok {
			fake.events <- tbl
		} else if _, ok := evt.(*MailboxChangeEvent); ok {
			fake.hints++
		} else if _, ok := evt.(*MailboxEchoEvent); ok {
			fake.echoes++
		} else if evt, ok := evt.(*MailboxReadEvent); ok {
			fake.reads <- *evt
		}
	}

	ctx, cancel := context.WithCancel(context.Background())
	ready, stopped := make(chan error, 1), make(chan struct{})
	client.socket = dgw.NewSocket(dgw.SocketOptions{
		GetCookies: func() string { return "" },
		WSURL:      "ws" + strings.TrimPrefix(server.URL, "http"),
		Log:        zerolog.Nop(),
		OnConnect: func(ctx context.Context, socket *dgw.Socket, _ func(error)) error {
			stream, err := socket.EstablishStream(ctx, dgw.StreamInit{Parameters: json.RawMessage(`{}`), FrameHandler: client.handleFrame})
			if err == nil {
				client.syncManager.streams.Set(1, stream)
			}
			ready <- err
			return err
		},
	})
	go func() {
		defer close(stopped)
		_ = client.socket.Connect(ctx)
	}()
	t.Cleanup(func() { cancel(); <-stopped })
	select {
	case err := <-ready:
		if err != nil {
			t.Fatal(err)
		}
	case <-time.After(5 * time.Second):
		t.Fatal("the socket never opened")
	}

	cancelOwner := cancel
	client.stopCurrentConnections.Store(&cancelOwner)
	client.startMailboxResnapshotSession(&cancelOwner, ctx)
	fake.client = client
	return fake
}

func (fake *fakeMailbox) serveSocket(w http.ResponseWriter, r *http.Request) {
	conn, err := websocket.Accept(w, r, &websocket.AcceptOptions{InsecureSkipVerify: true})
	if err != nil {
		return
	}
	defer conn.CloseNow()
	write := func(frames ...dgw.Frame) {
		var data []byte
		for _, frame := range frames {
			data = frame.MarshalAppend(data)
		}
		_ = conn.Write(r.Context(), websocket.MessageBinary, data)
	}
	for {
		_, data, err := conn.Read(r.Context())
		if err != nil {
			return
		}
		for len(data) > 0 {
			frame := dgw.CheckFrameType(data)
			if data, err = frame.Unmarshal(data); err != nil {
				return
			}
			switch frame := frame.(type) {
			case *dgw.EstablishStreamFrame:
				write(&dgw.EstablishStreamFrame{StreamID: frame.StreamID, RawParameters: json.RawMessage(`{"code":200}`)})
			case *dgw.DataFrame:
				var request SocketLSRequestPayload
				if json.Unmarshal(frame.Payload, &request) != nil {
					return
				}
				write(&dgw.AckFrame{StreamID: frame.StreamID, AckID: frame.AckID})
				fake.resubscribed <- struct{}{}
				if _, ok := <-fake.answer; !ok {
					return
				}
				// The live update is in the same write, so nothing separates it from the response.
				push := func(id int64, calls ...[]any) *dgw.DataFrame {
					payload, _ := json.Marshal(&PublishResponseData{RequestID: id, Payload: lightspeedPayload(calls...),
						Sp: []string{"executeFirstBlockForSyncTransactionV4", "deleteThenInsertThread"}})
					return &dgw.DataFrame{StreamID: frame.StreamID, Payload: payload}
				}
				write(push(int64(request.RequestID), mailboxTransaction("snapshot", "snapshot")),
					push(0, mailboxTransaction("snapshot", "live"), movedThread("4", "12000")))
			}
		}
	}
}

func (fake *fakeMailbox) next(t *testing.T, what string) *table.LSTable {
	t.Helper()
	select {
	case tbl := <-fake.events:
		return tbl
	case <-time.After(5 * time.Second):
		t.Fatalf("timed out waiting for %s", what)
		return nil
	}
}

// A history request sent before Meta has answered the resubscribe can lose its page, so what the snapshot found is
// passed on only then, and before any live update that followed the response.
func TestMailboxSnapshotIsPassedOnOnceResubscribed(t *testing.T) {
	fake := startFakeMailbox(t)
	done := make(chan struct{})
	go func() {
		defer close(done)
		fake.client.resnapshotMailbox(fake.client.mailboxResnapshot.timerGen)
	}()
	select {
	case <-fake.resubscribed:
	case <-time.After(5 * time.Second):
		t.Fatal("the database was never resubscribed")
	}
	select {
	case <-fake.events:
		t.Fatal("the snapshot was passed on before the resubscribe was answered")
	case <-time.After(100 * time.Millisecond):
	}
	fake.answer <- struct{}{}
	first := fake.next(t, "the snapshot")
	if len(first.LSDeleteThenInsertThread) != 1 || first.LSDeleteThenInsertThread[0].LastActivityTimestampMs != 9000 {
		t.Fatal("the snapshot must come before the live update that followed it")
	}
	if cursor := fake.client.syncManager.GetCursor(1); cursor != "snapshot" {
		t.Fatalf("a history request now must use the snapshot's cursor, got %q", cursor)
	}
	live := false
	for range 2 {
		tbl := fake.next(t, "the response and the live update")
		live = live || len(tbl.LSDeleteThenInsertThread) == 1 && tbl.LSDeleteThenInsertThread[0].LastActivityTimestampMs == 12000
	}
	<-done
	if !live {
		t.Fatal("the live update was lost")
	}
	if activity := fake.client.mailboxResnapshot.dumpActivity()[4]; activity != 9000 {
		t.Fatalf("the snapshot's activity must be recorded, got %d", activity)
	}
}

// Runs one snapshot to its end and returns the seen markers it passed on. The fake's own answer and live update follow.
func (fake *fakeMailbox) seenAfter(t *testing.T, snapshot ...[]any) (seen []*table.LSUpdateReadReceipt, threads int) {
	t.Helper()
	fake.snapshot = snapshot
	done := make(chan struct{})
	go func() {
		defer close(done)
		fake.client.resnapshotMailbox(fake.client.mailboxResnapshot.timerGen)
	}()
	<-fake.resubscribed
	fake.answer <- struct{}{}
	for {
		tbl := fake.next(t, "the live update")
		if len(tbl.LSDeleteThenInsertThread) == 1 && tbl.LSDeleteThenInsertThread[0].LastActivityTimestampMs == 12000 {
			<-done
			return seen, threads
		}
		seen = append(seen, tbl.LSUpdateReadReceipt...)
		threads += len(tbl.LSDeleteThenInsertThread)
	}
}

func (fake *fakeMailbox) bump(t *testing.T, cursor, seq string) bool {
	t.Helper()
	frame, _ := json.Marshal(PublishResponseData{
		Payload: lightspeedPayload(mailboxTransaction(cursor, "next"), []any{"upsertSequenceId", i64(seq)}),
		Sp:      []string{"executeFirstBlockForSyncTransactionV4", "upsertSequenceId"},
	})
	if err := fake.client.handleFrame(t.Context(), frame); err != nil {
		t.Fatal(err)
	}
	st := &fake.client.mailboxResnapshot
	st.Lock()
	defer st.Unlock()
	return st.pending
}

func TestMailboxFirstBumpCanBeANewMessage(t *testing.T) {
	for _, seq := range []string{"999", "0"} {
		t.Run(seq, func(t *testing.T) {
			fake := startFakeMailbox(t)
			defer fake.client.mailboxResnapshot.stop()
			fake.client.configs.MessengerOpenWrite = true
			fake.seenAfter(t, movedThread("4", "9000"))
			if !fake.bump(t, "snapshot", seq) || fake.hints != 1 {
				t.Fatal("a later or unknown sequence from the same cursor must still trigger catch-up")
			}
		})
	}
}

func TestMailboxChangedSnapshotDoesNotScheduleItself(t *testing.T) {
	fake := startFakeMailbox(t)
	defer fake.client.mailboxResnapshot.stop()
	fake.client.configs.MessengerOpenWrite = true
	fake.seenAfter(t, movedThread("4", "9000"))
	if fake.bump(t, "snapshot", "1") {
		t.Fatal("the resubscribe echo scheduled another inbox read")
	}
	if !fake.bump(t, "live", "2") {
		t.Fatal("the next real change failed to schedule an inbox read")
	}
}

func TestMailboxHintsRemainLiveWhileInboxReadIsPending(t *testing.T) {
	fake := startFakeMailbox(t)
	defer fake.client.mailboxResnapshot.stop()
	fake.client.configs.MessengerOpenWrite = true
	fake.seenAfter(t, movedThread("4", "9000"))
	fake.bump(t, "snapshot", "1")
	if fake.hints != 0 {
		t.Fatal("the echo was passed on as a change")
	}
	fake.bump(t, "live", "2")
	fake.bump(t, "next", "3")
	if fake.hints != 2 {
		t.Fatalf("got %d change hints for two live bumps", fake.hints)
	}
	st := &fake.client.mailboxResnapshot
	st.Lock()
	st.backoff = time.Minute
	st.Unlock()
	fake.bump(t, "later", "4")
	if fake.hints != 2 {
		t.Fatal("passed on a change hint during rate limit backoff")
	}
}

// Reading a conversation doesn't move its last activity, so a snapshot's seen markers have to be compared on their own.
func TestMailboxSnapshotPassesOnSeenMarkersOfAQuietConversation(t *testing.T) {
	fake := startFakeMailbox(t)
	fake.seenAfter(t, movedThread("4", "9000"), readReceipt("4", "7", "8000"), readReceipt("4", "8", "8000"))

	seen, threads := fake.seenAfter(t, movedThread("4", "9000"), readReceipt("4", "7", "9000"), readReceipt("4", "8", "8000"))
	if len(seen) != 1 || seen[0].ContactId != 7 || seen[0].ReadWatermarkTimestampMs != 9000 || threads != 0 {
		t.Fatalf("only the marker that moved must be passed on, got %d markers and %d conversations", len(seen), threads)
	}
	// The resubscribe's own sequence bump must not ask for another snapshot.
	if !fake.client.mailboxResnapshot.isEcho(&table.LSTable{LSExecuteFirstBlockForSyncTransactionV4: []*table.LSExecuteFirstBlockForSyncTransactionV4{{CurrentCursor: "snapshot"}}}) {
		t.Error("a seen marker alone cost another snapshot")
	}
	if seen, _ = fake.seenAfter(t, movedThread("4", "9000"), readReceipt("4", "7", "9000"), readReceipt("4", "8", "8000")); len(seen) != 0 {
		t.Fatalf("markers already passed on came again: %d", len(seen))
	}

	seen, threads = fake.seenAfter(t, movedThread("4", "9000"), movedThread("6", "9500"), readReceipt("4", "8", "9000"), readReceipt("6", "8", "9500"))
	if len(seen) != 2 || threads != 1 {
		t.Fatalf("a new message elsewhere must not hide a marker, got %d markers and %d conversations", len(seen), threads)
	}
	if seen, _ = fake.seenAfter(t, movedThread("6", "9600"), readReceipt("4", "8", "9000"), readReceipt("6", "8", "9500")); len(seen) != 1 || seen[0].ThreadKey != 6 {
		t.Fatalf("a conversation with a new message keeps all its markers, got %d", len(seen))
	}
}

// The connection loop ends the session before it reports a drop. Rows passed on after that would be filed as history and
// recorded as seen, so they stay unrecorded and the snapshot taken after the reconnect brings them again.
func TestMailboxSnapshotWaitsForTheNextSessionWhenTheConnectionDrops(t *testing.T) {
	fake := startFakeMailbox(t)
	done := make(chan struct{})
	go func() {
		defer close(done)
		fake.client.resnapshotMailbox(fake.client.mailboxResnapshot.timerGen)
	}()
	<-fake.resubscribed
	fake.client.mailboxResnapshot.stopSession(fake.client.mailboxResnapshot.currentSession())
	fake.client.clearSocketSyncWaiters()
	<-done
	select {
	case <-fake.events:
		t.Error("the snapshot was passed on after its connection ended")
	default:
	}
	if activity := fake.client.mailboxResnapshot.dumpActivity(); activity[4] != 0 {
		t.Errorf("activity nobody was told about was recorded as seen: %d", activity[4])
	}
	close(fake.answer)
}

// The connection is still up but Meta's answer never comes. No later snapshot is due, so the rows are passed on anyway.
func TestMailboxSnapshotIsPassedOnOnceWhenResubscribingFails(t *testing.T) {
	fake := startFakeMailbox(t)
	done := make(chan struct{})
	go func() {
		defer close(done)
		fake.client.resnapshotMailbox(fake.client.mailboxResnapshot.timerGen)
	}()
	<-fake.resubscribed
	fake.client.clearSocketSyncWaiters()
	if tbl := fake.next(t, "the snapshot"); len(tbl.LSDeleteThenInsertThread) != 1 {
		t.Fatal("the snapshot's rows were lost")
	}
	<-done
	select {
	case <-fake.events:
		t.Fatal("the snapshot was passed on twice")
	default:
	}
	close(fake.answer)
}

// A history request made during a read or its resubscribe can lose its page, so the helper has to be able to wait it out.
func TestMailboxReadIsReportedUntilResubscribed(t *testing.T) {
	fake := startFakeMailbox(t)
	if running, backingOff := fake.client.MailboxRead(); running != nil || backingOff {
		t.Fatal("reported a read before there was one")
	}
	go fake.client.resnapshotMailbox(fake.client.mailboxResnapshot.timerGen)
	<-fake.resubscribed
	running, backingOff := fake.client.MailboxRead()
	if running == nil || backingOff {
		t.Fatal("the read must be reported while its resubscribe is unanswered")
	}
	select {
	case <-running:
		t.Fatal("the read was reported as over too soon")
	default:
	}
	fake.answer <- struct{}{}
	select {
	case <-running:
	case <-time.After(5 * time.Second):
		t.Fatal("the end of the read was never reported")
	}
	if running, _ = fake.client.MailboxRead(); running != nil {
		t.Fatal("still reported after it ended")
	}
}

func TestMailboxReadSaysWhatItBroughtInCounts(t *testing.T) {
	fake := startFakeMailbox(t)
	defer fake.client.mailboxResnapshot.stop()
	read := func() MailboxReadEvent {
		t.Helper()
		select {
		case evt := <-fake.reads:
			evt.Took = 0
			return evt
		case <-time.After(5 * time.Second):
			t.Fatal("the read wasn't reported")
			return MailboxReadEvent{}
		}
	}
	fake.seenAfter(t, movedThread("4", "9000"), readReceipt("4", "7", "8000"))
	if got := read(); got != (MailboxReadEvent{Result: MailboxReadOK, Chats: 1, Receipts: 1}) {
		t.Fatalf("got %+v", got)
	}
	fake.seenAfter(t, movedThread("4", "9000"), readReceipt("4", "7", "8000"))
	if got := read(); got != (MailboxReadEvent{Result: MailboxReadOK}) {
		t.Fatalf("a quiet read must be reported too, got %+v", got)
	}
	for _, want := range []MailboxReadResult{MailboxReadFailed, MailboxReadRateLimited} {
		fake.status = map[MailboxReadResult]int{MailboxReadFailed: http.StatusNotFound, MailboxReadRateLimited: http.StatusTooManyRequests}[want]
		fake.client.resnapshotMailbox(fake.client.mailboxResnapshot.timerGen)
		if got := read(); got != (MailboxReadEvent{Result: want}) {
			t.Fatalf("got %+v, want %s", got, want)
		}
		if _, backingOff := fake.client.MailboxRead(); backingOff != (want == MailboxReadRateLimited) {
			t.Fatalf("after %s the rate limit wait was reported as %v", want, backingOff)
		}
	}
}

func TestMailboxEchoIsReported(t *testing.T) {
	fake := startFakeMailbox(t)
	defer fake.client.mailboxResnapshot.stop()
	fake.client.configs.MessengerOpenWrite = true
	fake.seenAfter(t, movedThread("4", "9000"))
	fake.bump(t, "snapshot", "1")
	fake.bump(t, "live", "2")
	if fake.echoes != 1 || fake.hints != 1 {
		t.Fatalf("got %d echoes and %d changes, want one of each", fake.echoes, fake.hints)
	}
}
