package main

import (
	"context"
	"strconv"
	"time"
)

// Facebook serves a conversation's history right up until it moves that conversation to end-to-end encryption, and
// then never again — the messages are still there, but only in a form this protocol cannot read. That change is
// happening to this account conversation by conversation, so every conversation not yet encrypted is holding history
// on a deadline nobody announces.
//
// This walks those conversations in the background and pages each one back as far as Facebook will go, writing what
// it finds to the local database. It is slow and unhurried on purpose: the app is using the same pipe.
const archiveDepth = 500
const archivePages = 12

func (a *adapter) archive(ctx context.Context, pause func(context.Context, time.Duration) bool) {
	defer func() { _ = recover() }()
	// Behind the first load and the list paging; there is no hurry within a session, only across weeks.
	if !pause(ctx, 45*time.Second) {
		return
	}
	for _, chat := range a.chats.chats(0) {
		if ctx.Err() != nil {
			return
		}
		if chat.Encrypted {
			continue
		}
		key, err := parseKey(chat.ID)
		if err != nil {
			continue
		}
		// A conversation walked to its end before does not need walking again; only new messages arrive now, and
		// those come on their own.
		a.mu.Lock()
		kept := a.kept
		a.mu.Unlock()
		if kept.complete(ctx, key) {
			continue
		}
		a.archiveOne(ctx, key, pause)
		if !pause(ctx, 3*time.Second) {
			return
		}
	}
	logf("archive pass finished")
}

// Pages one conversation back until Facebook brings nothing more, this build's depth is reached, or it runs out of
// pages. Only the first finishes it: one cut off by an error, a refusal or a drop is walked on from there next time.
func (a *adapter) archiveOne(ctx context.Context, key int64, pause func(context.Context, time.Duration) bool) {
	shown := a.chats.oldestDrawable(key)
	defer func() { a.announceOlder(ctx, key, shown) }()
	for page := 0; page < archivePages; page++ {
		oldest := a.chats.oldestKnown(key)
		// Nothing held and nothing named: there is no message to ask from.
		if ctx.Err() != nil || oldest.id == "" || a.chats.messageCount(key) >= archiveDepth {
			return
		}
		// Asked for from the oldest message, not as the newest page, which is answered from memory; one with nothing
		// held has no message there, and its newest page is asked of Facebook.
		before := oldest.at
		if a.chats.messageCount(key) == 0 {
			before = 0
		}
		if _, code := a.history(ctx, key, 50, before); code != "" {
			return
		}
		if a.chats.quiet(key) {
			logf("archive chat=%s reached the end at %d messages after %d pages", tag(key), a.chats.messageCount(key), page+1)
			a.mu.Lock()
			kept := a.kept
			a.mu.Unlock()
			kept.markComplete(ctx, key)
			return
		}
		if a.chats.oldestKnown(key) == oldest {
			logf("archive chat=%s got no answer at %d messages", tag(key), a.chats.messageCount(key))
			return
		}
		if !pause(ctx, 2*time.Second) {
			return
		}
	}
	logf("archive chat=%s stopped at %d messages", tag(key), a.chats.messageCount(key))
}

// Names the oldest message a walk brought to the app, when it lies before the oldest that could be shown before the
// walk. The server may have taken the conversation for read to its start, and rows that came in a reply are announced
// by nothing else. As history, so it is never told as something new.
func (a *adapter) announceOlder(ctx context.Context, key int64, shown pageAnchor) {
	oldest := a.chats.oldestDrawable(key)
	if ctx.Err() != nil || shown.id == "" || oldest.at >= shown.at {
		return
	}
	named := map[string][]string{strconv.FormatInt(key, 10): {oldest.id}}
	a.out.write(response{Event: "changed", Result: &changes{Messages: named, History: named}})
}
