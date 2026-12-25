package main

import (
	"context"
	"encoding/json"
	"testing"

	"go.mau.fi/mautrix-meta/pkg/messagix/socket"
	"go.mau.fi/mautrix-meta/pkg/messagix/table"
	waTypes "go.mau.fi/whatsmeow/types"
)

func editableStore() *store {
	s := newStore()
	s.self = 1
	s.messages[7] = map[string]*message{
		"a": {id: "a", sender: 1, text: "first", timestamp: 100},
		"b": {id: "b", sender: 2, text: "theirs", timestamp: 200},
	}
	current := s.get(7)
	current.lastActivity = 200
	current.snippet = "theirs"
	return s
}

func TestEditChangesTheWordsAndSaysWhatToRedraw(t *testing.T) {
	s := editableStore()
	touched := s.applyEdit(author{7, 1}, "a", "corrected", 300)
	if s.messages[7]["a"].text != "corrected" || s.messages[7]["a"].editedAt != 300 {
		t.Fatalf("the message reads %q edited=%d", s.messages[7]["a"].text, s.messages[7]["a"].editedAt)
	}
	if len(touched.Messages["7"]) != 1 {
		t.Fatalf("the edit asked to redraw %+v", touched)
	}
	// The same edit arriving again — Facebook repeats itself — is not a change and must not redraw the conversation.
	if again := s.applyEdit(author{7, 1}, "a", "corrected", 300); !again.empty() {
		t.Fatalf("a repeated edit redrew %+v", again)
	}
	// An edit for a message this build has never seen invents nothing.
	if unknown := s.applyEdit(author{7, 1}, "missing", "text", 400); !unknown.empty() {
		t.Fatalf("an unknown message was edited into existence: %+v", unknown)
	}
	// Correcting the newest message corrects what the conversation list shows for it.
	s.applyEdit(author{7, 2}, "b", "theirs, corrected", 500)
	if s.threads[7].snippet != "theirs, corrected" {
		t.Fatalf("the list still says %q", s.threads[7].snippet)
	}
}

// A conversation that turned read-only refuses an edit before anything is asked of Facebook, even while the app still lists it as writable.
func TestEditInAReadOnlyConversationIsRefused(t *testing.T) {
	s := editableStore()
	s.threads[7].cannotReply = true
	a := &adapter{chats: s}
	if _, refusal := a.editMessage(context.Background(), request{Params: json.RawMessage(`{"chatId":"7","messageId":"a","text":"corrected"}`)}); refusal != "read_only" {
		t.Fatalf("the edit was answered %q", refusal)
	}
	if s.messages[7]["a"].text != "first" {
		t.Fatalf("the message reads %q", s.messages[7]["a"].text)
	}
}

// Facebook names the message and not its conversation, so the conversation has to be found by the message.
func TestIncomingEditFindsItsConversation(t *testing.T) {
	s := editableStore()
	touched := s.apply(&table.LSTable{LSEditMessage: []*table.LSEditMessage{{MessageID: "a", Text: "from the phone"}}})
	if s.messages[7]["a"].text != "from the phone" || s.messages[7]["a"].editedAt == 0 {
		t.Fatalf("the edit did not land: %q", s.messages[7]["a"].text)
	}
	if len(touched.Messages["7"]) == 0 {
		t.Fatalf("the conversation was not redrawn: %+v", touched)
	}
}

func TestRemovingAnEncryptedMessageSaysItIsGone(t *testing.T) {
	s := editableStore()
	s.attach("a", &attachment{id: "e2ee:a", name: "Photo"})
	s.files["e2ee:a"] = &secureMedia{kind: "image"}
	touched := s.removeEncrypted(author{7, 1}, "a")
	if _, still := s.messages[7]["a"]; still {
		t.Fatal("the message is still in the conversation")
	}
	if len(s.attached["a"]) != 0 || s.media["e2ee:a"] != nil || s.files["e2ee:a"] != nil {
		t.Fatal("the message went but its attachment stayed")
	}
	if len(touched.Deleted["7"]) != 1 {
		t.Fatalf("the removal was reported as %+v", touched)
	}
	// Taking back something already gone reports nothing rather than a phantom deletion.
	if again := s.removeEncrypted(author{7, 1}, "a"); !again.empty() {
		t.Fatalf("a second removal reported %+v", again)
	}
}

// The key that names an existing message. A group has to say whose message it is; a one-to-one must not.
func TestEncryptedMessageKeyNamesTheRightThings(t *testing.T) {
	direct := waTypes.JID{User: "500", Server: waTypes.MessengerServer}
	key := encryptedMessageKey(direct, viewMessage{ID: "m", Sender: "2", Outgoing: false})
	if key.GetID() != "m" || key.GetFromMe() || key.GetParticipant() != "" {
		t.Fatalf("a one-to-one key came out as %+v", key)
	}
	mine := encryptedMessageKey(direct, viewMessage{ID: "m", Sender: "1", Outgoing: true})
	if !mine.GetFromMe() {
		t.Fatal("a message this account sent was not marked as its own")
	}
	group := encryptedMessageKey(waTypes.JID{User: "900", Server: waTypes.GroupServer}, viewMessage{ID: "m", Sender: "2"})
	if group.GetParticipant() == "" {
		t.Fatal("a group key does not say whose message it is")
	}
}

// An ordinary chat's take-back is only as good as Facebook's answer. A failed task or an error is a refusal, and no
// answer leaves it unknown. The message stays held either way, and nothing is asked twice.
func TestAnUnsendFacebookRefusedIsNotAccepted(t *testing.T) {
	for name, tc := range map[string]struct {
		reply *table.LSTable
		err   error
		code  string
	}{
		"taken back":     {reply: &table.LSTable{}},
		"failed task":    {reply: &table.LSTable{LSHandleFailedTask: []*table.LSHandleFailedTask{{}}}, code: "delete_rejected"},
		"error":          {reply: &table.LSTable{LSIssueNewError: []*table.LSIssueNewError{{}}}, code: "delete_rejected"},
		"no answer":      {code: "delete_failed"},
		"request failed": {err: errSynthetic, code: "delete_failed"},
	} {
		for _, everyone := range []string{"true", "false"} {
			t.Run(name+" everyone="+everyone, func(t *testing.T) {
				rig := newSendRig(t)
				rig.a.chats.addKept(7, "mine", 1, "sent", "", 2000, false)
				asked := 0
				rig.a.executeTasks = func(context.Context, ...socket.Task) (*table.LSTable, error) {
					asked++
					return tc.reply, tc.err
				}
				result, code := call(rig.a, "ui.deleteMessage", `{"chatId":"7","messageId":"mine","everyone":`+everyone+`}`)
				if code != tc.code || asked != 1 {
					t.Fatalf("answered %v %q after %d requests, want %q", result, code, asked, tc.code)
				}
				if answer, _ := result.(map[string]any); code == "" && answer["outcome"] != "accepted" {
					t.Fatalf("answered %v", result)
				}
				if !rig.a.chats.holdsMessage(7, "mine") {
					t.Fatal("the message went without Facebook saying so")
				}
			})
		}
	}
}

// The list's line goes with the message it showed, in a restart's copy too: the newest message left takes its place.
func TestTheListDropsTheWordsOfAMessageTakenBack(t *testing.T) {
	for name, tc := range map[string]struct {
		before func(*adapter)
		sender string
		want   string
		mine   bool // The list calls the line this account's.
	}{
		"the only message":    {sender: "2"},
		"one from here":       {sender: "1"},
		"this account's left": {before: func(a *adapter) { a.applyEncrypted(deliver("100", "1", "old", 500, wordsOf("mine"))) }, sender: "2", want: "mine", mine: true},
		// Never somebody else's words as this account's.
		"theirs left under one from here": {before: func(a *adapter) { a.applyEncrypted(deliver("100", "3", "old", 500, wordsOf("before"))) }, sender: "1"},
		"an earlier one left":             {before: func(a *adapter) { a.applyEncrypted(deliver("100", "3", "old", 500, wordsOf("before"))) }, sender: "2", want: "before"},
		"a photo left": {before: func(a *adapter) {
			a.chats.encryptedIdentity(100, 100, waTypes.GroupServer)
			a.addEncrypted(a.kept, author{100, 3}, arrival{id: "old", at: 500, files: []encryptedShareMedia{{&attachment{id: "e2ee:old", name: "Photo"}, &secureMedia{kind: "image"}}}})
		}, sender: "2", want: "Photo"},
	} {
		t.Run(name, func(t *testing.T) {
			a := authorAdapter(t)
			a.chats.get(100).name = "Test group"
			if tc.before != nil {
				tc.before(a)
			}
			a.applyEncrypted(deliver("100", tc.sender, "m", 1000, wordsOf("taken back")))
			if held := a.chats.get(100).snippet; held != "taken back" {
				t.Fatalf("the list says %q before", held)
			}
			a.applyEncrypted(deliver("100", tc.sender, "r", 2000, unsendOf("m")))
			for when, s := range a.heldNowAndAfterRestart() {
				chat, ok := s.chatByKey(100)
				if !ok || chat.Preview != tc.want || tc.want != "" && chat.PreviewOutgoing != tc.mine {
					t.Errorf("%s: held=%v, the list says %q mine=%v, want %q", when, ok, chat.Preview, chat.PreviewOutgoing, tc.want)
				}
			}
		})
	}
}

// Another message's line stays: one newer than the message taken back, and the one Facebook states for an ordinary chat.
// An ordinary chat Facebook states nothing for falls back to the newest message left, as an encrypted one does.
func TestATakeBackLeavesAnotherMessagesLine(t *testing.T) {
	a := authorAdapter(t)
	a.applyEncrypted(deliver("100", "2", "m", 1000, wordsOf("taken back")))
	a.applyEncrypted(deliver("100", "3", "newer", 1500, wordsOf("after")))
	a.applyEncrypted(deliver("100", "2", "r", 2000, unsendOf("m")))
	if line := a.chats.get(100).snippet; line != "after" {
		t.Fatalf("the list says %q", line)
	}
	for want, thread := range map[string][]*table.LSUpdateOrInsertThread{
		"theirs": nil,
		"stated": {{ThreadKey: 7, ThreadType: table.ONE_TO_ONE, LastActivityTimestampMs: 300, Snippet: "stated"}},
	} {
		s := editableStore()
		s.messages[7]["c"] = &message{id: "c", sender: 2, text: "taken back", timestamp: 300}
		s.threads[7].lastActivity, s.threads[7].snippet = 300, "taken back"
		s.apply(&table.LSTable{LSUpdateOrInsertThread: thread, LSDeleteMessage: []*table.LSDeleteMessage{{ThreadKey: 7, MessageId: "c"}}})
		if line := s.threads[7].snippet; line != want {
			t.Fatalf("the list says %q, want %q", line, want)
		}
	}
}
