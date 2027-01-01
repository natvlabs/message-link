package main

import "time"

// One budget across all chats and socket reconnects, shared with the reads of named messages (namedread.go). Only
// actual attempts count, and skipped bumps never queue.
type hintBudget struct {
	running bool
	reads   []time.Time
	misses  int
	errors  int
	waiting *namedWait // The one named message waiting for its read. Hints leave it the next one.
	tried   []string   // The latest named messages a read was made for.
}

const hintGap = 10 * time.Second

// The only limit that passes by itself within seconds.
const hintSpacing = "spacing"

// Which limit stops a read now, or nothing.
func (b *hintBudget) limit(now time.Time) string {
	for len(b.reads) != 0 && now.Sub(b.reads[0]) >= time.Hour {
		b.reads = b.reads[1:]
	}
	switch {
	case b.errors != 0:
		return "errors"
	case b.misses >= 5:
		return "misses"
	case len(b.reads) >= 60:
		return "hour"
	case b.spacingLeft(now) > 0:
		return hintSpacing
	}
	return ""
}

// How long until the next read may start. A read ends within the spacing that began with it, so a running worker with
// none left is about to begin one.
func (b *hintBudget) spacingLeft(now time.Time) (left time.Duration) {
	if len(b.reads) != 0 {
		left = max(0, hintGap-now.Sub(b.reads[len(b.reads)-1]))
	}
	if left == 0 && b.running {
		left = hintGap
	}
	return left
}

// A sequence bump identifies no conversation. Choose by incoming typing or message time.
// A thread timestamp alone could be a receipt or an inbox preview. A fetch needs an actual message to anchor at.
func (s *store) hintCandidate(now time.Time) (key, newest int64, id string) {
	s.mu.Lock()
	defer s.mu.Unlock()
	cutoff := now.Add(-5 * time.Minute).UnixMilli()
	var latest int64
	for k, t := range s.threads {
		if !t.ordinary || t.encrypted() || !s.visible(t) || s.hybrid[k] != 0 {
			continue
		}
		message := s.latestMessageTimestampLocked(k)
		if message == 0 {
			continue
		}
		at := max(message, t.lastTyping)
		// A server clock a few seconds behind Facebook should still pick the newest conversation.
		if at > now.Add(5*time.Second).UnixMilli() {
			continue
		}
		at = min(at, now.UnixMilli())
		if at >= cutoff && at > latest {
			key, latest = k, at
		}
	}
	newest, id = s.newestHeldLocked(key)
	return
}

// Check the budget before starting a worker. Only one may look for a candidate or read its page.
// Call with the lock held.
func (c *activityCatchUp) hintLocked(a *adapter) {
	if c.hints.waiting == nil && c.hints.limit(time.Now()) == "" {
		c.hints.running = true
		go c.tryHint(a)
	}
}

func (c *activityCatchUp) tryHint(a *adapter) {
	defer c.releaseHint()
	key, newest, id := a.chats.hintCandidate(time.Now())
	if id == "" || a.refreshRunning(key, 0) || !a.socketLive.Load() || a.lifetime.Err() != nil {
		return
	}
	c.mu.Lock()
	began := time.Now()
	page := c.beginHint(key, newest, id, began)
	c.mu.Unlock()
	if page == nil {
		return
	}
	_, counts := c.readHint(a, key, page)
	logf("mailbox hint %s ms=%d", counts, time.Since(began).Milliseconds())
}

func (c *activityCatchUp) releaseHint() {
	_ = recover()
	c.mu.Lock()
	c.hints.running = false
	c.mu.Unlock()
}

// Counts one read and claims the chat for it, unless a confirmed gap's own read has it. Call with the lock held.
func (c *activityCatchUp) beginHint(key, newest int64, id string, now time.Time) *pageRead {
	chat := c.chatLocked(key)
	if chat.running || chat.pending != 0 || !chat.hint && now.Before(chat.liveUntil) {
		return nil
	}
	c.hints.reads = append(c.hints.reads, now)
	chat.running = true
	chat.mark, chat.hint = newest, true
	return chat.beginRead(newest, id)
}

// Makes the read beginHint claimed. Returns whether its page brought what it was for, and the budget's counts after it.
func (c *activityCatchUp) readHint(a *adapter, key int64, page *pageRead) (brought bool, counts string) {
	before := a.historyTroubles()
	result := a.readNewest(key, page)
	failed := result.failed || before != a.historyTroubles()
	c.mu.Lock()
	defer c.mu.Unlock()
	chat := c.chatLocked(key)
	if failed {
		c.hints.errors++
	} else if result.brought {
		c.hints.misses = 0
	} else {
		c.hints.misses++
	}
	chat.waiting = nil
	chat.liveUntil = time.Now().Add(activityCatchUpLanding)
	// A confirmed gap still gets its own read and retry at the usual interval from the last confirmed read.
	chat.running = chat.due
	if chat.due {
		go c.run(a, key, max(0, activityCatchUpGap-time.Since(chat.last)))
	}
	return result.brought, c.hints.String()
}
