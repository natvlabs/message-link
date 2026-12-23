package main

import (
	"bytes"
	"context"
	"encoding/json"
	"strings"
	"sync"
	"testing"
	"time"

	"go.mau.fi/whatsmeow/proto/waCommon"
	"go.mau.fi/whatsmeow/proto/waConsumerApplication"
	waTypes "go.mau.fi/whatsmeow/types"
	"go.mau.fi/whatsmeow/types/events"
	"google.golang.org/protobuf/proto"
)

// What the app is told, safe to read while a later try writes.
type toldApp struct {
	mu   sync.Mutex
	text bytes.Buffer
}

func (w *toldApp) Write(data []byte) (int, error) {
	w.mu.Lock()
	defer w.mu.Unlock()
	return w.text.Write(data)
}

func (w *toldApp) String() string {
	w.mu.Lock()
	defer w.mu.Unlock()
	return w.text.String()
}

func listeningAdapter(t *testing.T) (*adapter, *toldApp) {
	t.Helper()
	previous := forgetRetryDelay
	forgetRetryDelay = 10 * time.Millisecond
	t.Cleanup(func() { forgetRetryDelay = previous })
	a, told := authorAdapter(t), &toldApp{}
	a.out = &output{encoder: json.NewEncoder(told)}
	return a, told
}

func (a *adapter) execSynthetic(t *testing.T, statement string) {
	t.Helper()
	_, err := a.kept.db.ExecContext(context.Background(), statement)
	backupMust(t, err)
}

func eventually(t *testing.T, what string, done func() bool) {
	t.Helper()
	for deadline := time.Now().Add(5 * time.Second); !done(); time.Sleep(10 * time.Millisecond) {
		if time.Now().After(deadline) {
			t.Fatalf("never happened: %s", what)
		}
	}
}

func reactionTo(id string) *waConsumerApplication.ConsumerApplication {
	return syntheticContent(&waConsumerApplication.ConsumerApplication_Content{Content: &waConsumerApplication.ConsumerApplication_Content_ReactionMessage{
		ReactionMessage: &waConsumerApplication.ConsumerApplication_ReactionMessage{Key: &waCommon.MessageKey{ID: proto.String(id)}, Text: proto.String("ok")}}})
}

func shareFrom(t *testing.T, chat, sender, id string) *events.FBMessage {
	t.Helper()
	evt := armadilloEvent(t, retainedShareFixture(t))
	evt.Info = deliver(chat, sender, id, 2000, nil).Info
	return evt
}

// The store can hold a message memory has not got: a row the last start could not open. Somebody else's use of its id
// changes nothing in memory, tells the app nothing and leaves nothing in the store.
func TestAnIdOnlyTheStoreHoldsForAnotherIsNeverShown(t *testing.T) {
	assistant := "156025504001094"
	for name, arrive := range map[string]func(*adapter){
		"words":                      func(a *adapter) { a.applyEncrypted(deliver("100", "3", "m", 2000, wordsOf("forged"))) },
		"words in another chat":      func(a *adapter) { a.applyEncrypted(deliver("200", "2", "m", 2000, wordsOf("forged"))) },
		"a share":                    func(a *adapter) { a.applyEncrypted(shareFrom(t, "100", "3", "m")) },
		"the assistant's words":      func(a *adapter) { a.applyEncrypted(deliver("100", assistant, "m", 2000, wordsOf("forged"))) },
		"one that can't be read":     func(a *adapter) { a.placeUnreadable(100, deliver("100", "3", "m", 2000, nil).Info) },
		"an edit":                    func(a *adapter) { a.applyEncrypted(deliver("100", "3", "x", 2000, editOf("m", "forged"))) },
		"a reaction in another chat": func(a *adapter) { a.applyEncrypted(deliver("200", "3", "x", 2000, reactionTo("m"))) },
	} {
		t.Run(name, func(t *testing.T) {
			a, told := listeningAdapter(t)
			a.kept.remember(context.Background(), 100, "m", 2, "their words", "", 1000)
			a.execSynthetic(t, `UPDATE encrypted_message SET body = x'00ff00ff'`)
			a.restartSynthetic()
			if a.chats.copiesOf("m") != 0 {
				t.Fatal("the row was read back, so this tests nothing")
			}
			arrive(a)
			if copies := a.chats.copiesOf("m"); copies != 0 || len(a.chats.attached["m"]) != 0 || len(a.chats.reactions["m"]) != 0 {
				t.Errorf("memory took it: %d copies, %d files, %d reactions", copies, len(a.chats.attached["m"]), len(a.chats.reactions["m"]))
			}
			if told.String() != "" {
				t.Errorf("the app was told: %s", told)
			}
			var sender int64
			backupMust(t, a.kept.db.QueryRow(`SELECT sender FROM encrypted_message WHERE id = 'm' AND thread = 100 AND body = x'00ff00ff'`).Scan(&sender))
			for _, table := range hungOnAMessage {
				if rows := tableCount(t, a.kept, table); rows != 0 {
					t.Errorf("%s gained %d rows", table, rows)
				}
			}
			if sender != 2 {
				t.Errorf("the row is now %d's", sender)
			}
		})
	}
}

// Its author's own second delivery puts the message back.
func TestAnIdOnlyTheStoreHoldsComesBackFromItsAuthor(t *testing.T) {
	a, _ := listeningAdapter(t)
	a.kept.remember(context.Background(), 100, "m", 2, "their words", "", 1000)
	a.execSynthetic(t, `UPDATE encrypted_message SET body = x'00ff00ff'`)
	a.restartSynthetic()
	a.applyEncrypted(deliver("100", "2", "m", 1000, wordsOf("their words")))
	expectHeld(t, a, 100, "m", 2, "their words")
}

// A message comes once. When the store can't take it, it is shown all the same and written, with what hangs on it and
// any edit since, as soon as the store can.
func TestAMessageTheStoreCannotTakeIsShownAndKeptLater(t *testing.T) {
	a, told := listeningAdapter(t)
	a.execSynthetic(t, `CREATE TRIGGER refuse BEFORE INSERT ON encrypted_message BEGIN SELECT RAISE(ABORT, 'synthetic'); END`)
	a.applyEncrypted(shareFrom(t, "100", "2", "m"))
	a.applyEncrypted(deliver("100", "2", "gone", 2100, wordsOf("taken back")))
	if a.chats.copiesOf("m") != 1 || !strings.Contains(told.String(), `"m"`) {
		t.Fatalf("the message was not shown: %s", told)
	}
	for _, table := range hungOnAMessage {
		if rows := tableCount(t, a.kept, table); rows != 0 {
			t.Errorf("%s has %d rows of a message the store does not have", table, rows)
		}
	}
	a.applyEncrypted(deliver("100", "2", "x", 3000, editOf("m", "corrected")))
	a.applyEncrypted(deliver("100", "2", "y", 3100, unsendOf("gone")))
	a.execSynthetic(t, `DROP TRIGGER refuse`)
	eventually(t, "the message is kept", func() bool { return tableCount(t, a.kept, "encrypted_message") == 1 })
	eventually(t, "the edit is kept", func() bool {
		var at int64
		return a.kept.db.QueryRow(`SELECT edited_at FROM encrypted_message WHERE id = 'm'`).Scan(&at) == nil && at > 0
	})
	expectHeld(t, a, 100, "m", 2, "corrected")
	expectCopies(t, a, "gone", 0)
	if tableCount(t, a.kept, "encrypted_share") != 1 || tableCount(t, a.kept, "encrypted_media") != 1 {
		t.Error("the share was not kept with its message")
	}
}

// When the store cannot even say whose an id is, the message is shown, and taken away again once it says somebody else's.
func TestAMessageShownBeforeTheStoreAnswersIsWithdrawn(t *testing.T) {
	a, told := listeningAdapter(t)
	a.kept.remember(context.Background(), 100, "m", 2, "their words", "", 1000)
	a.execSynthetic(t, `ALTER TABLE encrypted_message RENAME TO away`)
	a.applyEncrypted(shareFrom(t, "100", "3", "m"))
	if a.chats.copiesOf("m") != 1 || !strings.Contains(told.String(), `"messages":{"100":["m"]}`) {
		t.Fatalf("the message was not shown: %s", told)
	}
	a.execSynthetic(t, `ALTER TABLE away RENAME TO encrypted_message`)
	eventually(t, "the app is told it is gone", func() bool { return strings.Contains(told.String(), `"deleted":{"100":["m"]}`) })
	a.state.Lock()
	defer a.state.Unlock()
	if a.chats.copiesOf("m") != 0 || len(a.chats.attached["m"]) != 0 || a.chats.revoked["m"] {
		t.Error("memory still has some of it, or took the id back from its author")
	}
	for _, table := range hungOnAMessage {
		if rows := tableCount(t, a.kept, table); rows != 0 {
			t.Errorf("%s gained %d rows", table, rows)
		}
	}
}

// A take-back that met its message but could not be settled in the store goes on waiting in memory too.
func TestATakeBackTheStoreCannotSettleGoesOnWaiting(t *testing.T) {
	a, _ := listeningAdapter(t)
	a.applyEncrypted(deliver("100", "2", "x", 1500, unsendOf("m")))
	a.execSynthetic(t, `CREATE TRIGGER refuse BEFORE DELETE ON early_unsend BEGIN SELECT RAISE(ABORT, 'synthetic'); END`)
	a.applyEncrypted(deliver("100", "2", "m", 1000, wordsOf("taken back")))
	if len(a.chats.early) != 1 || a.chats.revoked["m"] || a.chats.copiesOf("m") != 0 {
		t.Errorf("memory settled what the store did not: %d waiting", len(a.chats.early))
	}
	a.execSynthetic(t, `DROP TRIGGER refuse`)
	a.applyEncrypted(deliver("100", "2", "m", 1000, wordsOf("taken back")))
	if len(a.chats.early) != 0 || tableCount(t, a.kept, "early_unsend") != 0 {
		t.Error("the take-back was not settled by the next delivery")
	}
	expectCopies(t, a, "m", 0)
}

// A later try writes the message as it is by then, not the line that stood for it when the store failed.
func TestALaterTryWritesWhatTheMessageHasBecome(t *testing.T) {
	a, _ := listeningAdapter(t)
	// The later try is made below, once the words are here.
	forgetRetryDelay = time.Hour
	a.execSynthetic(t, `CREATE TRIGGER refuse BEFORE INSERT ON encrypted_message BEGIN SELECT RAISE(ABORT, 'synthetic'); END`)
	a.placeUnreadable(100, deliver("100", "2", "m", 1000, nil).Info)
	a.execSynthetic(t, `DROP TRIGGER refuse`)
	a.applyEncrypted(deliver("100", "2", "m", 1000, wordsOf("readable after all")))
	backupMust(t, a.keepArrivalLater(a.kept, author{100, 2}, arrival{id: "m", text: unreadableText, at: 1000}))
	expectHeld(t, a, 100, "m", 2, "readable after all")
}

// The write of a message shown before the store took it reads memory, then writes, under a.state. An edit or a take-back
// from here waits for both or comes before both. Between them, it would be undone at the next start.
func TestAChangeFromHereWaitsForALaterTry(t *testing.T) {
	for name, change := range map[string]struct {
		make func(*testing.T, *adapter, func())
		want func(*testing.T, *adapter)
	}{
		"an edit": {func(_ *testing.T, a *adapter, sent func()) {
			sent()
			a.editHeld(a.kept, author{100, 1}, "m", "corrected", 9000)
		}, func(t *testing.T, a *adapter) { expectHeld(t, a, 100, "m", 1, "corrected") }},
		"a take-back": {func(t *testing.T, a *adapter, sent func()) {
			a.revokeSend = func(context.Context, waTypes.JID, *waConsumerApplication.ConsumerApplication, string) error {
				sent()
				return nil
			}
			params, _ := json.Marshal(map[string]any{"chatId": "100", "messageId": "m", "everyone": true})
			if _, code := a.deleteMessage(context.Background(), request{Params: params}); code != "" {
				t.Errorf("the take-back was refused: %s", code)
			}
		}, func(t *testing.T, a *adapter) {
			expectCopies(t, a, "m", 0)
			// A row left behind would come back once the take-back's wait is over.
			if rows := tableCount(t, a.kept, "encrypted_message"); rows != 0 {
				t.Errorf("the store still has %d rows of it", rows)
			}
		}},
	} {
		t.Run(name, func(t *testing.T) {
			a, _ := listeningAdapter(t)
			a.chats.encryptedIdentity(100, 100, waTypes.MessengerServer)
			a.chats.hybrid[100] = 100
			a.chats.addEncrypted(100, "m", 1, "first", "", 1000)
			sent, done := make(chan struct{}), make(chan struct{})
			// A later try that has read memory and not yet written.
			a.state.Lock()
			go func() {
				defer close(done)
				change.make(t, a, func() { close(sent) })
			}()
			// The send itself waits for nothing.
			select {
			case <-sent:
			case <-time.After(5 * time.Second):
				a.state.Unlock()
				t.Fatal("the send waited for the later try")
			}
			select {
			case <-done:
			case <-time.After(300 * time.Millisecond):
			}
			err := a.keepArrival(context.Background(), a.kept, author{100, 1}, arrival{id: "m", text: "first", at: 1000})
			a.state.Unlock()
			backupMust(t, err)
			<-done
			change.want(t, a)
		})
	}
}

// A take-back's own later try takes its turn too.
func TestATakeBacksLaterTryTakesItsTurn(t *testing.T) {
	a, _ := listeningAdapter(t)
	a.kept.remember(context.Background(), 100, "m", 1, "first", "", 1000)
	a.execSynthetic(t, `CREATE TRIGGER refuse BEFORE DELETE ON encrypted_message BEGIN SELECT RAISE(ABORT, 'synthetic'); END`)
	a.state.Lock()
	a.unsendKept(a.kept, author{100, 1}, "m")
	a.execSynthetic(t, `DROP TRIGGER refuse`)
	time.Sleep(300 * time.Millisecond)
	early := tableCount(t, a.kept, "deleted_message")
	a.state.Unlock()
	if early != 0 {
		t.Error("it wrote in the middle of another change")
	}
	eventually(t, "the record is written", func() bool { return tableCount(t, a.kept, "deleted_message") == 1 })
}

// What is held outlives the encrypted connection: something of a closed one's that comes late is checked against the
// store and kept in it all the same.
func TestWhatComesAfterTheConnectionClosedIsCheckedAndKept(t *testing.T) {
	for name, late := range map[string]struct {
		text   string
		arrive func(a *adapter, sender string)
	}{
		"a line for one that can't be read": {unreadableText, func(a *adapter, sender string) { a.placeUnreadable(100, deliver("100", sender, "m", 2000, nil).Info) }},
		"words": {"late words", func(a *adapter, sender string) {
			a.applyEncrypted(deliver("100", sender, "m", 2000, wordsOf("late words")))
		}},
	} {
		t.Run(name, func(t *testing.T) {
			a, _ := listeningAdapter(t)
			a.crypto = nil
			late.arrive(a, "2")
			expectHeld(t, a, 100, "m", 2, late.text)
		})
		t.Run(name+", under another's id", func(t *testing.T) {
			a, told := listeningAdapter(t)
			a.kept.remember(context.Background(), 100, "m", 2, "their words", "", 1000)
			a.execSynthetic(t, `UPDATE encrypted_message SET body = x'00ff00ff'`)
			a.restartSynthetic()
			a.crypto = nil
			late.arrive(a, "3")
			if copies := a.chats.copiesOf("m"); copies != 0 || told.String() != "" {
				t.Errorf("it was shown: %d copies, the app told %q", copies, told)
			}
		})
	}
}
