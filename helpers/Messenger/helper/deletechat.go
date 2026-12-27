package main

import (
	"context"
	"encoding/json"
	"slices"
	"strconv"
	"time"

	"go.mau.fi/mautrix-meta/pkg/messagix/socket"
	"go.mau.fi/mautrix-meta/pkg/messagix/table"
)

// Deleting a whole conversation starts its history fresh. Hidden identity remains so later encrypted messages can
// recover the conversation even when Facebook does not repeat its ordinary thread record.

func (a *adapter) deleteChat(ctx context.Context, r request) (any, string) {
	var p struct {
		ChatID string `json:"chatId"`
	}
	if json.Unmarshal(r.Params, &p) != nil {
		return nil, "invalid_input"
	}
	key, err := strconv.ParseInt(p.ChatID, 10, 64)
	if err != nil {
		return nil, "invalid_input"
	}
	if _, known := a.chats.chatByKey(key); !known {
		return nil, "chat_unavailable"
	}
	// The offline tests stand in for the socket, as startGroup's do.
	if a.client == nil && a.executeTasks == nil {
		return nil, "login_required"
	}
	if a.executeTasks == nil && !a.readyToSend(ctx) {
		return nil, "not_connected"
	}
	confirmed, stopWatching := a.watchThreadDeletion(key)
	defer stopWatching()
	// An encrypted conversation is deleted through its ordinary-side thread in a different sync group, as upstream does.
	group := int64(1)
	if encrypted, _ := a.chats.encryptedThread(key); encrypted {
		group = 95
	}
	asked := time.Now().UnixMilli()
	tbl, err := a.request(ctx, func() []socket.Task {
		return []socket.Task{&socket.DeleteThreadTask{ThreadKey: key, RemoveType: 0, SyncGroup: group}}
	})
	if err != nil {
		logf("delete chat=%s failed", tag(key))
		return nil, "delete_failed"
	}
	if tbl == nil || len(tbl.LSHandleFailedTask) > 0 || len(tbl.LSIssueNewError) > 0 {
		logf("delete chat=%s refused", tag(key))
		return nil, "delete_rejected"
	}
	touched := a.applyTable(ctx, tbl)
	logRows("delete reply", tbl, touched)
	if !a.chats.confirmedThreadDeletion(tbl, key) && !waitForThreadDeletion(ctx, confirmed, deletionWait) {
		// An empty task acknowledgement only proves that Meta received the request. Treating it as deletion would
		// wipe the local copy even when the phone still retained the chat. The matching socket event is authoritative,
		// but may arrive just before or shortly after this otherwise-empty reply. With no messages here there is
		// nothing to lose: one deleted on another device before this helper read such notices is never confirmed again.
		if ctx.Err() == nil && a.forgetEmptyEncrypted(ctx, key, asked) {
			logf("delete chat=%s accepted group=%d confirmed=false empty=true", tag(key), group)
			return map[string]any{"outcome": "accepted"}, ""
		}
		logf("delete chat=%s unconfirmed group=%d", tag(key), group)
		return nil, "delete_unconfirmed"
	}
	logf("delete chat=%s accepted group=%d", tag(key), group)
	return map[string]any{"outcome": "accepted"}, ""
}

// How long a delete waits for the matching deletion after its reply.
var deletionWait = 2 * time.Second

func (a *adapter) watchThreadDeletion(key int64) (<-chan struct{}, func()) {
	a.deleteMu.Lock()
	confirmed := make(chan struct{})
	a.deleteWatches[key] = confirmed
	a.deleteMu.Unlock()
	return confirmed, func() {
		a.deleteMu.Lock()
		if a.deleteWatches[key] == confirmed {
			delete(a.deleteWatches, key)
		}
		a.deleteMu.Unlock()
	}
}

func (a *adapter) noteThreadDeletion(key int64) {
	a.deleteMu.Lock()
	if confirmed := a.deleteWatches[key]; confirmed != nil {
		close(confirmed)
		delete(a.deleteWatches, key)
	}
	a.deleteMu.Unlock()
}

func waitForThreadDeletion(ctx context.Context, confirmed <-chan struct{}, timeout time.Duration) bool {
	timer := time.NewTimer(timeout)
	defer timer.Stop()
	select {
	case <-confirmed:
		return true
	case <-ctx.Done():
		return false
	case <-timer.C:
		return false
	}
}

// Whether these rows report this conversation deleted.
func (s *store) confirmedThreadDeletion(tbl *table.LSTable, key int64) bool {
	return slices.Contains(s.deletedConversations(tbl), key)
}

// The conversations these rows report deleted, each once. One the same rows also describe was replaced, not removed.
func (s *store) deletedConversations(tbl *table.LSTable) []int64 {
	s.mu.Lock()
	defer s.mu.Unlock()
	active := map[int64]bool{}
	for number := range activeThreadRows(tbl) {
		key, known := s.deletionMeansLocked(number)
		if !known {
			key = s.hybrid[number]
		}
		active[key] = true
	}
	var deleted []int64
	for _, number := range deletedThreadKeys(tbl) {
		key, known := s.deletionMeansLocked(number)
		if !known {
			logf("chat deletion ambiguous number=%s chat=%s kept", tag(number), tag(s.hybrid[number]))
			continue
		}
		if !active[key] && !slices.Contains(deleted, key) {
			deleted = append(deleted, key)
		}
	}
	return deleted
}

// Which conversation a row that gives this number means; false when it can't be told, and then nothing may be removed.
//
// An ordinary one-to-one's number is the other person's id, which is also their address on the encrypted connection. So
// with a pairing, one number can mean two conversations. The one held under it as an ordinary conversation is meant
// first, also once it is deleted. A pairing can have joined it into the encrypted one since (store.apply), where what it
// held can't be told from what a deletion of that one would take. One joined before that was noted is known by its
// messages. A deletion on the encrypted connection names the address and never means the ordinary one
// (encryptedThreadAt). Call with the lock held.
func (s *store) deletionMeansLocked(number int64) (int64, bool) {
	paired := s.hybrid[number]
	if paired == 0 || paired == number {
		return number, true
	}
	if held := s.threads[number]; held != nil && !held.encrypted() {
		return number, held.kind != table.UNKNOWN_THREAD_TYPE
	}
	if current := s.threads[paired]; current != nil && current.joined {
		return 0, false
	}
	for _, held := range s.messages[paired] {
		if !held.encrypted && !held.notice {
			return 0, false
		}
	}
	return paired, true
}

// Messenger uses deletePartialThread when a person deletes a chat for themselves. Older clients and some sync paths
// still emit deleteThread, while pending requests have their own equally authoritative deletion row.
func deletedThreadKeys(tbl *table.LSTable) []int64 {
	if tbl == nil {
		return nil
	}
	keys := make([]int64, 0, len(tbl.LSDeleteThread)+len(tbl.LSDeletePartialThread)+len(tbl.LSDeleteMessageRequest))
	for _, row := range tbl.LSDeleteThread {
		keys = append(keys, row.ThreadKey)
	}
	for _, row := range tbl.LSDeletePartialThread {
		keys = append(keys, row.ThreadKey)
	}
	for _, row := range tbl.LSDeleteMessageRequest {
		keys = append(keys, row.ThreadKey)
	}
	return keys
}

// A delete followed by a current thread row in the same sync is a replacement, not removal. This mirrors the pinned
// connector's event projection and prevents a mixed sync batch from hiding a conversation that still exists.
func activeThreadRows(tbl *table.LSTable) map[int64]bool {
	active := map[int64]bool{}
	if tbl == nil {
		return active
	}
	for _, row := range tbl.LSVerifyThreadExists {
		active[row.ThreadKey] = true
	}
	for _, row := range tbl.LSUpdateOrInsertThread {
		active[row.ThreadKey] = true
	}
	for _, row := range tbl.LSDeleteThenInsertThread {
		active[row.ThreadKey] = true
	}
	for _, row := range tbl.LSInsertNewMessageRange {
		active[row.ThreadKey] = true
	}
	return active
}

// The numbers these rows report deleted without describing them again, as the rows give them (deletionMeansLocked).
func removedThreadKeys(tbl *table.LSTable) map[int64]bool {
	gone, active := map[int64]bool{}, activeThreadRows(tbl)
	for _, number := range deletedThreadKeys(tbl) {
		gone[number] = !active[number]
	}
	return gone
}

// Hide the conversation, remove its history from memory/disk, retain identity, and tell the app.
func (a *adapter) forgetChat(ctx context.Context, key int64) {
	a.state.Lock()
	defer a.state.Unlock()
	a.forgetChatLocked(ctx, key)
}

func (a *adapter) forgetChatLocked(ctx context.Context, key int64) {
	a.forgottenLocked(ctx, key, a.chats.forgetThread(key))
}

// An encrypted conversation holding no messages, removed as of the moment its deletion was asked for: a message sent
// since then still brings it back. False, changing nothing, for any other conversation.
func (a *adapter) forgetEmptyEncrypted(ctx context.Context, key, asked int64) bool {
	a.state.Lock()
	defer a.state.Unlock()
	if encrypted, _ := a.chats.encryptedThread(key); !encrypted || a.chats.messageCount(key) != 0 {
		return false
	}
	return a.forgetChatThroughLocked(ctx, key, asked) == forgotWhole
}

// What a deletion made at a known moment did here.
type forgotten string

const (
	forgotNothing  forgotten = "nothing"
	forgotCutoff   forgotten = "cutoff" // no message held, but older ones can no longer arrive
	forgotMessages forgotten = "messages"
	forgotWhole    forgotten = "conversation"
)

// A deletion made at a known moment (Unix ms), which may be long before it is learned of. Messages since then stay,
// and the conversation with them. Call with a.state held.
func (a *adapter) forgetChatThroughLocked(ctx context.Context, key, through int64) forgotten {
	count, dropped, outcome := a.chats.forgetThreadThrough(key, through)
	switch outcome {
	case forgotWhole:
		a.forgottenLocked(ctx, key, count)
		a.noteThreadDeletion(key)
	case forgotCutoff, forgotMessages:
		a.mu.Lock()
		kept := a.kept
		a.mu.Unlock()
		// Saving the cutoff removes what is stored up to it.
		kept.saveIdentity(ctx, a.chats)
		if len(dropped) > 0 && a.out != nil {
			chat := strconv.FormatInt(key, 10)
			a.out.write(response{Event: "changed", Result: &changes{Chats: []string{chat}, Deleted: map[string][]string{chat: dropped}}})
		}
	}
	return outcome
}

func (a *adapter) forgottenLocked(ctx context.Context, key int64, messages int) {
	a.mu.Lock()
	kept := a.kept
	a.mu.Unlock()
	kept.saveIdentity(ctx, a.chats)
	rows := kept.forgetThread(ctx, key)
	a.mu.Lock()
	delete(a.asked, key)
	delete(a.emptyFailed, key)
	delete(a.refreshing, key)
	a.mu.Unlock()
	logf("chat removed chat=%s messages=%d stored=%d", tag(key), messages, rows)
	if a.out != nil {
		a.out.write(response{Event: "changed", Result: &changes{ChatsDeleted: []string{strconv.FormatInt(key, 10)}}})
	}
}

// Call without the lock. Returns how many messages were dropped.
func (s *store) forgetThread(key int64) int {
	s.mu.Lock()
	defer s.mu.Unlock()
	current := s.get(key)
	if current.deleted {
		return 0
	}
	return s.forgetThreadLocked(key, max(current.lastActivity, time.Now().UnixMilli()))
}

// A deletion made at through (Unix ms): the messages up to then go, and the whole conversation when none is newer.
// Nothing when an earlier deletion already reaches that far. Call without the lock. Returns how
// many messages were dropped, and their ids when the conversation stays.
func (s *store) forgetThreadThrough(key, through int64) (count int, dropped []string, outcome forgotten) {
	s.mu.Lock()
	defer s.mu.Unlock()
	return s.forgetThreadThroughLocked(key, through, false)
}

func (s *store) forgetThreadThroughLocked(key, through int64, fromBackup bool) (count int, dropped []string, outcome forgotten) {
	current := s.threads[key]
	if current == nil || through <= current.deletedAt {
		return 0, nil, forgotNothing
	}
	if current.deleted {
		// Already gone; only how far back the deletion reaches moves.
		current.deletedAt = through
		return 0, nil, forgotCutoff
	}
	// At import the signed-in list can be newer than the backup even before its messages arrive.
	keepList := fromBackup && current.lastActivity > through
	var newest, oldLine *message
	for _, held := range s.messages[key] {
		if held.timestamp > through {
			if newest == nil || held.timestamp > newest.timestamp {
				newest = held
			}
		} else if keepList && current.snippet != "" && current.snippet == s.lineLocked(held) &&
			(oldLine == nil || held.timestamp > oldLine.timestamp) {
			oldLine = held
		}
	}
	// Facebook can date the list entry slightly after the message it describes.
	if newest == nil && (!keepList || oldLine != nil && current.lastActivity-oldLine.timestamp <= activityCatchUpSlack.Milliseconds()) {
		return s.forgetThreadLocked(key, through), nil, forgotWhole
	}
	current.deletedAt = through
	dropped = s.cutBefore(key, through)
	if len(dropped) == 0 {
		return 0, nil, forgotCutoff
	}
	// The list can already describe a message newer than any held here. Keep its line unless the cut took it.
	if newest != nil && (!keepList || oldLine != nil || current.snippet == "" ||
		current.lastActivity-newest.timestamp <= activityCatchUpSlack.Milliseconds()) {
		current.snippet = s.lineLocked(newest)
	} else if oldLine != nil {
		current.snippet = ""
	}
	if current.anchorAt <= through {
		current.anchorAt, current.anchorID = 0, ""
	}
	return len(dropped), dropped, forgotMessages
}

// The whole conversation, deleted at through (Unix ms). Call with the lock held. Returns how many messages were dropped.
func (s *store) forgetThreadLocked(key, through int64) int {
	thread := s.messages[key]
	current := s.get(key)
	for id, held := range thread {
		current.cutLocked(held, through)
		for _, item := range s.attached[id] {
			delete(s.media, item.id)
			delete(s.files, item.id)
		}
		delete(s.attached, id)
		delete(s.reactions, id)
	}
	delete(s.messages, key)
	s.staleLocked(key)
	current.deletedAt = max(current.deletedAt, through)
	current.deleted, current.joined = true, false
	current.snippet, current.lastActivity, current.readAt = "", 0, 0
	current.previewOutgoing = false
	current.folder = ""
	current.anchorAt, current.anchorID = 0, ""
	current.readBy = map[int64]int64{}
	s.forgetThreadReceipts(key)
	delete(s.fromStore, key)
	delete(s.pages, key)
	delete(s.rev, key)
	for pair := range s.shares {
		if pair.thread == key {
			delete(s.shares, pair)
		}
	}
	for otid, id := range s.sent {
		if thread[id] != nil {
			delete(s.sent, otid)
		}
	}
	return len(thread)
}

// Notes a message a deletion takes out of the conversation, and how far that deletion reached. Call with the lock held.
func (t *thread) cutLocked(held *message, through int64) {
	if !held.encrypted && !held.notice {
		t.cutOrdinary = max(t.cutOrdinary, through)
	}
}

// Everything written down for the conversation. Returns the number of stored messages removed.
func (m *messageStore) forgetThread(ctx context.Context, key int64) int64 {
	if m == nil {
		return 0
	}
	// What hangs off the messages first, found through them, then the messages themselves.
	for _, statement := range []string{
		`DELETE FROM encrypted_share WHERE message IN (SELECT id FROM encrypted_message WHERE thread = ?)`,
		`DELETE FROM encrypted_media WHERE thread = ?`,
		`DELETE FROM message_attachment WHERE thread = ?`,
		`DELETE FROM encrypted_reaction WHERE thread = ?`,
		`DELETE FROM deleted_message WHERE thread = ?`,
		`DELETE FROM early_unsend WHERE thread = ?`,
		forgetThreadWatermarks,
		forgetThreadWaiting,
	} {
		_, _ = m.db.ExecContext(ctx, statement, key)
	}
	removed := int64(0)
	if result, err := m.db.ExecContext(ctx, `DELETE FROM encrypted_message WHERE thread = ?`, key); err == nil {
		removed, _ = result.RowsAffected()
	} else {
		logf("a deleted conversation could not be removed from the store")
	}
	_, _ = m.db.ExecContext(ctx, `DELETE FROM archived_v3 WHERE thread = ?`, key)
	return removed
}
