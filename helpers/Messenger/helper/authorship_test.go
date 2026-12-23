package main

import (
	"context"
	"encoding/json"
	"io"
	"path/filepath"
	"strconv"
	"testing"
	"time"

	"go.mau.fi/mautrix-meta/pkg/messagix/table"
	"go.mau.fi/whatsmeow/proto/waCommon"
	"go.mau.fi/whatsmeow/proto/waConsumerApplication"
	waTypes "go.mau.fi/whatsmeow/types"
	"go.mau.fi/whatsmeow/types/events"
	"google.golang.org/protobuf/proto"
)

// Invented people: 1 is this account, 2 and 3 are others. 100 is a group with everyone in it, 200 another conversation.

func deliver(chat, sender, id string, at int64, app *waConsumerApplication.ConsumerApplication) *events.FBMessage {
	evt := &events.FBMessage{Message: app}
	evt.Info.ID = id
	evt.Info.Chat = waTypes.NewJID(chat, waTypes.GroupServer)
	evt.Info.Sender = waTypes.NewJID(sender, waTypes.MessengerServer)
	evt.Info.IsFromMe = sender == "1"
	evt.Info.Timestamp = time.UnixMilli(at)
	return evt
}

func syntheticContent(content *waConsumerApplication.ConsumerApplication_Content) *waConsumerApplication.ConsumerApplication {
	return &waConsumerApplication.ConsumerApplication{Payload: &waConsumerApplication.ConsumerApplication_Payload{
		Payload: &waConsumerApplication.ConsumerApplication_Payload_Content{Content: content}}}
}

func wordsOf(text string) *waConsumerApplication.ConsumerApplication {
	return syntheticContent(&waConsumerApplication.ConsumerApplication_Content{Content: &waConsumerApplication.ConsumerApplication_Content_MessageText{
		MessageText: &waCommon.MessageText{Text: proto.String(text)}}})
}

func editOf(id, text string) *waConsumerApplication.ConsumerApplication {
	return syntheticContent(&waConsumerApplication.ConsumerApplication_Content{Content: &waConsumerApplication.ConsumerApplication_Content_EditMessage{
		EditMessage: &waConsumerApplication.ConsumerApplication_EditMessage{Key: &waCommon.MessageKey{ID: proto.String(id)},
			Message: &waCommon.MessageText{Text: proto.String(text)}, TimestampMS: proto.Int64(9000)}}})
}

func unsendOf(id string) *waConsumerApplication.ConsumerApplication {
	return &waConsumerApplication.ConsumerApplication{Payload: &waConsumerApplication.ConsumerApplication_Payload{
		Payload: &waConsumerApplication.ConsumerApplication_Payload_ApplicationData{ApplicationData: &waConsumerApplication.ConsumerApplication_ApplicationData{
			ApplicationContent: &waConsumerApplication.ConsumerApplication_ApplicationData_Revoke{
				Revoke: &waConsumerApplication.ConsumerApplication_RevokeMessage{Key: &waCommon.MessageKey{ID: proto.String(id)}}}}}}}
}

func authorAdapter(t *testing.T) *adapter {
	t.Helper()
	kept, err := openMessageStore(context.Background(), filepath.Join(t.TempDir(), "synthetic.db"))
	if err != nil {
		t.Fatal(err)
	}
	a := newAdapter(&output{encoder: json.NewEncoder(io.Discard)})
	t.Cleanup(func() { a.stop(); _ = kept.db.Close() })
	a.kept = kept
	a.crypto = &encrypted{messages: kept}
	a.chats.setSelf(1)
	return a
}

// The conversations as this run holds them, and as the next start would read them back.
func (a *adapter) heldNowAndAfterRestart() map[string]*store {
	again := newStore()
	again.setSelf(1)
	a.kept.restore(context.Background(), again)
	return map[string]*store{"now": a.chats, "after a restart": again}
}

func expectHeld(t *testing.T, a *adapter, key int64, id string, sender int64, text string) {
	t.Helper()
	for when, s := range a.heldNowAndAfterRestart() {
		by, words, _, _, ok := s.rawMessage(key, id)
		if !ok || by != sender || words != text {
			t.Errorf("%s: %s in %d is held=%v from %d reading %q, want %q from %d", when, id, key, ok, by, words, text, sender)
		}
	}
}

func expectGone(t *testing.T, a *adapter, key int64, id string) {
	t.Helper()
	for when, s := range a.heldNowAndAfterRestart() {
		if s.holdsMessage(key, id) {
			t.Errorf("%s: %s is still in %d", when, id, key)
		}
	}
}

// Nobody but its author can reword, take back or replace a message, from its own conversation or another.
func TestOnlyTheAuthorChangesAnEncryptedMessage(t *testing.T) {
	for _, tc := range []struct {
		name, chat, id string
		app            *waConsumerApplication.ConsumerApplication
	}{
		{"edits another's", "100", "x", editOf("theirs", "forged")},
		{"edits the user's", "100", "x", editOf("own", "forged")},
		{"edits from another conversation", "200", "x", editOf("theirs", "forged")},
		{"takes back another's", "100", "x", unsendOf("theirs")},
		{"takes back the user's", "100", "x", unsendOf("own")},
		{"takes back from another conversation", "200", "x", unsendOf("theirs")},
		{"reuses another's id", "100", "theirs", wordsOf("forged")},
		{"reuses the user's id", "100", "own", wordsOf("forged")},
		{"reuses an id from another conversation", "200", "theirs", wordsOf("forged")},
	} {
		t.Run(tc.name, func(t *testing.T) {
			a := authorAdapter(t)
			a.applyEncrypted(deliver("100", "2", "theirs", 1000, wordsOf("their words")))
			a.applyEncrypted(deliver("100", "1", "own", 2000, wordsOf("my words")))
			a.applyEncrypted(deliver(tc.chat, "3", tc.id, 5000, tc.app))
			expectHeld(t, a, 100, "theirs", 2, "their words")
			expectHeld(t, a, 100, "own", 1, "my words")
			expectGone(t, a, 200, "theirs")
		})
	}
}

// Its author can, this account from another of its devices included.
func TestTheAuthorChangesTheirEncryptedMessage(t *testing.T) {
	for sender, number := range map[string]int64{"1": 1, "2": 2} {
		a := authorAdapter(t)
		a.applyEncrypted(deliver("100", sender, "m", 1000, wordsOf("first")))
		a.applyEncrypted(deliver("100", sender, "x", 2000, editOf("m", "corrected")))
		expectHeld(t, a, 100, "m", number, "corrected")
		a.applyEncrypted(deliver("100", sender, "y", 3000, unsendOf("m")))
		expectGone(t, a, 100, "m")
		a.applyEncrypted(deliver("100", sender, "m", 1000, wordsOf("first")))
		expectGone(t, a, 100, "m")
	}
}

// A change still being read as the encrypted connection closes is kept as well as shown: it came once, and won't again.
func TestTheAuthorsChangeIsKeptAsTheConnectionCloses(t *testing.T) {
	a := authorAdapter(t)
	a.applyEncrypted(deliver("100", "2", "m", 1000, wordsOf("first")))
	a.applyEncrypted(deliver("100", "2", "n", 1100, wordsOf("second")))
	a.crypto = nil
	a.applyEncrypted(deliver("100", "2", "x", 2000, editOf("m", "corrected")))
	a.applyEncrypted(deliver("100", "2", "y", 3000, unsendOf("n")))
	expectHeld(t, a, 100, "m", 2, "corrected")
	expectGone(t, a, 100, "n")
}

func (a *adapter) pairSynthetic(jid, key int64) {
	a.keepMessages(context.Background(), a.chats.apply(&table.LSTable{LSVerifyHybridThreadExists: []*table.LSVerifyHybridThreadExists{
		{ThreadJID: jid, ThreadKey: key, ThreadType: table.ENCRYPTED_OVER_WA_GROUP, IsGroupThread: true}}}))
}

// A conversation first held under its encrypted number is the same one once Facebook names its thread.
func TestTheAuthorKeepsTheirMessageAcrossAPairing(t *testing.T) {
	a := authorAdapter(t)
	a.applyEncrypted(deliver("100", "2", "m", 1000, wordsOf("first")))
	a.applyEncrypted(deliver("100", "2", "n", 1100, wordsOf("second")))
	a.pairSynthetic(100, 700)
	a.applyEncrypted(deliver("100", "3", "w", 1500, editOf("m", "forged")))
	a.applyEncrypted(deliver("100", "3", "x", 1600, unsendOf("n")))
	expectHeld(t, a, 700, "m", 2, "first")
	expectHeld(t, a, 700, "n", 2, "second")
	a.applyEncrypted(deliver("100", "2", "y", 2000, editOf("m", "corrected")))
	a.applyEncrypted(deliver("100", "2", "z", 3000, unsendOf("n")))
	expectHeld(t, a, 700, "m", 2, "corrected")
	expectGone(t, a, 700, "n")
	expectGone(t, a, 100, "n")
}

// A row an earlier build left under the encrypted number, with its pairing already known, is still its author's.
func TestAKeptRowUnderTheEncryptedNumberIsStillItsAuthors(t *testing.T) {
	ctx := context.Background()
	a := authorAdapter(t)
	a.pairSynthetic(100, 700)
	for _, id := range []string{"m", "n", "again"} {
		a.kept.remember(ctx, 100, id, 2, "first", "", 1000)
	}
	a.chats = newStore()
	a.chats.setSelf(1)
	a.kept.restore(ctx, a.chats)
	a.applyEncrypted(deliver("100", "2", "x", 2000, editOf("m", "corrected")))
	a.applyEncrypted(deliver("100", "2", "y", 3000, unsendOf("n")))
	expectHeld(t, a, 100, "m", 2, "corrected")
	expectGone(t, a, 100, "n")
	// Delivered again it is still one message, now where its pairing says, and one take-back removes it.
	a.applyEncrypted(deliver("100", "2", "again", 1000, wordsOf("first")))
	expectCopies(t, a, "again", 1)
	expectHeld(t, a, 700, "again", 2, "first")
	a.applyEncrypted(deliver("100", "2", "z", 3000, unsendOf("again")))
	expectCopies(t, a, "again", 0)
}

// A second delivery that can't be read does not cover the message, wherever it is held.
func TestAnUnreadableDeliveryLeavesAKeptRowUnderTheEncryptedNumber(t *testing.T) {
	a := authorAdapter(t)
	a.pairSynthetic(100, 700)
	a.kept.remember(context.Background(), 100, "m", 2, "first", "", 1000)
	a.restartSynthetic()
	a.placeUnreadable(100, deliver("100", "2", "m", 1000, nil).Info)
	expectCopies(t, a, "m", 1)
	expectHeld(t, a, 100, "m", 2, "first")
}

// A take-back can overtake its message. The author's still wins, a restart or a pairing in between included, and
// somebody else's neither hides the message nor stands in the way of the author's.
func TestATakeBackBeforeItsMessage(t *testing.T) {
	restart := func(a *adapter) {
		a.chats = newStore()
		a.chats.setSelf(1)
		a.kept.restore(context.Background(), a.chats)
	}
	for name, between := range map[string]func(*adapter) int64{
		"at once":         func(*adapter) int64 { return 100 },
		"after a restart": func(a *adapter) int64 { restart(a); return 100 },
		"after a pairing": func(a *adapter) int64 { a.pairSynthetic(100, 700); restart(a); return 700 },
	} {
		t.Run(name, func(t *testing.T) {
			a := authorAdapter(t)
			a.applyEncrypted(deliver("100", "2", "other", 900, wordsOf("hello")))
			a.applyEncrypted(deliver("100", "3", "x", 1500, unsendOf("shown")))
			a.applyEncrypted(deliver("200", "2", "x2", 1500, unsendOf("shown")))
			a.applyEncrypted(deliver("100", "3", "x3", 1500, unsendOf("gone")))
			a.applyEncrypted(deliver("100", "2", "y", 1600, unsendOf("gone")))
			key := between(a)
			a.applyEncrypted(deliver("100", "2", "shown", 1000, wordsOf("their words")))
			a.applyEncrypted(deliver("100", "2", "gone", 1100, wordsOf("taken back")))
			expectHeld(t, a, key, "shown", 2, "their words")
			expectGone(t, a, key, "gone")
		})
	}
}

// A deletion record from a released version names no sender and still keeps its message out, whoever sent it.
func TestAReleasedDeletionRecordStillStands(t *testing.T) {
	ctx := context.Background()
	a := authorAdapter(t)
	if _, err := a.kept.db.ExecContext(ctx, `INSERT INTO deleted_message (id, thread, at) VALUES ('m', 100, 1)`); err != nil {
		t.Fatal(err)
	}
	a.chats = newStore()
	a.chats.setSelf(1)
	a.kept.restore(ctx, a.chats)
	a.applyEncrypted(deliver("100", "2", "m", 1000, wordsOf("back again")))
	expectGone(t, a, 100, "m")
}

// The rule in memory and the rule in the kept store answer alike.
func TestTheAuthorRuleIsTheSameInMemoryAndOnDisk(t *testing.T) {
	ctx := context.Background()
	a := authorAdapter(t)
	a.pairSynthetic(100, 700)
	allowed := 0
	for _, held := range []author{{100, 2}, {700, 2}, {200, 2}, {700, 0}} {
		if _, err := a.kept.db.ExecContext(ctx, `DELETE FROM encrypted_message`); err != nil {
			t.Fatal(err)
		}
		a.kept.remember(ctx, held.thread, "m", held.sender, "first", "", 1000)
		for _, by := range []author{{100, 2}, {700, 2}, {200, 2}, {300, 2}, {700, 3}, {100, 3}, {700, 0}} {
			var count int
			if err := a.kept.db.QueryRowContext(ctx, `SELECT COUNT(*) FROM encrypted_message WHERE id = 'm' AND `+authored("?", "?"),
				by.sender, by.thread, by.thread).Scan(&count); err != nil {
				t.Fatal(err)
			}
			want := by.mayChange(held, a.chats.hybrid)
			if (count == 1) != want {
				t.Errorf("%v on a message of %v: memory says %v, the store %v", by, held, want, count == 1)
			}
			if want {
				allowed++
			}
		}
	}
	if allowed != 5 {
		t.Errorf("%d pairs were allowed, want 5", allowed)
	}
}

// The mark a sender can put on a take-back, saying a group admin made it, gives them nothing.
func TestAnAdminMarkDoesNotTakeBackAnothersMessage(t *testing.T) {
	a := authorAdapter(t)
	a.applyEncrypted(deliver("100", "2", "m", 1000, wordsOf("their words")))
	forged := deliver("100", "3", "x", 2000, unsendOf("m"))
	forged.Info.Edit = waTypes.EditAttributeAdminRevoke
	a.applyEncrypted(forged)
	expectHeld(t, a, 100, "m", 2, "their words")
}

// An attachment's id is its message's with a colon, so a message may not bring a colon of its own.
func TestAMessageIdCannotNameAnotherMessagesAttachment(t *testing.T) {
	a := authorAdapter(t)
	a.applyEncrypted(deliver("100", "2", "m", 1000, wordsOf("their words")))
	a.applyEncrypted(deliver("100", "3", "m:share:card", 2000, wordsOf("forged")))
	expectGone(t, a, 100, "m:share:card")
}

// How many copies of a message there are, in every conversation.
func (s *store) copiesOf(id string) int {
	s.mu.Lock()
	defer s.mu.Unlock()
	count := 0
	for _, thread := range s.messages {
		if thread[id] != nil {
			count++
		}
	}
	return count
}

func expectCopies(t *testing.T, a *adapter, id string, want int) {
	t.Helper()
	for when, s := range a.heldNowAndAfterRestart() {
		if got := s.copiesOf(id); got != want {
			t.Errorf("%s: %d copies of %s, want %d", when, got, id, want)
		}
	}
}

func (a *adapter) restartSynthetic() {
	a.chats = newStore()
	a.chats.setSelf(1)
	a.kept.restore(context.Background(), a.chats)
}

// One sender can take back the same id in two conversations before either message comes. Each counts in its own.
func TestEarlyTakeBacksInTwoConversationsBothCount(t *testing.T) {
	for _, restart := range []bool{false, true} {
		a := authorAdapter(t)
		a.applyEncrypted(deliver("100", "2", "x", 1500, unsendOf("m")))
		a.applyEncrypted(deliver("200", "2", "y", 1600, unsendOf("m")))
		if restart {
			a.restartSynthetic()
		}
		a.applyEncrypted(deliver("100", "2", "m", 1000, wordsOf("taken back")))
		expectCopies(t, a, "m", 0)
	}
}

// A take-back that has met its message waits no longer: the author's becomes an ordinary deletion record, which a
// second delivery meets, and anybody else's is dropped.
func TestAnEarlyTakeBackIsSettledByItsMessage(t *testing.T) {
	a := authorAdapter(t)
	a.applyEncrypted(deliver("100", "3", "x1", 1500, unsendOf("shown")))
	a.applyEncrypted(deliver("100", "3", "x2", 1500, unsendOf("gone")))
	a.applyEncrypted(deliver("100", "2", "x3", 1500, unsendOf("gone")))
	if waiting := tableCount(t, a.kept, "early_unsend"); waiting != 3 {
		t.Fatalf("%d take-backs wait, want 3", waiting)
	}
	a.applyEncrypted(deliver("100", "2", "shown", 1000, wordsOf("their words")))
	a.applyEncrypted(deliver("100", "2", "gone", 1100, wordsOf("taken back")))
	if waiting := tableCount(t, a.kept, "early_unsend"); waiting != 0 || len(a.chats.early) != 0 {
		t.Errorf("%d take-backs still wait in the store and %d in memory", waiting, len(a.chats.early))
	}
	if recorded := tableCount(t, a.kept, "deleted_message"); recorded != 1 {
		t.Errorf("%d deletion records, want 1", recorded)
	}
	a.restartSynthetic()
	a.applyEncrypted(deliver("100", "2", "gone", 1100, wordsOf("taken back")))
	expectHeld(t, a, 100, "shown", 2, "their words")
	expectCopies(t, a, "gone", 0)
}

// The same take-back noted under both of a conversation's numbers is one once they are paired.
func TestEarlyTakeBacksMergeWhenPaired(t *testing.T) {
	a := authorAdapter(t)
	a.applyEncrypted(deliver("100", "2", "x", 1500, unsendOf("m")))
	a.applyEncrypted(deliver("700", "2", "y", 1600, unsendOf("m")))
	a.pairSynthetic(100, 700)
	if waiting := tableCount(t, a.kept, "early_unsend"); waiting != 1 {
		t.Errorf("%d take-backs wait after the pairing, want 1", waiting)
	}
	a.restartSynthetic()
	a.applyEncrypted(deliver("100", "2", "m", 1000, wordsOf("taken back")))
	expectCopies(t, a, "m", 0)
}

// Take-backs whose message never comes are given up like waiting receipts, by age and by number.
func TestEarlyTakeBacksAreGivenUp(t *testing.T) {
	ctx := context.Background()
	original := receiptClock
	t.Cleanup(func() { receiptClock = original })
	now := original()
	receiptClock = func() int64 { return now }
	a := authorAdapter(t)
	a.applyEncrypted(deliver("100", "2", "x", 1500, unsendOf("old")))
	now += waitingReceiptAge - 1
	a.restartSynthetic()
	if len(a.chats.early) != 1 {
		t.Fatal("a take-back was given up before its time")
	}
	now += 2
	a.restartSynthetic()
	if waiting := tableCount(t, a.kept, "early_unsend"); waiting != 0 || len(a.chats.early) != 0 {
		t.Errorf("%d old take-backs are still kept and %d remembered", waiting, len(a.chats.early))
	}
	tx, err := a.kept.db.BeginTx(ctx, nil)
	backupMust(t, err)
	for index := range maxWaitingReceipts {
		_, err := tx.ExecContext(ctx, `INSERT INTO early_unsend (message, sender, thread, at) VALUES (?, 3, 100, ?)`, strconv.Itoa(index), now+int64(index))
		backupMust(t, err)
	}
	backupMust(t, tx.Commit())
	a.restartSynthetic()
	now += maxWaitingReceipts
	a.applyEncrypted(deliver("100", "2", "y", 1500, unsendOf("newest")))
	if waiting := tableCount(t, a.kept, "early_unsend"); waiting != maxWaitingReceipts || len(a.chats.early) != maxWaitingReceipts {
		t.Errorf("%d take-backs are kept and %d remembered, want %d", waiting, len(a.chats.early), maxWaitingReceipts)
	}
	a.applyEncrypted(deliver("100", "2", "newest", 1000, wordsOf("taken back")))
	expectCopies(t, a, "newest", 0)
}

// A message the kept store refuses, held there though memory has not got it, leaves nothing hung on the one it holds.
func TestWhatTheStoreRefusesHangsNothingOnAnothersMessage(t *testing.T) {
	a := authorAdapter(t)
	a.kept.remember(context.Background(), 100, "m", 2, "their words", "", 1000)
	forged := armadilloEvent(t, retainedShareFixture(t))
	forged.Info = deliver("100", "3", "m", 2000, nil).Info
	a.applyEncrypted(forged)
	for _, name := range hungOnAMessage {
		if rows := tableCount(t, a.kept, name); rows != 0 {
			t.Errorf("%s gained %d rows", name, rows)
		}
	}
}
