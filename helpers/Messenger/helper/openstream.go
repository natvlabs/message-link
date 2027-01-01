package main

import (
	"context"
	"slices"
	"strconv"
	"strings"
	"time"

	"go.mau.fi/mautrix-meta/pkg/messagix"
	"go.mau.fi/mautrix-meta/pkg/messagix/table"
)

// Facebook's additional stream (messagix's openignition.go) names some messages and read receipts sooner than the
// ordinary connection. It can't carry everything, so what it brings never proves that nothing came before it: a text
// can follow a photo it left out. Its messages are therefore marked as streamed until the ordinary connection brings
// them too. Until then the catch-up reads, page counts and kept store go on as if only the ordinary connection's
// messages were held.

// Until confirmed, a message is either quiet pending a catch-up page, or needs no further notification.
type streamDisposition uint8

const (
	streamDeferred streamDisposition = iota + 1 // An older text may still be new to this conversation.
	streamSettled                               // Already announced or read on another device.
)

func (a *adapter) openStreamUpdate(ctx context.Context, update *messagix.OpenStreamUpdateEvent) {
	touched, arrivals, left := a.keepStreamed(ctx, update)
	for _, line := range arrivalLines(arrivals, "stream", "237", time.Now()) {
		logf("%s", line)
	}
	for _, row := range update.Receipts {
		age := "unknown"
		if row.ReadActionTimestampMs > 0 {
			age = strconv.FormatInt(ageMs(row.ReadActionTimestampMs), 10)
		}
		logf("open stream receipt chat=%s age_ms=%s", tag(row.ThreadKey), age)
	}
	for _, skip := range update.Skips {
		logf("open stream skipped kind=%s reason=%s", skip.Kind, skip.Reason)
	}
	if len(left.Messages)+len(left.Receipts)+len(left.Removed) > 0 {
		logf("open stream left messages=%d receipts=%d removed=%d", len(left.Messages), len(left.Receipts), len(left.Removed))
	}
	if !touched.empty() {
		a.out.write(response{Event: "changed", Result: touched})
	}
	a.activity.streamed(len(update.Receipts), len(update.Messages))
	for _, row := range update.Unshown {
		a.activity.named(a, row)
	}
}

func (a *adapter) keepStreamed(ctx context.Context, update *messagix.OpenStreamUpdateEvent) (*changes, []arrivalRow, messagix.OpenStreamUpdateEvent) {
	a.state.Lock()
	defer a.state.Unlock()
	touched, arrivals, left := a.chats.applyStreamed(update)
	a.keepMessages(ctx, touched)
	a.keepReceipts(ctx)
	return touched, arrivals, left
}

func logOpenStream(status *messagix.OpenStreamStatusEvent) {
	logf("open stream state=%s reason=%s catchup=%s messages=%d receipts=%d removed=%d skipped=%d",
		status.State, status.Reason, yesNo(status.CatchUp), status.Messages, status.Receipts, status.Removed, status.Skipped)
}

// applyStreamed takes in the rows it can place in an ordinary inbox conversation and returns the others in left.
func (s *store) applyStreamed(update *messagix.OpenStreamUpdateEvent) (touched *changes, arrivals []arrivalRow, left messagix.OpenStreamUpdateEvent) {
	s.mu.Lock()
	defer s.mu.Unlock()
	rows := &table.LSTable{}
	streamed := map[string]streamDisposition{}
	revisions := map[int64]int{}
	var known []*table.LSInsertMessage
	for _, row := range update.Messages {
		if streamed[row.MessageId] != 0 || !s.streamedMessageFits(row) {
			left.Messages = append(left.Messages, row)
			continue
		}
		// One already read on another device, or older than the newest held, is shown without being announced.
		streamed[row.MessageId] = streamSettled
		if row.TimestampMs <= s.threads[row.ThreadKey].readAt {
			known = append(known, row)
		} else if row.TimestampMs <= s.latestMessageTimestampLocked(row.ThreadKey) {
			known = append(known, row)
			streamed[row.MessageId] = streamDeferred
		}
		revisions[row.ThreadKey] = s.rev[row.ThreadKey]
		rows.LSInsertMessage = append(rows.LSInsertMessage, row)
	}
	for _, row := range update.Receipts {
		if thread := s.streamedChat(row.ThreadKey); thread == nil || s.self == 0 || row.ContactId == s.self || !thread.has(row.ContactId) {
			left.Receipts = append(left.Receipts, row)
			continue
		}
		rows.LSUpdateReadReceipt = append(rows.LSUpdateReadReceipt, row)
	}
	for _, row := range update.Removed {
		if held := s.messages[row.ThreadKey][row.MessageId]; streamed[row.MessageId] == 0 && (held == nil || held.stream == 0) {
			left.Removed = append(left.Removed, row)
			continue
		}
		rows.LSDeleteMessage = append(rows.LSDeleteMessage, row)
	}
	touched = s.applyLocked(rows)
	for _, row := range rows.LSInsertMessage {
		if held := s.messages[row.ThreadKey][row.MessageId]; held != nil {
			held.stream = streamed[row.MessageId]
			arrivals = append(arrivals, arrivalRow{chat: row.ThreadKey, id: row.MessageId, sentMs: row.TimestampMs, fresh: true})
		}
	}
	for _, row := range known {
		touched.alreadyAnnounced(row.ThreadKey, row.MessageId)
	}
	// Not an answer to a request that is waiting for its page.
	for key, revision := range revisions {
		s.rev[key] = revision
	}
	return touched, arrivals, left
}

// Call with the lock held. The conversation, if it is one the stream may add to: ordinary, in the inbox and shown.
func (s *store) streamedChat(key int64) *thread {
	current := s.threads[key]
	if current == nil || !current.ordinary || current.deleted || !s.visible(current) || s.hybrid[key] != 0 ||
		current.kind != table.ONE_TO_ONE && current.kind != table.GROUP_THREAD ||
		current.folder != "" && !strings.EqualFold(current.folder, "inbox") {
		return nil
	}
	return current
}

func (t *thread) has(person int64) bool {
	_, member := t.participants[person]
	return member || t.kind == table.ONE_TO_ONE && person == t.key
}

// Call with the lock held.
func (s *store) streamedMessageFits(row *table.LSInsertMessage) bool {
	current := s.streamedChat(row.ThreadKey)
	if current == nil || s.self == 0 || row.SenderId == s.self || !current.has(row.SenderId) || row.TimestampMs <= current.deletedAt {
		return false
	}
	if _, _, held := s.messageAnywhere(row.MessageId); held {
		return false
	}
	// Without a message of the ordinary connection's before it, no catch-up read could find what may be missing.
	for _, held := range s.messages[row.ThreadKey] {
		if held.stream == 0 && !held.unsent && held.timestamp < row.TimestampMs {
			return true
		}
	}
	return false
}

// alreadyAnnounced files a changed message under History, where promoteArrival then leaves it.
func (c *changes) alreadyAnnounced(key int64, id string) {
	chat := strconv.FormatInt(key, 10)
	if !slices.Contains(c.Messages[chat], id) {
		return
	}
	if c.announced == nil {
		c.announced = map[string]bool{}
	}
	c.announced[id] = true
	if slices.Contains(c.History[chat], id) {
		return
	}
	if c.History == nil {
		c.History = map[string][]string{}
	}
	c.History[chat] = append(c.History[chat], id)
}

func (s *store) streamedOnly(key int64, id string) bool {
	s.mu.Lock()
	defer s.mu.Unlock()
	held := s.messages[key][id]
	return held != nil && held.stream != 0
}
