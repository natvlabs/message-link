package main

import (
	"context"
	"fmt"
	"slices"
	"strings"
	"testing"
	"testing/synctest"
	"time"

	"go.mau.fi/mautrix-meta/pkg/messagix"
	"go.mau.fi/mautrix-meta/pkg/messagix/table"
)

// A group with one message from the ordinary connection, held at 1000. Person 6 wrote it, 7 reads along, 5 is this account.
func openStreamAdapter(t *testing.T) (*adapter, *historyRecoveryBuffer) {
	t.Helper()
	a, events := activityAdapter(t, table.GROUP_THREAD)
	a.chats.apply(&table.LSTable{LSAddParticipantIdToGroupThread: []*table.LSAddParticipantIdToGroupThread{
		{ThreadKey: 4, ContactId: 5}, {ThreadKey: 4, ContactId: 6}, {ThreadKey: 4, ContactId: 7}}})
	return a, events
}

func streamedText(id string, at int64) *messagix.OpenStreamUpdateEvent {
	return &messagix.OpenStreamUpdateEvent{Messages: []*table.LSInsertMessage{{ThreadKey: 4, MessageId: id, SenderId: 6, Text: id, TimestampMs: at}}}
}

func liveRow(id string, at int64) *table.LSTable {
	return &table.LSTable{LSInsertMessage: []*table.LSInsertMessage{{ThreadKey: 4, MessageId: id, SenderId: 6, Text: id, TimestampMs: at}}}
}

func announced(t *testing.T, events *historyRecoveryBuffer, id string) int {
	t.Helper()
	messages, history := changedFor4(t, events)
	return liveCount(messages, history, id)
}

func TestStreamedMessageIsAnnouncedOnce(t *testing.T) {
	for name, repeat := range map[string]func(*adapter){
		"live":     func(a *adapter) { a.handle(t.Context(), liveRow("text", 5000)) },
		"history":  func(a *adapter) { a.handle(t.Context(), socketPage(textRow("text", 5000))) },
		"streamed": func(a *adapter) { a.handle(t.Context(), streamedText("text", 5000)) },
		"live first, then streamed again": func(a *adapter) {
			a.handle(t.Context(), liveRow("text", 5000))
			a.handle(t.Context(), streamedText("text", 5000))
		},
	} {
		t.Run(name, func(t *testing.T) {
			a, events := openStreamAdapter(t)
			a.handle(t.Context(), streamedText("text", 5000))
			if announced(t, events, "text") != 1 {
				t.Fatal("the message wasn't announced when it came")
			}
			if chat, ok := a.chats.chatByKey(4); !ok || chat.Preview != "text" {
				t.Fatal("the conversation list didn't move")
			}
			repeat(a)
			if got := announced(t, events, "text"); got != 1 {
				t.Fatalf("announced %d times", got)
			}
		})
	}
}

func TestStreamedReceiptOnlyMarksWhoHasSeenIt(t *testing.T) {
	a, events := openStreamAdapter(t)
	receipt := func(person, upTo int64) {
		a.handle(t.Context(), &messagix.OpenStreamUpdateEvent{Receipts: []*table.LSUpdateReadReceipt{
			{ThreadKey: 4, ContactId: person, ReadWatermarkTimestampMs: upTo, ReadActionTimestampMs: upTo + 1}}})
	}
	before, _ := a.chats.chatByKey(4)
	receipt(7, 1500)
	events.mu.Lock()
	text := events.String()
	events.mu.Unlock()
	if !strings.Contains(text, `"receipts":{"4":["mid:old"]}`) || strings.Contains(text, `"messages"`) || strings.Contains(text, `"chats"`) {
		t.Fatalf("a receipt must only redraw the messages it covers: %s", text)
	}
	if seen := a.chats.history(4, 0)[0].SeenBy; len(seen) != 1 || seen[0] != "7" {
		t.Fatalf("seen by %v", seen)
	}
	receipt(7, 1200) // Older.
	receipt(5, 1500) // This account, on another device.
	receipt(8, 1500) // Nobody known here.
	events.mu.Lock()
	again := events.String()
	events.mu.Unlock()
	after, _ := a.chats.chatByKey(4)
	if again != text || after.ReadAt != before.ReadAt || after.Unread != before.Unread {
		t.Fatal("an old, own or unknown receipt changed something")
	}
}

// The stream names a text but can't carry the photo before it. Whichever way the ordinary connection then says that the
// conversation moved, the page is still read from the last message it confirmed itself.
func TestStreamedTextDoesNotHideAnEarlierPhoto(t *testing.T) {
	row := movedRow(9003)
	for name, moved := range map[string]*table.LSTable{"row alone": row, "row with a preview": previewOf("text", 9000)} {
		t.Run(name, func(t *testing.T) {
			synctest.Test(t, func(t *testing.T) {
				a, events := openStreamAdapter(t)
				var anchors []string
				a.fetch = func(_ context.Context, _ int64, anchor pageAnchor) (*table.LSTable, error) {
					anchors = append(anchors, anchor.id)
					return socketPage(textRow("mid:old", 1000), textRow("photo", 5000), textRow("text", 9000)), nil
				}
				a.handle(t.Context(), streamedText("text", 9000))
				a.handle(t.Context(), moved)
				time.Sleep(activityCatchUpGap)
				if len(anchors) != 1 || anchors[0] == "" {
					t.Fatalf("read %d pages, want one", len(anchors))
				}
				if name == "row alone" && anchors[0] != "mid:old" {
					t.Fatal("the read must start where the ordinary connection's own messages end")
				}
				if announced(t, events, "photo") != 1 || announced(t, events, "text") != 1 {
					t.Fatalf("announced the photo %d times and the text %d times", announced(t, events, "photo"), announced(t, events, "text"))
				}
				// The page confirmed both, so nothing is owed any more.
				a.handle(t.Context(), movedRow(9004))
				time.Sleep(time.Hour)
				if len(anchors) != 1 {
					t.Fatalf("read %d pages after everything was confirmed", len(anchors))
				}
			})
		})
	}
}

// The first read finds nothing, more text is streamed meanwhile, and the gap is still closed by the retry.
func TestStreamedTextKeepsAnUnansweredGapOpen(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		a, events := openStreamAdapter(t)
		reads := 0
		a.fetch = func(context.Context, int64, pageAnchor) (*table.LSTable, error) {
			reads++
			if reads == 1 {
				go a.handle(context.Background(), streamedText("second", 12000))
				return &table.LSTable{}, nil
			}
			return socketPage(textRow("photo", 5000), textRow("first", 9000), textRow("second", 12000)), nil
		}
		a.handle(t.Context(), streamedText("first", 9000))
		a.handle(t.Context(), previewOf("first", 9000))
		time.Sleep(3 * activityCatchUpGap)
		if reads != 2 {
			t.Fatalf("read %d pages, want the read and its retry", reads)
		}
		for _, id := range []string{"photo", "first", "second"} {
			if got := announced(t, events, id); got != 1 {
				t.Fatalf("announced %s %d times", id, got)
			}
		}
	})
}

func TestStreamedMessageLeavesHintsAsTheyWere(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		a, _ := openStreamAdapter(t)
		hintChat(a, 4, table.GROUP_THREAD, time.Minute)
		now := time.Now().UnixMilli()
		var anchors []string
		a.fetch = func(_ context.Context, _ int64, anchor pageAnchor) (*table.LSTable, error) {
			anchors = append(anchors, anchor.id)
			return socketPage(textRow("anchor", now-60000), textRow("text", now)), nil
		}
		a.handle(t.Context(), streamedText("text", now))
		if len(anchors) != 0 {
			t.Fatal("a streamed message must not cause a read")
		}
		a.handle(t.Context(), &messagix.MailboxChangeEvent{})
		synctest.Wait()
		a.activity.mu.Lock()
		reads, misses := len(a.activity.hints.reads), a.activity.hints.misses
		a.activity.mu.Unlock()
		if len(anchors) != 1 || anchors[0] != "anchor" || reads != 1 || misses != 0 {
			t.Fatalf("anchors=%v reads=%d misses=%d", anchors, reads, misses)
		}
	})
}

func TestStreamedMessageAnswersNoHistoryRequest(t *testing.T) {
	a, _ := openStreamAdapter(t)
	revision := a.chats.revision(4)
	held, _ := a.chats.pageHeld(4, 0, 50)
	a.handle(t.Context(), streamedText("text", 5000))
	if a.chats.revision(4) != revision {
		t.Fatal("a request waiting for its page would take the message for it")
	}
	if now, enough := a.chats.pageHeld(4, 0, 2); now != held || enough {
		t.Fatal("a page with a possible gap must still be asked for")
	}
	a.handle(t.Context(), socketPage(textRow("text", 5000)))
	if _, enough := a.chats.pageHeld(4, 0, 2); a.chats.revision(4) == revision || !enough {
		t.Fatal("the ordinary connection's copy must count")
	}
}

func TestStreamLeavesOtherConversationsToTheOrdinaryConnection(t *testing.T) {
	group := func(change func(*table.LSDeleteThenInsertThread)) *table.LSTable {
		row := &table.LSDeleteThenInsertThread{ThreadKey: 4, ThreadType: table.GROUP_THREAD, LastActivityTimestampMs: 1000}
		change(row)
		return &table.LSTable{LSDeleteThenInsertThread: []*table.LSDeleteThenInsertThread{row}}
	}
	for name, setup := range map[string]*table.LSTable{
		"archived":     {LSMoveThreadToArchivedFolder: []*table.LSMoveThreadToArchivedFolder{{ThreadKey: 4}}},
		"pending":      group(func(row *table.LSDeleteThenInsertThread) { row.FolderName = "pending" }),
		"marketplace":  group(func(row *table.LSDeleteThenInsertThread) { row.ThreadType = table.MARKETPLACE }),
		"encrypted":    group(func(row *table.LSDeleteThenInsertThread) { row.ThreadType = table.ENCRYPTED_OVER_WA_GROUP }),
		"disappearing": group(func(row *table.LSDeleteThenInsertThread) { row.IsDisappearingMode = true }),
		"paired":       {LSVerifyHybridThreadExists: []*table.LSVerifyHybridThreadExists{{ThreadJID: 4, ThreadKey: 44}}},
		"deleted":      {LSDeleteThread: []*table.LSDeleteThread{{ThreadKey: 4}}},
	} {
		t.Run(name, func(t *testing.T) {
			a, events := openStreamAdapter(t)
			a.handle(t.Context(), setup)
			before, held := a.chats.chatByKey(4)
			update := streamedText("text", 5000)
			update.Receipts = []*table.LSUpdateReadReceipt{{ThreadKey: 4, ContactId: 7, ReadWatermarkTimestampMs: 1500}}
			events.mu.Lock()
			sent := events.String()
			events.mu.Unlock()
			a.handle(t.Context(), update)
			after, still := a.chats.chatByKey(4)
			events.mu.Lock()
			defer events.mu.Unlock()
			if events.String() != sent || held != still || before.Preview != after.Preview || before.Archived != after.Archived {
				t.Fatal("the stream changed a conversation it must leave alone")
			}
		})
	}
}

func TestStreamSkipsWhatItCannotPlace(t *testing.T) {
	a, events := openStreamAdapter(t)
	a.handle(t.Context(), liveRow("edited", 4000))
	a.handle(t.Context(), &table.LSTable{LSEditMessage: []*table.LSEditMessage{{MessageID: "edited", Text: "corrected", EditCount: 1}}})
	a.handle(t.Context(), liveRow("removed", 4500))
	a.handle(t.Context(), &table.LSTable{LSDeleteMessage: []*table.LSDeleteMessage{{ThreadKey: 4, MessageId: "removed"}}})
	events.mu.Lock()
	sent := events.String()
	events.mu.Unlock()

	message := func(change func(*table.LSInsertMessage)) *messagix.OpenStreamUpdateEvent {
		update := streamedText("text", 5000)
		change(update.Messages[0])
		return update
	}
	for name, update := range map[string]*messagix.OpenStreamUpdateEvent{
		"already edited":       streamedText("edited", 4000),
		"already removed":      streamedText("removed", 4500),
		"own":                  message(func(row *table.LSInsertMessage) { row.SenderId = 5 }),
		"unknown sender":       message(func(row *table.LSInsertMessage) { row.SenderId = 8 }),
		"unknown conversation": message(func(row *table.LSInsertMessage) { row.ThreadKey = 99 }),
		"before all held":      streamedText("ancient", 900),
	} {
		a.handle(t.Context(), update)
		events.mu.Lock()
		if events.String() != sent {
			t.Errorf("%s: something was announced", name)
		}
		events.mu.Unlock()
	}
	for _, shown := range a.chats.history(4, 0) {
		if shown.ID == "edited" && shown.Text != "corrected" {
			t.Error("a repeat undid an edit")
		}
	}
	if _, known := a.chats.chatByKey(99); known {
		t.Error("a conversation was made up")
	}
}

func TestCatchUpAnnouncesOutOfOrderStreamedTextOnce(t *testing.T) {
	for _, read := range []bool{false, true} {
		t.Run(fmt.Sprintf("read_elsewhere_%v", read), func(t *testing.T) {
			synctest.Test(t, func(t *testing.T) {
				a, events := openStreamAdapter(t)
				if read {
					a.handle(t.Context(), &table.LSTable{LSUpdateOrInsertThread: []*table.LSUpdateOrInsertThread{
						{ThreadKey: 4, ThreadType: table.GROUP_THREAD, LastActivityTimestampMs: 1000, LastReadWatermarkTimestampMs: 6000}}})
				}
				a.fetch = func(context.Context, int64, pageAnchor) (*table.LSTable, error) {
					return socketPage(textRow("earlier", 5000), textRow("later", 9000)), nil
				}
				a.handle(t.Context(), streamedText("later", 9000))
				a.handle(t.Context(), streamedText("earlier", 5000))
				a.handle(t.Context(), previewOf("later", 9000))
				synctest.Wait()
				want := 1
				if read {
					want = 0
				}
				if got := announced(t, events, "earlier"); got != want || announced(t, events, "later") != 1 {
					t.Fatalf("announced earlier %d times, want %d, later %d times, want 1", got, want, announced(t, events, "later"))
				}
			})
		})
	}
}

func TestStreamedMessageOlderThanWhatIsKnownIsNotNews(t *testing.T) {
	a, events := openStreamAdapter(t)
	a.handle(t.Context(), liveRow("newer", 5000))
	a.handle(t.Context(), streamedText("between", 3000))
	messages, history := changedFor4(t, events)
	if !slices.Contains(messages, "between") || !slices.Contains(history, "between") {
		t.Fatal("a message older than the newest held must be shown without being announced")
	}
	a, events = openStreamAdapter(t)
	a.handle(t.Context(), &table.LSTable{LSUpdateOrInsertThread: []*table.LSUpdateOrInsertThread{
		{ThreadKey: 4, ThreadType: table.GROUP_THREAD, LastActivityTimestampMs: 1000, LastReadWatermarkTimestampMs: 6000}}})
	a.handle(t.Context(), streamedText("read elsewhere", 5000))
	if _, history = changedFor4(t, events); !slices.Contains(history, "read elsewhere") {
		t.Fatal("a message this account already read must not be announced")
	}
}

func TestStreamOnlyRemovesWhatItBrought(t *testing.T) {
	remove := func(id string) *messagix.OpenStreamUpdateEvent {
		return &messagix.OpenStreamUpdateEvent{Removed: []*table.LSDeleteMessage{{ThreadKey: 4, MessageId: id}}}
	}
	a, _ := openStreamAdapter(t)
	a.handle(t.Context(), streamedText("text", 5000))
	a.handle(t.Context(), remove("text"))
	a.handle(t.Context(), streamedText("text", 5000))
	a.handle(t.Context(), remove("mid:old"))
	a.handle(t.Context(), remove("never seen"))
	a.handle(t.Context(), liveRow("never seen", 6000))
	var held []string
	for _, shown := range a.chats.history(4, 0) {
		held = append(held, shown.ID)
	}
	if fmt.Sprint(held) != "[mid:old never seen]" {
		t.Fatalf("held %v", held)
	}
}

func TestStreamedMessageIsKeptOnlyOnceConfirmed(t *testing.T) {
	a, _ := openStreamAdapter(t)
	kept, err := openAccountMessageStore(t.Context(), freshKeptPath(t, t.TempDir()), 5)
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { _ = kept.db.Close() })
	a.kept = kept
	rows := func() (count int) {
		if err := a.kept.db.QueryRow(`SELECT COUNT(*) FROM encrypted_message WHERE id = 'text'`).Scan(&count); err != nil {
			t.Fatal(err)
		}
		return count
	}
	a.handle(t.Context(), streamedText("text", 5000))
	if rows() != 0 {
		t.Fatal("the next start would take the gap before this message for filled")
	}
	a.handle(t.Context(), socketPage(textRow("text", 5000)))
	if rows() != 1 {
		t.Fatal("the confirmed message wasn't kept")
	}
}

func TestStreamLogsNamesNothing(t *testing.T) {
	read := captureHelperLog(t)
	a, _ := openStreamAdapter(t)
	a.handle(t.Context(), &messagix.OpenStreamStatusEvent{State: messagix.OpenStreamFallback, Reason: messagix.OpenStreamGap, CatchUp: true,
		Messages: 3, Receipts: 2, Removed: 1, Skipped: 4})
	a.handle(t.Context(), streamedText("private words", time.Now().UnixMilli()))
	unknown := streamedText("private words too", 5000)
	unknown.Messages[0].SenderId = 987654
	a.handle(t.Context(), unknown)
	text := read()
	for _, want := range []string{"open stream state=fallback reason=gap catchup=yes messages=3 receipts=2 removed=1 skipped=4\n",
		"source=stream group=237 n=1 ", "open stream left messages=1 receipts=0 removed=0\n"} {
		if !strings.Contains(text, want) {
			t.Errorf("missing %q in %q", want, text)
		}
	}
	for _, private := range []string{"private", "987654"} {
		if strings.Contains(text, private) {
			t.Errorf("the log names %q", private)
		}
	}
}
