package main

import (
	"context"
	"slices"
	"strconv"
	"sync"
	"time"

	"go.mau.fi/mautrix-meta/pkg/messagix/table"
)

// Facebook's open write experiment keeps the new messages of some ordinary conversations out of the web mailbox: the
// socket gets only a sequence bump, and messagix answers it by reading the mailbox again and passing on the rows of
// the conversations whose last activity moved (upstream mautrix/meta#764). They can include a single preview. The bridge
// follows them with a forward backfill; here a conversation whose row says it moved past the newest message held has
// its newest page read, and what that read brings past the held newest is announced as arrivals, not history, so it
// notifies like a pushed message would.

// Facebook puts a conversation's activity a few milliseconds past its last message even when nothing changed.
const activityCatchUpSlack = time.Second

// Between two reads of one conversation. messagix itself reads the mailbox again at most every 30 seconds.
const activityCatchUpGap = 30 * time.Second

// Bounds one read, as for the sent-row read.
const activityCatchUpWait = 8 * time.Second

// How long after the reply its page may take to land. It took up to 0.7 seconds in two days of one account's log.
const activityCatchUpAnswer = 2 * time.Second

// How long after its read a conversation's rows still count as that read's: the page lands over the socket a moment
// after the reply.
const activityCatchUpLanding = 10 * time.Second

type activityCatchUp struct {
	mu    sync.Mutex
	chats map[int64]*activityChat
	hints hintBudget
	bumps bumpHolder
	// When this run first connected (Unix ms). What was sent earlier may only have been missed while the helper was closed.
	// This is this computer's clock against Facebook's message times: one that runs fast keeps the first moments quiet,
	// one that runs slow can let in the last moments before.
	connectedAt int64
}

type activityChat struct {
	running bool
	last    time.Time
	// Whether another read is owed: the conversation moved since the last one began, or that one gets its retry.
	due bool
	// The newest message held before the earliest gap no page has covered yet, and the latest activity a page must
	// cover. The boundary outlives the reads that brought nothing, so whichever read closes the gap still knows that
	// the skipped messages are arrivals.
	pending, requested int64
	// The running or just-finished read's own boundary, and until when rows past it are its arrivals.
	mark      int64
	liveUntil time.Time
	hint      bool
	waiting   *pageRead
	// The same for a lookup of a sent message (sentrow.go). Kept apart because mark and liveUntil also decide when the
	// next read goes out.
	sentMark  int64
	sentUntil time.Time
}

type pageRead struct {
	newest int64
	id     string
	named  string    // The message this read is for, when the stream named one (namedread.go).
	landed chan bool // What brought says of the socket page.
}

func (chat *activityChat) beginRead(newest int64, id string) *pageRead {
	chat.waiting = &pageRead{newest: newest, id: id, landed: make(chan bool, 1)}
	chat.liveUntil = time.Now().Add(activityCatchUpWait + activityCatchUpLanding)
	return chat.waiting
}

// Whether a page holds what its read was for: the named message, or otherwise a new one past the anchor. A named message
// that came another way meanwhile doesn't count, so a page without it is still a miss.
func (p *pageRead) brought(key int64, rows []arrivalRow) bool {
	return slices.ContainsFunc(rows, func(row arrivalRow) bool {
		if row.chat != key || !row.upsert || row.id == "" {
			return false
		}
		if p.named != "" {
			return row.id == p.named
		}
		return row.fresh && row.sentMs > p.newest
	})
}

type pageResult struct {
	answered, brought, failed bool
	rows                      int
}

type inboxPreview struct {
	before int64
	row    arrivalRow
}

// What a table brought, judged against the store as it was just before.
type arrivalBatch struct {
	touched  *changes
	rows     []arrivalRow
	previews map[int64]inboxPreview
	skipped  bool // Whether touched announces a message that only this fetched page brought.
}

// Applies a table that can hold a page of messages. Under one lock, so two copies of a page that come together can't both
// find the same message new.
func (a *adapter) applyArrivals(ctx context.Context, tbl *table.LSTable) (batch arrivalBatch) {
	a.state.Lock()
	defer a.state.Unlock()
	batch.rows = a.chats.arrivalRows(tbl)
	batch.previews = a.inboxPreviews(tbl, batch.rows)
	batch.touched = a.applyTableLocked(ctx, tbl)
	batch.skipped = a.activity.promote(a, batch.rows, batch.touched)
	return batch
}

// A mailbox sync can carry just the latest text and omit a photo immediately before it. Save the old
// boundary before applying that text. A live insert, a replay or a page of history isn't a preview.
func (a *adapter) inboxPreviews(tbl *table.LSTable, arrivals []arrivalRow) map[int64]inboxPreview {
	if tbl == nil || !a.socketLive.Load() || len(tbl.LSDeleteThenInsertThread) == 0 || len(tbl.LSUpsertMessage) == 0 {
		return nil
	}
	single := map[int64]arrivalRow{}
	for _, row := range arrivals {
		if _, seen := single[row.chat]; seen {
			single[row.chat] = arrivalRow{}
		} else {
			single[row.chat] = row
		}
	}
	previews := map[int64]inboxPreview{}
	a.chats.mu.Lock()
	defer a.chats.mu.Unlock()
	for _, thread := range tbl.LSDeleteThenInsertThread {
		row := single[thread.ThreadKey]
		if !row.upsert || !row.fresh || row.id == "" {
			continue
		}
		before, _ := a.chats.newestHeldLocked(row.chat)
		if before > 0 && row.sentMs > before && thread.LastActivityTimestampMs > before+activityCatchUpSlack.Milliseconds() {
			previews[row.chat] = inboxPreview{before, row}
		}
	}
	return previews
}

// After a live table is applied, check the resolved conversation and its encryption status.
// Nothing before the connection is live: the opening sync is the startup catch-up's (catchup.go).
func (a *adapter) noteActivity(tbl *table.LSTable, previews map[int64]inboxPreview, touched *changes) {
	if !a.socketLive.Load() || len(tbl.LSDeleteThenInsertThread)+len(tbl.LSUpdateOrInsertThread) == 0 {
		return
	}
	activity := map[int64]int64{}
	for _, row := range tbl.LSDeleteThenInsertThread {
		activity[row.ThreadKey] = max(activity[row.ThreadKey], row.LastActivityTimestampMs)
	}
	for _, row := range tbl.LSUpdateOrInsertThread {
		activity[row.ThreadKey] = max(activity[row.ThreadKey], row.LastActivityTimestampMs)
	}
	for raw, at := range activity {
		key := a.chats.threadFor(raw)
		if !a.pageRefreshable(key) {
			continue
		}
		newest, id := a.chats.newestHeld(key)
		if p, ok := previews[key]; ok && p.row.id == id {
			if p.row.self {
				// A local send already has its own lookup. A reply on another device can hide an earlier incoming message.
				if _, paired := a.chats.sentPairing(id); paired {
					continue
				}
			} else {
				touched.promoteArrival(p.row)
			}
			logf("activity catchup chat=%s preview_ms=%d", tag(key), at-p.before)
			a.activity.schedule(a, key, p.before, at)
			continue
		}
		// One with nothing held has no message to anchor at; its first history read brings it.
		if id == "" || at <= newest+activityCatchUpSlack.Milliseconds() {
			continue
		}
		logf("activity catchup chat=%s behind_ms=%d", tag(key), at-newest)
		a.activity.schedule(a, key, newest, at)
	}
}

func (c *activityCatchUp) chatLocked(key int64) *activityChat {
	if c.chats == nil {
		c.chats = map[int64]*activityChat{}
	}
	chat := c.chats[key]
	if chat == nil {
		chat = &activityChat{}
		c.chats[key] = chat
	}
	return chat
}

func (c *activityCatchUp) schedule(a *adapter, key, before, at int64) {
	c.mu.Lock()
	defer c.mu.Unlock()
	chat := c.chatLocked(key)
	// The page can come back on the socket with the same thread row as the sync that requested it.
	if at <= chat.requested && time.Now().Before(chat.liveUntil) {
		return
	}
	chat.requested = at
	chat.due = true
	if chat.pending == 0 || before < chat.pending {
		chat.pending = before
	}
	if chat.running {
		return
	}
	chat.running = true
	go c.run(a, key, max(0, activityCatchUpGap-time.Since(chat.last)))
}

// Reads the newest page, then again once the gap has passed if more bumps came meanwhile.
func (c *activityCatchUp) run(a *adapter, key int64, wait time.Duration) {
	defer func() { _ = recover() }()
	retried := false
	for {
		if !sleepFor(a.lifetime, wait) {
			return
		}
		newest, id := a.chats.newestHeld(key)
		c.mu.Lock()
		chat := c.chats[key]
		chat.due = false
		chat.mark, chat.pending, chat.hint = chat.pending, 0, false
		page := chat.beginRead(newest, id)
		c.mu.Unlock()
		canRead := id != "" && a.pageRefreshable(key)
		var answered bool
		if canRead {
			began := time.Now()
			result := a.readNewest(key, page)
			answered = result.answered
			if result.failed {
				logf("activity catchup chat=%s read failed", tag(key))
			} else {
				logf("activity catchup chat=%s read rows=%d answered=%v ms=%d", tag(key), result.rows, answered, time.Since(began).Milliseconds())
			}
		}
		c.mu.Lock()
		chat.waiting = nil
		chat.last = time.Now()
		chat.liveUntil = chat.last.Add(activityCatchUpLanding)
		if canRead && !answered && (chat.pending == 0 || chat.mark < chat.pending) {
			chat.pending = chat.mark
		}
		// A repeated preview already looks current, so nothing else would ask again. One more attempt follows after the
		// normal gap, shared with any newer activity. Past that the gap waits for the conversation to move.
		retried = canRead && !answered && !retried
		chat.due = chat.due || retried
		again := chat.due
		if !again {
			chat.running = false
		}
		c.mu.Unlock()
		if !again {
			return
		}
		wait = activityCatchUpGap
	}
}

// One read of the conversation's newest page, anchored past the present at the newest message held (see sentrow.go).
// Whether the page came, in the reply or over the socket a moment later.
func (a *adapter) readNewest(key int64, page *pageRead) (result pageResult) {
	// A malformed reply must not leave the conversation marked as running.
	defer func() {
		if recover() != nil {
			result = pageResult{failed: true}
		}
	}()
	ctx, cancel := context.WithTimeout(a.lifetime, activityCatchUpWait)
	defer cancel()
	tbl, err := a.fetchFrom(ctx, key, pageAnchor{at: time.Now().Add(sentRowAhead).UnixMilli(), id: page.id})
	if err != nil || tbl == nil {
		return pageResult{failed: true}
	}
	a.observeHistoryTable(tbl)
	batch := a.applyArrivals(ctx, tbl)
	arrivals := batch.rows
	if !batch.touched.empty() {
		a.out.write(response{Event: "changed", Result: batch.touched})
	}
	result.rows = len(arrivals)
	result.answered = slices.ContainsFunc(arrivals, func(row arrivalRow) bool { return row.chat == key })
	if result.answered {
		result.brought = page.brought(key, arrivals)
	} else {
		select {
		case result.brought = <-page.landed:
			result.answered = true
		case <-time.After(activityCatchUpAnswer):
		case <-ctx.Done():
		}
	}
	return result
}

// Ends the read whose page a socket table brings. Other tables touch the conversation while a read waits, and taking one
// for the page would forget the gap: a mailbox snapshot's preview comes without the sync transaction a page has, a live
// message is an insert, and a page someone opened further back ends before the newest message held.
func (c *activityCatchUp) pageLanded(tbl *table.LSTable, arrivals []arrivalRow, previews map[int64]inboxPreview) {
	if len(tbl.GetLSExecuteFirstBlockForSyncTransactionV4()) == 0 {
		return
	}
	c.mu.Lock()
	defer c.mu.Unlock()
	for _, row := range arrivals {
		chat := c.chats[row.chat]
		if chat == nil || !row.upsert {
			continue
		}
		if chat.waiting == nil || row.sentMs < chat.waiting.newest && row.id != chat.waiting.id {
			continue
		}
		// Only the page that answers the hint can request itself. A later preview may hide a gap.
		if chat.hint && row.sentMs > chat.mark {
			delete(previews, row.chat)
		}
		chat.waiting.landed <- chat.waiting.brought(row.chat, arrivals)
		chat.waiting = nil
	}
}

func (c *activityCatchUp) connected() {
	c.mu.Lock()
	defer c.mu.Unlock()
	if c.connectedAt == 0 {
		c.connectedAt = time.Now().UnixMilli()
	}
}

// Call before a sent message's lookup reads the newest page. A lookup soon after another keeps the first one's
// boundary, since a push in between can have moved the newest held past what was skipped.
func (c *activityCatchUp) beginSentLook(a *adapter, key int64) {
	newest, id := a.chats.newestHeld(key)
	if id == "" || !a.socketLive.Load() {
		return
	}
	c.mu.Lock()
	defer c.mu.Unlock()
	chat := c.chatLocked(key)
	now := time.Now()
	if now.After(chat.sentUntil) {
		chat.sentMark = newest
	}
	chat.sentUntil = now.Add(sentRowWait + activityCatchUpLanding)
}

// Messages new to the store that a read brought past the conversation's held newest are arrivals: Facebook sent them as
// fetched rows only because the push never came. Reports whether there were any. A sent message that was looked up isn't
// one, whichever read brings it.
func (c *activityCatchUp) promote(a *adapter, arrivals []arrivalRow, touched *changes) (found bool) {
	if touched == nil || len(touched.History) == 0 {
		return false
	}
	now := time.Now()
	c.mu.Lock()
	defer c.mu.Unlock()
	for _, row := range arrivals {
		chat := c.chats[row.chat]
		if chat == nil || !row.fresh || row.id == "" || row.self && a.sentLookedUp(row.id) {
			continue
		}
		if !now.After(chat.liveUntil) && row.sentMs > chat.mark || row.sentMs > c.connectedAt && chat.skipped(row, now) {
			found = touched.promoteArrival(row) || found
		}
	}
	return found
}

// Whether a row that no catch-up read asked for is a message Facebook skipped: past a gap still waiting for its read,
// or past what was held when a sent message was looked up. Once held, the gap's own read would no longer announce it.
func (chat *activityChat) skipped(row arrivalRow, now time.Time) bool {
	return !row.self && (chat.pending != 0 && row.sentMs > chat.pending || !now.After(chat.sentUntil) && row.sentMs > chat.sentMark)
}

// Whether the message was filed as history and no longer is.
func (touched *changes) promoteArrival(row arrivalRow) bool {
	name := strconv.FormatInt(row.chat, 10)
	ids := touched.History[name]
	at := slices.Index(ids, row.id)
	if at < 0 || touched.announced[row.id] {
		return false
	}
	if len(ids) == 1 {
		delete(touched.History, name)
	} else {
		touched.History[name] = slices.Delete(ids, at, at+1)
	}
	return true
}

func sleepFor(ctx context.Context, wait time.Duration) bool {
	if wait <= 0 {
		return ctx.Err() == nil
	}
	timer := time.NewTimer(wait)
	defer timer.Stop()
	select {
	case <-ctx.Done():
		return false
	case <-timer.C:
		return true
	}
}

// The conversation a thread key belongs to: an encrypted conversation's ordinary key maps to it.
func (s *store) threadFor(raw int64) int64 {
	s.mu.Lock()
	defer s.mu.Unlock()
	if mapped, ok := s.hybrid[raw]; ok {
		return mapped
	}
	return raw
}

// The newest message held for a conversation that is still there, and its id. A streamed one doesn't count: something
// before it may be missing, and the read that finds it starts here (openstream.go).
func (s *store) newestHeld(key int64) (int64, string) {
	s.mu.Lock()
	defer s.mu.Unlock()
	return s.newestHeldLocked(key)
}

func (s *store) newestHeldLocked(key int64) (int64, string) {
	var at int64
	var id string
	for current, message := range s.messages[key] {
		if !message.unsent && message.stream == 0 && message.timestamp > at {
			at, id = message.timestamp, current
		}
	}
	return at, id
}
