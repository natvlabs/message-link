package messagix

import (
	"context"
	"errors"
	"maps"
	"reflect"
	"sync"
	"time"

	"github.com/rs/zerolog"

	"go.mau.fi/mautrix-meta/pkg/messagix/httpclient"
	"go.mau.fi/mautrix-meta/pkg/messagix/socket"
	"go.mau.fi/mautrix-meta/pkg/messagix/table"
)

const (
	mailboxResnapshotDelay          = 3 * time.Second
	mailboxResnapshotMinInterval    = 30 * time.Second
	mailboxResnapshotInitialBackoff = time.Minute
	mailboxResnapshotMaxBackoff     = 15 * time.Minute
	mailboxResubscribeEchoWindow    = 5 * time.Second
)

type mailboxReader struct{ thread, contact int64 }

type mailboxResnapshotState struct {
	sync.Mutex
	session      uint64
	sessionCtx   context.Context
	pending      bool
	running      bool
	timer        *time.Timer
	timerGen     uint64
	runDone      chan struct{} // Closed when the running read has ended.
	cancelRun    context.CancelFunc
	last         time.Time
	backoff      time.Duration
	lastActivity map[int64]int64
	lastRead     map[mailboxReader]int64
	echoCursor   string
	echoSequence int64
	echoUntil    time.Time

	synced bool // Database 1 is subscribed on the current connection.
	owed   bool // The additional stream may have missed something no snapshot has covered yet.
}

func (st *mailboxResnapshotState) clearLocked() {
	st.echoCursor = ""
	st.timerGen++
	if st.timer != nil {
		st.timer.Stop()
		st.timer = nil
	}
	if st.cancelRun != nil {
		st.cancelRun()
		st.cancelRun = nil
	}
	st.pending = false
	st.synced = false
}

func (st *mailboxResnapshotState) stopLocked() {
	st.session++
	st.sessionCtx = nil
	st.clearLocked()
}

func (c *Client) startMailboxResnapshotSession(owner *context.CancelFunc, ctx context.Context) uint64 {
	c.mailboxResnapshot.Lock()
	defer c.mailboxResnapshot.Unlock()
	if ctx == nil || ctx.Err() != nil || c.stopCurrentConnections.Load() != owner {
		return 0
	}
	c.mailboxResnapshot.session++
	c.mailboxResnapshot.sessionCtx = ctx
	c.mailboxResnapshot.clearLocked()
	return c.mailboxResnapshot.session
}

func (c *Client) stopMailboxResnapshotIfCurrent(owner *context.CancelFunc) {
	c.mailboxResnapshot.Lock()
	defer c.mailboxResnapshot.Unlock()
	if c.stopCurrentConnections.Load() != owner {
		return
	}
	c.mailboxResnapshot.stopLocked()
}

func (st *mailboxResnapshotState) stopSession(session uint64) {
	if session == 0 {
		return
	}
	st.Lock()
	defer st.Unlock()
	if st.session != session {
		return
	}
	st.stopLocked()
}

func (st *mailboxResnapshotState) stop() {
	st.Lock()
	defer st.Unlock()
	st.stopLocked()
}

func (st *mailboxResnapshotState) currentSession() uint64 {
	st.Lock()
	defer st.Unlock()
	return st.session
}

func (st *mailboxResnapshotState) updateActivity(threads []*table.LSDeleteThenInsertThread) {
	st.Lock()
	defer st.Unlock()
	if st.lastActivity == nil {
		st.lastActivity = make(map[int64]int64, len(threads))
	}
	for _, thread := range threads {
		if thread.LastActivityTimestampMs > st.lastActivity[thread.ThreadKey] {
			st.lastActivity[thread.ThreadKey] = thread.LastActivityTimestampMs
		}
	}
}

func (st *mailboxResnapshotState) changedActivity(threads []*table.LSDeleteThenInsertThread) map[int64]int64 {
	st.Lock()
	defer st.Unlock()
	changed := make(map[int64]int64)
	for _, thread := range threads {
		prev := st.lastActivity[thread.ThreadKey]
		if cur, ok := changed[thread.ThreadKey]; ok && cur > prev {
			prev = cur
		}
		if thread.LastActivityTimestampMs > prev {
			changed[thread.ThreadKey] = thread.LastActivityTimestampMs
		}
	}
	return changed
}

func (st *mailboxResnapshotState) commitActivity(changed map[int64]int64) {
	if len(changed) == 0 {
		return
	}
	st.Lock()
	defer st.Unlock()
	if st.lastActivity == nil {
		st.lastActivity = make(map[int64]int64, len(changed))
	}
	for threadKey, ts := range changed {
		if ts > st.lastActivity[threadKey] {
			st.lastActivity[threadKey] = ts
		}
	}
}

// movedReceipts returns the read receipts of changed threads and those ahead of what was last passed on. Reading doesn't
// move a thread's last activity, so changedActivity can't find the latter.
func (st *mailboxResnapshotState) movedReceipts(receipts []*table.LSUpdateReadReceipt, changed map[int64]int64) []*table.LSUpdateReadReceipt {
	st.Lock()
	defer st.Unlock()
	var moved []*table.LSUpdateReadReceipt
	for _, receipt := range receipts {
		_, threadChanged := changed[receipt.ThreadKey]
		if threadChanged || receipt.ReadWatermarkTimestampMs > st.lastRead[mailboxReader{receipt.ThreadKey, receipt.ContactId}] {
			moved = append(moved, receipt)
		}
	}
	return moved
}

func (st *mailboxResnapshotState) commitReceipts(receipts []*table.LSUpdateReadReceipt) {
	st.Lock()
	defer st.Unlock()
	if st.lastRead == nil {
		st.lastRead = make(map[mailboxReader]int64, len(receipts))
	}
	for _, receipt := range receipts {
		reader := mailboxReader{receipt.ThreadKey, receipt.ContactId}
		st.lastRead[reader] = max(st.lastRead[reader], receipt.ReadWatermarkTimestampMs)
	}
}

func (st *mailboxResnapshotState) dumpActivity() map[int64]int64 {
	st.Lock()
	defer st.Unlock()
	return maps.Clone(st.lastActivity)
}

func (st *mailboxResnapshotState) expectEcho(ctx context.Context, cursor string, snapshot *table.LSTable, changed bool) {
	st.Lock()
	defer st.Unlock()
	if ctx.Err() != nil {
		return
	}
	// A quiet snapshot retains the existing one-bump guard against a resubscribe loop.
	// After a change, the next bump could be a quick reply from the very same cursor.
	st.echoSequence = 0
	if changed {
		st.echoCursor = ""
		for _, block := range snapshot.GetLSExecuteFirstBlockForSyncTransactionV4() {
			if block.DatabaseID == 1 && block.NextCursor == cursor && block.CurrentSeqID > 0 {
				st.echoSequence = block.CurrentSeqID
				break
			}
		}
		if st.echoSequence == 0 {
			return
		}
	}
	st.echoCursor = cursor
	st.echoUntil = time.Now().Add(mailboxResubscribeEchoWindow)
}

func (st *mailboxResnapshotState) isEcho(tbl *table.LSTable) bool {
	st.Lock()
	defer st.Unlock()
	cursor := st.echoCursor
	st.echoCursor = ""
	if cursor == "" || !time.Now().Before(st.echoUntil) {
		return false
	}
	block := tbl.GetLSExecuteFirstBlockForSyncTransactionV4()[0]
	return block.CurrentCursor == cursor && (st.echoSequence == 0 ||
		block.CurrentSeqID == st.echoSequence && len(tbl.LSUpsertSequenceId) == 1 &&
			tbl.LSUpsertSequenceId[0].LastAppliedMailboxSequenceId == st.echoSequence)
}

func isSequenceOnlyMailboxTransaction(tbl *table.LSTable) bool {
	blocks := tbl.GetLSExecuteFirstBlockForSyncTransactionV4()
	if len(blocks) != 1 || blocks[0].DatabaseID != 1 || len(tbl.LSUpsertSequenceId) == 0 {
		return false
	}
	for _, field := range tbl.NonNilFields() {
		switch field {
		case "LSExecuteFirstBlockForSyncTransaction", "LSExecuteFirstBlockForSyncTransactionV4",
			"LSExecuteFinallyBlockForSyncTransaction", "LSUpsertSequenceId", "LSDisableSyncForSyncGroup":
		default:
			return false
		}
	}
	return true
}

func filterTableThreads(tbl *table.LSTable, threads map[int64]int64) {
	val := reflect.ValueOf(tbl).Elem()
	for i := range val.NumField() {
		field := val.Field(i)
		if field.Kind() != reflect.Slice || field.Len() == 0 || field.Type().Elem().Kind() != reflect.Pointer {
			continue
		}
		threadKey, ok := field.Type().Elem().Elem().FieldByName("ThreadKey")
		if !ok || threadKey.Type.Kind() != reflect.Int64 {
			continue
		}
		kept := reflect.MakeSlice(field.Type(), 0, field.Len())
		for j := range field.Len() {
			if _, ok = threads[field.Index(j).Elem().FieldByIndex(threadKey.Index).Int()]; ok {
				kept = reflect.Append(kept, field.Index(j))
			}
		}
		if kept.Len() == 0 {
			kept = reflect.Zero(field.Type())
		}
		field.Set(kept)
	}
}

// MailboxChangeEvent reports a live open-write sequence bump, even when an inbox read is already queued.
// Scheduling reconnect catch-up alone emits no event. An unrecognized bump still counts as a change.
type MailboxChangeEvent struct{}

// MailboxEchoEvent reports a bump left out because this connection's own resubscribe caused it.
type MailboxEchoEvent struct{}

type MailboxReadResult string

const (
	MailboxReadOK          MailboxReadResult = "ok"
	MailboxReadFailed      MailboxReadResult = "failed"
	MailboxReadRateLimited MailboxReadResult = "rate_limited"
	MailboxReadResubscribe MailboxReadResult = "resubscribe_failed" // What it brought was still passed on.
)

// MailboxReadEvent reports one finished inbox read in counts. A read its connection ended during isn't reported.
type MailboxReadEvent struct {
	Result          MailboxReadResult
	Chats, Receipts int // What it passed on.
	Took            time.Duration
}

// MailboxRead tells whether an inbox read or its resubscribe is running, as a channel closed when it ends, and whether
// reads are waiting out a rate limit. A history request made meanwhile could lose its page or be one too many.
func (c *Client) MailboxRead() (running <-chan struct{}, backingOff bool) {
	c.mailboxResnapshot.Lock()
	defer c.mailboxResnapshot.Unlock()
	if c.mailboxResnapshot.running {
		running = c.mailboxResnapshot.runDone
	}
	return running, c.mailboxResnapshot.backoff != 0
}

func (c *Client) handleMailboxSequenceBump(ctx context.Context, tbl *table.LSTable) {
	if c.mailboxResnapshot.isEcho(tbl) {
		zerolog.Ctx(ctx).Debug().Msg("Ignoring mailbox sequence bump caused by resubscribing")
		c.HandleEvent(ctx, &MailboxEchoEvent{})
	} else if c.nativeMailbox.active() {
		seq := tbl.LSUpsertSequenceId[0].LastAppliedMailboxSequenceId
		session := c.mailboxResnapshot.currentSession()
		time.AfterFunc(nativeMailboxPushWindow, func() {
			if ctx.Err() != nil {
				return
			}
			if received, covered := c.nativeMailbox.pushCovered(seq); !covered {
				zerolog.Ctx(ctx).Debug().
					Int64("sequence_id", seq).
					Bool("received", received).
					Msg("Native mailbox didn't cover sequence bump")
				c.scheduleMailboxResnapshotSession(ctx, session)
			}
		})
	} else if c.configs.MessengerOpenWrite {
		st := &c.mailboxResnapshot
		st.Lock()
		notify := c.scheduleMailboxResnapshotLocked(ctx) && !st.running && st.backoff == 0
		st.Unlock()
		if notify {
			c.HandleEvent(ctx, &MailboxChangeEvent{})
		}
	}
}

// oweMailboxResnapshot asks for one snapshot at the usual pace, now or once database 1 is next subscribed.
func (c *Client) oweMailboxResnapshot() {
	st := &c.mailboxResnapshot
	st.Lock()
	defer st.Unlock()
	st.owed = true
	if st.synced && st.sessionCtx != nil {
		c.scheduleMailboxResnapshotLocked(st.sessionCtx)
	}
}

func (c *Client) mailboxSynced(ctx context.Context) {
	st := &c.mailboxResnapshot
	st.Lock()
	defer st.Unlock()
	if st.sessionCtx == nil || ctx.Err() != nil {
		return
	}
	st.synced = true
	if st.owed {
		c.scheduleMailboxResnapshotLocked(ctx)
	}
}

func (c *Client) scheduleMailboxResnapshot(ctx context.Context) {
	c.mailboxResnapshot.Lock()
	defer c.mailboxResnapshot.Unlock()
	c.scheduleMailboxResnapshotLocked(ctx)
}

func (c *Client) scheduleMailboxResnapshotSession(ctx context.Context, session uint64) {
	c.mailboxResnapshot.Lock()
	defer c.mailboxResnapshot.Unlock()
	if session == 0 || c.mailboxResnapshot.session != session {
		return
	}
	c.scheduleMailboxResnapshotLocked(ctx)
}

// Reports whether this connection has a live inbox read queued, including an earlier request.
func (c *Client) scheduleMailboxResnapshotLocked(ctx context.Context) bool {
	if c.mailboxResnapshot.sessionCtx == nil || c.mailboxResnapshot.sessionCtx.Err() != nil || ctx.Err() != nil {
		return false
	}
	if c.mailboxResnapshot.pending {
		return true
	}
	c.mailboxResnapshot.pending = true
	if !c.mailboxResnapshot.running {
		c.armMailboxResnapshotLocked()
	}
	return c.mailboxResnapshot.pending
}

func (c *Client) armMailboxResnapshotLocked() {
	if c.mailboxResnapshot.sessionCtx == nil || c.mailboxResnapshot.sessionCtx.Err() != nil {
		c.mailboxResnapshot.pending = false
		return
	}
	interval := max(mailboxResnapshotMinInterval, c.mailboxResnapshot.backoff)
	delay := max(mailboxResnapshotDelay, interval-time.Since(c.mailboxResnapshot.last))
	c.mailboxResnapshot.timerGen++
	gen := c.mailboxResnapshot.timerGen
	c.mailboxResnapshot.timer = time.AfterFunc(delay, func() {
		c.resnapshotMailbox(gen)
	})
}

func (c *Client) resnapshotMailbox(gen uint64) {
	c.mailboxResnapshot.Lock()
	if c.mailboxResnapshot.timerGen != gen {
		c.mailboxResnapshot.Unlock()
		return
	}
	ctx := c.mailboxResnapshot.sessionCtx
	c.mailboxResnapshot.timer = nil
	c.mailboxResnapshot.pending = false
	if ctx == nil || ctx.Err() != nil {
		c.mailboxResnapshot.Unlock()
		return
	}
	session := c.mailboxResnapshot.session
	runCtx, cancelRun := context.WithCancel(ctx)
	c.mailboxResnapshot.running = true
	c.mailboxResnapshot.runDone = make(chan struct{})
	c.mailboxResnapshot.cancelRun = cancelRun
	owed := c.mailboxResnapshot.owed
	c.mailboxResnapshot.owed = false
	c.mailboxResnapshot.Unlock()

	began := time.Now()
	report := &MailboxReadEvent{Result: MailboxReadFailed}
	var snapshotOK bool
	err := c.syncManager.ResyncDatabase(runCtx, ctx, 1, socket.MailBox, func(tbl *table.LSTable, cursor string) (func(), error) {
		changed := c.mailboxResnapshot.changedActivity(tbl.LSDeleteThenInsertThread)
		changedKeys := make([]int64, 0, len(changed))
		for key := range changed {
			changedKeys = append(changedKeys, key)
		}
		receipts := c.mailboxResnapshot.movedReceipts(tbl.LSUpdateReadReceipt, changed)
		zerolog.Ctx(ctx).Debug().
			Int("thread_count", len(tbl.LSDeleteThenInsertThread)).
			Ints64("changed_threads", changedKeys).
			Int("moved_receipts", len(receipts)).
			Msg("Resnapshotted mailbox")
		if ctx.Err() != nil {
			return nil, ctx.Err()
		}
		snapshotOK = true
		// Resubscribing can echo our own cursor even when the snapshot brought new messages.
		c.mailboxResnapshot.expectEcho(runCtx, cursor, tbl, len(changed) > 0)
		if len(changed) > 0 {
			filterTableThreads(tbl, changed)
			tbl.LSExecuteFirstBlockForSyncTransactionV4 = nil
			tbl.LSExecuteFirstBlockForSyncTransaction = nil
			tbl.LSExecuteFinallyBlockForSyncTransaction = nil
			tbl.LSUpsertSyncGroupThreadsRange = nil
		} else {
			if len(receipts) == 0 {
				return nil, nil
			}
			tbl = &table.LSTable{}
		}
		tbl.LSUpdateReadReceipt = receipts
		return func() {
			// Once the connection has ended, leave the rows to the snapshot that follows the reconnect.
			if runCtx.Err() != nil {
				return
			}
			report.Chats, report.Receipts = len(changed), len(receipts)
			c.HandleEvent(ctx, tbl)
			if runCtx.Err() == nil {
				c.mailboxResnapshot.commitActivity(changed)
				c.mailboxResnapshot.commitReceipts(receipts)
			}
		}, nil
	})

	rateLimited := !snapshotOK && errors.Is(err, httpclient.ErrRateLimited)

	c.mailboxResnapshot.Lock()
	sameSession := c.mailboxResnapshot.session == session && runCtx.Err() == nil
	cancelRun()
	c.mailboxResnapshot.running = false
	close(c.mailboxResnapshot.runDone)
	if c.mailboxResnapshot.session == session {
		c.mailboxResnapshot.cancelRun = nil
	}
	c.mailboxResnapshot.last = time.Now()
	if owed && (!snapshotOK || !sameSession) {
		c.mailboxResnapshot.owed = true
	}
	if snapshotOK {
		c.mailboxResnapshot.backoff = 0
	} else if rateLimited {
		c.mailboxResnapshot.backoff = min(max(c.mailboxResnapshot.backoff*2, mailboxResnapshotInitialBackoff), mailboxResnapshotMaxBackoff)
		if sameSession {
			c.mailboxResnapshot.pending = true
		}
	}
	backoff := c.mailboxResnapshot.backoff
	if c.mailboxResnapshot.sessionCtx != nil && c.mailboxResnapshot.pending {
		c.armMailboxResnapshotLocked()
	}
	c.mailboxResnapshot.Unlock()

	if sameSession {
		if err == nil {
			report.Result = MailboxReadOK
		} else if snapshotOK {
			report.Result = MailboxReadResubscribe
		} else if rateLimited {
			report.Result = MailboxReadRateLimited
		}
		report.Took = time.Since(began)
		c.HandleEvent(ctx, report)
	}
	if err != nil && (sameSession || (rateLimited && ctx.Err() == nil)) {
		logEvt := zerolog.Ctx(ctx).Err(err)
		if backoff > 0 {
			logEvt = logEvt.Dur("backoff", backoff)
		}
		logEvt.Msg("Failed to resync mailbox")
	}
}
