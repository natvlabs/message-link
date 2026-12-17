package main

import (
	"bytes"
	"context"
	"errors"
	"slices"
	"strconv"
	"testing"
	"time"

	"go.mau.fi/mautrix-meta/pkg/messagix/socket"
	"go.mau.fi/mautrix-meta/pkg/messagix/table"
	"go.mau.fi/whatsmeow/proto/waArmadilloApplication"
	waTypes "go.mau.fi/whatsmeow/types"
	"go.mau.fi/whatsmeow/types/events"
	"google.golang.org/protobuf/proto"
)

type (
	syncAction     = waArmadilloApplication.Armadillo_ApplicationData_MetadataSyncAction
	syncChatAction = waArmadilloApplication.Armadillo_ApplicationData_MetadataSyncAction_SyncChatAction
	syncRange      = waArmadilloApplication.Armadillo_ApplicationData_MetadataSyncAction_SyncActionMessageRange
)

// What the account's other devices send into its conversation with itself. Invented: no notice has been captured.
func metadataNotice(sender string, sent time.Time, actions ...*syncAction) *events.FBMessage {
	return &events.FBMessage{Info: waTypes.MessageInfo{
		MessageSource: waTypes.MessageSource{Chat: waTypes.NewJID(sender, waTypes.MessengerServer),
			Sender: waTypes.NewJID(sender, waTypes.MessengerServer), IsFromMe: sender == "1"},
		ID: "notice-" + strconv.FormatInt(sent.UnixNano(), 10), Timestamp: sent,
	}, Message: &waArmadilloApplication.Armadillo{Payload: &waArmadilloApplication.Armadillo_Payload{
		Payload: &waArmadilloApplication.Armadillo_Payload_ApplicationData{ApplicationData: &waArmadilloApplication.Armadillo_ApplicationData{
			ApplicationData: &waArmadilloApplication.Armadillo_ApplicationData_MetadataSync{
				MetadataSync: &waArmadilloApplication.Armadillo_ApplicationData_MetadataSyncNotification{Actions: actions}}}}}}}
}

func chatDeleted(chat string, at, last int64) *syncAction {
	deleted := &waArmadilloApplication.Armadillo_ApplicationData_MetadataSyncAction_SyncChatAction_ActionChatDelete{}
	if last != 0 {
		deleted.MessageRange = &syncRange{LastMessageTimestamp: proto.Int64(last)}
	}
	action := &syncAction{ActionType: &waArmadilloApplication.Armadillo_ApplicationData_MetadataSyncAction_ChatAction{
		ChatAction: &syncChatAction{ChatID: proto.String(chat),
			Action: &waArmadilloApplication.Armadillo_ApplicationData_MetadataSyncAction_SyncChatAction_ChatDelete{ChatDelete: deleted}}}}
	if at != 0 {
		action.ActionTimestamp = proto.Int64(at)
	}
	return action
}

// A day of invented messages; second n of it, and the same in milliseconds.
func noticeTime(n int64) time.Time { return time.Unix(1_700_000_000+n, 0) }
func noticeMs(n int64) int64       { return noticeTime(n).UnixMilli() }

// An encrypted one-to-one, thread 7 at address 555, holding one encrypted message at each of these seconds.
func noticeChat(t *testing.T, seconds ...int64) (*adapter, *bytes.Buffer) {
	t.Helper()
	a, wire := identityAdapter(t)
	rows := identityRows(false)
	rows.LSInsertMessage = nil
	a.applyTable(context.Background(), rows)
	for _, second := range seconds {
		a.applyEncrypted(encryptedEnvelope("m"+strconv.FormatInt(second, 10), noticeMs(second), false, false))
	}
	if a.chats.messageCount(7) != len(seconds) {
		t.Fatal("the conversation was not set up")
	}
	wire.Reset()
	return a, wire
}

func storedMessages(t *testing.T, a *adapter, key int64) (stored int) {
	t.Helper()
	if err := a.kept.db.QueryRow(`SELECT COUNT(*) FROM encrypted_message WHERE thread = ?`, key).Scan(&stored); err != nil {
		t.Fatal(err)
	}
	return
}

func heldIDs(a *adapter, key int64) []string {
	ids := []string{}
	for id := range a.chats.messages[key] {
		ids = append(ids, id)
	}
	slices.Sort(ids)
	return ids
}

func TestChatDeleteNoticeRemovesTheConversation(t *testing.T) {
	for name, action := range map[string]*syncAction{
		"milliseconds":    chatDeleted("555@msgr", noticeMs(20), 0),
		"seconds":         chatDeleted("555@msgr", noticeTime(20).Unix(), 0),
		"bare address":    chatDeleted("555", noticeMs(20), 0),
		"range only":      chatDeleted("555@msgr", 0, noticeTime(10).Unix()),
		"slow clock":      chatDeleted("555@msgr", noticeMs(-500), noticeMs(10)),
		"no times at all": chatDeleted("555@msgr", 0, 0),
	} {
		t.Run(name, func(t *testing.T) {
			a, wire := noticeChat(t, 5, 10)
			confirmed, stopWatching := a.watchThreadDeletion(7)
			defer stopWatching()
			a.encryptedEvent(a.crypto, metadataNotice("1", noticeTime(21), action))
			if _, visible := a.chats.chatByKey(7); visible || len(a.chats.chats(0)) != 0 || a.chats.messageCount(7) != 0 || storedMessages(t, a, 7) != 0 {
				t.Fatal("the deleted conversation or its history stayed")
			}
			if bytes.Count(wire.Bytes(), []byte("\n")) != 1 || bytes.Count(wire.Bytes(), []byte(`"chatsDeleted":["7"]`)) != 1 {
				t.Fatalf("clients were not told exactly once: %s", wire.String())
			}
			if !waitForThreadDeletion(context.Background(), confirmed, time.Second) {
				t.Fatal("the notice did not confirm a delete waiting for one")
			}
			// Repeated, it says nothing new.
			wire.Reset()
			a.encryptedEvent(a.crypto, metadataNotice("1", noticeTime(21), action))
			if wire.Len() != 0 {
				t.Fatalf("a repeated notice told clients again: %s", wire.String())
			}
			restartIdentityAdapter(t, a)
			a.applyEncrypted(encryptedEnvelope("m10", noticeMs(10), false, false))
			if len(a.chats.chats(0)) != 0 {
				t.Fatal("the conversation came back with its old history")
			}
			// Sent after the deletion, delivered after the notice: the cutoff is the deletion, not the notice's arrival.
			a.applyEncrypted(encryptedEnvelope("m30", noticeMs(30), false, false))
			if _, visible := a.chats.chatByKey(7); !visible || !slices.Equal(heldIDs(a, 7), []string{"m30"}) {
				t.Fatalf("a new message did not bring back only itself: %v", heldIDs(a, 7))
			}
		})
	}
}

func TestChatDeleteNoticeForAGroup(t *testing.T) {
	a, _ := identityAdapter(t)
	a.applyTable(context.Background(), identityRows(true))
	a.applyEncrypted(metadataNotice("1", noticeTime(21), chatDeleted("555@msgr", noticeMs(20), 0)))
	if _, visible := a.chats.chatByKey(7); !visible {
		t.Fatal("a notice naming a person removed a group")
	}
	a.applyEncrypted(metadataNotice("1", noticeTime(21), chatDeleted("555@g.us", noticeMs(20), 0)))
	if _, visible := a.chats.chatByKey(7); visible {
		t.Fatal("the group's own notice did nothing")
	}
}

func TestLateChatDeleteNoticeKeepsNewerMessages(t *testing.T) {
	a, wire := noticeChat(t, 5, 10, 30)
	late := metadataNotice("1", noticeTime(21), chatDeleted("555@msgr", noticeMs(20), 0))
	a.applyEncrypted(late)
	chat, visible := a.chats.chatByKey(7)
	if !visible || !slices.Equal(heldIDs(a, 7), []string{"m30"}) || storedMessages(t, a, 7) != 1 || chat.At.UnixMilli() != noticeMs(30) {
		t.Fatalf("held=%v stored=%d visible=%v", heldIDs(a, 7), storedMessages(t, a, 7), visible)
	}
	if bytes.Contains(wire.Bytes(), []byte("chatsDeleted")) || !bytes.Contains(wire.Bytes(), []byte(`"deleted":{"7":["m10","m5"]}`)) {
		t.Fatalf("clients were not told which messages went: %s", wire.String())
	}
	wire.Reset()
	a.applyEncrypted(late)
	if wire.Len() != 0 {
		t.Fatalf("a repeated notice changed something: %s", wire.String())
	}
	restartIdentityAdapter(t, a)
	if !slices.Equal(heldIDs(a, 7), []string{"m30"}) {
		t.Fatalf("after a restart the conversation holds %v", heldIDs(a, 7))
	}
}

// The line in the list is the kept message's own: a voice message has no words, and shows its name there.
func TestLateChatDeleteNoticeKeepsTheLineOfAPhotoOrRecording(t *testing.T) {
	a, _ := noticeChat(t, 10)
	a.keepMessages(context.Background(), a.chats.addEncrypted(7, "voice", 555, "", "", noticeMs(30)))
	a.chats.attachSecure(7, "voice", noticeMs(30), &attachment{id: "file", name: "Voice message", mime: "audio/mp4"}, nil)
	a.applyEncrypted(metadataNotice("1", noticeTime(21), chatDeleted("555@msgr", noticeMs(20), 0)))
	if chat, visible := a.chats.chatByKey(7); !visible || chat.Preview != "Voice message" || !slices.Equal(heldIDs(a, 7), []string{"voice"}) {
		t.Fatalf("the list reads %q", chat.Preview)
	}
}

// Started again here after the deletion, and still empty: the same notice delivered again is not a second deletion.
func TestRepeatedChatDeleteNoticeKeepsAConversationStartedAgain(t *testing.T) {
	a, wire := noticeChat(t, 10)
	notice := metadataNotice("1", noticeTime(21), chatDeleted("555@msgr", noticeMs(20), 0))
	a.applyEncrypted(notice)
	a.changeIdentity(context.Background(), func() { a.chats.activateDirect(555, noticeMs(40)) })
	wire.Reset()
	a.applyEncrypted(notice)
	if _, visible := a.chats.chatByKey(7); !visible || wire.Len() != 0 {
		t.Fatalf("a repeated notice removed a conversation started since: %s", wire.String())
	}
}

// A clock running ahead on the other device cannot reach past the moment Facebook took the notice.
func TestChatDeleteNoticeIsNeverLaterThanItWasSent(t *testing.T) {
	a, _ := noticeChat(t, 10, 30)
	a.applyEncrypted(metadataNotice("1", noticeTime(21), chatDeleted("555@msgr", noticeMs(9000), noticeMs(9000))))
	if !slices.Equal(heldIDs(a, 7), []string{"m30"}) {
		t.Fatalf("a fast clock removed newer messages: %v", heldIDs(a, 7))
	}
}

func TestChatDeleteNoticeTouchesNothingElse(t *testing.T) {
	chatRead := &syncAction{ActionType: &waArmadilloApplication.Armadillo_ApplicationData_MetadataSyncAction_ChatAction{
		ChatAction: &syncChatAction{ChatID: proto.String("555@msgr"),
			Action: &waArmadilloApplication.Armadillo_ApplicationData_MetadataSyncAction_SyncChatAction_ChatRead{}}}}
	for name, notice := range map[string]*events.FBMessage{
		"someone else":        metadataNotice("555", noticeTime(21), chatDeleted("555@msgr", noticeMs(20), 0)),
		"unknown":             metadataNotice("1", noticeTime(21), chatDeleted("999@msgr", noticeMs(20), 0)),
		"no address":          metadataNotice("1", noticeTime(21), chatDeleted("", noticeMs(20), 0)),
		"not an address":      metadataNotice("1", noticeTime(21), chatDeleted("x:y@z@msgr", noticeMs(20), 0)),
		"another action":      metadataNotice("1", noticeTime(21), chatRead, nil),
		"nothing in it":       metadataNotice("1", noticeTime(21)),
		"no time to judge by": metadataNotice("1", time.Time{}, chatDeleted("555@msgr", 0, 0)),
	} {
		t.Run(name, func(t *testing.T) {
			a, wire := noticeChat(t, 5, 10)
			threads := len(a.chats.threads)
			a.applyEncrypted(notice)
			if wire.Len() != 0 || a.chats.messageCount(7) != 2 || storedMessages(t, a, 7) != 2 {
				t.Fatalf("the notice changed something: %s", wire.String())
			}
			// Neither a conversation with oneself nor a blank message in one.
			if len(a.chats.threads) != threads || a.chats.messageCount(1) != 0 || storedMessages(t, a, 1) != 0 {
				t.Fatal("the notice was kept as a message")
			}
		})
	}
}

func TestChatDeleteNoticeLeavesTheOtherConversationWithThatPerson(t *testing.T) {
	ctx := context.Background()
	a, _ := noticeChat(t, 10)
	// An earlier encrypted conversation with the same person, and an ordinary one under the person's own id.
	for key, kind := range map[int64]table.ThreadType{6: table.ENCRYPTED_OVER_WA_ONE_TO_ONE, 555: table.ONE_TO_ONE} {
		a.chats.get(key).kind = kind
		a.chats.get(key).participants[555] = struct{}{}
		a.keepMessages(ctx, a.chats.addEncrypted(key, "kept"+strconv.FormatInt(key, 10), 555, "stays", "", noticeMs(10)))
	}
	a.applyEncrypted(metadataNotice("1", noticeTime(21), chatDeleted("555@msgr", noticeMs(20), 0)))
	if a.chats.messageCount(7) != 0 || a.chats.messageCount(6) != 1 || a.chats.messageCount(555) != 1 || storedMessages(t, a, 6) != 1 {
		t.Fatal("the notice reached another conversation with the same person")
	}
	// With no pairing held, the ordinary conversation is under the number the notice names. It is still not the one meant.
	delete(a.chats.hybrid, 555)
	a.applyEncrypted(metadataNotice("1", noticeTime(21), chatDeleted("555@msgr", noticeMs(20), 0)))
	if a.chats.messageCount(555) != 1 || a.chats.threads[555].deleted {
		t.Fatal("the notice removed an ordinary conversation")
	}
}

func deleteRequest(a *adapter) string {
	_, code := a.deleteChat(context.Background(), request{Params: []byte(`{"chatId":"7"}`)})
	return code
}

func TestUnconfirmedDeleteRemovesOnlyAnEmptyEncryptedConversation(t *testing.T) {
	waited := deletionWait
	deletionWait = 10 * time.Millisecond
	t.Cleanup(func() { deletionWait = waited })
	accepted := func() (*table.LSTable, error) { return &table.LSTable{}, nil }
	for name, tc := range map[string]struct {
		messages []int64
		ordinary bool
		answer   func() (*table.LSTable, error)
		code     string
	}{
		"empty":          {answer: accepted},
		"holds messages": {messages: []int64{10}, answer: accepted, code: "delete_unconfirmed"},
		"ordinary":       {ordinary: true, answer: accepted, code: "delete_unconfirmed"},
		"refused": {answer: func() (*table.LSTable, error) {
			return &table.LSTable{LSHandleFailedTask: []*table.LSHandleFailedTask{{}}}, nil
		}, code: "delete_rejected"},
		"failed": {answer: func() (*table.LSTable, error) { return nil, errors.New("synthetic") }, code: "delete_failed"},
	} {
		t.Run(name, func(t *testing.T) {
			a, wire := noticeChat(t, tc.messages...)
			if tc.ordinary {
				a.chats.threads[7].kind = table.ONE_TO_ONE
			}
			a.executeTasks = func(context.Context, ...socket.Task) (*table.LSTable, error) { return tc.answer() }
			if code := deleteRequest(a); code != tc.code {
				t.Fatalf("answered %q, want %q", code, tc.code)
			}
			_, visible := a.chats.chatByKey(7)
			if tc.code != "" {
				if !visible || a.chats.messageCount(7) != len(tc.messages) || wire.Len() != 0 {
					t.Fatalf("a conversation to keep was changed: %s", wire.String())
				}
				return
			}
			if visible || bytes.Count(wire.Bytes(), []byte(`"chatsDeleted":["7"]`)) != 1 {
				t.Fatalf("the empty conversation stayed: %s", wire.String())
			}
			restartIdentityAdapter(t, a)
			a.applyEncrypted(encryptedEnvelope("old", noticeMs(10), false, false))
			if len(a.chats.chats(0)) != 0 {
				t.Fatal("an old message brought the conversation back")
			}
			a.applyEncrypted(encryptedEnvelope("new", time.Now().Add(time.Minute).UnixMilli(), false, false))
			if _, visible := a.chats.chatByKey(7); !visible || !slices.Equal(heldIDs(a, 7), []string{"new"}) {
				t.Fatal("a new message did not bring the conversation back")
			}
		})
	}
}

// What arrives while the delete waits for its confirmation is a message held here, and keeps the conversation.
func TestMessageDuringAnUnconfirmedDeleteIsKept(t *testing.T) {
	waited := deletionWait
	deletionWait = 10 * time.Millisecond
	t.Cleanup(func() { deletionWait = waited })
	a, _ := noticeChat(t)
	a.executeTasks = func(context.Context, ...socket.Task) (*table.LSTable, error) {
		a.applyEncrypted(encryptedEnvelope("meanwhile", time.Now().UnixMilli(), false, false))
		return &table.LSTable{}, nil
	}
	if code := deleteRequest(a); code != "delete_unconfirmed" || a.chats.messageCount(7) != 1 {
		t.Fatalf("answered %q holding %d messages", code, a.chats.messageCount(7))
	}
}
