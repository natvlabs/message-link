package messagix

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"sync"
	"time"

	"github.com/rs/zerolog"
	"google.golang.org/protobuf/proto"

	"go.mau.fi/mautrix-meta/pkg/instameow/mdCoreSync"
	"go.mau.fi/mautrix-meta/pkg/messagix/dgw"
	"go.mau.fi/mautrix-meta/pkg/messagix/httpclient"
	"go.mau.fi/mautrix-meta/pkg/messagix/table"
)

// The additional stream reads database 237, where Meta names new messages and read receipts that database 1 only counts
// for some logins. It only receives. The main connection, its cursors and its recovery work as if it weren't there.
// Adapted from mautrix/meta#859 at 298175d15daf. See NATIVE_MESSAGES_PATCH.md.

const (
	openStreamDatabaseID       = 237
	openStreamGraphQLDocID     = "41345125538411776"
	openStreamRestartDelay     = 10 * time.Second // Doubles within a round.
	openStreamSubscribeTimeout = 30 * time.Second
	openStreamStableAfter      = 10 * time.Minute // A subscription this long forgives earlier failures.
	openStreamRound            = 3                // Failures in a row before waiting for the main connection's next reconnect.
	openStreamMaxFailures      = 9                // Failures in a row before giving up until the next Connect.
)

// OpenStreamUpdateEvent carries what one update on the additional stream named. The rows can repeat or arrive after the
// main connection's, and never say that anything before them is complete.
type OpenStreamUpdateEvent struct {
	Messages []*table.LSInsertMessage // Plain text only.
	Receipts []*table.LSUpdateReadReceipt
	Removed  []*table.LSDeleteMessage // Unsent or deleted. Only meant for messages this stream brought.
	Unshown  []OpenStreamUnshown      // New messages the main connection has to bring.
	Skips    []OpenStreamSkip         // Everything left to the main connection, Unshown included.
}

// OpenStreamUnshown names a new message that isn't plain text, and nothing it says or carries.
type OpenStreamUnshown struct {
	ThreadKey, SenderID int64
	MessageID           string
	SentMs              int64
}

// OpenStreamSkip is safe to log: both are fixed names.
type OpenStreamSkip struct {
	Kind   OpenStreamKind
	Reason OpenStreamSkipReason
}

// OpenStreamKind is a payload or content type this library knows by name.
type OpenStreamKind string

const OpenStreamOtherKind OpenStreamKind = "other"

type OpenStreamSkipReason string

const (
	OpenStreamSkipNamed       OpenStreamSkipReason = "named" // Passed on as Unshown.
	OpenStreamSkipUnsupported OpenStreamSkipReason = "unsupported"
	OpenStreamSkipUnreadable  OpenStreamSkipReason = "unreadable"
	OpenStreamSkipIncomplete  OpenStreamSkipReason = "incomplete" // An id or a time is missing or can't be right.
	OpenStreamSkipFolder      OpenStreamSkipReason = "folder"
	OpenStreamSkipParent      OpenStreamSkipReason = "parent"
	OpenStreamSkipLimits      OpenStreamSkipReason = "limits" // It may expire or limit who sees it how often.
	OpenStreamSkipNotice      OpenStreamSkipReason = "notice"
)

type OpenStreamState string

const (
	OpenStreamUnavailable OpenStreamState = "unavailable" // Nothing said where to start.
	OpenStreamSubscribed  OpenStreamState = "subscribed"
	OpenStreamSkipped     OpenStreamState = "skipped"
	OpenStreamRetrying    OpenStreamState = "retrying"
	OpenStreamFallback    OpenStreamState = "fallback" // Waiting for the main connection's next reconnect.
	OpenStreamStopped     OpenStreamState = "stopped"
)

type OpenStreamReason string

const (
	OpenStreamNoReason     OpenStreamReason = "none"
	OpenStreamNoCursor     OpenStreamReason = "no_cursor"
	OpenStreamFolder       OpenStreamReason = "folder"
	OpenStreamUnauthorized OpenStreamReason = "unauthorized"
	OpenStreamGap          OpenStreamReason = "gap"
	OpenStreamResnapshot   OpenStreamReason = "resnapshot"
	OpenStreamRefused      OpenStreamReason = "refused"
	OpenStreamTimeout      OpenStreamReason = "timeout"
	OpenStreamDial         OpenStreamReason = "dial"
	OpenStreamClosed       OpenStreamReason = "closed"
)

// OpenStreamStatusEvent is safe to log: fixed names, and counts since the previous status.
type OpenStreamStatusEvent struct {
	State                                OpenStreamState
	Reason                               OpenStreamReason
	CatchUp                              bool // A mailbox snapshot was asked for.
	Messages, Receipts, Removed, Skipped int
}

type openStream struct {
	enabled bool

	mu         sync.Mutex
	complete   bool
	target     httpclient.OpenIgnitionTarget
	cursor     int64 // The stream's own position. Database 1's cursor is separate and never written here.
	snapshotAt time.Time
	worker     *openStreamWorker
}

type openStreamWorker struct {
	client   *Client
	stream   *openStream
	target   httpclient.OpenIgnitionTarget
	ctx      context.Context
	primary  chan struct{} // The main connection has synced again.
	done     chan struct{}
	requests int

	// Used by the frame handler while a socket is open and by the worker otherwise.
	counts         OpenStreamStatusEvent
	folderReported bool
}

// load takes a new page's values. A page that left any out keeps the stream closed.
func (st *openStream) load(inputs *httpclient.OpenIgnitionInputs, target httpclient.OpenIgnitionTarget, mailboxSeqID int64) {
	st.mu.Lock()
	defer st.mu.Unlock()
	st.complete, st.target, st.snapshotAt = inputs.Complete(), target, time.Now()
	// The older position can only repeat something. The newer one could skip it.
	st.cursor = max(target.MailboxSeqID, 0)
	if mailboxSeqID > 0 && (st.cursor == 0 || mailboxSeqID < st.cursor) {
		st.cursor = mailboxSeqID
	}
}

// primarySynced starts the one worker of this Connect call, or tells it that the main connection is back.
func (st *openStream) primarySynced(c *Client, ctx context.Context) {
	st.mu.Lock()
	defer st.mu.Unlock()
	previous := st.worker
	if previous != nil && previous.ctx == ctx {
		select {
		case previous.primary <- struct{}{}:
		default:
		}
		return
	}
	if !st.enabled || !st.complete || ctx.Err() != nil {
		return
	}
	st.worker = &openStreamWorker{client: c, stream: st, target: st.target, ctx: ctx,
		primary: make(chan struct{}, 1), done: make(chan struct{})}
	go st.worker.run(previous)
}

func (st *openStream) wait(timeout time.Duration) bool {
	st.mu.Lock()
	worker := st.worker
	st.mu.Unlock()
	if worker == nil {
		return true
	}
	select {
	case <-worker.done:
		return true
	case <-time.After(timeout):
		return false
	}
}

func (st *openStream) position() (cursor int64, snapshotAt time.Time) {
	st.mu.Lock()
	defer st.mu.Unlock()
	return st.cursor, st.snapshotAt
}

func (st *openStream) advance(cursor int64) {
	st.mu.Lock()
	defer st.mu.Unlock()
	st.cursor, st.snapshotAt = max(st.cursor, cursor), time.Now()
}

func (w *openStreamWorker) run(previous *openStreamWorker) {
	defer close(w.done)
	if previous != nil {
		<-previous.done
	}
	if cursor, _ := w.stream.position(); cursor <= 0 {
		w.report(OpenStreamUnavailable, OpenStreamNoCursor, false)
		return
	}
	failures := 0
	for w.ctx.Err() == nil {
		// Only a reconnect that predates this attempt is stale.
		select {
		case <-w.primary:
		default:
		}
		reason, stable := w.connect()
		if w.ctx.Err() != nil {
			return
		}
		if stable {
			failures = 0
		}
		failures++
		// A mailbox snapshot can omit receipts and removals. Never skip forward to its position.
		// If Meta requires a fresh starting position, leave delivery to the main connection until login.
		stop := reason == OpenStreamUnauthorized || reason == OpenStreamResnapshot || failures >= openStreamMaxFailures
		park := failures%openStreamRound == 0
		catchUp := reason == OpenStreamGap || stop || park
		if catchUp {
			w.client.oweMailboxResnapshot()
		}
		if stop {
			w.report(OpenStreamStopped, reason, catchUp)
			return
		}
		var retry <-chan time.Time
		var resumed <-chan struct{}
		if park {
			resumed = w.primary
			w.report(OpenStreamFallback, reason, catchUp)
		} else {
			retry = time.After(openStreamRestartDelay << (failures%openStreamRound - 1))
			w.report(OpenStreamRetrying, reason, catchUp)
		}
		select {
		case <-retry:
		case <-resumed:
		case <-w.ctx.Done():
			return
		}
	}
}

// report also ends the count, so each status says what came since the last one.
func (w *openStreamWorker) report(state OpenStreamState, reason OpenStreamReason, catchUp bool) {
	status := w.counts
	w.counts = OpenStreamStatusEvent{}
	status.State, status.Reason, status.CatchUp = state, reason, catchUp
	if w.ctx.Err() == nil {
		w.client.HandleEvent(w.ctx, &status)
	}
}

var (
	errOpenStreamGap        = errors.New("open stream update couldn't be read")
	errOpenStreamResnapshot = errors.New("open stream asked for a snapshot")
	errOpenStreamRefused    = errors.New("open stream subscription refused")
	errOpenStreamTimeout    = errors.New("open stream subscription unanswered")
	errOpenStreamClosed     = errors.New("open stream closed")
)

// openStreamSocket is one connection. Its frame handler has ended when Connect returns.
type openStreamSocket struct {
	*openStreamWorker
	requested    int64
	subscribedAt time.Time
	timeout      *time.Timer
	ended        error // What the stream itself ended with. A close status can hide it from the socket's error.
}

func (w *openStreamWorker) connect() (reason OpenStreamReason, stable bool) {
	c := w.client
	s := &openStreamSocket{openStreamWorker: w}
	socket := dgw.NewSocket(dgw.SocketOptions{
		GetCookies: func() string { return c.GetCookies().String() },
		OnConnect:  s.subscribe,
		Origin:     c.GetEndpoint("base_url"),
		WSURL:      c.GetEndpoint("dgw_lightspeed"),
		DialOpts:   *c.http.GetWebsocketDialer(),
		Log:        zerolog.Nop(), // The socket logs whole frames.
		Facebook:   true,
		AppID:      c.socket.AppID,
		UserID:     c.socket.UserID,
		DeviceID:   w.target.DeviceID,
		RegionHint: w.target.Region,
		Strict:     true,
	})
	err := socket.Connect(zerolog.Nop().WithContext(w.ctx))
	if s.timeout != nil {
		s.timeout.Stop()
	}
	return s.reason(err), !s.subscribedAt.IsZero() && time.Since(s.subscribedAt) >= openStreamStableAfter
}

func (s *openStreamSocket) reason(err error) OpenStreamReason {
	is := func(target error) bool { return errors.Is(err, target) || errors.Is(s.ended, target) }
	switch {
	case dgw.IsUnauthorized(err), is(dgw.ErrUnauthorized), is(dgw.ErrDeauthFrame):
		return OpenStreamUnauthorized
	case is(errOpenStreamResnapshot):
		return OpenStreamResnapshot
	case is(errOpenStreamGap), is(dgw.ErrUnreadableFrame):
		return OpenStreamGap
	case is(errOpenStreamRefused):
		return OpenStreamRefused
	case is(errOpenStreamTimeout), is(dgw.ErrAckTimeout):
		return OpenStreamTimeout
	case is(dgw.ErrDial):
		return OpenStreamDial
	default:
		return OpenStreamClosed
	}
}

func (s *openStreamSocket) subscribe(ctx context.Context, socket *dgw.Socket, fatal func(error)) error {
	request, err := s.request()
	if err != nil {
		return err
	}
	s.timeout = time.AfterFunc(openStreamSubscribeTimeout, func() { fatal(errOpenStreamTimeout) })
	_, err = socket.EstablishStream(ctx, dgw.StreamInit{
		Parameters:   json.RawMessage(`{}`),
		InitPayload:  request,
		FrameHandler: s.handleFrame,
		OnClose: func(reason dgw.EndOfDataReason) {
			s.ended = errOpenStreamClosed
			if reason == dgw.EndOfDataReasonAuthError {
				s.ended = dgw.ErrUnauthorized
			}
			fatal(s.ended)
		},
	})
	return err
}

func (s *openStreamSocket) request() ([]byte, error) {
	cursor, snapshotAt := s.stream.position()
	s.requested = cursor
	var marshalErr error
	text := func(value any) string {
		data, err := json.Marshal(value)
		marshalErr = errors.Join(marshalErr, err)
		return string(data)
	}
	payload := text(map[string]any{
		"database":            openStreamDatabaseID,
		"epoch_id":            0,
		"failure_count":       s.requests,
		"last_applied_cursor": text(map[string]any{"seq_id": cursor}),
		"sync_params": text(map[string]any{
			"user_agent":                  "WMI Web",
			"snapshot_at_ms":              snapshotAt.UnixMilli(),
			"prevalidated_graphql_doc_id": openStreamGraphQLDocID,
		}),
		"version": -3,
	})
	s.requests++
	request := text(map[string]any{
		"app_id":     s.target.AppID,
		"device_id":  s.target.DeviceID,
		"payload":    payload,
		"request_id": s.requests, // This socket's own numbering. The main connection's stays untouched.
		"type":       2,
	})
	return []byte(request), marshalErr
}

func (s *openStreamSocket) handleFrame(ctx context.Context, frame []byte) (err error) {
	defer func() {
		if err != nil {
			s.ended = err
		}
	}()
	var response struct {
		ErrorCode int    `json:"error_code"`
		Payload   []byte `json:"payload"`
	}
	if json.Unmarshal(frame, &response) != nil {
		return errOpenStreamGap
	} else if response.ErrorCode != 0 {
		return errOpenStreamRefused
	}
	var update mdCoreSync.LSResponse
	if proto.Unmarshal(response.Payload, &update) != nil {
		return errOpenStreamGap
	}
	for _, op := range update.Operations {
		if ctx.Err() != nil {
			return ctx.Err()
		}
		if err = s.handleOperation(op); err != nil {
			return err
		}
	}
	return nil
}

func (s *openStreamSocket) handleOperation(op *mdCoreSync.Operation) error {
	switch op := op.Operation.(type) {
	case *mdCoreSync.Operation_Subscribe:
		s.timeout.Stop()
		if s.subscribedAt.IsZero() {
			s.subscribedAt = time.Now()
		}
		// Meta started later than asked, so something in between never comes here.
		skipped := op.Subscribe.GetSubscribedSeqID() > s.requested
		if skipped {
			s.client.oweMailboxResnapshot()
		}
		s.report(OpenStreamSubscribed, OpenStreamNoReason, skipped)
	case *mdCoreSync.Operation_Delta:
		cursor, _ := s.stream.position()
		delta, err := decodeOpenDelta(op.Delta.GetDelta(), cursor, time.Now())
		if err != nil {
			return fmt.Errorf("%w: %w", errOpenStreamGap, err)
		}
		s.counts.Messages += len(delta.Messages)
		s.counts.Receipts += len(delta.Receipts)
		s.counts.Removed += len(delta.Removed)
		s.counts.Skipped += len(delta.Skips)
		if delta.unknownFolder && !s.folderReported {
			s.folderReported = true
			s.report(OpenStreamSkipped, OpenStreamFolder, false)
		}
		if s.ctx.Err() != nil {
			return s.ctx.Err()
		}
		if len(delta.Messages)+len(delta.Receipts)+len(delta.Removed)+len(delta.Skips) > 0 {
			s.client.HandleEvent(s.ctx, &delta.OpenStreamUpdateEvent)
		}
		s.stream.advance(delta.seqID)
	case *mdCoreSync.Operation_Resnapshot:
		return errOpenStreamResnapshot
	case *mdCoreSync.Operation_Failure:
		return errOpenStreamRefused
	}
	return nil
}
