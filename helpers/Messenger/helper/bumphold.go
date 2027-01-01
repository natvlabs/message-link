package main

import (
	"slices"
	"time"
)

// While the additional stream is subscribed, a bump is held for a moment before any hint. The stream usually says what
// it was about: a message, whose own chat is then read (namedread.go), or a read receipt. This account's own reactions
// and read marks come back as bumps too. None of those needs a guess at which chat to read. Without the stream every
// bump is hinted at once.

// A bump came 80 to 120 ms before its message on the stream, and up to 40 ms after its receipt.
const bumpHold = 500 * time.Millisecond

// How long an action Facebook hasn't answered may explain a bump. Past it, a bump is likelier to be somebody's message.
const ownActionWait = 3 * time.Second

type bumpHolder struct {
	streaming bool
	held      []*heldBump
	echoes    []*bumpEcho
	textUntil time.Time // Until when the next bump is taken for a streamed text's.
}

type heldBump struct {
	by     *bumpEcho // What explained it, if anything has.
	needed bool      // A streamed text needs the hint that confirms it, whatever else explains a bump.
}

// What one receipt or action explains: one bump, so a second one still counts.
type bumpEcho struct {
	reason string
	until  time.Time
}

func (h *bumpHolder) explain(reason string, now time.Time) {
	echo := &bumpEcho{reason, now.Add(bumpHold)}
	for _, bump := range h.held {
		if bump.by == nil && !bump.needed {
			bump.by = echo
			return
		}
	}
	h.echoes = append(h.echoes, echo)
}

func (h *bumpHolder) hold(now time.Time) *heldBump {
	h.echoes = slices.DeleteFunc(h.echoes, func(echo *bumpEcho) bool { return now.After(echo.until) })
	bump := &heldBump{needed: !now.After(h.textUntil)}
	h.textUntil = time.Time{}
	if !bump.needed && len(h.echoes) != 0 {
		bump.by = h.echoes[0]
		h.echoes = h.echoes[1:]
	}
	h.held = append(h.held, bump)
	return bump
}

// Nothing explains the bumps around a streamed text: the ones held, or else the next.
func (h *bumpHolder) keepHints(now time.Time) {
	h.echoes = nil
	if len(h.held) == 0 {
		h.textUntil = now.Add(bumpHold)
	}
	for _, bump := range h.held {
		bump.by, bump.needed = nil, true
	}
}

// Facebook refused the action, so the bump it seemed to explain was about something else.
func (h *bumpHolder) revoke(echo *bumpEcho) {
	h.echoes = slices.DeleteFunc(h.echoes, func(other *bumpEcho) bool { return other == echo })
	for _, bump := range h.held {
		if bump.by == echo {
			bump.by = nil
		}
	}
}

// A bump as messagix reports it, on the socket's goroutine.
func (c *activityCatchUp) bump(a *adapter) {
	c.mu.Lock()
	defer c.mu.Unlock()
	if !c.bumps.streaming {
		c.hintLocked(a)
		return
	}
	go c.settle(a, c.bumps.hold(time.Now()))
}

func (c *activityCatchUp) settle(a *adapter, bump *heldBump) {
	defer func() { _ = recover() }()
	if !sleepFor(a.lifetime, bumpHold) {
		return
	}
	c.mu.Lock()
	defer c.mu.Unlock()
	at := slices.Index(c.bumps.held, bump)
	if at < 0 {
		return
	}
	c.bumps.held = slices.Delete(c.bumps.held, at, at+1)
	c.settleLocked(a, bump)
}

// Call with the lock held, once bump is no longer held.
func (c *activityCatchUp) settleLocked(a *adapter, bump *heldBump) {
	if bump.by != nil {
		logIgnoredBump(bump.by.reason)
		return
	}
	// messagix reports no bump during an inbox read or a rate limit wait, and one may have begun since.
	if inbox, backingOff := a.inboxRead(); inbox == nil && !backingOff {
		c.hintLocked(a)
	}
}

func (c *activityCatchUp) setStreaming(a *adapter, on bool) {
	c.mu.Lock()
	defer c.mu.Unlock()
	c.bumps.streaming = on
	if on {
		return
	}
	// Nothing will explain them any more.
	held := c.bumps.held
	c.bumps.held, c.bumps.echoes, c.bumps.textUntil = nil, nil, time.Time{}
	for _, bump := range held {
		c.settleLocked(a, bump)
	}
}

func (c *activityCatchUp) streamed(receipts, texts int) {
	c.mu.Lock()
	defer c.mu.Unlock()
	for range receipts {
		c.bumps.explain("receipt", time.Now())
	}
	if texts != 0 {
		c.bumps.keepHints(time.Now())
	}
}

// Call as this account's own action goes out, and the returned function with Facebook's answer. Its bump can come
// before that answer.
func (c *activityCatchUp) ownAction(reason string) (answered func(accepted bool)) {
	c.mu.Lock()
	defer c.mu.Unlock()
	if !c.bumps.streaming {
		return func(bool) {}
	}
	echo := &bumpEcho{reason, time.Now().Add(ownActionWait)}
	c.bumps.echoes = append(c.bumps.echoes, echo)
	return func(accepted bool) {
		c.mu.Lock()
		defer c.mu.Unlock()
		if accepted {
			echo.until = time.Now().Add(bumpHold)
		} else {
			c.bumps.revoke(echo)
		}
	}
}

func logIgnoredBump(reason string) { logf("mailbox bump ignored reason=%s", reason) }
