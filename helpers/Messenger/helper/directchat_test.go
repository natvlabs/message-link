package main

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"strconv"
	"strings"
	"testing"
	"time"

	"go.mau.fi/mautrix-meta/pkg/messagix/socket"
	"go.mau.fi/mautrix-meta/pkg/messagix/table"
)

// New chat opened an empty conversation with somebody whose archived one held the history. Person 200 is invented, as
// is everything Facebook answers here.
const (
	newChatPerson = int64(200)
	ordinaryChat  = table.ONE_TO_ONE
	encryptedChat = table.ENCRYPTED_OVER_WA_ONE_TO_ONE
)

type heldChat struct {
	key      int64
	kind     table.ThreadType
	folder   string
	messages int
	// Lines Facebook wrote in it itself.
	notices int
	at      int64
	snippet string
	// Facebook says nothing can be sent in it.
	closed  bool
	deleted bool
}

type newChatCase struct {
	held   []heldChat
	paired int64
	// The encrypted connection is down when New chat is used, and comes back while Facebook is being asked.
	offline bool
	opens   int64
}

// A signed-in helper holding these conversations, with Facebook stood in for: it answers the encrypted create by
// pairing the person with 700. Every batch of tasks sent is counted.
func newChatAdapter(t *testing.T, c newChatCase) (*adapter, *int) {
	t.Helper()
	a, _ := identityAdapter(t)
	waited := pairingWait
	pairingWait = 10 * time.Millisecond
	t.Cleanup(func() { pairingWait = waited })
	s := a.chats
	s.setSecure(!c.offline)
	s.rememberSearchContact(newChatPerson, "Alex", "")
	for _, held := range c.held {
		current := s.get(held.key)
		current.kind, current.folder, current.lastActivity, current.snippet = held.kind, held.folder, held.at, held.snippet
		current.cannotReply, current.deleted = held.closed, held.deleted
		if held.deleted {
			current.deletedAt = held.at
		}
		current.participants[newChatPerson], current.participants[1] = struct{}{}, struct{}{}
		for n := range held.messages + held.notices {
			id := fmt.Sprintf("m%d-%d", held.key, n)
			if s.messages[held.key] == nil {
				s.messages[held.key] = map[string]*message{}
			}
			s.messages[held.key][id] = &message{id: id, sender: newChatPerson, text: "hi", notice: n >= held.messages, timestamp: held.at - int64(n)}
		}
	}
	if c.paired != 0 {
		s.hybrid[newChatPerson] = c.paired
	}
	asks := 0
	a.executeTasks = func(_ context.Context, tasks ...socket.Task) (*table.LSTable, error) {
		asks++
		if _, secure := tasks[0].(*socket.CreateWhatsAppThreadTask); !secure {
			return &table.LSTable{}, nil
		}
		a.chats.setSecure(true)
		return pairing(700), nil
	}
	return a, &asks
}

func pairing(key int64) *table.LSTable {
	return &table.LSTable{LSVerifyHybridThreadExists: []*table.LSVerifyHybridThreadExists{
		{ThreadKey: key, ThreadJID: newChatPerson, ThreadType: encryptedChat}}}
}

func startNewChat(t *testing.T, a *adapter) viewChat {
	t.Helper()
	result, code := a.startDirect(context.Background(), request{Method: "ui.startDirect", Params: json.RawMessage(`{"personId":"200"}`)})
	if code != "" {
		t.Fatalf("start: %s", code)
	}
	return result.(viewChat)
}

// What the list tells the server New chat opens for the person.
func listedDirect(a *adapter) []string {
	var found []string
	for _, chat := range a.chats.chats(0) {
		if chat.DirectWith == strconv.FormatInt(newChatPerson, 10) {
			found = append(found, chat.ID)
		}
	}
	return found
}

func TestNewChatOpensTheConversationAlreadyHeld(t *testing.T) {
	for name, c := range map[string]newChatCase{
		"archived, ordinary":        {held: []heldChat{{key: 200, kind: ordinaryChat, folder: "archived", messages: 3, at: 100}}, opens: 200},
		"archived, encrypted":       {held: []heldChat{{key: 600, kind: encryptedChat, folder: "archived", messages: 3, at: 100}}, paired: 600, opens: 600},
		"encrypted connection down": {held: []heldChat{{key: 600, kind: encryptedChat, folder: "archived", messages: 3, at: 100}}, paired: 600, offline: true, opens: 600},
		"closed, ordinary":          {held: []heldChat{{key: 200, kind: ordinaryChat, folder: "archived", at: 100, closed: true}}, opens: 200},
		"closed, encrypted":         {held: []heldChat{{key: 600, kind: encryptedChat, folder: "archived", messages: 3, at: 100, closed: true}}, paired: 600, opens: 600},
		// As before this rule: only a closed conversation sends New chat to Facebook for another.
		"moved, its other deleted": {paired: 700, opens: 200, held: []heldChat{
			{key: 200, kind: ordinaryChat, folder: "e2ee_cutover_archived", messages: 3, at: 100}, {key: 700, kind: encryptedChat, at: 900, deleted: true}}},
		"moved, its other unknown": {held: []heldChat{{key: 200, kind: ordinaryChat, folder: "e2ee_cutover_archived", messages: 3, at: 100}}, opens: 200},
		"both closed, one unpaired": {opens: 600, held: []heldChat{
			{key: 200, kind: ordinaryChat, folder: "archived", at: 50, closed: true}, {key: 600, kind: encryptedChat, messages: 3, at: 100, closed: true}}},
	} {
		t.Run(name, func(t *testing.T) {
			a, asks := newChatAdapter(t, c)
			if listed := listedDirect(a); len(listed) != 1 || listed[0] != strconv.FormatInt(c.opens, 10) {
				t.Errorf("the list names %v for the person", listed)
			}
			opened := startNewChat(t, a)
			if opened.ID != strconv.FormatInt(c.opens, 10) || *asks != 0 {
				t.Fatalf("opened %s after asking Facebook %d times", opened.ID, *asks)
			}
		})
	}
}

// Two conversations with one person: the same one each time, whatever order they are met in, and neither is touched.
func TestNewChatChoosesTheSameOfTwo(t *testing.T) {
	for name, c := range map[string]newChatCase{
		"ordinary with history, encrypted empty": {paired: 700, opens: 200, held: []heldChat{
			{key: 200, kind: ordinaryChat, folder: "archived", messages: 3, at: 100}, {key: 700, kind: encryptedChat, at: 900}}},
		"ordinary not read yet, encrypted empty": {paired: 700, opens: 200, held: []heldChat{
			{key: 200, kind: ordinaryChat, folder: "archived", snippet: "see you", at: 100}, {key: 700, kind: encryptedChat, at: 900}}},
		"only Facebook's own lines in the encrypted one": {paired: 700, opens: 200, held: []heldChat{
			{key: 200, kind: ordinaryChat, folder: "archived", messages: 3, at: 100}, {key: 700, kind: encryptedChat, notices: 2, at: 900}}},
		"encrypted with history, ordinary empty": {paired: 700, opens: 700, held: []heldChat{
			{key: 200, kind: ordinaryChat, at: 900}, {key: 700, kind: encryptedChat, folder: "archived", messages: 3, at: 100}}},
		// What Facebook shows of an unread one can be a line of its own, so messages held here are surer.
		"encrypted with history, ordinary not read": {paired: 600, opens: 600, held: []heldChat{
			{key: 200, kind: ordinaryChat, snippet: "You can now message and call each other", at: 900}, {key: 600, kind: encryptedChat, folder: "archived", messages: 1, at: 100}}},
		"both with history": {paired: 700, opens: 700, held: []heldChat{
			{key: 200, kind: ordinaryChat, folder: "archived", messages: 3, at: 100}, {key: 700, kind: encryptedChat, messages: 1, at: 900}}},
		// Messages sent in these two would not arrive.
		"closed with history, encrypted empty": {paired: 700, opens: 700, held: []heldChat{
			{key: 200, kind: ordinaryChat, folder: "archived", messages: 3, at: 100, closed: true}, {key: 700, kind: encryptedChat, at: 900}}},
		"moved to encryption, encrypted empty": {paired: 700, opens: 700, held: []heldChat{
			{key: 200, kind: ordinaryChat, folder: "e2ee_cutover_archived", messages: 3, at: 100}, {key: 700, kind: encryptedChat, at: 900}}},
		// The person's address belongs to 700 now, so what is written in 600 would be filed there.
		"address moved to an empty one": {paired: 700, opens: 700, held: []heldChat{
			{key: 600, kind: encryptedChat, folder: "archived", messages: 3, at: 100}, {key: 700, kind: encryptedChat, at: 900}}},
		// Only Facebook can name the address of 600, and it isn't needed.
		"encrypted one nobody paired": {opens: 200, held: []heldChat{
			{key: 200, kind: ordinaryChat, folder: "archived", messages: 3, at: 100}, {key: 600, kind: encryptedChat, messages: 1, at: 900}}},
		"the other one deleted": {paired: 700, opens: 200, held: []heldChat{
			{key: 200, kind: ordinaryChat, folder: "archived", messages: 3, at: 100}, {key: 700, kind: encryptedChat, at: 900, deleted: true}}},
	} {
		t.Run(name, func(t *testing.T) {
			// A map's order changes from one walk to the next.
			a, asks := newChatAdapter(t, c)
			for range 30 {
				if listed := listedDirect(a); len(listed) != 1 || listed[0] != strconv.FormatInt(c.opens, 10) {
					t.Fatalf("the list names %v for the person", listed)
				}
				if opened := startNewChat(t, a); opened.ID != strconv.FormatInt(c.opens, 10) || *asks != 0 {
					t.Fatalf("opened %s after asking Facebook %d times", opened.ID, *asks)
				}
			}
			for _, held := range c.held {
				if a.chats.threads[held.key].deleted != held.deleted || a.chats.messageCount(held.key) != held.messages+held.notices {
					t.Fatalf("conversation %d was changed by choosing", held.key)
				}
			}
		})
	}
}

// The two arrive as Facebook sends them: an archived ordinary conversation in a list page, a pairing that names an
// encrypted one before any message of the first is held, then the first one's messages when it is opened.
func TestNewChatAfterAPairingBesideAnArchivedConversation(t *testing.T) {
	a, asks := newChatAdapter(t, newChatCase{})
	ctx := context.Background()
	a.applyTable(ctx, &table.LSTable{
		LSDeleteThenInsertThread: []*table.LSDeleteThenInsertThread{{ThreadKey: 200, ThreadType: ordinaryChat, FolderName: "archived",
			Snippet: "see you", LastActivityTimestampMs: 100}},
		LSVerifyContactParticipantExist: []*table.LSVerifyContactParticipantExist{{ThreadKey: 200, ContactID: newChatPerson, Name: "Alex"}},
	})
	a.applyTable(ctx, pairing(700))
	a.applyTable(ctx, &table.LSTable{LSDeleteThenInsertThread: []*table.LSDeleteThenInsertThread{{ThreadKey: 700, ThreadType: encryptedChat,
		FolderName: "inbox", LastActivityTimestampMs: 900}}})
	a.applyTable(ctx, &table.LSTable{LSUpsertMessage: []*table.LSUpsertMessage{{ThreadKey: 200, MessageId: "old", SenderId: newChatPerson,
		Text: "see you", TimestampMs: 100}}})
	for range 30 {
		if opened := startNewChat(t, a); opened.ID != "200" || *asks != 0 {
			t.Fatalf("opened %s, which holds %d messages", opened.ID, a.chats.messageCount(700))
		}
	}
}

// An archived conversation older than the list reaches is unknown here until Facebook answers the first create with it.
func TestNewChatOpensTheConversationFacebookAnswersWith(t *testing.T) {
	now := time.Now().UnixMilli()
	for name, c := range map[string]struct {
		folder, snippet string
		at              int64
		late            bool
		opens           string
		asks            int
	}{
		"archived":                  {folder: "archived", snippet: "see you", at: 100, opens: "200", asks: 1},
		"named after the pairing":   {folder: "archived", snippet: "see you", at: 100, late: true, opens: "200", asks: 2},
		"made just now":             {folder: "inbox", snippet: "Say hi to Alex", at: now, opens: "700", asks: 2},
		"nothing in it":             {folder: "inbox", at: 100, opens: "700", asks: 2},
		"kept only as history":      {folder: "e2ee_cutover_archived", snippet: "see you", at: 100, opens: "700", asks: 2},
		"nothing can be sent in it": {folder: "archived", snippet: "see you", at: -100, opens: "700", asks: 2},
	} {
		t.Run(name, func(t *testing.T) {
			a, asks := newChatAdapter(t, newChatCase{})
			row := &table.LSDeleteThenInsertThread{ThreadKey: 200, ThreadType: ordinaryChat, FolderName: c.folder, Snippet: c.snippet, LastActivityTimestampMs: c.at}
			if c.at < 0 {
				row.LastActivityTimestampMs, row.CannotReplyReason = -c.at, "blocked"
			}
			known := &table.LSTable{LSDeleteThenInsertThread: []*table.LSDeleteThenInsertThread{row}}
			answer := a.executeTasks
			a.executeTasks = func(ctx context.Context, tasks ...socket.Task) (*table.LSTable, error) {
				reply, err := answer(ctx, tasks...)
				if _, ordinary := tasks[0].(*socket.CreateThreadTask); ordinary != c.late {
					if c.late {
						reply.LSDeleteThenInsertThread = known.LSDeleteThenInsertThread
						return reply, err
					}
					return known, err
				}
				return reply, err
			}
			if opened := startNewChat(t, a); opened.ID != c.opens || opened.ReadOnly || *asks != c.asks {
				t.Fatalf("opened %s read-only=%t after asking Facebook %d times", opened.ID, opened.ReadOnly, *asks)
			}
		})
	}
}

// Starting again with somebody whose conversation was deleted starts fresh: what was in it stays gone, also when
// Facebook sends it again. An older encrypted conversation the deleted one had replaced can't reach them either.
func TestNewChatAfterADeletionStartsFresh(t *testing.T) {
	for name, held := range map[string][]heldChat{
		"deleted":                      {{key: 700, kind: encryptedChat, messages: 3, at: 100}},
		"deleted, having replaced one": {{key: 700, kind: encryptedChat, messages: 3, at: 100}, {key: 600, kind: encryptedChat, messages: 2, at: 50}},
	} {
		t.Run(name, func(t *testing.T) {
			a, asks := newChatAdapter(t, newChatCase{held: held, paired: 700})
			a.forgetChat(context.Background(), 700)
			opened := startNewChat(t, a)
			if opened.ID != "700" || opened.ReadOnly || *asks != 2 {
				t.Fatalf("opened %s read-only=%t after asking Facebook %d times", opened.ID, opened.ReadOnly, *asks)
			}
			a.applyTable(context.Background(), &table.LSTable{LSUpsertMessage: []*table.LSUpsertMessage{
				{ThreadKey: 700, MessageId: "m700-0", SenderId: newChatPerson, Text: "hi", TimestampMs: 100}}})
			if a.chats.messageCount(700) != 0 {
				t.Fatal("the deleted messages came back")
			}
			if len(held) > 1 && (a.chats.threads[600].deleted || a.chats.messageCount(600) != 2) {
				t.Fatal("the older conversation lost its messages")
			}
		})
	}
}

// Facebook sends some conversations with neither a name nor who is in them. New chat knows who was picked, so the one it
// opens carries that person's name and stays in the list, after a restart too.
func TestNewChatNamesAConversationThatCameWithoutItsPerson(t *testing.T) {
	for name, c := range map[string]struct {
		rows  []*table.LSTable
		opens string
		// The person was picked from an answer the server kept, and this helper never heard their name.
		unheard bool
	}{
		"ordinary": {opens: "200", rows: []*table.LSTable{{LSDeleteThenInsertThread: []*table.LSDeleteThenInsertThread{
			{ThreadKey: 200, ThreadType: ordinaryChat, FolderName: "archived", Snippet: "see you", LastActivityTimestampMs: 100}}}}},
		"encrypted": {opens: "600", rows: []*table.LSTable{
			{LSUpdateThreadAuthorityAndMappingWithOTIDFromJID: []*table.LSUpdateThreadAuthorityAndMappingWithOTIDFromJID{{ThreadKey: 600, ThreadJID: newChatPerson}}},
			{LSDeleteThenInsertThread: []*table.LSDeleteThenInsertThread{{ThreadKey: 600, ThreadType: encryptedChat, FolderName: "archived", LastActivityTimestampMs: 100}}}}},
		"encrypted, its person never named": {opens: "600", unheard: true, rows: []*table.LSTable{
			pairing(600),
			{LSDeleteThenInsertThread: []*table.LSDeleteThenInsertThread{{ThreadKey: 600, ThreadType: encryptedChat, FolderName: "archived", LastActivityTimestampMs: 100}}}}},
	} {
		t.Run(name, func(t *testing.T) {
			a, asks := newChatAdapter(t, newChatCase{})
			if c.unheard {
				delete(a.chats.contacts, newChatPerson)
			}
			for _, rows := range c.rows {
				a.applyTable(context.Background(), rows)
			}
			if listed := listedDirect(a); len(listed) != 0 {
				t.Fatalf("the server would open %v without a name", listed)
			}
			opened := startNewChat(t, a)
			if opened.ID != c.opens || (opened.Title != "Alex") != c.unheard || opened.ReadOnly || *asks != 0 {
				t.Fatalf("opened %s titled %q read-only=%t after asking Facebook %d times", opened.ID, opened.Title, opened.ReadOnly, *asks)
			}
			if listed := listedDirect(a); len(listed) != 1 || listed[0] != c.opens {
				t.Fatalf("the list names %v for the person", listed)
			}
			restartIdentityAdapter(t, a)
			if listed := listedDirect(a); len(listed) != 1 || listed[0] != c.opens {
				t.Fatalf("after a restart the list names %v for the person", listed)
			}
		})
	}
}

// An encrypted conversation whose address Facebook never named, beside what else is held with the person.
var besideUnnamed = map[string][]heldChat{
	"nothing else held":                    nil,
	"the ordinary one closed":              {{key: 200, kind: ordinaryChat, at: 50, closed: true}},
	"the ordinary one moved to encryption": {{key: 200, kind: ordinaryChat, folder: "e2ee_cutover_archived", messages: 2, at: 50}},
	"the ordinary one deleted":             {{key: 200, kind: ordinaryChat, at: 50, deleted: true}},
}

func unnamedCase(others []heldChat) newChatCase {
	return newChatCase{held: append([]heldChat{{key: 600, kind: encryptedChat, folder: "archived", messages: 3, at: 100}}, others...)}
}

// Nothing can be written in what is held until Facebook names the encrypted one's address, so it is asked for that
// alone: creating the ordinary conversation as well could leave an empty one behind.
func TestNewChatAsksForTheAddressOfAnEncryptedConversation(t *testing.T) {
	for name, others := range besideUnnamed {
		t.Run(name, func(t *testing.T) {
			a, asks := newChatAdapter(t, unnamedCase(others))
			a.executeTasks = func(_ context.Context, tasks ...socket.Task) (*table.LSTable, error) {
				*asks++
				if _, secure := tasks[0].(*socket.CreateWhatsAppThreadTask); !secure || len(tasks) != 1 {
					t.Errorf("sent %T", tasks[0])
				}
				return pairing(600), nil
			}
			if listed := listedDirect(a); len(listed) != 0 {
				t.Fatalf("the server would open %v, where nothing can be written", listed)
			}
			for range 3 {
				if opened := startNewChat(t, a); opened.ID != "600" || opened.ReadOnly || !opened.Archived || *asks != 1 {
					t.Fatalf("opened %s read-only=%t archived=%t after asking Facebook %d times", opened.ID, opened.ReadOnly, opened.Archived, *asks)
				}
			}
			messages := 3
			for _, other := range others {
				messages += other.messages
			}
			// The pairing Facebook names joins the two, whoever asked for it.
			if held := a.chats.messageCount(600); held != messages {
				t.Fatalf("%d messages are in it", held)
			}
		})
	}
}

// Facebook answers without the address, or not at all. It isn't asked again, what is held opens to be read, and nothing
// about it is changed, so the address still counts when it comes.
func TestNewChatAsksForAnAddressOnlyOnce(t *testing.T) {
	answers := map[string]func() (*table.LSTable, error){
		"no address": func() (*table.LSTable, error) { return &table.LSTable{}, nil },
		"refused": func() (*table.LSTable, error) {
			return &table.LSTable{LSHandleFailedTask: []*table.LSHandleFailedTask{{}}}, nil
		},
		"no answer": func() (*table.LSTable, error) { return nil, errors.New("synthetic") },
	}
	for name, others := range besideUnnamed {
		for said, answer := range answers {
			if said != "no address" && others != nil {
				continue
			}
			t.Run(name+", "+said, func(t *testing.T) {
				a, asks := newChatAdapter(t, unnamedCase(others))
				a.executeTasks = func(context.Context, ...socket.Task) (*table.LSTable, error) { *asks++; return answer() }
				opens := "600"
				if len(others) > 0 && movedToEncryption(others[0].folder) {
					opens = "200"
				}
				for range 3 {
					if opened := startNewChat(t, a); opened.ID != opens || *asks != 1 {
						t.Fatalf("opened %s after asking Facebook %d times", opened.ID, *asks)
					}
				}
				if listed := listedDirect(a); len(listed) != 1 || listed[0] != opens {
					t.Fatalf("the list names %v for the person", listed)
				}
				if a.chats.hybrid[newChatPerson] != 0 {
					t.Fatalf("New chat paired the person with %d itself", a.chats.hybrid[newChatPerson])
				}
				for _, other := range others {
					if kept := a.chats.threads[200]; kept.kind != other.kind || kept.deleted != other.deleted || kept.cannotReply != other.closed {
						t.Fatalf("the ordinary one became kind %d deleted=%t closed=%t", kept.kind, kept.deleted, kept.cannotReply)
					}
				}
				a.applyTable(context.Background(), pairing(600))
				if opened := startNewChat(t, a); opened.ID != "600" || opened.ReadOnly || *asks != 1 {
					t.Fatalf("with its address, opened %s read-only=%t after asking Facebook %d times", opened.ID, opened.ReadOnly, *asks)
				}
			})
		}
	}
}

// Opening a conversation from New chat must not tie it to the ordinary one that has the person's id for its number:
// Facebook saying that one was deleted, whether or not it was ever held here, leaves this one alone. So does a notice
// on the encrypted connection, which names only the person.
func TestNewChatLeavesNothingForADeletionToFollow(t *testing.T) {
	for name, others := range besideUnnamed {
		t.Run(name, func(t *testing.T) {
			ctx := context.Background()
			c := unnamedCase(others)
			c.held[0].messages = 0
			a, _ := newChatAdapter(t, c)
			for n := range 3 {
				a.keepMessages(ctx, a.chats.addEncrypted(600, fmt.Sprintf("kept%d", n), newChatPerson, "hi", "", int64(100+n)))
			}
			a.executeTasks = func(context.Context, ...socket.Task) (*table.LSTable, error) { return &table.LSTable{}, nil }
			startNewChat(t, a)
			a.applyTable(ctx, &table.LSTable{LSDeleteThread: []*table.LSDeleteThread{{ThreadKey: 200}}})
			a.applyEncrypted(metadataNotice("1", time.Now(), chatDeleted("200@msgr", time.Now().UnixMilli(), 0)))
			restartIdentityAdapter(t, a)
			if a.chats.threads[600].deleted || a.chats.messageCount(600) != 3 {
				t.Fatalf("600 is deleted=%t and holds %d messages", a.chats.threads[600].deleted, a.chats.messageCount(600))
			}
		})
	}
}

// The encrypted conversation was deleted on purpose and the ordinary one takes no messages: New chat starts a fresh one
// each time that happens, as it does with nothing held, and the list doesn't name the closed one in its place.
func TestNewChatStartsFreshBesideAClosedConversation(t *testing.T) {
	a, asks := newChatAdapter(t, newChatCase{paired: 700, held: []heldChat{
		{key: 200, kind: ordinaryChat, folder: "archived", snippet: "see you", at: 50, closed: true}, {key: 700, kind: encryptedChat, messages: 3, at: 100}}})
	for round := 1; round <= 2; round++ {
		a.forgetChat(context.Background(), 700)
		if listed := listedDirect(a); len(listed) != 0 {
			t.Fatalf("the server would open %v", listed)
		}
		for range 2 {
			if opened := startNewChat(t, a); opened.ID != "700" || opened.ReadOnly || *asks != round {
				t.Fatalf("opened %s read-only=%t after asking Facebook %d times", opened.ID, opened.ReadOnly, *asks)
			}
		}
		if a.chats.messageCount(700) != 0 || a.chats.threads[200].deleted {
			t.Fatalf("%d deleted messages are back; the closed one is deleted=%t", a.chats.messageCount(700), a.chats.threads[200].deleted)
		}
	}
}

// Facebook has named an address for it already, under another number than its participant row gives, and perhaps under
// both. It is the person's conversation either way, so nothing is asked for and no address is added.
func TestNewChatKeepsTheAddressAConversationHas(t *testing.T) {
	other := func(address int64) *table.LSTable {
		return &table.LSTable{LSVerifyHybridThreadExists: []*table.LSVerifyHybridThreadExists{{ThreadKey: 600, ThreadJID: address, ThreadType: encryptedChat}}}
	}
	for name, rows := range map[string][]*table.LSTable{"a higher one": {other(300)}, "a lower one": {other(100)}, "both": {other(300), pairing(600)}} {
		t.Run(name, func(t *testing.T) {
			// A map's order changes from one walk to the next.
			for range 10 {
				a, asks := newChatAdapter(t, unnamedCase(nil))
				for _, row := range rows {
					a.applyTable(context.Background(), row)
				}
				paired := a.chats.hybrid[newChatPerson]
				opened := startNewChat(t, a)
				if opened.ID != "600" || opened.ReadOnly || *asks != 0 || a.chats.hybrid[newChatPerson] != paired {
					t.Fatalf("opened %s read-only=%t after asking Facebook %d times, the person now paired with %d", opened.ID, opened.ReadOnly, *asks, a.chats.hybrid[newChatPerson])
				}
				// The list has room for one address, the lowest; for another the server asks the helper.
				if chat, _ := a.chats.chatByKey(600); chat.DirectWith != map[string]string{"a lower one": "100"}[name] && chat.DirectWith != "200" {
					t.Fatalf("the list names %q", chat.DirectWith)
				}
			}
		})
	}
}

// Facebook later names another conversation for the person: what they have written since New chat was used is in it,
// and what was there before stays where it was.
func TestLaterPairingTakesWhatArrivedSinceNewChat(t *testing.T) {
	a, _ := newChatAdapter(t, unnamedCase(nil))
	a.executeTasks = func(context.Context, ...socket.Task) (*table.LSTable, error) { return &table.LSTable{}, nil }
	startNewChat(t, a)
	arrived := encryptedEnvelope("since", 500, false, false)
	arrived.Info.Chat.User, arrived.Info.Sender.User = "200", "200"
	a.applyEncrypted(arrived)
	a.applyTable(context.Background(), pairing(700))
	if a.chats.messageCount(700) != 1 || a.chats.messageCount(600) != 3 {
		t.Fatalf("700 holds %d messages and 600 holds %d", a.chats.messageCount(700), a.chats.messageCount(600))
	}
}

// Somebody wrote on the encrypted connection before Facebook named a pairing, so the conversation is numbered by their
// own address. That can be written to even when Facebook stays silent.
func TestNewChatWritesInAConversationNumberedByItsAddress(t *testing.T) {
	a, asks := newChatAdapter(t, newChatCase{held: []heldChat{{key: 200, kind: encryptedChat, messages: 2, at: 100}}})
	a.executeTasks = func(context.Context, ...socket.Task) (*table.LSTable, error) { *asks++; return &table.LSTable{}, nil }
	for range 2 {
		if opened := startNewChat(t, a); opened.ID != "200" || opened.ReadOnly || *asks != 1 || a.chats.messageCount(200) != 2 {
			t.Fatalf("opened %s read-only=%t holding %d messages after asking Facebook %d times", opened.ID, opened.ReadOnly, a.chats.messageCount(200), *asks)
		}
	}
}

// The person has written to the address before Facebook named whose it is, beside an encrypted one without an address.
// What they wrote can be answered there, and Facebook naming the older one later joins the two.
func TestNewChatAnswersAtTheAddressBesideOneWithoutIt(t *testing.T) {
	// A map's order changes from one walk to the next.
	for range 10 {
		a, asks := newChatAdapter(t, unnamedCase([]heldChat{{key: 200, kind: encryptedChat, messages: 1, at: 900}}))
		a.executeTasks = func(context.Context, ...socket.Task) (*table.LSTable, error) { *asks++; return &table.LSTable{}, nil }
		for range 2 {
			if opened := startNewChat(t, a); opened.ID != "200" || opened.ReadOnly || *asks != 1 || a.chats.messageCount(600) != 3 {
				t.Fatalf("opened %s read-only=%t after asking Facebook %d times", opened.ID, opened.ReadOnly, *asks)
			}
		}
		a.applyTable(context.Background(), pairing(600))
		if opened := startNewChat(t, a); opened.ID != "600" || opened.ReadOnly || a.chats.messageCount(600) != 4 {
			t.Fatalf("with its address, opened %s read-only=%t holding %d messages", opened.ID, opened.ReadOnly, a.chats.messageCount(600))
		}
	}
}

// The ordinary conversation was joined into the encrypted one, which was then deleted. Facebook still answers with its
// own copy of the ordinary one, whose messages are the deleted ones.
func TestNewChatAfterADeletionLeavesFacebooksOldCopy(t *testing.T) {
	ctx := context.Background()
	for name, remove := range map[string]func(*adapter){
		"deleted": func(a *adapter) { a.forgetChat(ctx, 700) },
		// A deletion elsewhere can reach exactly as far as the last message.
		"deleted up to its last message": func(a *adapter) { a.changeIdentity(ctx, func() { a.chats.forgetThreadThrough(700, 100) }) },
		// Moved to another computer in a backup.
		"deleted, then restored from a backup": func(a *adapter) {
			a.forgetChat(ctx, 700)
			saved := a.chats.threads[700]
			fresh := newStore()
			fresh.setSelf(1)
			fresh.rememberSearchContact(newChatPerson, "Alex", "")
			fresh.adoptBackupIdentity(&backupPageIn{Threads: []backupThread{threadForBackup(savedThread{Key: 700, Kind: saved.kind, Participants: saved.participants,
				Deleted: true, DeletedAt: saved.deletedAt, CutOrdinary: saved.cutOrdinary})}, Mappings: []backupMapping{{JID: newChatPerson, Thread: 700}}}, &backupImportResult{}, &importChanges{})
			a.changeIdentity(ctx, func() { a.chats = fresh })
		},
	} {
		t.Run(name, func(t *testing.T) {
			a, asks := newChatAdapter(t, newChatCase{held: []heldChat{{key: 200, kind: ordinaryChat, folder: "archived", messages: 3, snippet: "see you", at: 100}}})
			a.applyTable(ctx, pairing(700))
			remove(a)
			restartIdentityAdapter(t, a)
			answer := a.executeTasks
			a.executeTasks = func(ctx context.Context, tasks ...socket.Task) (*table.LSTable, error) {
				reply, err := answer(ctx, tasks...)
				if _, ordinary := tasks[0].(*socket.CreateThreadTask); ordinary {
					reply.LSDeleteThenInsertThread = []*table.LSDeleteThenInsertThread{
						{ThreadKey: 200, ThreadType: ordinaryChat, FolderName: "archived", Snippet: "see you", LastActivityTimestampMs: 100}}
					reply.LSUpsertMessage = []*table.LSUpsertMessage{{ThreadKey: 200, MessageId: "m200-0", SenderId: newChatPerson, Text: "hi", TimestampMs: 100}}
				}
				return reply, err
			}
			for range 2 {
				if opened := startNewChat(t, a); opened.ID != "700" || opened.ReadOnly || *asks != 2 || a.chats.messageCount(700) != 0 {
					t.Fatalf("opened %s read-only=%t holding %d messages after asking Facebook %d times", opened.ID, opened.ReadOnly, a.chats.messageCount(700), *asks)
				}
			}
		})
	}
}

// An address that comes late is the answer. When the conversation is deleted after that, New chat asks for a fresh one.
func TestNewChatAsksAgainOnceTheAddressCame(t *testing.T) {
	a, asks := newChatAdapter(t, unnamedCase(besideUnnamed["the ordinary one closed"]))
	reply := &table.LSTable{}
	a.executeTasks = func(context.Context, ...socket.Task) (*table.LSTable, error) { *asks++; return reply, nil }
	startNewChat(t, a)
	a.applyTable(context.Background(), pairing(600))
	a.forgetChat(context.Background(), 600)
	reply = pairing(600)
	if opened := startNewChat(t, a); opened.ID != "600" || opened.ReadOnly || *asks != 2 {
		t.Fatalf("opened %s read-only=%t after asking Facebook %d times", opened.ID, opened.ReadOnly, *asks)
	}
}

// Facebook repeats its pairings on every connect, which is no answer to what New chat asked.
func TestRepeatedPairingDoesNotAskAgain(t *testing.T) {
	a, asks := newChatAdapter(t, newChatCase{paired: 700, held: []heldChat{
		{key: 200, kind: ordinaryChat, at: 50, closed: true}, {key: 700, kind: encryptedChat, at: 100, deleted: true}}})
	a.executeTasks = func(context.Context, ...socket.Task) (*table.LSTable, error) {
		*asks++
		return nil, errors.New("synthetic")
	}
	for range 3 {
		if opened := startNewChat(t, a); opened.ID != "200" || !opened.ReadOnly || *asks != 1 {
			t.Fatalf("opened %s read-only=%t after asking Facebook %d times", opened.ID, opened.ReadOnly, *asks)
		}
		a.applyTable(context.Background(), pairing(700))
	}
}

// With nothing held there was nothing to open, so that attempt doesn't count once the person has written.
func TestNewChatAsksAfterAFailureWithNothingHeld(t *testing.T) {
	a, asks := newChatAdapter(t, newChatCase{})
	fails := true
	a.executeTasks = func(context.Context, ...socket.Task) (*table.LSTable, error) {
		*asks++
		if fails {
			return nil, errors.New("synthetic")
		}
		return &table.LSTable{}, nil
	}
	if _, code := a.startDirect(context.Background(), request{Method: "ui.startDirect", Params: json.RawMessage(`{"personId":"200"}`)}); code != "start_failed" {
		t.Fatalf("start: %q", code)
	}
	fails, *asks = false, 0
	arrived := encryptedEnvelope("first", 500, false, false)
	arrived.Info.Chat.User, arrived.Info.Sender.User = "200", "200"
	a.applyEncrypted(arrived)
	if opened := startNewChat(t, a); opened.ID != "200" || opened.ReadOnly || *asks != 1 || a.chats.messageCount(200) != 1 {
		t.Fatalf("opened %s read-only=%t after asking Facebook %d times", opened.ID, opened.ReadOnly, *asks)
	}
}

// Facebook's answer carries the conversation it just made, and the pairing takes longer than New chat waits. It opens
// to be written in meanwhile, and the pairing then replaces it.
func TestNewChatOpensBeforeALatePairing(t *testing.T) {
	a, _ := newChatAdapter(t, newChatCase{})
	a.executeTasks = func(_ context.Context, tasks ...socket.Task) (*table.LSTable, error) {
		if _, secure := tasks[0].(*socket.CreateWhatsAppThreadTask); !secure {
			return &table.LSTable{}, nil
		}
		return &table.LSTable{
			LSDeleteThenInsertThread:        []*table.LSDeleteThenInsertThread{{ThreadKey: 700, ThreadType: encryptedChat, FolderName: "inbox", LastActivityTimestampMs: time.Now().UnixMilli()}},
			LSAddParticipantIdToGroupThread: []*table.LSAddParticipantIdToGroupThread{{ThreadKey: 700, ContactId: newChatPerson}},
		}, nil
	}
	for range 2 {
		if opened := startNewChat(t, a); opened.ID != "200" || opened.ReadOnly {
			t.Fatalf("opened %s read-only=%t", opened.ID, opened.ReadOnly)
		}
	}
	a.applyTable(context.Background(), pairing(700))
	if opened := startNewChat(t, a); opened.ID != "700" || opened.ReadOnly {
		t.Fatalf("with its address, opened %s read-only=%t", opened.ID, opened.ReadOnly)
	}
	if listed := a.chats.chats(0); len(listed) != 1 || listed[0].ID != "700" {
		t.Fatalf("%d conversations are listed", len(listed))
	}
}

// Facebook gave the person's address to a conversation it hasn't described yet. The one that had it before can't reach
// them, so New chat asks, as when the current one was deleted.
func TestNewChatAsksWhenTheCurrentConversationIsNotDescribed(t *testing.T) {
	a, asks := newChatAdapter(t, newChatCase{paired: 600, held: []heldChat{{key: 600, kind: encryptedChat, messages: 3, at: 100}}})
	a.applyTable(context.Background(), &table.LSTable{LSUpdateThreadAuthorityAndMappingWithOTIDFromJID: []*table.LSUpdateThreadAuthorityAndMappingWithOTIDFromJID{
		{ThreadKey: 700, ThreadJID: newChatPerson}}})
	if listed := listedDirect(a); len(listed) != 0 {
		t.Fatalf("the server would open %v", listed)
	}
	if opened := startNewChat(t, a); opened.ID != "700" || opened.ReadOnly || *asks != 2 || a.chats.messageCount(600) != 3 {
		t.Fatalf("opened %s read-only=%t after asking Facebook %d times", opened.ID, opened.ReadOnly, *asks)
	}
}

// The conversation a person keeps with themselves is nobody's direct conversation.
func TestOwnConversationIsNobodysDirectChat(t *testing.T) {
	a, _ := newChatAdapter(t, newChatCase{})
	a.applyTable(context.Background(), &table.LSTable{LSDeleteThenInsertThread: []*table.LSDeleteThenInsertThread{
		{ThreadKey: 1, ThreadType: ordinaryChat, ThreadName: "Me", FolderName: "inbox", Snippet: "note", LastActivityTimestampMs: 100}}})
	a.chats.threads[1].participants[1] = struct{}{}
	if listed := a.chats.chats(0); len(listed) != 1 || listed[0].DirectWith != "" {
		t.Fatalf("%d conversations are listed: %+v", len(listed), listed)
	}
}

// The encrypted one deleted is the empty one New chat started, so the ordinary one Facebook answers with holds what the
// two have written, none of it deleted.
func TestNewChatAfterDeletingAnEmptyOneOpensTheHistory(t *testing.T) {
	for name, deleted := range map[string]heldChat{
		"empty":                              {key: 700, kind: encryptedChat, at: 900},
		"with a line of Facebook's":          {key: 700, kind: encryptedChat, notices: 1, at: 900},
		"with what came over the connection": {key: 700, kind: encryptedChat, messages: 2, at: 900},
	} {
		t.Run(name, func(t *testing.T) {
			a, asks := newChatAdapter(t, newChatCase{paired: 700, held: []heldChat{deleted}})
			for _, held := range a.chats.messages[700] {
				held.encrypted = !held.notice
			}
			a.forgetChat(context.Background(), 700)
			answer := a.executeTasks
			a.executeTasks = func(ctx context.Context, tasks ...socket.Task) (*table.LSTable, error) {
				reply, err := answer(ctx, tasks...)
				reply.LSDeleteThenInsertThread = []*table.LSDeleteThenInsertThread{
					{ThreadKey: 200, ThreadType: ordinaryChat, FolderName: "archived", Snippet: "see you", LastActivityTimestampMs: 100}}
				return reply, err
			}
			for range 2 {
				if opened := startNewChat(t, a); opened.ID != "200" || opened.ReadOnly || *asks != 1 {
					t.Fatalf("opened %s read-only=%t after asking Facebook %d times", opened.ID, opened.ReadOnly, *asks)
				}
			}
			// One of Facebook's own lines brings the other back, still without anything written in it.
			a.applyTable(context.Background(), &table.LSTable{LSUpsertMessage: []*table.LSUpsertMessage{
				{ThreadKey: 700, MessageId: "line", SenderId: newChatPerson, Text: "A line of Facebook's", TimestampMs: time.Now().Add(time.Minute).UnixMilli(), IsAdminMessage: true}}})
			if opened := startNewChat(t, a); opened.ID != "200" || a.chats.threads[700].deleted {
				t.Fatalf("opened %s with the other back=%t", opened.ID, !a.chats.threads[700].deleted)
			}
		})
	}
}

// A list row without a time, beside an encrypted one that was never deleted.
func TestNewChatCountsHistoryWithoutATime(t *testing.T) {
	a, asks := newChatAdapter(t, newChatCase{paired: 700, held: []heldChat{
		{key: 200, kind: ordinaryChat, folder: "archived", snippet: "see you"}, {key: 700, kind: encryptedChat}}})
	if opened := startNewChat(t, a); opened.ID != "200" || *asks != 0 {
		t.Fatalf("opened %s after asking Facebook %d times", opened.ID, *asks)
	}
}

// An ordinary conversation is with the person it is numbered by, whoever else its participant rows name.
func TestNewChatOpensAnOrdinaryConversationByItsNumber(t *testing.T) {
	a, asks := newChatAdapter(t, newChatCase{held: []heldChat{{key: 200, kind: ordinaryChat, messages: 1, at: 100}}})
	a.chats.threads[200].participants[100] = struct{}{}
	if listed := listedDirect(a); len(listed) != 1 || listed[0] != "200" {
		t.Fatalf("the list names %v for the person", listed)
	}
	if opened := startNewChat(t, a); opened.ID != "200" || *asks != 0 {
		t.Fatalf("opened %s after asking Facebook %d times", opened.ID, *asks)
	}
}

// The ordinary conversation was deleted as part of the encrypted one, which has been started again since. What the
// person writes in the ordinary one after that is nothing the deletion took.
func TestNewChatCountsWhatCameAfterTheDeletion(t *testing.T) {
	ctx := context.Background()
	pair := func(key int64) backupMapping { return backupMapping{JID: newChatPerson, Thread: key} }
	for name, remove := range map[string]func(*adapter){
		"deleted whole": func(a *adapter) { a.forgetChat(ctx, 700) },
		"a part deleted, then the rest": func(a *adapter) {
			a.chats.messages[700]["new"] = &message{id: "new", sender: newChatPerson, text: "new", encrypted: true, timestamp: 300}
			if _, dropped, _ := a.chats.forgetThreadThrough(700, 200); len(dropped) != 3 {
				t.Fatalf("%d messages were deleted", len(dropped))
			}
			a.forgetChat(ctx, 700)
		},
		"deleted in a backup this computer restores": func(a *adapter) {
			delete(a.chats.messages, 700)
			a.chats.adoptBackupIdentity(&backupPageIn{Threads: []backupThread{{Key: 700, DeletedAt: 200, CutOrdinary: 200}}, Mappings: []backupMapping{pair(700)}},
				&backupImportResult{}, &importChanges{})
		},
		"deleted before Facebook numbered it anew": func(a *adapter) {
			a.forgetChat(ctx, 700)
			a.changeIdentity(ctx, func() { a.chats.activateDirect(newChatPerson, 1) })
			a.applyTable(ctx, pairing(800))
		},
	} {
		t.Run(name, func(t *testing.T) {
			a, _ := newChatAdapter(t, newChatCase{held: []heldChat{{key: 200, kind: ordinaryChat, messages: 3, at: 100}}})
			a.applyTable(ctx, pairing(700))
			remove(a)
			current := a.chats.hybrid[newChatPerson]
			a.changeIdentity(ctx, func() { a.chats.activateDirect(newChatPerson, time.Now().Add(time.Minute).UnixMilli()) })
			a.applyTable(ctx, &table.LSTable{LSDeleteThenInsertThread: []*table.LSDeleteThenInsertThread{
				{ThreadKey: 200, ThreadType: ordinaryChat, FolderName: "inbox", Snippet: "see you", LastActivityTimestampMs: 100}}})
			if opened := startNewChat(t, a); opened.ID != strconv.FormatInt(current, 10) {
				t.Fatalf("beside Facebook's old copy, opened %s", opened.ID)
			}
			at := time.Now().Add(time.Second).UnixMilli()
			a.applyTable(ctx, &table.LSTable{
				LSDeleteThenInsertThread: []*table.LSDeleteThenInsertThread{{ThreadKey: 200, ThreadType: ordinaryChat, FolderName: "inbox", Snippet: "again", LastActivityTimestampMs: at}},
				LSUpsertMessage:          []*table.LSUpsertMessage{{ThreadKey: 200, MessageId: "again", SenderId: newChatPerson, Text: "again", TimestampMs: at}}})
			if opened := startNewChat(t, a); opened.ID != "200" {
				t.Fatalf("with something new in the ordinary one, opened %s", opened.ID)
			}
		})
	}
}

// The conversation at the address was deleted and started again, empty, before Facebook named the older one. That one's
// messages were never deleted, so they stay, after a restart too.
func TestLateAddressKeepsTheMessagesOfTheOlderConversation(t *testing.T) {
	ctx := context.Background()
	a, _ := newChatAdapter(t, newChatCase{})
	a.executeTasks = func(context.Context, ...socket.Task) (*table.LSTable, error) { return &table.LSTable{}, nil }
	a.applyTable(ctx, &table.LSTable{LSDeleteThenInsertThread: []*table.LSDeleteThenInsertThread{{ThreadKey: 600, ThreadType: encryptedChat, FolderName: "inbox", LastActivityTimestampMs: 100}},
		LSAddParticipantIdToGroupThread: []*table.LSAddParticipantIdToGroupThread{{ThreadKey: 600, ContactId: 1}, {ThreadKey: 600, ContactId: newChatPerson}}})
	for _, at := range []int64{98, 99, 100} {
		old := encryptedEnvelope(fmt.Sprintf("old%d", at), at, false, false)
		a.chats.mu.Lock()
		if a.chats.messages[600] == nil {
			a.chats.messages[600] = map[string]*message{}
		}
		a.chats.messages[600][old.Info.ID] = &message{id: old.Info.ID, sender: newChatPerson, text: "hi", encrypted: true, timestamp: at}
		a.chats.mu.Unlock()
		if err := a.kept.rememberChecked(ctx, 600, old.Info.ID, newChatPerson, "hi", "", at); err != nil {
			t.Fatal(err)
		}
	}
	arrived := encryptedEnvelope("since", 500, false, false)
	arrived.Info.Chat.User, arrived.Info.Sender.User = "200", "200"
	a.applyEncrypted(arrived)
	if opened := startNewChat(t, a); opened.ID != "200" {
		t.Fatalf("opened %s", opened.ID)
	}
	a.forgetChat(ctx, 200)
	startNewChat(t, a)
	a.applyTable(ctx, pairing(600))
	for _, when := range []string{"named", "after a restart"} {
		if a.chats.messageCount(600) != 3 || storedMessages(t, a, 600) != 3 {
			t.Fatalf("%s: %d messages are held, %d stored", when, a.chats.messageCount(600), storedMessages(t, a, 600))
		}
		restartIdentityAdapter(t, a)
	}
}

// Deleting the encrypted one again, with nothing of the ordinary one in it, doesn't reach what has been written in the
// ordinary one since the deletion that did.
func TestNewChatCountsWhatCameBetweenTwoDeletions(t *testing.T) {
	ctx := context.Background()
	ordinary := &table.LSTable{
		LSDeleteThenInsertThread: []*table.LSDeleteThenInsertThread{{ThreadKey: 200, ThreadType: ordinaryChat, FolderName: "inbox", Snippet: "again", LastActivityTimestampMs: 300}},
		LSUpsertMessage:          []*table.LSUpsertMessage{{ThreadKey: 200, MessageId: "again", SenderId: newChatPerson, Text: "again", TimestampMs: 300}}}
	for name, again := range map[string]func(*adapter){
		"deleted here": func(a *adapter) { a.forgetChat(ctx, 700) },
		"deleted in a backup": func(a *adapter) {
			a.changeIdentity(ctx, func() {
				a.chats.adoptBackupIdentity(&backupPageIn{Threads: []backupThread{{Key: 700, DeletedAt: 400}}}, &backupImportResult{}, &importChanges{})
			})
		},
	} {
		t.Run(name, func(t *testing.T) {
			a, asks := newChatAdapter(t, newChatCase{held: []heldChat{{key: 200, kind: ordinaryChat, messages: 3, at: 100}}})
			a.applyTable(ctx, pairing(700))
			a.changeIdentity(ctx, func() { a.chats.forgetThreadThrough(700, 200) })
			a.changeIdentity(ctx, func() { a.chats.activateDirect(newChatPerson, 250) })
			a.applyTable(ctx, ordinary)
			again(a)
			a.changeIdentity(ctx, func() { a.chats.activateDirect(newChatPerson, time.Now().Add(time.Minute).UnixMilli()) })
			if opened := startNewChat(t, a); opened.ID != "200" || *asks != 0 {
				t.Fatalf("opened %s after asking Facebook %d times", opened.ID, *asks)
			}
		})
	}
}

// Deleted in the backup with the ordinary one's messages in it, and later here without them: Facebook's old copy is still
// what was deleted.
func TestNewChatKnowsAnEarlierDeletionFromABackup(t *testing.T) {
	ctx := context.Background()
	a, _ := newChatAdapter(t, newChatCase{paired: 700, held: []heldChat{{key: 700, kind: encryptedChat, at: 900}}})
	a.forgetChat(ctx, 700)
	a.changeIdentity(ctx, func() {
		a.chats.adoptBackupIdentity(&backupPageIn{Threads: []backupThread{{Key: 700, Deleted: true, DeletedAt: 200, CutOrdinary: 200}}}, &backupImportResult{}, &importChanges{})
		a.chats.activateDirect(newChatPerson, time.Now().Add(time.Minute).UnixMilli())
	})
	a.applyTable(ctx, &table.LSTable{LSDeleteThenInsertThread: []*table.LSDeleteThenInsertThread{
		{ThreadKey: 200, ThreadType: ordinaryChat, FolderName: "inbox", Snippet: "see you", LastActivityTimestampMs: 100}}})
	if opened := startNewChat(t, a); opened.ID != "700" {
		t.Fatalf("opened %s", opened.ID)
	}
}

// A conversation saved before this field existed reads the same as one saved now, so none is rewritten for it.
func TestSavedConversationLeavesOutWhatNoDeletionTook(t *testing.T) {
	if saved, err := json.Marshal(savedThread{Key: 700}); err != nil || strings.Contains(string(saved), "CutOrdinary") {
		t.Fatalf("saved as %s", saved)
	}
}

// The two were joined and deleted, and Facebook gives the person a new number since. Its old copy of the ordinary one is
// still what was deleted, whether it comes before the new number or after.
func TestNewNumberAfterADeletionLeavesFacebooksOldCopy(t *testing.T) {
	ctx := context.Background()
	old := func() *table.LSTable {
		return &table.LSTable{
			LSDeleteThenInsertThread: []*table.LSDeleteThenInsertThread{{ThreadKey: 200, ThreadType: ordinaryChat, FolderName: "archived", Snippet: "see you", LastActivityTimestampMs: 100}},
			LSUpsertMessage:          []*table.LSUpsertMessage{{ThreadKey: 200, MessageId: "m200-0", SenderId: newChatPerson, Text: "hi", TimestampMs: 100}}}
	}
	joinedThenDeleted := func(t *testing.T) (*adapter, *int) {
		a, asks := newChatAdapter(t, newChatCase{held: []heldChat{{key: 200, kind: ordinaryChat, folder: "archived", messages: 3, snippet: "see you", at: 100}}})
		a.applyTable(ctx, pairing(700))
		a.forgetChat(ctx, 700)
		return a, asks
	}
	t.Run("with Facebook's answer", func(t *testing.T) {
		a, _ := joinedThenDeleted(t)
		a.executeTasks = func(_ context.Context, tasks ...socket.Task) (*table.LSTable, error) {
			if _, secure := tasks[0].(*socket.CreateWhatsAppThreadTask); secure {
				return pairing(800), nil
			}
			rows := old()
			rows.LSUpsertMessage = nil
			return rows, nil
		}
		for _, when := range []string{"asked", "again", "after a restart"} {
			if when == "after a restart" {
				restartIdentityAdapter(t, a)
				a.chats.setSecure(true)
			}
			if opened := startNewChat(t, a); opened.ID != "800" || opened.ReadOnly {
				t.Fatalf("%s: opened %s read-only=%t", when, opened.ID, opened.ReadOnly)
			}
		}
	})
	t.Run("after the old copy", func(t *testing.T) {
		a, _ := joinedThenDeleted(t)
		a.executeTasks = func(context.Context, ...socket.Task) (*table.LSTable, error) { return &table.LSTable{}, nil }
		startNewChat(t, a)
		a.applyTable(ctx, old())
		a.applyTable(ctx, pairing(800))
		for _, when := range []string{"paired", "after a restart"} {
			if a.chats.messageCount(800) != 0 || storedMessages(t, a, 800) != 0 || a.chats.threads[800].snippet != "" {
				t.Fatalf("%s: %d deleted messages are back, %d stored, with %q in the list", when, a.chats.messageCount(800), storedMessages(t, a, 800), a.chats.threads[800].snippet)
			}
			restartIdentityAdapter(t, a)
		}
	})
}

// The conversation Facebook names holds nothing older but a line of Facebook's, so the deletion still covers what comes
// to it from before.
func TestLateAddressTakesTheDeletionPastFacebooksLine(t *testing.T) {
	ctx := context.Background()
	a, _ := newChatAdapter(t, newChatCase{held: []heldChat{{key: 600, kind: encryptedChat, notices: 1, at: 100}, {key: 200, kind: encryptedChat, at: 900}}})
	a.changeIdentity(ctx, func() { a.chats.forgetThreadThrough(200, 900); a.chats.activateDirect(newChatPerson, 1000) })
	a.applyTable(ctx, pairing(600))
	if reached := a.chats.threads[600].deletedAt; reached != 900 {
		t.Fatalf("the deletion reaches %d", reached)
	}
}

// How far each deletion of ordinary messages reached, the furthest kept.
func TestFurthestDeletionOfOrdinaryMessagesIsKept(t *testing.T) {
	s := newStore()
	s.get(700)
	s.messages[700] = map[string]*message{"a": {id: "a", timestamp: 100}, "b": {id: "b", timestamp: 300}, "c": {id: "c", timestamp: 500}}
	s.forgetThreadThrough(700, 200)
	s.forgetThreadThrough(700, 400)
	if reached := s.threads[700].cutOrdinary; reached != 400 {
		t.Fatalf("after two deletions it reaches %d", reached)
	}
	s.adoptBackupIdentity(&backupPageIn{Threads: []backupThread{{Key: 700, DeletedAt: 200, CutOrdinary: 200}}}, &backupImportResult{}, &importChanges{})
	if reached := s.threads[700].cutOrdinary; reached != 400 {
		t.Fatalf("after an older backup it reaches %d", reached)
	}
}

// The encrypted one was deleted without anything ordinary in it and started again. What the person wrote in the ordinary
// one before that deletion was never deleted, so a new number takes it along.
func TestNewNumberTakesTheOrdinaryHistoryAlong(t *testing.T) {
	ctx := context.Background()
	a, _ := newChatAdapter(t, newChatCase{paired: 700, held: []heldChat{{key: 700, kind: encryptedChat, at: 90}}})
	a.forgetChat(ctx, 700)
	a.changeIdentity(ctx, func() { a.chats.activateDirect(newChatPerson, time.Now().Add(time.Minute).UnixMilli()) })
	a.applyTable(ctx, &table.LSTable{
		LSDeleteThenInsertThread: []*table.LSDeleteThenInsertThread{{ThreadKey: 200, ThreadType: ordinaryChat, FolderName: "archived", Snippet: "see you", LastActivityTimestampMs: 100}},
		LSUpsertMessage:          []*table.LSUpsertMessage{{ThreadKey: 200, MessageId: "m200-0", SenderId: newChatPerson, Text: "hi", TimestampMs: 100}}})
	a.applyTable(ctx, pairing(800))
	for _, when := range []string{"paired", "after a restart"} {
		if a.chats.messageCount(800) != 1 || storedMessages(t, a, 800) != 1 {
			t.Fatalf("%s: %d messages are held, %d stored", when, a.chats.messageCount(800), storedMessages(t, a, 800))
		}
		restartIdentityAdapter(t, a)
	}
}

// Two encrypted ones were deleted with ordinary messages in them, and Facebook has named an older one, never deleted.
// Its messages count, and Facebook's copy of the ordinary one is what the further of the two deletions took.
func TestNewChatPrefersWhatWasNeverDeleted(t *testing.T) {
	// A map's order changes from one walk to the next.
	for range 10 {
		a, _ := newChatAdapter(t, newChatCase{paired: 600, held: []heldChat{
			{key: 600, kind: encryptedChat, messages: 2, at: 90}, {key: 200, kind: ordinaryChat, messages: 1, at: 300},
			{key: 700, kind: encryptedChat, at: 200, deleted: true}, {key: 800, kind: encryptedChat, at: 400, deleted: true}}})
		a.chats.threads[700].cutOrdinary, a.chats.threads[800].cutOrdinary = 200, 400
		if opened := startNewChat(t, a); opened.ID != "600" {
			t.Fatalf("opened %s", opened.ID)
		}
	}
}

// The stand-in's deletion took ordinary messages, but the conversation Facebook names holds older encrypted ones, which
// no deletion reached.
func TestLateAddressKeepsEncryptedMessagesPastAnOrdinaryDeletion(t *testing.T) {
	ctx := context.Background()
	a, _ := newChatAdapter(t, newChatCase{held: []heldChat{{key: 600, kind: encryptedChat, messages: 2, at: 100}, {key: 200, kind: encryptedChat, at: 900}}})
	for _, held := range a.chats.messages[600] {
		held.encrypted = true
	}
	a.changeIdentity(ctx, func() { a.chats.forgetThreadThrough(200, 900); a.chats.activateDirect(newChatPerson, 1000) })
	a.chats.threads[200].cutOrdinary = 900
	a.applyTable(ctx, pairing(600))
	if current := a.chats.threads[600]; a.chats.messageCount(600) != 2 || current.deletedAt != 0 || current.cutOrdinary != 900 {
		t.Fatalf("%d messages are left, deleted through %d, ordinary ones through %d", a.chats.messageCount(600), current.deletedAt, current.cutOrdinary)
	}
}

// Facebook names the real conversation late, with a line for the list and none of its messages. No deletion reaches it,
// so the line stays.
func TestLateAddressKeepsTheListLine(t *testing.T) {
	ctx := context.Background()
	for name, deletedAt := range map[string]int64{"nothing deleted": 0, "deleted before it": 900} {
		t.Run(name, func(t *testing.T) {
			a, _ := newChatAdapter(t, newChatCase{held: []heldChat{{key: 200, kind: encryptedChat, at: 1000}}})
			a.chats.threads[200].deletedAt = deletedAt
			rows := pairing(700)
			rows.LSDeleteThenInsertThread = []*table.LSDeleteThenInsertThread{{ThreadKey: 700, ThreadType: encryptedChat, FolderName: "inbox", Snippet: "hello", LastActivityTimestampMs: 2000}}
			a.applyTable(ctx, rows)
			for _, when := range []string{"paired", "after a restart"} {
				if current := a.chats.threads[700]; current.snippet != "hello" || current.deletedAt != deletedAt {
					t.Fatalf("%s: the line is %q, deleted through %d", when, current.snippet, current.deletedAt)
				}
				restartIdentityAdapter(t, a)
			}
		})
	}
}
