package messagix

import (
	"context"
	"encoding/json"
	"fmt"
	"io"
	"maps"
	"net"
	"net/http"
	"net/url"
	"slices"
	"strings"
	"sync"
	"testing"
	"testing/synctest"
	"time"

	"github.com/coder/websocket"
	"github.com/rs/zerolog"
	"google.golang.org/protobuf/proto"

	"go.mau.fi/mautrix-meta/pkg/instameow/mdCoreSync"
	"go.mau.fi/mautrix-meta/pkg/messagix/cookies"
	"go.mau.fi/mautrix-meta/pkg/messagix/dgw"
	"go.mau.fi/mautrix-meta/pkg/messagix/types"
)

// fakeMeta answers the messages page, the mailbox snapshot and both sockets in memory, so a synctest bubble can run the
// library's real waits. Every id and text is invented.
type fakeMeta struct {
	t          *testing.T
	client     *Client
	listener   *pipeListener
	streams    chan *fakeStream
	primary    chan *fakeStream
	refuse     int  // HTTP status to return instead of upgrading the additional socket.
	denyStream bool // Refuse the subscription after upgrading.

	mu        sync.Mutex
	dials     int
	snapshots int
	snapshot  func(*http.Request) (int, string)
	events    []any
}

type fakePage struct {
	platform                  types.Platform
	openWrite                 string // The page flag that turns open write on.
	leaveOut                  string // An input this page doesn't supply.
	preloadName, preloadSeqID string
	mailboxSeqID              string
}

func eligiblePage() fakePage {
	return fakePage{platform: types.Facebook, openWrite: `"qexData":{"2933":{"r":true}}`,
		preloadName: "RelayPrefetchedStreamCache@0123abcd", preloadSeqID: "40", mailboxSeqID: "50"}
}

func (p fakePage) html() string {
	define := []string{
		`["CurrentUserInitialData",[],{"ACCOUNT_ID":"5","USER_ID":"5","APP_ID":"fake-page-app"},1]`,
		`["DGWWebConfig",[],{"appId":"fake-socket-app"},2]`,
		`["WmiMessagingRegion",[],{"regionNullable":"FAKE"},3]`,
	}
	for name, module := range map[string]string{
		"start":    `["cr:1",[],{"__rc":["WmiMessengerOpenIgnitionStart"]},0]`,
		"ignition": `["cr:2",[],{"__rc":["WmiMessengerOpenIgnition"]},0]`,
		"device":   `["WmiIgnitionDeviceID",[],{"openDeviceID":"fake-open-device"},4]`,
		"app":      `["ServerAppID",[],{"app_id":"fake-server-app"},5]`,
	} {
		if name != p.leaveOut {
			define = append(define, module)
		}
	}
	require := []string{
		`["CometPlatformRootClient","initialize",[],[{"expectedPreloaders":[{"preloaderID":"adp_LSPlatformGraphQLLightspeedRequestQuery","variables":{"requestPayload":"{\"version\":7}"}}]}]]`,
	}
	if p.leaveOut != "write" {
		require = append(require, `["HasteSupportData","handle",[],[{`+p.openWrite+`}]]`)
	}
	if p.preloadSeqID != "" {
		require = append(require, `["`+p.preloadName+`","next",[],["adp_FBMessengerOpenMailboxQueryRelayPreloader_1",{"__bbox":{"complete":true,"result":{"data":{"get_fb_mailbox_for_iris_subscription":{"iris_inactive_subscription_uq_seq_id":"`+p.preloadSeqID+`"}}}}}]]`)
	}
	return `<html><script type="application/json">{"require":[["ScheduledServerJS","handle",null,[{"__bbox":{"require":[` +
		strings.Join(require, ",") + `],"define":[` + strings.Join(define, ",") + `]}}]]]}</script></html>`
}

type pipeListener struct {
	conns  chan net.Conn
	closed chan struct{}
	once   sync.Once
}

func (l *pipeListener) Accept() (net.Conn, error) {
	select {
	case conn := <-l.conns:
		return conn, nil
	case <-l.closed:
		return nil, net.ErrClosed
	}
}
func (l *pipeListener) Close() error   { l.once.Do(func() { close(l.closed) }); return nil }
func (l *pipeListener) Addr() net.Addr { return &net.UnixAddr{Name: "fake", Net: "unix"} }

// fakeStream is one accepted socket. The additional one reports what it asked for and sends what the test tells it to.
type fakeStream struct {
	t       *testing.T
	conn    *websocket.Conn
	query   url.Values
	request map[string]any // The first request on the additional stream.
	id      dgw.StreamID
	gone    chan struct{}
}

// newFakeMeta loads a page. Call it inside a synctest bubble.
func newFakeMeta(t *testing.T, page fakePage, optIn bool) *fakeMeta {
	t.Helper()
	fake := &fakeMeta{t: t, streams: make(chan *fakeStream, 64), primary: make(chan *fakeStream, 64),
		listener: &pipeListener{conns: make(chan net.Conn), closed: make(chan struct{})}}
	fake.snapshot = func(*http.Request) (int, string) {
		body, _ := json.Marshal(map[string]any{"data": map[string]any{"viewer": map[string]any{"lightspeed_web_request": map[string]any{
			"dependencies": []any{map[string]any{"name": "executeFirstBlockForSyncTransactionV4", "value": map[string]any{"__dr": "LSExecuteFirstBlockForSyncTransactionV4"}}},
			"payload": lightspeedPayload([]any{"executeFirstBlockForSyncTransactionV4", i64("1"), i64("1"), "before", "snapshot",
				i64(page.mailboxSeqID), i64("1"), false, i64("0"), true, i64("1")}),
		}}}})
		return http.StatusOK, string(body)
	}
	jar := &cookies.Cookies{Platform: page.platform}
	jar.UpdateValues(map[cookies.MetaCookieName]string{cookies.FBCookieXS: "session", cookies.FBCookieCUser: "5"})
	client := NewClient(jar, zerolog.Nop(), &Config{OpenStream: optIn})
	client.endpoints = maps.Clone(client.endpoints)
	client.http.SetTransportOverride(roundTrip(func(r *http.Request) (*http.Response, error) {
		status, body := http.StatusOK, page.html()
		if r.Method == http.MethodPost {
			fake.mu.Lock()
			fake.snapshots++
			answer := fake.snapshot
			fake.mu.Unlock()
			status, body = answer(r)
		}
		return &http.Response{StatusCode: status, Header: http.Header{}, Body: io.NopCloser(strings.NewReader(body)), Request: r}, nil
	}))
	dial := func(ctx context.Context, _, _ string) (net.Conn, error) {
		near, far := net.Pipe()
		select {
		case fake.listener.conns <- far:
			return near, nil
		case <-fake.listener.closed:
			return nil, net.ErrClosed
		case <-ctx.Done():
			return nil, ctx.Err()
		}
	}
	// Both sockets dial through this one client.
	client.http.GetWebsocketDialer().HTTPClient.Transport = &http.Transport{DialContext: dial, DialTLSContext: dial, DisableKeepAlives: true}
	client.SetEventHandler(func(_ context.Context, evt any) {
		fake.mu.Lock()
		defer fake.mu.Unlock()
		fake.events = append(fake.events, evt)
	})
	fake.client = client
	server := &http.Server{Handler: http.HandlerFunc(fake.serve)}
	go func() { _ = server.Serve(fake.listener) }()
	t.Cleanup(func() { client.Disconnect(); _ = server.Close(); synctest.Wait() })
	if _, _, err := client.LoadMessagesPage(t.Context()); err != nil {
		t.Fatal(err)
	}
	fake.mu.Lock()
	fake.snapshots = 0
	fake.mu.Unlock()
	return fake
}

func (fake *fakeMeta) serve(w http.ResponseWriter, r *http.Request) {
	additional := r.URL.Query().Get("x-dgw-deviceid") == "fake-open-device"
	if additional {
		fake.mu.Lock()
		fake.dials++
		refuse := fake.refuse
		fake.mu.Unlock()
		if refuse != 0 {
			http.Error(w, "refused", refuse)
			return
		}
	}
	conn, err := websocket.Accept(w, r, &websocket.AcceptOptions{InsecureSkipVerify: true})
	if err != nil {
		return
	}
	defer conn.CloseNow()
	stream := &fakeStream{t: fake.t, conn: conn, query: r.URL.Query(), gone: make(chan struct{})}
	defer close(stream.gone)
	if !additional {
		fake.primary <- stream
	}
	for {
		_, data, err := conn.Read(context.Background())
		if err != nil {
			return
		}
		for len(data) > 0 {
			frame := dgw.CheckFrameType(data)
			if _, ok := frame.(*dgw.EstablishStreamFrame); ok && len(data) >= 6 && data[3]|data[4]|data[5] == 0 {
				// The main connection sends no parameters, which the library's own reader refuses.
				stream.write(&dgw.EstablishStreamFrame{StreamID: dgw.StreamID(data[1]) | dgw.StreamID(data[2])<<8, RawParameters: json.RawMessage(`{"code":200}`)})
				data = data[6:]
				continue
			}
			if data, err = frame.Unmarshal(data); err != nil {
				return
			}
			switch frame := frame.(type) {
			case *dgw.PingFrame:
				stream.write(&dgw.PongFrame{})
			case *dgw.EstablishStreamFrame:
				if additional && fake.denyStream {
					stream.write(&dgw.EstablishStreamFrame{StreamID: frame.StreamID, RawParameters: json.RawMessage(`{"code":403}`)})
					continue
				}
				stream.write(&dgw.EstablishStreamFrame{StreamID: frame.StreamID, RawParameters: json.RawMessage(`{"code":200}`)})
			case *dgw.DataFrame:
				if frame.RequiresAck {
					stream.write(&dgw.AckFrame{StreamID: frame.StreamID, AckID: frame.AckID})
				}
				if additional {
					stream.id = frame.StreamID
					_ = json.Unmarshal(frame.Payload, &stream.request)
					fake.streams <- stream
					continue
				}
				var request SocketLSRequestPayload
				if json.Unmarshal(frame.Payload, &request) == nil {
					payload, _ := json.Marshal(&PublishResponseData{RequestID: int64(request.RequestID), Payload: lightspeedPayload()})
					stream.write(&dgw.DataFrame{StreamID: frame.StreamID, Payload: payload})
				}
			}
		}
	}
}

func (s *fakeStream) write(frames ...dgw.Frame) {
	var data []byte
	for _, frame := range frames {
		data = frame.MarshalAppend(data)
	}
	_ = s.conn.Write(context.Background(), websocket.MessageBinary, data)
}

func (s *fakeStream) operations(ops ...*mdCoreSync.Operation) dgw.Frame {
	s.t.Helper()
	raw, err := proto.Marshal(&mdCoreSync.LSResponse{Operations: ops})
	if err != nil {
		s.t.Fatal(err)
	}
	payload, _ := json.Marshal(map[string]any{"error_code": 0, "payload": raw})
	return &dgw.DataFrame{StreamID: s.id, Payload: payload, RequiresAck: true, AckID: 1}
}

func (s *fakeStream) subscribed(seqID int64) {
	s.write(s.operations(&mdCoreSync.Operation{Operation: &mdCoreSync.Operation_Subscribe{
		Subscribe: &mdCoreSync.OnIrisSubscribe{SubscribedSeqID: proto.Int64(seqID), LatestSeqID: proto.Int64(seqID)}}}))
}

func deltaOf(payloads ...string) *mdCoreSync.Operation {
	return &mdCoreSync.Operation{Operation: &mdCoreSync.Operation_Delta{Delta: &mdCoreSync.OnMailboxDelta{
		Delta: proto.String(`{"data":{"mi_realtime_messaging_payloads":[` + strings.Join(payloads, ",") + `]}}`)}}}
}

func (s *fakeStream) deltas(payloads ...string) { s.write(s.operations(deltaOf(payloads...))) }

func at(minutes int) int64 { return time.Now().Add(time.Duration(minutes) * time.Minute).UnixMilli() }

func openMessage(seq int64, thread, id, sender string, sentMs int64, more string) string {
	return fmt.Sprintf(`{"__typename":"FBNewMessageMessagingPayload","uq_seq_id":"%d","thread_key":"%s","thread_lists_by_folder":[{"folder":{"system_folder":"INBOX"}}],
		"message":{"message_id":"%s","sender_fbid":"%s","timestamp_ms":"%d","offline_threading_id":"77","content":{"__typename":"FBMessageTextContent","text_body":"invented %s"}%s}}`,
		seq, thread, id, sender, sentMs, id, more)
}

func openReceipt(seq int64, thread, person string, upToMs int64) string {
	return fmt.Sprintf(`{"__typename":"FBReadReceiptMessagingPayload","uq_seq_id":"%d","thread_key":"%s","read_receipt":{"participant_fbid":"%s","watermark_timestamp_ms":"%d","read_action_timestamp_ms":"%d"}}`,
		seq, thread, person, upToMs, upToMs)
}

func (fake *fakeMeta) connect() {
	fake.t.Helper()
	if err := fake.client.Connect(context.Background()); err != nil {
		fake.t.Fatal(err)
	}
}

// opened waits, in the bubble's time, for the additional stream to subscribe again.
func (fake *fakeMeta) opened(within time.Duration) *fakeStream {
	fake.t.Helper()
	select {
	case stream := <-fake.streams:
		return stream
	case <-time.After(within):
		fake.t.Fatalf("no additional stream within %s", within)
		return nil
	}
}

func (fake *fakeMeta) notOpened(within time.Duration) {
	fake.t.Helper()
	select {
	case <-fake.streams:
		fake.t.Fatalf("an additional stream opened within %s", within)
	case <-time.After(within):
	}
}

func eventsOf[T any](fake *fakeMeta) (found []T) {
	synctest.Wait()
	fake.mu.Lock()
	defer fake.mu.Unlock()
	for _, evt := range fake.events {
		if evt, ok := evt.(T); ok {
			found = append(found, evt)
		}
	}
	return found
}

func (fake *fakeMeta) messageIDs() (ids []string) {
	for _, update := range eventsOf[*OpenStreamUpdateEvent](fake) {
		for _, row := range update.Messages {
			ids = append(ids, row.MessageId)
		}
	}
	return ids
}

func (fake *fakeMeta) snapshotCount() int {
	synctest.Wait()
	fake.mu.Lock()
	defer fake.mu.Unlock()
	return fake.snapshots
}

func (s *fakeStream) cursor() int64 {
	s.t.Helper()
	var query struct {
		Database          int    `json:"database"`
		LastAppliedCursor string `json:"last_applied_cursor"`
	}
	var cursor struct {
		SeqID int64 `json:"seq_id"`
	}
	payload, _ := s.request["payload"].(string)
	if json.Unmarshal([]byte(payload), &query) != nil || query.Database != 237 || json.Unmarshal([]byte(query.LastAppliedCursor), &cursor) != nil {
		s.t.Fatal("the stream didn't ask for database 237 with a cursor")
	}
	return cursor.SeqID
}

func TestOpenStreamDeliversMessagesAndReceipts(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		fake := newFakeMeta(t, eligiblePage(), true)
		fake.connect()
		stream := fake.opened(5 * time.Second)

		if stream.query.Get("x-dgw-appid") != "fake-socket-app" || stream.query.Get("x-dgw-uuid") != "5" || stream.query.Get("x-dgw-regionhint") != "FAKE" {
			t.Fatal("the stream must use this session's own socket identity")
		}
		if stream.request["app_id"] != "fake-server-app" || stream.request["device_id"] != "fake-open-device" || stream.request["type"] != 2.0 {
			t.Fatal("the subscription must name what the page supplied")
		}
		if got := stream.cursor(); got != 40 {
			t.Fatalf("started at %d, want the older of the page's two positions", got)
		}

		stream.subscribed(40)
		sent := at(-1)
		stream.deltas(openMessage(41, "900", "mid.one", "7", sent, `,"replied_to_message_id":"mid.zero"`), openReceipt(42, "900", "8", sent))
		updates := eventsOf[*OpenStreamUpdateEvent](fake)
		if len(updates) != 1 || len(updates[0].Messages) != 1 || len(updates[0].Receipts) != 1 {
			t.Fatalf("got %d updates", len(updates))
		}
		row, receipt := updates[0].Messages[0], updates[0].Receipts[0]
		if row.ThreadKey != 900 || row.MessageId != "mid.one" || row.SenderId != 7 || row.TimestampMs != sent ||
			row.Text != "invented mid.one" || row.OfflineThreadingId != "77" || row.ReplySourceId != "mid.zero" {
			t.Fatal("the message lost something on the way")
		}
		if receipt.ThreadKey != 900 || receipt.ContactId != 8 || receipt.ReadWatermarkTimestampMs != sent {
			t.Fatal("the receipt lost something on the way")
		}
		if fake.snapshotCount() != 0 {
			t.Fatal("a working stream read the mailbox")
		}
	})
}

// quietPage turns the stream on through a flag that leaves the main connection's own mailbox reads off, so every
// snapshot counted is one the stream asked for.
func quietPage() fakePage {
	page := eligiblePage()
	page.openWrite = `"gkxData":{"30559":{"result":true}}`
	return page
}

func (fake *fakeMeta) statuses() (states []string) {
	for _, status := range eventsOf[*OpenStreamStatusEvent](fake) {
		states = append(states, string(status.State)+" "+string(status.Reason))
	}
	return states
}

func (fake *fakeMeta) dialCount() int {
	synctest.Wait()
	fake.mu.Lock()
	defer fake.mu.Unlock()
	return fake.dials
}

func TestOpenStreamStaysClosedWithoutEveryInput(t *testing.T) {
	for _, missing := range []string{"write", "start", "ignition", "device", "app", "opt-in"} {
		t.Run(missing, func(t *testing.T) {
			synctest.Test(t, func(t *testing.T) {
				page := eligiblePage()
				page.leaveOut = missing
				fake := newFakeMeta(t, page, missing != "opt-in")
				fake.connect()
				time.Sleep(time.Hour)
				if fake.dialCount() != 0 || len(fake.statuses()) != 0 {
					t.Fatal("an ineligible session tried the additional stream")
				}
				if len(eventsOf[*ConnectedEvent](fake)) != 1 {
					t.Fatal("the main connection must work as before")
				}
			})
		})
	}
}

func TestOpenStreamStartsFromTheOlderKnownPosition(t *testing.T) {
	for name, test := range map[string]struct {
		preload, seq, mailbox string
		want                  int64
	}{
		"plain preload":     {"RelayPrefetchedStreamCache", "40", "50", 40},
		"mailbox is older":  {"RelayPrefetchedStreamCache@x", "60", "50", 50},
		"no preload":        {"", "", "50", 50},
		"only the preload":  {"RelayPrefetchedStreamCache@x", "40", "0", 40},
		"malformed preload": {"RelayPrefetchedStreamCache@x", "forty", "50", 50},
		"unrelated module":  {"RelayPrefetchedStreamCacheOther", "40", "50", 50},
	} {
		t.Run(name, func(t *testing.T) {
			synctest.Test(t, func(t *testing.T) {
				page := quietPage()
				page.preloadName, page.preloadSeqID, page.mailboxSeqID = test.preload, test.seq, test.mailbox
				fake := newFakeMeta(t, page, true)
				fake.connect()
				if got := fake.opened(5 * time.Second).cursor(); got != test.want {
					t.Fatalf("started at %d, want %d", got, test.want)
				}
			})
		})
	}
	synctest.Test(t, func(t *testing.T) {
		page := quietPage()
		page.preloadSeqID, page.mailboxSeqID = "", "0"
		fake := newFakeMeta(t, page, true)
		fake.connect()
		time.Sleep(time.Hour)
		if got := fake.statuses(); fake.dialCount() != 0 || len(got) != 1 || got[0] != "unavailable no_cursor" {
			t.Fatalf("without a position the stream must stay closed and say so, got %q", got)
		}
	})
}

func TestOpenStreamReportsUnrecognizedFolderOnce(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		fake := newFakeMeta(t, quietPage(), true)
		fake.connect()
		stream := fake.opened(5 * time.Second)
		stream.subscribed(40)
		for _, seq := range []int64{41, 42} {
			payload := openMessage(seq, "900", "mid.no", "7", at(-1), "")
			stream.deltas(strings.Replace(payload, "INBOX", "PRIVATE_FOLDER", 1))
		}
		if got := strings.Join(fake.statuses(), ","); got != "subscribed none,skipped folder" || len(fake.messageIDs()) != 0 {
			t.Fatalf("expected one fixed status and no messages, got %v", got)
		}
	})
}

func TestOpenStreamLeavesWhatItCannotCarryToTheMainConnection(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		fake := newFakeMeta(t, quietPage(), true)
		fake.connect()
		stream := fake.opened(5 * time.Second)
		stream.subscribed(40)
		text := func(old, with string) string {
			payload := openMessage(41, "900", "mid.no", "7", at(-1), "")
			if !strings.Contains(payload, old) {
				t.Fatalf("the test's own message has no %s", old)
			}
			return strings.Replace(payload, old, with, 1)
		}
		const content = `"text_body":"invented mid.no"`
		unsupported := []string{
			openMessage(41, "900", "mid.no", "7", at(-1), `,"expiration_timestamp_ms":"1900000000000"`),
			openMessage(41, "900", "mid.no", "7", at(-1), `,"view_expiration_timestamp_ms":1`),
			openMessage(41, "900", "mid.no", "7", at(-1), `,"expiration_timestamp_ms":"soon"`),
			openMessage(41, "900", "mid.no", "7", at(-1), `,"ephemeral_ttl":"86400"`),
			openMessage(41, "900", "mid.no", "7", at(60*48), ""),
			openMessage(41, "900", "mid.no", "7", 0, ""),
			openMessage(41, "900", "", "7", at(-1), ""),
			openMessage(41, "900", "mid.no", "", at(-1), ""),
			openMessage(41, "", "mid.no", "7", at(-1), ""),
			text(`FBMessageTextContent`, `FBMessageImagesContent`),
			text(`FBMessageTextContent`, `FBMessageXMATContent`),
			text(content, `"text_body":" "`),
			text(content, content+`,"images":[{"id":"1"}]`),
			text(content, content+`,"xma":{"title":"card"}`),
			text(`INBOX`, `PENDING`),
			text(`INBOX`, `ARCHIVED`),
			text(`"thread_key":"900"`, `"thread_key":"900","bump_thread":{"parent_thread_key":"12"}`),
			openReceipt(41, "900", "0", at(-1)),
			openReceipt(41, "900", "8", 0),
			openReceipt(41, "900", "8", at(60*48)),
			`{"__typename":"FBMarkReadMessagingPayload","uq_seq_id":"41","thread_key":"900","read_timestamp_ms":"1"}`,
			`{"__typename":"FBEditMessageMessagingPayload","uq_seq_id":"41","thread_key":"900","message_id":"mid.no","text_body":"x"}`,
			`{"__typename":"FBReplaceMessageMessagingPayload","uq_seq_id":"41","thread_key":"900","replaced_message_id":"mid.no"}`,
			`{"__typename":"FBCreateReactionMessagingPayload","uq_seq_id":"41","thread_key":"900","message_id":"mid.no"}`,
			`{"__typename":"FBRecallMessageMessagingPayload","uq_seq_id":"41","thread_key":"900"}`,
			`{"__typename":"SomethingNew","uq_seq_id":"41"}`,
			`{"__typename":"FBNewMessageMessagingPayload","uq_seq_id":41,"thread_key":"900","message":"not an object"}`,
		}
		for _, payload := range unsupported {
			stream.deltas(payload)
		}
		stream.deltas(append(unsupported[:3:3], openMessage(43, "900", "mid.plain", "7", at(0), `,"expiration_timestamp_ms":"0"`))...)
		if got := fake.messageIDs(); len(got) != 1 || got[0] != "mid.plain" {
			t.Fatalf("got %q, want only the plain message", got)
		}
		for _, update := range eventsOf[*OpenStreamUpdateEvent](fake) {
			if len(update.Receipts)+len(update.Removed) != 0 {
				t.Fatal("passed on something it can't vouch for")
			}
		}
		rows, skips := fake.unshown()
		want := []string{"text limits", "text limits", "text limits", "text limits", "text incomplete", "text incomplete", "text incomplete", "text incomplete", "text incomplete",
			"photo named", "notice notice", "text named", "text named", "text named", "text folder", "text folder", "text parent",
			"receipt incomplete", "receipt incomplete", "receipt incomplete",
			"mark_read unsupported", "edit unsupported", "replacement unsupported", "reaction unsupported", "removal incomplete", "other incomplete", "other unreadable",
			"text limits", "text limits", "text limits"}
		if !slices.Equal(skips, want) || len(rows) != 4 {
			t.Fatalf("named %d messages, skipped %q", len(rows), skips)
		}
		_ = stream.conn.CloseNow()
		if got := fake.opened(time.Minute).cursor(); got != 43 {
			t.Fatalf("resumed at %d, want past what it understood but couldn't carry", got)
		}
		status := eventsOf[*OpenStreamStatusEvent](fake)
		if last := status[len(status)-1]; last.Skipped != len(unsupported)+3 || last.Messages != 1 {
			t.Fatalf("counted %+v", last)
		}
		if fake.snapshotCount() != 0 {
			t.Fatal("an unsupported update must not read the mailbox")
		}
	})
}

func TestOpenStreamResumesFromItsOwnPosition(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		fake := newFakeMeta(t, quietPage(), true)
		fake.connect()
		stream := fake.opened(5 * time.Second)
		sent := fake.client.packetsSent.Load()
		stream.subscribed(40)
		stream.deltas(openMessage(45, "900", "mid.a", "7", at(-2), ""))
		stream.deltas(openMessage(44, "900", "mid.late", "7", at(-3), ""), openMessage(46, "901", "mid.b", "7", at(-1), ""))
		synctest.Wait()
		stream.write(&dgw.DrainFrame{DrainReason: dgw.DrainReasonAppServerPush})
		again := fake.opened(11 * time.Second)
		if got := again.cursor(); got != 46 {
			t.Fatalf("resumed at %d, want 46", got)
		}
		again.subscribed(46)
		again.deltas(openMessage(45, "900", "mid.a", "7", at(-2), ""))
		again.deltas(openMessage(47, "901", "mid.c", "7", at(0), ""))
		if got := strings.Join(fake.messageIDs(), " "); got != "mid.a mid.b mid.c" {
			t.Fatalf("got %q, want each message ahead of the position once", got)
		}
		if fake.snapshotCount() != 0 {
			t.Fatal("a drop the stream resumes by itself must not read the mailbox")
		}
		if fake.client.packetsSent.Load() != sent || fake.client.GetCursor(1) != "snapshot" || fake.client.syncManager.currentSeqID(1) != 50 {
			t.Fatal("the stream touched the main connection's numbering")
		}
	})
}

func TestOpenStreamStopsOnAuthorizationRefusal(t *testing.T) {
	for name, code := range map[string]int{"unauthorized": http.StatusUnauthorized, "forbidden": http.StatusForbidden, "stream denied": 0} {
		t.Run(name, func(t *testing.T) {
			synctest.Test(t, func(t *testing.T) {
				fake := newFakeMeta(t, quietPage(), true)
				fake.refuse = code
				fake.denyStream = code == 0
				fake.connect()
				time.Sleep(time.Minute)
				fake.client.ForceReconnect()
				time.Sleep(time.Minute)
				if fake.dialCount() != 1 || fake.snapshotCount() != 1 || !fake.client.IsConnected() {
					t.Fatalf("after refusal: %d dials, %d catch-ups, states %v", fake.dialCount(), fake.snapshotCount(), fake.statuses())
				}
			})
		})
	}
}

func TestOpenStreamStopsWhenMetaEndsTheSession(t *testing.T) {
	for name, end := range map[string]func(*fakeStream){
		"deauth frame": func(s *fakeStream) {
			s.write(&dgw.DeauthFrame{}, s.operations(deltaOf(openMessage(41, "900", "mid.after", "7", at(0), ""))))
		},
		"unauthorized close": func(s *fakeStream) { _ = s.conn.Close(dgw.CloseStatusUnauthorized, "") },
		"stream auth error": func(s *fakeStream) {
			s.write(&dgw.EndOfDataWithReasonFrame{StreamID: s.id, Reason: dgw.EndOfDataReasonAuthError})
		},
	} {
		t.Run(name, func(t *testing.T) {
			synctest.Test(t, func(t *testing.T) {
				fake := newFakeMeta(t, quietPage(), true)
				fake.connect()
				stream := fake.opened(5 * time.Second)
				stream.subscribed(40)
				synctest.Wait()
				end(stream)
				time.Sleep(time.Minute)
				if got := strings.Join(fake.statuses(), ","); got != "subscribed none,stopped unauthorized" {
					t.Fatalf("got %q", got)
				}
				if fake.snapshotCount() != 1 {
					t.Fatalf("read the mailbox %d times, want one catch-up", fake.snapshotCount())
				}
				fake.client.ForceReconnect()
				fake.notOpened(time.Hour)
				if len(fake.messageIDs()) != 0 || len(eventsOf[*PermanentErrorEvent](fake)) != 0 || !fake.client.IsConnected() {
					t.Fatal("ending the additional stream must change nothing on the main connection")
				}
			})
		})
	}
}

func TestOpenStreamDoesNotSkipUpdatesAfterFailedCatchUp(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		fake := newFakeMeta(t, quietPage(), true)
		fake.snapshot = func(*http.Request) (int, string) { return http.StatusOK, "{}" }
		fake.connect()
		stream := fake.opened(5 * time.Second)
		stream.subscribed(40)
		stream.deltas(openReceipt(41, "900", "8", at(-1)))
		synctest.Wait()
		stream.write(&dgw.UnsupportedFrame{Raw: []byte{99, 1, 2}})
		again := fake.opened(time.Minute)
		if got := again.cursor(); got != 41 {
			t.Fatalf("failed catch-up skipped ahead to %d, want last applied update 41", got)
		}
		again.subscribed(41)
		again.deltas(openReceipt(42, "900", "9", at(0)))
		if len(eventsOf[*OpenStreamUpdateEvent](fake)) != 2 || fake.snapshotCount() != 1 {
			t.Fatal("the next receipt must arrive without an extra mailbox read")
		}
	})
}

func TestOpenStreamRecoversWhatItCouldNotRead(t *testing.T) {
	after := func(s *fakeStream) dgw.Frame {
		return s.operations(deltaOf(openMessage(60, "900", "mid.after", "7", at(0), "")))
	}
	data := func(s *fakeStream, payload string) dgw.Frame {
		return &dgw.DataFrame{StreamID: s.id, Payload: []byte(payload)}
	}
	for name, breakIt := range map[string]func(*fakeStream){
		"unknown frame": func(s *fakeStream) { s.write(&dgw.UnsupportedFrame{Raw: []byte{99, 1, 2}}) },
		"cut off frame": func(s *fakeStream) { s.write(&dgw.UnsupportedFrame{Raw: []byte{byte(dgw.FrameTypeData), 1}}) },
		"text message": func(s *fakeStream) {
			_ = s.conn.Write(context.Background(), websocket.MessageText, []byte("{}"))
			s.write(after(s))
		},
		"unknown stream": func(s *fakeStream) { s.write(&dgw.DataFrame{StreamID: s.id + 9, Payload: []byte("{}")}, after(s)) },
		"not JSON":       func(s *fakeStream) { s.write(data(s, "?"), after(s)) },
		"not protobuf":   func(s *fakeStream) { s.write(data(s, `{"payload":"/////w=="}`), after(s)) },
		"no list": func(s *fakeStream) {
			s.write(data(s, `{}`), s.operations(&mdCoreSync.Operation{Operation: &mdCoreSync.Operation_Delta{Delta: &mdCoreSync.OnMailboxDelta{Delta: proto.String(`{"data":null}`)}}}), after(s))
		},
		"no sequence": func(s *fakeStream) {
			s.write(s.operations(deltaOf(`{"__typename":"FBNewMessageMessagingPayload","thread_key":"900"}`)), after(s))
		},
		"resnapshot": func(s *fakeStream) {
			s.write(s.operations(&mdCoreSync.Operation{Operation: &mdCoreSync.Operation_Resnapshot{Resnapshot: &mdCoreSync.OnResnapshot{}}}), after(s))
		},
	} {
		t.Run(name, func(t *testing.T) {
			synctest.Test(t, func(t *testing.T) {
				fake := newFakeMeta(t, quietPage(), true)
				fake.connect()
				stream := fake.opened(5 * time.Second)
				stream.subscribed(40)
				synctest.Wait()
				breakIt(stream)
				if name == "resnapshot" {
					fake.notOpened(time.Minute)
					if got := fake.statuses(); got[len(got)-1] != "stopped resnapshot" {
						t.Fatalf("expected fallback until a new login, got %v", got)
					}
				} else if got := fake.opened(time.Minute).cursor(); got != 40 {
					t.Fatalf("resumed at %d, want the stream's own position 40", got)
				}
				if ids := fake.messageIDs(); len(ids) != 0 {
					t.Fatalf("passed on %q from after the gap", ids)
				}
				if fake.snapshotCount() != 1 {
					t.Fatalf("read the mailbox %d times, want one catch-up", fake.snapshotCount())
				}
			})
		})
	}
}

func TestOpenStreamKeepsAReconnectDuringTheLastAttempt(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		fake := newFakeMeta(t, quietPage(), true)
		fake.connect()
		for range 2 {
			_ = fake.opened(time.Minute).conn.CloseNow()
		}
		third := fake.opened(time.Minute)
		third.subscribed(40)
		fake.client.ForceReconnect()
		time.Sleep(5 * time.Second)
		if len(eventsOf[*ReconnectedEvent](fake)) != 1 {
			t.Fatal("main connection did not resume")
		}
		_ = third.conn.CloseNow()
		fake.opened(time.Minute).subscribed(40)
	})
}

func TestOpenStreamGivesUpInBoundedSteps(t *testing.T) {
	for name, fail := range map[string]func(*fakeMeta){
		"refused": func(fake *fakeMeta) { fake.refuse = http.StatusServiceUnavailable },
		"drops right after subscribing": func(fake *fakeMeta) {
			go func() {
				for stream := range fake.streams {
					stream.subscribed(40)
					_ = stream.conn.CloseNow()
				}
			}()
		},
		"never answers": func(fake *fakeMeta) {
			go func() {
				for range fake.streams {
				}
			}()
		},
	} {
		t.Run(name, func(t *testing.T) {
			synctest.Test(t, func(t *testing.T) {
				fake := newFakeMeta(t, quietPage(), true)
				defer close(fake.streams)
				defer func() { fake.client.Disconnect(); synctest.Wait() }()
				fail(fake)
				fake.connect()
				for round := 1; round <= 5; round++ {
					time.Sleep(time.Hour)
					if got, want := fake.dialCount(), min(round, 3)*3; got != want {
						t.Fatalf("%d connections after round %d, want %d", got, round, want)
					}
					if got, want := fake.snapshotCount(), min(round, 3); got != want {
						t.Fatalf("%d mailbox reads after round %d, want %d", got, round, want)
					}
					fake.client.ForceReconnect()
				}
				if got := fake.statuses(); !strings.HasPrefix(got[len(got)-1], "stopped ") {
					t.Fatalf("ended with %q", got[len(got)-1])
				}
			})
		})
	}
}

func TestOpenStreamForgivesFailuresAfterALongSubscription(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		fake := newFakeMeta(t, quietPage(), true)
		fake.connect()
		for range 20 {
			stream := fake.opened(11 * time.Second)
			stream.subscribed(40)
			time.Sleep(openStreamStableAfter + time.Second)
			_ = stream.conn.Close(dgw.CloseStatusGracefulClose, "")
		}
		if fake.snapshotCount() != 0 {
			t.Fatal("routine closes must not read the mailbox")
		}
	})
}

func TestOpenStreamEndsWithTheClient(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		fake := newFakeMeta(t, quietPage(), true)
		fake.connect()
		stream := fake.opened(5 * time.Second)
		stream.subscribed(40)
		stream.deltas(openMessage(41, "900", "mid.a", "7", at(0), ""))
		synctest.Wait()
		// The main connection's own reconnect must not open a second one beside it.
		fake.client.ForceReconnect()
		fake.notOpened(time.Hour)

		fake.connect() // Without a Disconnect, a second call replaces the first.
		again := fake.opened(time.Minute)
		select {
		case <-stream.gone:
		default:
			t.Fatal("two additional sockets were open at once")
		}
		if got := again.cursor(); got != 41 {
			t.Fatalf("the new connection started at %d, want 41", got)
		}
		again.subscribed(41)
		fake.notOpened(time.Hour)

		fake.client.Disconnect()
		synctest.Wait()
		select {
		case <-again.gone:
		default:
			t.Fatal("the additional socket outlived the client")
		}
		before := len(eventsOf[any](fake))
		fake.notOpened(time.Hour)
		if len(eventsOf[any](fake)) != before {
			t.Fatal("something was passed on after disconnecting")
		}
	})
}

func TestOpenStreamReplacementWaitsForTheOldOne(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		fake := newFakeMeta(t, quietPage(), true)
		fake.connect()
		stream := fake.opened(5 * time.Second)
		stream.subscribed(40)
		synctest.Wait()
		busy := make(chan struct{})
		release := sync.OnceFunc(func() { close(busy) })
		defer release()
		fake.client.SetEventHandler(func(_ context.Context, evt any) {
			if _, ok := evt.(*OpenStreamUpdateEvent); ok {
				<-busy
			}
		})
		stream.deltas(openMessage(41, "900", "mid.a", "7", at(0), ""))
		synctest.Wait()
		fake.connect()
		fake.notOpened(time.Minute) // The old one is still handing over message 41.
		release()
		if got := fake.opened(time.Minute).cursor(); got != 41 {
			t.Fatalf("the new connection started at %d, want 41", got)
		}
	})
}

func TestOpenStreamCatchUpWaitsForTheMainConnection(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		fake := newFakeMeta(t, quietPage(), true)
		answer := fake.snapshot
		fake.snapshot = func(*http.Request) (int, string) { return http.StatusOK, "{}" }
		fake.connect()
		stream := fake.opened(5 * time.Second)
		stream.subscribed(40)
		stream.write(&dgw.DeauthFrame{})
		time.Sleep(time.Hour)
		if fake.snapshotCount() != 1 {
			t.Fatalf("read the mailbox %d times, want one failed catch-up", fake.snapshotCount())
		}
		fake.mu.Lock()
		fake.snapshot = answer
		fake.mu.Unlock()
		fake.client.ForceReconnect()
		time.Sleep(time.Hour)
		if fake.snapshotCount() != 2 {
			t.Fatal("a failed catch-up must be tried again after the reconnect")
		}
		fake.client.ForceReconnect()
		time.Sleep(time.Hour)
		if fake.snapshotCount() != 2 {
			t.Fatal("a finished catch-up must not repeat")
		}
	})
}

func TestOpenStreamCatchesUpWhenMetaStartsLater(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		fake := newFakeMeta(t, quietPage(), true)
		fake.connect()
		fake.opened(5 * time.Second).subscribed(48)
		time.Sleep(time.Minute)
		if fake.snapshotCount() != 1 {
			t.Fatalf("read the mailbox %d times, want one for the skipped part", fake.snapshotCount())
		}
	})
}

func TestOpenStreamNamesRemovedMessages(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		fake := newFakeMeta(t, quietPage(), true)
		fake.connect()
		stream := fake.opened(5 * time.Second)
		stream.subscribed(40)
		stream.deltas(`{"__typename":"FBRecallMessageMessagingPayload","uq_seq_id":"41","thread_key":"900","recall_message_id":"mid.a"}`,
			`{"__typename":"FBMessageDeleteMessagingPayload","uq_seq_id":"42","thread_key":900,"message_id":"mid.b"}`)
		updates := eventsOf[*OpenStreamUpdateEvent](fake)
		if len(updates) != 1 || len(updates[0].Removed) != 2 || updates[0].Removed[0].MessageId != "mid.a" || updates[0].Removed[1].MessageId != "mid.b" || updates[0].Removed[1].ThreadKey != 900 {
			t.Fatal("removed messages weren't named")
		}
	})
}

// openPhoto is a message the stream names without its text being all there is to it. Every link and word is invented.
func openPhoto(seq int64, id, sender string, sentMs int64, more string) string {
	return fmt.Sprintf(`{"__typename":"FBNewMessageMessagingPayload","uq_seq_id":"%d","thread_key":"900","thread_lists_by_folder":[{"folder":{"system_folder":"INBOX"}}],
		"message":{"message_id":"%s","sender_fbid":"%s","timestamp_ms":"%d","expiration_timestamp_ms":"0","content_type":"IMAGE","content":{"__typename":"FBMessageImagesContent","text_body":"private caption",
			"images":[{"__typename":"MessageImageAttachment","attachment_cdn_url":"https://example.test/private","attachment_cdn_url_expiration_timestamp_seconds":"1900000000","preview_cdn_url_expiration_timestamp_seconds":1900000000,"ephemeral_ttl":0}]}%s}}`,
		seq, id, sender, sentMs, more)
}

func (fake *fakeMeta) unshown() (rows []OpenStreamUnshown, skips []string) {
	for _, update := range eventsOf[*OpenStreamUpdateEvent](fake) {
		rows = append(rows, update.Unshown...)
		for _, skip := range update.Skips {
			skips = append(skips, string(skip.Kind)+" "+string(skip.Reason))
		}
	}
	return rows, skips
}

func TestOpenStreamNamesAMessageItCannotShowWithoutItsContent(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		fake := newFakeMeta(t, quietPage(), true)
		fake.connect()
		stream := fake.opened(5 * time.Second)
		stream.subscribed(40)
		sent := at(-1)
		noFolder := strings.Replace(openPhoto(42, "mid.nofolder", "8", sent, ""), `"thread_lists_by_folder":[{"folder":{"system_folder":"INBOX"}}],`, "", 1)
		stream.deltas(openPhoto(41, "mid.photo", "7", sent, ""), noFolder)
		rows, skips := fake.unshown()
		want := []OpenStreamUnshown{{ThreadKey: 900, SenderID: 7, MessageID: "mid.photo", SentMs: sent}, {ThreadKey: 900, SenderID: 8, MessageID: "mid.nofolder", SentMs: sent}}
		if !slices.Equal(rows, want) || !slices.Equal(skips, []string{"photo named", "photo named"}) {
			t.Fatalf("named %d messages, skips %q", len(rows), skips)
		}
		if text := fmt.Sprintf("%+v", eventsOf[*OpenStreamUpdateEvent](fake)[0]); strings.Contains(text, "private") || len(fake.messageIDs()) != 0 {
			t.Fatal("something from the message's content left the decoder")
		}
	})
}

// Nothing that may disappear or limits how often it is seen is ever named, wherever Meta says so and whatever it calls it.
func TestOpenStreamNeverNamesAMessageWithLimits(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		fake := newFakeMeta(t, quietPage(), true)
		fake.connect()
		stream := fake.opened(5 * time.Second)
		stream.subscribed(40)
		swap := func(old, with string) string {
			payload := openPhoto(41, "mid.no", "7", at(-1), "")
			if strings.Count(payload, old) != 1 {
				t.Fatalf("the test's own message must have one %s", old)
			}
			return strings.Replace(payload, old, with, 1)
		}
		const image = `"__typename":"MessageImageAttachment"`
		limited := []string{
			swap(`"expiration_timestamp_ms":"0"`, `"expiration_timestamp_ms":"1900000000000"`),
			swap(`"ephemeral_ttl":0`, `"ephemeral_ttl":86400`),
			swap(image, image+`,"view_mode":0`), // 0 is Instagram's view once.
			swap(image, image+`,"view_mode":"ONCE"`),
			swap(image, image+`,"viewMode":0`),
			swap(image, image+`,"ephemeralMediaViewMode":0`),
			swap(image, image+`,"view_limit":1`),
			swap(image, image+`,"media":{"viewLimit":"2"}`),
			swap(image, image+`,"is_view_once":true`),
			swap(image, image+`,"isViewOnce":true`),
			swap(image, image+`,"media":{"expiring_at":"soon"}`),
			swap(image, `"__typename":"MessageRavenImageAttachment"`),
			swap(`FBMessageImagesContent`, `FBMessageRavenImageContent`),
			swap(`FBMessageImagesContent`, `FBMessageViewOnceContent`),
			swap(`"content_type":"IMAGE"`, `"content_type":"EPHEMERAL_IMAGE"`),
			swap(`"thread_key":"900"`, `"thread_key":"900","thread":{"disappearing_setting":{"duration":60}}`),
		}
		for _, payload := range limited {
			stream.deltas(payload)
		}
		rows, skips := fake.unshown()
		if len(rows) != 0 || len(skips) != len(limited) {
			t.Fatalf("named %d of %d", len(rows), len(skips))
		}
		for i, skip := range skips {
			if !strings.HasSuffix(skip, " limits") {
				t.Errorf("payload %d: %s", i, skip)
			}
		}
	})
}

func TestOpenStreamNeverNamesANotice(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		fake := newFakeMeta(t, quietPage(), true)
		fake.connect()
		stream := fake.opened(5 * time.Second)
		stream.subscribed(40)
		photo := openPhoto(41, "mid.no", "7", at(-1), "")
		stream.deltas(strings.Replace(photo, "FBMessageImagesContent", "FBMessageXMATContent", 1))
		stream.deltas(strings.Replace(photo, "FBMessageImagesContent", `SomethingNew","admin_text_type":"private_kind`, 1))
		stream.deltas(openPhoto(41, "mid.no", "7", at(-1), `,"message_rendering_type":"NON_COLLAPSIBLE_ADMIN_MESSAGE"`))
		stream.deltas(strings.Replace(photo, "FBMessageImagesContent", "private_type", 1))
		if rows, skips := fake.unshown(); len(rows) != 1 || !slices.Equal(skips, []string{"notice notice", "other notice", "photo notice", "other named"}) {
			t.Fatalf("named %d, skipped %q", len(rows), skips)
		}
	})
}
