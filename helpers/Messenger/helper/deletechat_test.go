package main

import (
	"bytes"
	"context"
	"fmt"
	"path/filepath"
	"strconv"
	"testing"
	"time"

	"go.mau.fi/mautrix-meta/pkg/messagix/socket"
	"go.mau.fi/mautrix-meta/pkg/messagix/table"
)

func TestConversationDeletionRequiresProviderConfirmation(t *testing.T) {
	if newStore().confirmedThreadDeletion(nil, 7) || newStore().confirmedThreadDeletion(&table.LSTable{}, 7) ||
		newStore().confirmedThreadDeletion(&table.LSTable{LSDeleteThread: []*table.LSDeleteThread{{ThreadKey: 8}}}, 7) {
		t.Fatal("an empty or unrelated acknowledgement cannot delete local history")
	}
	for name, rows := range map[string]*table.LSTable{
		"whole":            {LSDeleteThread: []*table.LSDeleteThread{{ThreadKey: 7}}},
		"for this account": {LSDeletePartialThread: []*table.LSDeletePartialThread{{ThreadKey: 7}}},
		"message request":  {LSDeleteMessageRequest: []*table.LSDeleteMessageRequest{{ThreadKey: 7}}},
	} {
		t.Run(name, func(t *testing.T) {
			if !newStore().confirmedThreadDeletion(rows, 7) {
				t.Fatal("the provider's matching deletion row must be accepted")
			}
		})
	}
	if newStore().confirmedThreadDeletion(&table.LSTable{
		LSDeletePartialThread:  []*table.LSDeletePartialThread{{ThreadKey: 7}},
		LSUpdateOrInsertThread: []*table.LSUpdateOrInsertThread{{ThreadKey: 7}},
	}, 7) {
		t.Fatal("a thread replaced in the same sync must not be confirmed as deleted")
	}
}

func TestConversationDeletionAcceptsSocketConfirmationAroundEmptyReply(t *testing.T) {
	a := newAdapter(nil)
	t.Cleanup(a.stop)

	confirmed, stopWatching := a.watchThreadDeletion(7)
	a.noteThreadDeletion(7)
	if !waitForThreadDeletion(context.Background(), confirmed, time.Second) {
		t.Fatal("a socket confirmation that arrived before the request reply was lost")
	}
	stopWatching()

	confirmed, stopWatching = a.watchThreadDeletion(7)
	go func() {
		time.Sleep(10 * time.Millisecond)
		a.noteThreadDeletion(7)
	}()
	if !waitForThreadDeletion(context.Background(), confirmed, time.Second) {
		t.Fatal("a socket confirmation that arrived after the request reply was not observed")
	}
	stopWatching()
}

func TestConversationDeletionDoesNotAcceptUnrelatedSocketEvent(t *testing.T) {
	a := newAdapter(nil)
	t.Cleanup(a.stop)
	confirmed, stopWatching := a.watchThreadDeletion(7)
	defer stopWatching()
	a.noteThreadDeletion(8)
	if waitForThreadDeletion(context.Background(), confirmed, 20*time.Millisecond) {
		t.Fatal("an unrelated conversation deletion confirmed this request")
	}
}

func TestConversationDeletionConfirmationMapsEncryptedAddress(t *testing.T) {
	a := newAdapter(nil)
	t.Cleanup(a.stop)
	a.chats.hybrid[555] = 7
	if !a.chats.confirmedThreadDeletion(&table.LSTable{
		LSDeletePartialThread: []*table.LSDeletePartialThread{{ThreadKey: 555}},
	}, 7) {
		t.Fatal("an authoritative deletion under the encrypted address did not confirm its canonical conversation")
	}
	if a.chats.confirmedThreadDeletion(&table.LSTable{
		LSDeletePartialThread:  []*table.LSDeletePartialThread{{ThreadKey: 555}},
		LSUpdateOrInsertThread: []*table.LSUpdateOrInsertThread{{ThreadKey: 7}},
	}, 7) {
		t.Fatal("a canonical replacement row did not supersede encrypted-address deletion")
	}
}

func TestProviderConversationDeletionRowsRemoveCanonicalConversation(t *testing.T) {
	for name, rows := range map[string]*table.LSTable{
		"whole":            {LSDeleteThread: []*table.LSDeleteThread{{ThreadKey: 7}}},
		"for this account": {LSDeletePartialThread: []*table.LSDeletePartialThread{{ThreadKey: 7}}},
		"message request":  {LSDeleteMessageRequest: []*table.LSDeleteMessageRequest{{ThreadKey: 7}}},
		"encrypted jid":    {LSDeletePartialThread: []*table.LSDeletePartialThread{{ThreadKey: 555}}},
		"duplicate forms": {
			LSDeleteThread:        []*table.LSDeleteThread{{ThreadKey: 7}},
			LSDeletePartialThread: []*table.LSDeletePartialThread{{ThreadKey: 7}},
		},
	} {
		t.Run(name, func(t *testing.T) {
			a, wire := noticeChat(t, 10)
			a.applyTable(context.Background(), rows)
			if _, visible := a.chats.chatByKey(7); visible || a.chats.messageCount(7) != 0 || !a.chats.threads[7].deleted {
				t.Fatal("authoritative provider deletion did not remove the conversation and its history")
			}
			if mapped, ok := a.chats.threadForJID(555); !ok || mapped != 7 {
				t.Fatal("conversation deletion discarded the encrypted identity mapping")
			}
			if bytes.Count(wire.Bytes(), []byte(`"chatsDeleted":["7"]`)) != 1 {
				t.Fatalf("app was not notified of conversation deletion: %s", wire.String())
			}
		})
	}
}

func TestReplacementBatchDoesNotDeleteConversation(t *testing.T) {
	a, _ := identityAdapter(t)
	a.applyTable(context.Background(), identityRows(false))
	a.applyTable(context.Background(), &table.LSTable{
		LSDeletePartialThread:  []*table.LSDeletePartialThread{{ThreadKey: 7}},
		LSUpdateOrInsertThread: []*table.LSUpdateOrInsertThread{{ThreadKey: 7, LastActivityTimestampMs: 200}},
	})
	if _, visible := a.chats.chatByKey(7); !visible || a.chats.messageCount(7) != 1 || a.chats.threads[7].deleted {
		t.Fatal("delete-then-replace sync batch hid a live conversation")
	}
}

// Deleting a conversation removes it and everything stored for it, and nothing belonging to any other conversation.
func TestForgettingAConversationWipesOnlyThatConversation(t *testing.T) {
	ctx := context.Background()
	kept, err := openMessageStore(ctx, filepath.Join(t.TempDir(), "messages.db"))
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { _ = kept.db.Close() })
	kept.remember(ctx, 7, "gone1", 2, "one", "", 100)
	kept.remember(ctx, 7, "gone2", 2, "two", "", 200)
	kept.remember(ctx, 8, "stays", 3, "other", "", 300)
	kept.rememberReaction(ctx, 7, "gone1", 2, "👍")

	s := newStore()
	s.get(7)
	s.get(8)
	s.messages[7] = map[string]*message{"gone1": {id: "gone1"}, "gone2": {id: "gone2"}}
	s.messages[8] = map[string]*message{"stays": {id: "stays"}}
	s.hybrid[555] = 7

	if dropped := s.forgetThread(7); dropped != 2 {
		t.Fatalf("dropped %d messages from memory", dropped)
	}
	if _, ok := s.chatByKey(7); ok || s.messages[7] != nil || s.hybrid[555] != 7 || !s.threads[7].deleted {
		t.Fatal("deleted history must disappear while hidden identity and pairing remain")
	}
	if _, ok := s.threads[8]; !ok || len(s.messages[8]) != 1 {
		t.Fatal("another conversation was touched")
	}
	if removed := kept.forgetThread(ctx, 7); removed != 2 {
		t.Fatalf("removed %d stored messages", removed)
	}
	var left, reactions int
	_ = kept.db.QueryRowContext(ctx, `SELECT COUNT(*) FROM encrypted_message`).Scan(&left)
	_ = kept.db.QueryRowContext(ctx, `SELECT COUNT(*) FROM encrypted_reaction WHERE thread = 7`).Scan(&reactions)
	if left != 1 || reactions != 0 {
		t.Fatalf("stored messages left=%d reactions left=%d", left, reactions)
	}
}

// A conversation deleted in the same page that read its card: login names no card of it, as nothing else of it goes out.
func TestDeletedConversationSendsNoCardAtLogin(t *testing.T) {
	a, _ := identityAdapter(t)
	a.applyTable(context.Background(), &table.LSTable{
		LSDeleteThenInsertThread: []*table.LSDeleteThenInsertThread{{ThreadKey: 9, ThreadType: table.MARKETPLACE, ThreadName: "Synthetic assistant",
			LastActivityTimestampMs: 2000}},
		LSInsertMessage: []*table.LSInsertMessage{{ThreadKey: 9, MessageId: "synthetic-question", SenderId: 42, TimestampMs: 2000}},
	})
	card := &table.LSTable{
		LSUpsertMessage: []*table.LSUpsertMessage{{ThreadKey: 9, MessageId: "synthetic-question", SenderId: 42, TimestampMs: 2000}},
		LSInsertXmaAttachment: []*table.LSInsertXmaAttachment{
			{ThreadKey: 9, MessageId: "synthetic-question", AttachmentFbid: "synthetic-card", XmaDataclass: syntheticTemplate(t, syntheticQuestion)},
		},
	}
	if a.applyTable(context.Background(), card).cardChanges() == nil {
		t.Fatal("the card was not read, so this proves nothing")
	}
	card.LSDeleteThread = []*table.LSDeleteThread{{ThreadKey: 9}}
	if cards := a.applyTable(context.Background(), card).cardChanges(); cards != nil {
		t.Fatalf("a deleted conversation's card went out at login: %+v", cards)
	}
}

// The same person in two conversations: the encrypted one, number 7 at address 555, and the ordinary one, whose number
// is the person's own id and so the same 555. Both hold a message.
func bothChats(t *testing.T) (*adapter, *bytes.Buffer) {
	t.Helper()
	a, wire := noticeChat(t, 10)
	a.applyTable(context.Background(), ordinaryRows())
	if len(a.chats.chats(0)) != 2 || a.chats.messageCount(555) != 1 {
		t.Fatal("the two conversations were not set up")
	}
	wire.Reset()
	return a, wire
}

func ordinaryRows() *table.LSTable {
	return &table.LSTable{
		LSDeleteThenInsertThread: []*table.LSDeleteThenInsertThread{{ThreadKey: 555, ThreadType: table.ONE_TO_ONE, LastActivityTimestampMs: noticeMs(5)}},
		LSUpsertMessage:          []*table.LSUpsertMessage{{ThreadKey: 555, MessageId: "ordinary", SenderId: 555, Text: "ordinary history", TimestampMs: noticeMs(5)}},
	}
}

// Facebook repeats the pairing on every connect.
func pairingAgain() *table.LSTable {
	return &table.LSTable{LSVerifyHybridThreadExists: []*table.LSVerifyHybridThreadExists{{ThreadKey: 7, ThreadJID: 555, ThreadType: table.ENCRYPTED_OVER_WA_ONE_TO_ONE}}}
}

func deletionRows(key int64) map[string]*table.LSTable {
	return map[string]*table.LSTable{
		"whole":            {LSDeleteThread: []*table.LSDeleteThread{{ThreadKey: key}}},
		"for this account": {LSDeletePartialThread: []*table.LSDeletePartialThread{{ThreadKey: key}}},
		"message request":  {LSDeleteMessageRequest: []*table.LSDeleteMessageRequest{{ThreadKey: key}}},
	}
}

// What is listed and how many messages each holds, in memory and stored.
func checkChats(t *testing.T, a *adapter, when string, want map[int64]int) {
	t.Helper()
	for _, key := range []int64{7, 555} {
		_, listed := a.chats.chatByKey(key)
		count, expected := want[key]
		if listed != expected || a.chats.messageCount(key) != count || storedMessages(t, a, key) != count {
			t.Fatalf("%s: conversation %d listed=%t holds %d, stored %d; want listed=%t with %d", when, key, listed,
				a.chats.messageCount(key), storedMessages(t, a, key), expected, count)
		}
	}
}

func TestDeletingTheOrdinaryConversationKeepsTheEncryptedOne(t *testing.T) {
	for name, rows := range deletionRows(555) {
		t.Run(name, func(t *testing.T) {
			a, wire := bothChats(t)
			for _, when := range []string{"reported", "reported again"} {
				a.applyTable(context.Background(), rows)
				checkChats(t, a, when, map[int64]int{7: 1})
			}
			if bytes.Contains(wire.Bytes(), []byte(`"chatsDeleted":["7"]`)) || !bytes.Contains(wire.Bytes(), []byte(`"chatsDeleted":["555"]`)) {
				t.Fatalf("clients were told of the wrong conversation: %s", wire.String())
			}
			restartIdentityAdapter(t, a)
			checkChats(t, a, "after a restart", map[int64]int{7: 1})
			a.applyTable(context.Background(), pairingAgain())
			a.applyTable(context.Background(), rows)
			checkChats(t, a, "reported after a restart", map[int64]int{7: 1})
		})
	}
}

func TestDeletingTheEncryptedConversationKeepsTheOrdinaryOne(t *testing.T) {
	for name, rows := range deletionRows(7) {
		t.Run(name, func(t *testing.T) {
			a, _ := bothChats(t)
			// Facebook describing the ordinary one in the same batch doesn't speak for the encrypted one.
			rows.LSUpdateOrInsertThread = []*table.LSUpdateOrInsertThread{{ThreadKey: 555, LastActivityTimestampMs: noticeMs(5)}}
			a.applyTable(context.Background(), rows)
			checkChats(t, a, "reported", map[int64]int{555: 1})
			// The encrypted one's deletion doesn't reach what the pairing would move into it.
			a.applyTable(context.Background(), pairingAgain())
			checkChats(t, a, "paired again", map[int64]int{555: 1})
			restartIdentityAdapter(t, a)
			a.applyTable(context.Background(), pairingAgain())
			checkChats(t, a, "paired again after a restart", map[int64]int{555: 1})
			a.applyEncrypted(encryptedEnvelope("new", time.Now().Add(time.Minute).UnixMilli(), false, false))
			a.applyTable(context.Background(), pairingAgain())
			checkChats(t, a, "written in again", map[int64]int{7: 1, 555: 1})
		})
	}
}

// The encrypted one was deleted before Facebook paired it, so the pairing itself is new.
func TestFirstPairingWithADeletedConversationKeepsTheOrdinaryOne(t *testing.T) {
	a, _ := identityAdapter(t)
	ctx := context.Background()
	a.applyTable(ctx, &table.LSTable{LSDeleteThenInsertThread: []*table.LSDeleteThenInsertThread{
		{ThreadKey: 7, ThreadType: table.ENCRYPTED_OVER_WA_ONE_TO_ONE, LastActivityTimestampMs: noticeMs(10)}}})
	a.applyTable(ctx, ordinaryRows())
	a.forgetChat(ctx, 7)
	a.applyTable(ctx, pairingAgain())
	checkChats(t, a, "paired", map[int64]int{555: 1})
	restartIdentityAdapter(t, a)
	checkChats(t, a, "after a restart", map[int64]int{555: 1})
}

// Once a pairing has moved the ordinary one's messages into the encrypted one, Facebook can still report the ordinary
// one deleted. The two are one here, so all of it stays; under the encrypted one's own number all of it goes.
func TestDeletingAnOrdinaryConversationThatWasJoinedKeepsTheHistory(t *testing.T) {
	for name, rows := range deletionRows(555) {
		t.Run(name, func(t *testing.T) {
			a, _ := bothChats(t)
			ctx := context.Background()
			a.applyTable(ctx, pairingAgain())
			checkChats(t, a, "joined", map[int64]int{7: 2})
			a.applyTable(ctx, rows)
			checkChats(t, a, "reported", map[int64]int{7: 2})
			restartIdentityAdapter(t, a)
			a.applyTable(ctx, rows)
			checkChats(t, a, "reported after a restart", map[int64]int{7: 2})
			a.applyTable(ctx, deletionRows(7)[name])
			checkChats(t, a, "the encrypted one reported", nil)
		})
	}
}

// Facebook has named the number without saying what kind of conversation it is.
func TestDeletionOfAConversationOfUnknownKindKeepsBoth(t *testing.T) {
	a, _ := noticeChat(t, 10)
	a.chats.get(555)
	a.applyTable(context.Background(), deletionRows(555)["whole"])
	if a.chats.messageCount(7) != 1 || a.chats.threads[7].deleted || a.chats.threads[555].deleted {
		t.Fatal("a deletion that could mean either conversation removed one")
	}
	// A row that describes the number in the same batch could be the encrypted one's replacement.
	rows := deletionRows(7)["whole"]
	rows.LSUpdateOrInsertThread = []*table.LSUpdateOrInsertThread{{ThreadKey: 555, LastActivityTimestampMs: noticeMs(10)}}
	a.applyTable(context.Background(), rows)
	if a.chats.messageCount(7) != 1 || a.chats.threads[7].deleted {
		t.Fatal("a conversation that may have been replaced was removed")
	}
}

// Facebook writes lines of its own into an encrypted conversation over the ordinary connection. They are no sign of
// an ordinary conversation, so a deletion under the address still removes it.
func TestFacebooksOwnLineDoesNotMakeADeletionAmbiguous(t *testing.T) {
	a, _ := noticeChat(t, 10)
	ctx := context.Background()
	a.applyTable(ctx, &table.LSTable{LSUpsertMessage: []*table.LSUpsertMessage{
		{ThreadKey: 7, MessageId: "line", SenderId: 555, Text: "A line of Facebook's", TimestampMs: noticeMs(11), IsAdminMessage: true}}})
	checkChats(t, a, "with the line", map[int64]int{7: 2})
	a.applyTable(ctx, deletionRows(555)["whole"])
	checkChats(t, a, "reported", nil)
}

// A conversation started here stands in under the person's address until Facebook names its real number. Deleted under
// either number it goes once, and its old messages stay gone.
func TestDeletingAStandInThatWasPaired(t *testing.T) {
	for _, number := range []int64{7, 555} {
		t.Run(strconv.FormatInt(number, 10), func(t *testing.T) {
			a, wire := identityAdapter(t)
			ctx := context.Background()
			a.chats.remember(555, "Test peer", "", "")
			a.changeIdentity(ctx, func() { a.chats.activateDirect(555, noticeMs(1)) })
			a.applyEncrypted(encryptedEnvelope("m10", noticeMs(10), false, false))
			a.applyTable(ctx, pairingAgain())
			checkChats(t, a, "paired", map[int64]int{7: 1})
			wire.Reset()
			a.applyTable(ctx, deletionRows(number)["whole"])
			checkChats(t, a, "reported", nil)
			if bytes.Count(wire.Bytes(), []byte(`"chatsDeleted"`)) != 1 {
				t.Fatalf("clients were not told exactly once: %s", wire.String())
			}
			restartIdentityAdapter(t, a)
			a.applyTable(ctx, pairingAgain())
			a.applyEncrypted(encryptedEnvelope("m10", noticeMs(10), false, false))
			checkChats(t, a, "delivered again", nil)
		})
	}
}

func TestDeleteIsConfirmedOnlyByItsOwnConversation(t *testing.T) {
	waited := deletionWait
	deletionWait = 10 * time.Millisecond
	t.Cleanup(func() { deletionWait = waited })
	for name, tc := range map[string]struct {
		asked, reported int64
		code            string
		left            map[int64]int
	}{
		"the ordinary one":                         {asked: 555, reported: 555, left: map[int64]int{7: 1}},
		"the encrypted one":                        {asked: 7, reported: 7, left: map[int64]int{555: 1}},
		"the ordinary one, the encrypted reported": {asked: 555, reported: 7, code: "delete_unconfirmed", left: map[int64]int{555: 1}},
		"the encrypted one, the ordinary reported": {asked: 7, reported: 555, code: "delete_unconfirmed", left: map[int64]int{7: 1}},
	} {
		for _, over := range []string{"reply", "socket"} {
			t.Run(name+", "+over, func(t *testing.T) {
				a, _ := bothChats(t)
				report := deletionRows(tc.reported)["for this account"]
				a.executeTasks = func(context.Context, ...socket.Task) (*table.LSTable, error) {
					if over == "reply" {
						return report, nil
					}
					a.applyTable(context.Background(), report)
					return &table.LSTable{}, nil
				}
				_, code := a.deleteChat(context.Background(), request{Params: []byte(fmt.Sprintf(`{"chatId":"%d"}`, tc.asked))})
				if code != tc.code {
					t.Fatalf("answered %q, want %q", code, tc.code)
				}
				checkChats(t, a, "asked", tc.left)
			})
		}
	}
}

// Facebook can repeat or first name the pairing in the same batch as the deletion, as after a reconnect. The encrypted
// one goes alone. The ordinary one's deletion can be Facebook replacing it with the encrypted one, so the two are joined
// and nothing written goes.
func TestDeletionInTheSameBatchAsThePairing(t *testing.T) {
	for _, gone := range []int64{7, 555} {
		for name, described := range map[string]bool{"": false, ", the other described": true} {
			for _, first := range []bool{false, true} {
				t.Run(fmt.Sprintf("%d%s, first pairing %t", gone, name, first), func(t *testing.T) {
					var a *adapter
					ctx := context.Background()
					if first {
						a, _ = identityAdapter(t)
						a.chats.remember(555, "Test peer", "", "")
						a.applyTable(ctx, &table.LSTable{
							LSAddParticipantIdToGroupThread: []*table.LSAddParticipantIdToGroupThread{{ThreadKey: 7, ContactId: 1}, {ThreadKey: 7, ContactId: 555}},
							LSDeleteThenInsertThread:        []*table.LSDeleteThenInsertThread{{ThreadKey: 7, ThreadType: table.ENCRYPTED_OVER_WA_ONE_TO_ONE, LastActivityTimestampMs: noticeMs(10)}},
							LSUpsertMessage:                 []*table.LSUpsertMessage{{ThreadKey: 7, MessageId: "m10", SenderId: 555, Text: "hello", TimestampMs: noticeMs(10)}}})
						a.applyTable(ctx, ordinaryRows())
					} else {
						a, _ = bothChats(t)
					}
					other := 562 - gone
					batch := func() *table.LSTable {
						rows := pairingAgain()
						if described && other == 555 {
							rows.LSDeleteThenInsertThread, rows.LSUpsertMessage = ordinaryRows().LSDeleteThenInsertThread, ordinaryRows().LSUpsertMessage
						} else if described {
							rows.LSUpdateOrInsertThread = []*table.LSUpdateOrInsertThread{{ThreadKey: 7, ThreadType: table.ENCRYPTED_OVER_WA_ONE_TO_ONE, LastActivityTimestampMs: noticeMs(10)}}
						}
						rows.LSDeleteThread = []*table.LSDeleteThread{{ThreadKey: gone}}
						return rows
					}
					want := map[int64]int{other: 1}
					if gone == 555 {
						want = map[int64]int{7: 2}
					}
					a.applyTable(ctx, batch())
					checkChats(t, a, "reported", want)
					a.applyTable(ctx, batch())
					checkChats(t, a, "reported again", want)
					restartIdentityAdapter(t, a)
					checkChats(t, a, "after a restart", want)
					a.applyTable(ctx, pairingAgain())
					checkChats(t, a, "paired after a restart", want)
				})
			}
		}
	}
}

// A conversation described again in the batch that reports it deleted was replaced, so the pairing joins the two.
func TestReplacementInTheSameBatchAsThePairingJoinsTheTwo(t *testing.T) {
	a, _ := bothChats(t)
	rows := pairingAgain()
	rows.LSDeleteThread = []*table.LSDeleteThread{{ThreadKey: 7}}
	rows.LSUpdateOrInsertThread = []*table.LSUpdateOrInsertThread{{ThreadKey: 7, ThreadType: table.ENCRYPTED_OVER_WA_ONE_TO_ONE, LastActivityTimestampMs: noticeMs(10)}}
	a.applyTable(context.Background(), rows)
	checkChats(t, a, "replaced", map[int64]int{7: 2})
}

// A chat started here that nobody has written in yet is the encrypted one, whatever number it is deleted under.
func TestDeletingAnEmptyStandInThatWasPaired(t *testing.T) {
	a, _ := identityAdapter(t)
	ctx := context.Background()
	a.chats.remember(555, "Test peer", "", "")
	a.changeIdentity(ctx, func() { a.chats.activateDirect(555, noticeMs(1)) })
	a.applyTable(ctx, pairingAgain())
	checkChats(t, a, "paired", map[int64]int{7: 0})
	a.applyTable(ctx, deletionRows(555)["whole"])
	checkChats(t, a, "reported", nil)
}

// Written to on the encrypted connection after the encrypted one was deleted, before its pairing is known: the message
// is held under the address until then, and belongs to the encrypted one.
func TestPairingMovesWhatCameAfterADeletion(t *testing.T) {
	a, _ := identityAdapter(t)
	ctx := context.Background()
	a.chats.remember(555, "Test peer", "", "")
	a.applyTable(ctx, &table.LSTable{LSDeleteThenInsertThread: []*table.LSDeleteThenInsertThread{
		{ThreadKey: 7, ThreadType: table.ENCRYPTED_OVER_WA_ONE_TO_ONE, LastActivityTimestampMs: noticeMs(10)}}})
	a.forgetChat(ctx, 7)
	a.applyEncrypted(encryptedEnvelope("new", time.Now().Add(time.Minute).UnixMilli(), false, false))
	checkChats(t, a, "written to", map[int64]int{555: 1})
	a.applyTable(ctx, pairingAgain())
	checkChats(t, a, "paired", map[int64]int{7: 1})
}

// A signed-in helper whose store can be backed up, holding both, each with a message.
func bothChatsForBackup(t *testing.T) *adapter {
	t.Helper()
	a, _ := backupAdapter(t, t.TempDir(), backupViewer)
	a.crypto = &encrypted{messages: a.kept}
	a.chats.remember(555, "Test peer", "", "")
	a.applyTable(context.Background(), pairingAgain())
	a.applyEncrypted(encryptedEnvelope("m10", noticeMs(10), false, false))
	a.applyTable(context.Background(), ordinaryRows())
	checkChats(t, a, "set up", map[int64]int{7: 1, 555: 1})
	return a
}

// A backup from before one of the two was deleted: its messages stay gone, and none appear in the other.
func TestBackupKeepsTheTwoConversationsApart(t *testing.T) {
	for _, paired := range []bool{false, true} {
		for _, gone := range []int64{7, 555} {
			t.Run(fmt.Sprintf("deleted %d, paired again %t", gone, paired), func(t *testing.T) {
				a := bothChatsForBackup(t)
				pages := exportAll(t, a)
				a.applyTable(context.Background(), deletionRows(gone)["whole"])
				if paired {
					a.applyTable(context.Background(), pairingAgain())
				}
				want := map[int64]int{562 - gone: 1}
				importAll(t, a, pages)
				checkChats(t, a, "restored", want)
				backupRelogin(a)
				checkChats(t, a, "after a restart", want)
			})
		}
	}
}

// A backup taken before the pairing was known holds the encrypted one's messages under the address. They still go to
// the encrypted one here, also beside an ordinary one.
func TestBackupFromBeforeThePairingGoesToTheEncryptedConversation(t *testing.T) {
	source, _ := backupAdapter(t, t.TempDir(), backupViewer)
	source.crypto = &encrypted{messages: source.kept}
	source.chats.remember(555, "Test peer", "", "")
	source.applyEncrypted(encryptedEnvelope("m9", noticeMs(9), false, false))
	checkChats(t, source, "in the backup", map[int64]int{555: 1})
	a := bothChatsForBackup(t)
	importAll(t, a, exportAll(t, source))
	checkChats(t, a, "restored", map[int64]int{7: 2, 555: 1})
}

// A line of Facebook's own, backed up under the address while a chat started there stood in for the encrypted one. The
// stand-in left behind once it is paired is no ordinary conversation, so the line goes to the encrypted one.
func TestBackupOfAStandInGoesToTheEncryptedConversation(t *testing.T) {
	ctx := context.Background()
	standIn := func() *adapter {
		a, _ := backupAdapter(t, t.TempDir(), backupViewer)
		a.crypto = &encrypted{messages: a.kept}
		a.chats.remember(555, "Test peer", "", "")
		a.changeIdentity(ctx, func() { a.chats.activateDirect(555, noticeMs(1)) })
		return a
	}
	source := standIn()
	source.applyTable(ctx, &table.LSTable{LSUpsertMessage: []*table.LSUpsertMessage{
		{ThreadKey: 555, MessageId: "line", SenderId: 555, Text: "A line of Facebook's", TimestampMs: noticeMs(11), IsAdminMessage: true}}})
	checkChats(t, source, "in the backup", map[int64]int{555: 1})
	a := standIn()
	a.applyTable(ctx, pairingAgain())
	checkChats(t, a, "paired", map[int64]int{7: 0})
	importAll(t, a, exportAll(t, source))
	checkChats(t, a, "restored", map[int64]int{7: 1})
}

// Facebook moves an ordinary conversation to a new encrypted one, naming the pairing and the old one's deletion together.
// What was written is kept here only, so it goes along.
func TestMovingAConversationToEncryptionKeepsItsHistory(t *testing.T) {
	a, _ := identityAdapter(t)
	ctx := context.Background()
	a.chats.remember(555, "Test peer", "", "")
	a.applyTable(ctx, ordinaryRows())
	rows := pairingAgain()
	rows.LSDeleteThread = []*table.LSDeleteThread{{ThreadKey: 555}}
	a.applyTable(ctx, rows)
	checkChats(t, a, "moved", map[int64]int{7: 1})
	restartIdentityAdapter(t, a)
	a.applyTable(ctx, rows)
	checkChats(t, a, "reported after a restart", map[int64]int{7: 1})
}

// The ordinary one held nothing but a line of Facebook's when the pairing joined the two, so no message says it was
// there. Its deletion still can't be told from the encrypted one's.
func TestDeletingAnOrdinaryConversationWithOnlyFacebooksLine(t *testing.T) {
	for _, restored := range []bool{false, true} {
		t.Run(fmt.Sprintf("restored from a backup %t", restored), func(t *testing.T) {
			ctx := context.Background()
			a := bothChatsForBackup(t)
			a.chats.messages[555]["ordinary"].notice = true
			a.applyTable(ctx, pairingAgain())
			checkChats(t, a, "joined", map[int64]int{7: 2})
			if restored {
				pages := exportAll(t, a)
				a, _ = backupAdapter(t, t.TempDir(), backupViewer)
				importAll(t, a, pages)
				a.chats.messages[7]["ordinary"].notice = true
			}
			a.applyTable(ctx, deletionRows(555)["whole"])
			checkChats(t, a, "reported", map[int64]int{7: 2})
			backupRelogin(a)
			a.chats.messages[7]["ordinary"].notice = true
			a.applyTable(ctx, deletionRows(555)["whole"])
			checkChats(t, a, "reported after a restart", map[int64]int{7: 2})
			// Started again after its own deletion, it holds nothing of the ordinary one.
			a.applyTable(ctx, deletionRows(7)["whole"])
			a.crypto = &encrypted{messages: a.kept}
			a.applyEncrypted(encryptedEnvelope("new", time.Now().Add(time.Minute).UnixMilli(), false, false))
			checkChats(t, a, "written in again", map[int64]int{7: 1})
			a.applyTable(ctx, deletionRows(555)["whole"])
			checkChats(t, a, "the new one reported", nil)
		})
	}
}

// A backup whose ordinary conversation is paired with the encrypted one here goes into that one, as a pairing would join
// them, so a deletion under the number can't be told apart here either.
func TestDeletionAfterABackupJoinedTheTwo(t *testing.T) {
	ctx := context.Background()
	source, _ := backupAdapter(t, t.TempDir(), backupViewer)
	source.chats.remember(555, "Test peer", "", "")
	rows := ordinaryRows()
	rows.LSUpsertMessage[0].IsAdminMessage = true
	source.applyTable(ctx, rows)
	a, _ := backupAdapter(t, t.TempDir(), backupViewer)
	a.crypto = &encrypted{messages: a.kept}
	a.chats.remember(555, "Test peer", "", "")
	a.applyTable(ctx, pairingAgain())
	a.applyEncrypted(encryptedEnvelope("m10", noticeMs(10), false, false))
	importAll(t, a, exportAll(t, source))
	checkChats(t, a, "restored", map[int64]int{7: 2})
	a.applyTable(ctx, deletionRows(555)["whole"])
	checkChats(t, a, "reported", map[int64]int{7: 2})
}

// A picture the pairing moved into the encrypted one belongs to it from then on, also in the store. Facebook starting the
// ordinary one anew and that being deleted leaves the picture alone.
func TestDeletingAnOrdinaryConversationKeepsAPictureThatWasMoved(t *testing.T) {
	a, _ := noticeChat(t, 10)
	ctx := context.Background()
	rows := ordinaryRows()
	rows.LSInsertBlobAttachment = []*table.LSInsertBlobAttachment{{ThreadKey: 555, MessageId: "ordinary", AttachmentFbid: "picture", Filename: "picture.jpg",
		AttachmentType: table.AttachmentTypeImage, AttachmentMimeType: "image/jpeg", PreviewUrl: "https://example.test/picture.jpg", PlayableUrl: "https://example.test/picture.jpg"}}
	a.applyTable(ctx, rows)
	a.applyTable(ctx, pairingAgain())
	again := ordinaryRows()
	again.LSUpsertMessage[0].MessageId, again.LSUpsertMessage[0].TimestampMs = "again", noticeMs(20)
	a.applyTable(ctx, again)
	a.applyTable(ctx, deletionRows(555)["whole"])
	checkChats(t, a, "reported", map[int64]int{7: 2})
	restartIdentityAdapter(t, a)
	if len(a.chats.attached["ordinary"]) != 1 {
		t.Fatalf("%d pictures are left on the message after a restart", len(a.chats.attached["ordinary"]))
	}
}

// A message taken back on the encrypted connection before the pairing was known is recorded under the address. Restored
// beside an ordinary conversation, the record stays the encrypted one's and outlives the ordinary one.
func TestBackupKeepsAMessageTakenBackGone(t *testing.T) {
	ctx := context.Background()
	source, _ := backupAdapter(t, t.TempDir(), backupViewer)
	source.crypto = &encrypted{messages: source.kept}
	source.chats.remember(555, "Test peer", "", "")
	source.applyEncrypted(encryptedEnvelope("m9", noticeMs(9), false, false))
	before := exportAll(t, source)
	source.kept.forget(ctx, 555, "m9")
	backupRelogin(source)
	a := bothChatsForBackup(t)
	importAll(t, a, exportAll(t, source))
	a.applyTable(ctx, deletionRows(555)["whole"])
	backupRelogin(a)
	importAll(t, a, before)
	checkChats(t, a, "restored", map[int64]int{7: 1})
}

// A backup of the two joined, restored where the encrypted one is held alone, or was deleted since. Deleted, it takes
// nothing back, so what is written in it afterwards can be deleted under either number.
func TestBackupOfJoinedConversations(t *testing.T) {
	ctx := context.Background()
	for _, alone := range []bool{false, true} {
		for _, deleted := range []bool{false, true} {
			t.Run(fmt.Sprintf("the ordinary one kept apart in it %t, deleted here %t", alone, deleted), func(t *testing.T) {
				source := bothChatsForBackup(t)
				source.chats.messages[555]["ordinary"].notice = true
				if _, err := source.kept.db.Exec("UPDATE encrypted_message SET notice = 1 WHERE id = 'ordinary'"); err != nil {
					t.Fatal(err)
				}
				if !alone {
					source.applyTable(ctx, pairingAgain())
				}
				a, _ := backupAdapter(t, t.TempDir(), backupViewer)
				a.crypto = &encrypted{messages: a.kept}
				a.chats.remember(555, "Test peer", "", "")
				a.applyTable(ctx, pairingAgain())
				a.applyEncrypted(encryptedEnvelope("m10", noticeMs(10), false, false))
				want := map[int64]int{7: 2}
				if deleted {
					a.applyTable(ctx, deletionRows(7)["whole"])
					a.applyEncrypted(encryptedEnvelope("new", time.Now().Add(time.Minute).UnixMilli(), false, false))
					want = map[int64]int{7: 1}
				}
				importAll(t, a, exportAll(t, source))
				checkChats(t, a, "restored", want)
				if deleted {
					want = nil
				}
				a.applyTable(ctx, deletionRows(555)["whole"])
				checkChats(t, a, "reported", want)
			})
		}
	}
}

// A backup from before the pairing holds only the encrypted one, under the address. Restored, there is still only one.
func TestDeletionAfterABackupFromBeforeThePairing(t *testing.T) {
	ctx := context.Background()
	source, _ := backupAdapter(t, t.TempDir(), backupViewer)
	source.crypto = &encrypted{messages: source.kept}
	source.chats.remember(555, "Test peer", "", "")
	source.applyEncrypted(encryptedEnvelope("m9", noticeMs(9), false, false))
	a, _ := backupAdapter(t, t.TempDir(), backupViewer)
	a.crypto = &encrypted{messages: a.kept}
	a.chats.remember(555, "Test peer", "", "")
	a.applyTable(ctx, pairingAgain())
	a.applyEncrypted(encryptedEnvelope("m10", noticeMs(10), false, false))
	importAll(t, a, exportAll(t, source))
	checkChats(t, a, "restored", map[int64]int{7: 2})
	a.applyTable(ctx, deletionRows(555)["whole"])
	checkChats(t, a, "reported", nil)
}

// Joined by an earlier version, which didn't note it: the ordinary messages in it still say so.
func TestDeletingAnOrdinaryConversationJoinedByAnEarlierVersion(t *testing.T) {
	a, _ := bothChats(t)
	ctx := context.Background()
	a.applyTable(ctx, pairingAgain())
	a.changeIdentity(ctx, func() { a.chats.threads[7].joined = false })
	restartIdentityAdapter(t, a)
	a.applyTable(ctx, deletionRows(555)["whole"])
	checkChats(t, a, "reported", map[int64]int{7: 2})
}

// Facebook can name one picture in two conversations. What is stored of it stays with the message that had it first, so
// deleting the other conversation leaves it alone.
func TestDeletingAConversationKeepsAPictureAnotherShares(t *testing.T) {
	a, _ := noticeChat(t, 10)
	ctx := context.Background()
	for _, rows := range []*table.LSTable{ordinaryRows(), {
		LSDeleteThenInsertThread: []*table.LSDeleteThenInsertThread{{ThreadKey: 900, ThreadName: "Another", ThreadType: table.GROUP_THREAD, LastActivityTimestampMs: noticeMs(6)}},
		LSUpsertMessage:          []*table.LSUpsertMessage{{ThreadKey: 900, MessageId: "other", SenderId: 555, Text: "the same one", TimestampMs: noticeMs(6)}},
	}} {
		message := rows.LSUpsertMessage[0]
		rows.LSInsertBlobAttachment = []*table.LSInsertBlobAttachment{{ThreadKey: message.ThreadKey, MessageId: message.MessageId, AttachmentFbid: "picture", Filename: "picture.jpg",
			AttachmentType: table.AttachmentTypeImage, AttachmentMimeType: "image/jpeg", PreviewUrl: "https://example.test/picture.jpg", PlayableUrl: "https://example.test/picture.jpg"}}
		a.applyTable(ctx, rows)
	}
	a.applyTable(ctx, deletionRows(900)["whole"])
	restartIdentityAdapter(t, a)
	if len(a.chats.attached["ordinary"]) != 1 {
		t.Fatalf("%d pictures are left on the first message", len(a.chats.attached["ordinary"]))
	}
}

// Once joined, nothing but its own deletion says otherwise: not a backup from before that, nor a pairing that only
// brings more of the encrypted one.
func TestJoinedConversationStaysJoined(t *testing.T) {
	ctx := context.Background()
	for name, later := range map[string]func(*adapter, [][]byte){
		"an earlier backup": func(a *adapter, pages [][]byte) { importAll(t, a, pages) },
		"another pairing": func(a *adapter, _ [][]byte) {
			a.changeIdentity(ctx, func() { delete(a.chats.hybrid, 555) })
			a.applyEncrypted(encryptedEnvelope("m11", noticeMs(11), false, false))
			a.applyTable(ctx, pairingAgain())
		},
	} {
		t.Run(name, func(t *testing.T) {
			source, _ := backupAdapter(t, t.TempDir(), backupViewer)
			source.crypto = &encrypted{messages: source.kept}
			source.chats.remember(555, "Test peer", "", "")
			source.applyTable(ctx, pairingAgain())
			source.applyEncrypted(encryptedEnvelope("m11", noticeMs(11), false, false))
			a := bothChatsForBackup(t)
			a.chats.messages[555]["ordinary"].notice = true
			a.applyTable(ctx, pairingAgain())
			later(a, exportAll(t, source))
			checkChats(t, a, "joined", map[int64]int{7: 3})
			a.applyTable(ctx, deletionRows(555)["whole"])
			checkChats(t, a, "reported", map[int64]int{7: 3})
		})
	}
}
