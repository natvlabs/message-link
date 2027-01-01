package main

import (
	"fmt"
	"slices"
	"time"

	"go.mau.fi/mautrix-meta/pkg/messagix"
)

// A photo, sticker or shared card that the additional stream names but can't show (openstream.go). Its conversation's
// newest page is read at once instead of waiting for the inbox. The name only says where to look: what is shown, kept
// and announced is decided by the page, as for every other read. These reads spend the hints' budget (mailboxhint.go).

// Why a named message needs no read of its own, or nothing when it does. newest and id are the read's anchor.
func (s *store) namedNews(row messagix.OpenStreamUnshown) (newest int64, id, settled string) {
	s.mu.Lock()
	defer s.mu.Unlock()
	current := s.streamedChat(row.ThreadKey)
	switch {
	case current == nil:
		return 0, "", "left reason=chat"
	case s.self == 0 || row.SenderID == s.self:
		return 0, "", "left reason=own"
	case !current.has(row.SenderID):
		return 0, "", "left reason=sender"
	}
	if _, _, held := s.messageAnywhere(row.MessageID); held {
		return 0, "", "held"
	} else if s.revoked[row.MessageID] {
		return 0, "", "left reason=removed"
	}
	// Only a message past the newest one the ordinary connection brought would be announced by the read.
	if newest, id = s.newestHeldLocked(row.ThreadKey); id == "" || row.SentMs <= max(newest, current.deletedAt) {
		return 0, "", "left reason=older"
	}
	return newest, id, ""
}

// A named message waiting for its read, and every message that read is for.
type namedWait struct {
	messagix.OpenStreamUnshown
	ids []string
}

// The stream names a message again after it reconnects, seconds later. A budget of 60 reads an hour can't outrun this.
const mostTried = 64

// The inbox read running now, as a channel that closes when it ends, and whether such reads wait out a rate limit.
func (a *adapter) inboxRead() (running <-chan struct{}, backingOff bool) {
	if a.mailboxRead != nil {
		return a.mailboxRead()
	}
	if a.client == nil {
		return nil, false
	}
	return a.client.MailboxRead()
}

func (c *activityCatchUp) named(a *adapter, row messagix.OpenStreamUnshown) {
	c.mu.Lock()
	defer c.mu.Unlock()
	logNamed(row, c.nameLocked(a, namedWait{row, []string{row.MessageID}}, false))
}

// Starts the read a named message needs, and returns what became of it in fixed words. One request may wait, for the
// budget's spacing and a running inbox read. It looks again once (waited), and then reads or is given up.
// Call with the lock held.
func (c *activityCatchUp) nameLocked(a *adapter, row namedWait, waited bool) string {
	newest, id, settled := a.chats.namedNews(row.OpenStreamUnshown)
	if settled != "" {
		return settled
	}
	// Its page came without it, and another would cost as much to say the same.
	if slices.Contains(c.hints.tried, row.MessageID) {
		return "left reason=tried"
	}
	if !a.socketLive.Load() || a.lifetime.Err() != nil {
		return "blocked limit=offline"
	}
	now := time.Now()
	limit := c.hints.limit(now)
	inbox, backingOff := a.inboxRead()
	switch waiting := c.hints.waiting; {
	case limit != "" && limit != hintSpacing:
		return "blocked limit=" + limit
	case backingOff:
		return "blocked limit=backoff"
	case waiting != nil && waiting.ThreadKey != row.ThreadKey:
		return "blocked limit=waiting"
	case waiting != nil:
		// One page brings both.
		waiting.ids = append(waiting.ids, row.MessageID)
		if row.SentMs > waiting.SentMs {
			waiting.OpenStreamUnshown = row.OpenStreamUnshown
		}
		return "waiting"
	case limit == "" && inbox == nil:
	case waited && inbox != nil:
		return "blocked limit=inbox"
	case waited:
		return "blocked limit=" + limit
	default:
		c.hints.waiting = &row
		go c.waitNamed(a, c.hints.spacingLeft(now))
		return "waiting"
	}
	if a.refreshRunning(row.ThreadKey, 0) {
		return "blocked limit=refresh"
	}
	page := c.beginHint(row.ThreadKey, newest, id, now)
	if page == nil {
		return "blocked limit=catchup"
	}
	page.named = row.MessageID
	c.hints.tried = append(c.hints.tried, row.ids...)
	c.hints.tried = c.hints.tried[max(0, len(c.hints.tried)-mostTried):]
	c.hints.running = true
	go c.readNamed(a, row.OpenStreamUnshown, page, now)
	return "read"
}

func (c *activityCatchUp) waitNamed(a *adapter, wait time.Duration) {
	defer func() { _ = recover() }()
	if !sleepFor(a.lifetime, wait) {
		return
	}
	if inbox, _ := a.inboxRead(); inbox != nil {
		select {
		case <-inbox:
		case <-a.lifetime.Done():
			return
		}
	}
	c.mu.Lock()
	defer c.mu.Unlock()
	row := *c.hints.waiting
	c.hints.waiting = nil
	logNamed(row.OpenStreamUnshown, c.nameLocked(a, row, true))
}

func (c *activityCatchUp) readNamed(a *adapter, row messagix.OpenStreamUnshown, page *pageRead, began time.Time) {
	defer c.releaseHint()
	brought, counts := c.readHint(a, row.ThreadKey, page)
	logf("named read chat=%s arrived=%s age_ms=%d %s ms=%d", tag(row.ThreadKey), yesNo(brought), ageMs(row.SentMs), counts, time.Since(began).Milliseconds())
}

func logNamed(row messagix.OpenStreamUnshown, outcome string) {
	logf("named message chat=%s outcome=%s age_ms=%d", tag(row.ThreadKey), outcome, ageMs(row.SentMs))
}

func ageMs(at int64) int64 { return max(time.Now().UnixMilli()-at, 0) }

func (b *hintBudget) String() string {
	return fmt.Sprintf("reads_1h=%d successive_misses=%d errors=%d", len(b.reads), b.misses, b.errors)
}
