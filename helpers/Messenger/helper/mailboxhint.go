package main

import "time"

// One budget across all chats and socket reconnects. Only actual attempts count, and skipped bumps never queue.
type hintBudget struct {
	running bool
	reads   []time.Time
	misses  int
	errors  int
}

func (b *hintBudget) available(now time.Time) bool {
	for len(b.reads) != 0 && now.Sub(b.reads[0]) >= time.Hour {
		b.reads = b.reads[1:]
	}
	return !b.running && b.errors == 0 && b.misses < 5 && len(b.reads) < 60 &&
		(len(b.reads) == 0 || now.Sub(b.reads[len(b.reads)-1]) >= 10*time.Second)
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

// Check the budget on the socket goroutine. Only one worker may look for a candidate or read its page.
func (c *activityCatchUp) hint(a *adapter) {
	c.mu.Lock()
	defer c.mu.Unlock()
	if c.hints.available(time.Now()) {
		c.hints.running = true
		go c.tryHint(a)
	}
}

func (c *activityCatchUp) tryHint(a *adapter) {
	defer func() {
		_ = recover()
		c.mu.Lock()
		c.hints.running = false
		c.mu.Unlock()
	}()
	key, newest, id := a.chats.hintCandidate(time.Now())
	if id == "" || a.refreshRunning(key, 0) || !a.socketLive.Load() || a.lifetime.Err() != nil {
		return
	}
	c.mu.Lock()
	chat := c.chatLocked(key)
	now := time.Now()
	if chat.running || chat.pending != 0 || !chat.hint && now.Before(chat.liveUntil) {
		c.mu.Unlock()
		return
	}
	c.hints.reads = append(c.hints.reads, now)
	chat.running = true
	chat.mark, chat.hint = newest, true
	page := chat.beginRead(newest, id)
	c.mu.Unlock()

	before := a.historyTroubles()
	result := a.readNewest(key, page)
	failed := result.failed || before != a.historyTroubles()
	c.mu.Lock()
	if failed {
		c.hints.errors++
	} else if result.advanced {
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
	reads, misses, failures := len(c.hints.reads), c.hints.misses, c.hints.errors
	c.mu.Unlock()
	logf("mailbox hint reads_1h=%d successive_misses=%d errors=%d ms=%d", reads, misses, failures, time.Since(now).Milliseconds())
}
