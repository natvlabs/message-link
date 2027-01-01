package main

import (
	"context"
	"encoding/json"
	"fmt"
	"strings"
	"sync/atomic"
	"testing"
	"testing/synctest"
	"time"

	"go.mau.fi/mautrix-meta/pkg/messagix"
	"go.mau.fi/mautrix-meta/pkg/messagix/table"
)

// A conversation held up to a message at 1000, on a live socket, with what the helper announces captured.
func activityAdapter(t *testing.T, kind table.ThreadType) (*adapter, *historyRecoveryBuffer) {
	t.Helper()
	a := recentTestAdapter(t)
	events := &historyRecoveryBuffer{}
	a.out.encoder = json.NewEncoder(events)
	a.chats.setSelf(5)
	a.chats.apply(&table.LSTable{
		LSDeleteThenInsertThread: []*table.LSDeleteThenInsertThread{{ThreadKey: 4, ThreadType: kind, LastActivityTimestampMs: 1000}},
		LSUpsertMessage:          []*table.LSUpsertMessage{{ThreadKey: 4, MessageId: "mid:old", SenderId: 6, Text: "earlier", TimestampMs: 1000}},
	})
	a.socketLive.Store(true)
	return a, events
}

// What messagix passes on after re-reading the mailbox: the conversation's row alone, with no message in it.
func movedRow(activity int64) *table.LSTable {
	return &table.LSTable{
		LSDeleteThenInsertThread: []*table.LSDeleteThenInsertThread{{ThreadKey: 4, ThreadType: table.GROUP_THREAD, LastActivityTimestampMs: activity}},
	}
}

func newestPage(key int64) *table.LSTable {
	return &table.LSTable{LSUpsertMessage: []*table.LSUpsertMessage{
		{ThreadKey: key, MessageId: "mid:old", SenderId: 6, Text: "earlier", TimestampMs: 1000},
		{ThreadKey: key, MessageId: "mid:new", SenderId: 6, Text: "later", TimestampMs: 5000},
	}}
}

func TestActivityCatchUpRecoversPhotoBeforeInboxPreview(t *testing.T) {
	a, events := activityAdapter(t, table.GROUP_THREAD)
	preview := movedRow(22000)
	preview.LSUpsertMessage = []*table.LSUpsertMessage{
		{ThreadKey: 4, MessageId: "text", SenderId: 6, Text: "later", TimestampMs: 22000},
	}
	a.fetch = func(ctx context.Context, key int64, anchor pageAnchor) (*table.LSTable, error) {
		return &table.LSTable{
			LSUpsertMessage: []*table.LSUpsertMessage{
				{ThreadKey: key, MessageId: "older", SenderId: 6, Text: "history", TimestampMs: 500},
				{ThreadKey: key, MessageId: "photo", SenderId: 6, TimestampMs: 5000},
				{ThreadKey: key, MessageId: "text", SenderId: 6, Text: "later", TimestampMs: 22000},
				{ThreadKey: key, MessageId: "echo", SenderId: 5, Text: "mine", TimestampMs: 23000},
			},
			LSInsertBlobAttachment: []*table.LSInsertBlobAttachment{{ThreadKey: key, MessageId: "photo",
				AttachmentFbid: "image", AttachmentType: table.AttachmentTypeImage,
				PreviewUrl: "https://example.test/photo.jpg", PreviewWidth: 4, PreviewHeight: 3}},
		}, nil
	}
	a.handle(context.Background(), preview)
	waitFor(t, "the missing photo", func() bool {
		messages, _ := changedFor4(t, events)
		return contains(messages, "photo")
	})
	page := a.chats.historyBefore(4, 0, 10)
	if len(page) != 5 || page[2].ID != "photo" || len(page[2].Media) != 1 || page[3].ID != "text" {
		t.Fatal("expected one photo before the preview text")
	}
	messages, history := changedFor4(t, events)
	if liveCount(messages, history, "text") != 1 || liveCount(messages, history, "photo") != 1 ||
		!contains(history, "older") || liveCount(messages, history, "echo") != 1 {
		t.Fatalf("fresh rows should sync once and older rows remain history, history=%v", history)
	}
}

func TestActivityCatchUpAfterReplyOnAnotherDevice(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		a, events := activityAdapter(t, table.GROUP_THREAD)
		preview := movedRow(9000)
		preview.LSUpsertMessage = []*table.LSUpsertMessage{{ThreadKey: 4, MessageId: "reply", SenderId: 5, TimestampMs: 9000}}
		a.fetch = func(context.Context, int64, pageAnchor) (*table.LSTable, error) { return newestPage(4), nil }
		a.handle(t.Context(), preview)
		time.Sleep(time.Second)
		messages, history := changedFor4(t, events)
		if liveCount(messages, history, "mid:new") != 1 || liveCount(messages, history, "reply") != 0 {
			t.Fatalf("expected only the skipped incoming message as live, messages=%v history=%v", messages, history)
		}
	})
}

func TestActivityCatchUpRetriesFailedPreviewOnce(t *testing.T) {
	for _, name := range []string{"recovered", "still offline"} {
		t.Run(name, func(t *testing.T) {
			synctest.Test(t, func(t *testing.T) {
				a, events := activityAdapter(t, table.GROUP_THREAD)
				preview := movedRow(9000)
				preview.LSUpsertMessage = []*table.LSUpsertMessage{{ThreadKey: 4, MessageId: "preview", SenderId: 6, TimestampMs: 9000}}
				var calls atomic.Int32
				a.fetch = func(context.Context, int64, pageAnchor) (*table.LSTable, error) {
					if calls.Add(1) == 1 || name == "still offline" {
						return nil, context.DeadlineExceeded
					}
					return newestPage(4), nil
				}
				a.handle(t.Context(), preview)
				time.Sleep(activityCatchUpGap - time.Second)
				if calls.Load() != 1 {
					t.Fatal("retry bypassed the read limit")
				}
				time.Sleep(3 * activityCatchUpGap)
				messages, history := changedFor4(t, events)
				if calls.Load() != 2 || (name == "recovered" && liveCount(messages, history, "mid:new") != 1) {
					t.Fatalf("expected one retry preserving the original gap, calls=%d messages=%v history=%v", calls.Load(), messages, history)
				}
			})
		})
	}
}

func TestActivityCatchUpSocketPageDoesNotScheduleItself(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		a, events := activityAdapter(t, table.GROUP_THREAD)
		var calls atomic.Int32
		a.fetch = func(context.Context, int64, pageAnchor) (*table.LSTable, error) {
			calls.Add(1)
			return &table.LSTable{}, nil
		}
		a.handle(t.Context(), movedRow(5000))
		synctest.Wait()
		reply := socketPage(newestPage(4).LSUpsertMessage...)
		reply.LSDeleteThenInsertThread = movedRow(5000).LSDeleteThenInsertThread
		a.handle(t.Context(), reply)
		a.handle(t.Context(), reply)
		time.Sleep(2 * activityCatchUpGap)
		if calls.Load() != 1 {
			t.Fatalf("the socket page triggered another read, calls=%d", calls.Load())
		}
		messages, history := changedFor4(t, events)
		if liveCount(messages, history, "mid:new") != 1 {
			t.Fatalf("expected one live announcement, messages=%v history=%v", messages, history)
		}
	})
}

func liveCount(messages, history []string, id string) int {
	count := 0
	for _, current := range messages {
		if current == id {
			count++
		}
	}
	for _, current := range history {
		if current == id {
			count--
		}
	}
	return count
}

func TestActivityCatchUpCoalescesPreviewsDuringGap(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		a, events := activityAdapter(t, table.GROUP_THREAD)
		var calls atomic.Int32
		a.fetch = func(context.Context, int64, pageAnchor) (*table.LSTable, error) {
			if calls.Add(1) == 1 {
				return newestPage(4), nil
			}
			return &table.LSTable{LSUpsertMessage: []*table.LSUpsertMessage{
				{ThreadKey: 4, MessageId: "missing", SenderId: 6, Text: "gap", TimestampMs: 6000},
			}}, nil
		}
		a.handle(t.Context(), movedRow(5000))
		time.Sleep(time.Second)
		for i, id := range []string{"first", "second"} {
			at := int64(9000 + i*3000)
			preview := movedRow(at)
			preview.LSUpsertMessage = []*table.LSUpsertMessage{
				{ThreadKey: 4, MessageId: id, SenderId: 6, Text: id, TimestampMs: at},
			}
			a.handle(t.Context(), preview)
		}
		time.Sleep(activityCatchUpGap - 2*time.Second)
		if calls.Load() != 1 {
			t.Fatal("a preview bypassed the gap")
		}
		time.Sleep(2 * activityCatchUpGap)
		messages, history := changedFor4(t, events)
		if calls.Load() != 2 || liveCount(messages, history, "missing") != 1 {
			t.Fatalf("expected one follow-up covering both previews, calls=%d history=%v", calls.Load(), history)
		}
	})
}

func waitFor(t *testing.T, what string, done func() bool) {
	t.Helper()
	deadline := time.Now().Add(3 * time.Second)
	for !done() {
		if time.Now().After(deadline) {
			t.Fatalf("timed out waiting for %s", what)
		}
		time.Sleep(10 * time.Millisecond)
	}
}

// The changed events written so far, each as its messages and history ids for conversation 4.
func changedFor4(t *testing.T, events *historyRecoveryBuffer) (messages, history []string) {
	t.Helper()
	events.mu.Lock()
	text := events.String()
	events.mu.Unlock()
	for _, line := range strings.Split(strings.TrimSpace(text), "\n") {
		var evt struct {
			Event  string  `json:"event"`
			Result changes `json:"result"`
		}
		if json.Unmarshal([]byte(line), &evt) != nil || evt.Event != "changed" {
			continue
		}
		messages = append(messages, evt.Result.Messages["4"]...)
		history = append(history, evt.Result.History["4"]...)
	}
	return messages, history
}

// The reel sent from Facebook's own app: the socket said only that the conversation moved. Its newest page is read,
// anchored past the present at the newest message held, and what the page brings is announced as an arrival.
func TestMovedConversationReadsItsNewestPageAndAnnouncesWhatItBrings(t *testing.T) {
	a, events := activityAdapter(t, table.GROUP_THREAD)
	var calls atomic.Int32
	var seen atomic.Pointer[pageAnchor]
	a.fetch = func(ctx context.Context, key int64, anchor pageAnchor) (*table.LSTable, error) {
		calls.Add(1)
		seen.Store(&anchor)
		return newestPage(key), nil
	}
	a.handle(context.Background(), movedRow(5000))
	waitFor(t, "the newest page", func() bool { _, ok := a.chats.messageByID(4, "mid:new"); return ok })
	if calls.Load() != 1 {
		t.Fatalf("one read expected, got %d", calls.Load())
	}
	if anchor := seen.Load(); anchor.id != "mid:old" || anchor.at <= time.Now().UnixMilli() {
		t.Fatalf("the read must be anchored past now at the newest held message: %+v", *anchor)
	}
	waitFor(t, "the announcement", func() bool { messages, _ := changedFor4(t, events); return contains(messages, "mid:new") })
	if _, history := changedFor4(t, events); contains(history, "mid:new") {
		t.Fatal("a message the read brought past what was held was announced as history, so it would never notify")
	}
}

// Facebook puts a conversation's activity a few milliseconds past its last message even when nothing changed, an
// encrypted conversation's messages never come from this read, and the connection's opening sync is the startup
// catch-up's to handle: none of these reads anything.
func TestActivityCatchUpReadsOnlyWhenTheConversationMovedOnALiveSocket(t *testing.T) {
	cases := map[string]func(a *adapter) *table.LSTable{
		"live insert": func(a *adapter) *table.LSTable {
			tbl := movedRow(5000)
			tbl.LSInsertMessage = []*table.LSInsertMessage{{ThreadKey: 4, MessageId: "live", SenderId: 6, TimestampMs: 5000}}
			return tbl
		},
		"history page": func(a *adapter) *table.LSTable {
			tbl := movedRow(5000)
			tbl.LSUpsertMessage = newestPage(4).LSUpsertMessage
			return tbl
		},
		"paired echo": func(a *adapter) *table.LSTable {
			tbl := movedRow(5000)
			tbl.LSUpsertMessage = []*table.LSUpsertMessage{{ThreadKey: 4, MessageId: "self", SenderId: 5, TimestampMs: 5000}}
			tbl.LSReplaceOptimsiticMessage = []*table.LSReplaceOptimsiticMessage{{OfflineThreadingId: "local", MessageId: "self"}}
			return tbl
		},
		"within the slack": func(a *adapter) *table.LSTable { return movedRow(1000 + 5) },
		"encrypted": func(a *adapter) *table.LSTable {
			tbl := movedRow(5000)
			tbl.LSDeleteThenInsertThread[0].ThreadType = table.ENCRYPTED_OVER_WA_ONE_TO_ONE
			tbl.LSUpsertMessage = newestPage(4).LSUpsertMessage[1:]
			return tbl
		},
		"opening sync": func(a *adapter) *table.LSTable { a.socketLive.Store(false); return movedRow(5000) },
	}
	for name, row := range cases {
		t.Run(name, func(t *testing.T) {
			a, _ := activityAdapter(t, table.GROUP_THREAD)
			if name == "encrypted" {
				a, _ = activityAdapter(t, table.ENCRYPTED_OVER_WA_ONE_TO_ONE)
			}
			var calls atomic.Int32
			a.fetch = func(ctx context.Context, key int64, anchor pageAnchor) (*table.LSTable, error) {
				calls.Add(1)
				return newestPage(key), nil
			}
			a.handle(context.Background(), row(a))
			time.Sleep(200 * time.Millisecond)
			if calls.Load() != 0 {
				t.Fatalf("expected no read, got %d", calls.Load())
			}
		})
	}
}

// Bumps that come while a read runs, or soon after it, wait for the gap: a busy group costs one read per gap, never
// one per message.
func TestActivityCatchUpIsOneReadAtATimePerConversation(t *testing.T) {
	a, _ := activityAdapter(t, table.GROUP_THREAD)
	var calls atomic.Int32
	release := make(chan struct{})
	a.fetch = func(ctx context.Context, key int64, anchor pageAnchor) (*table.LSTable, error) {
		calls.Add(1)
		<-release
		return newestPage(key), nil
	}
	a.handle(context.Background(), movedRow(5000))
	waitFor(t, "the first read", func() bool { return calls.Load() == 1 })
	a.handle(context.Background(), movedRow(6000))
	a.handle(context.Background(), movedRow(7000))
	close(release)
	waitFor(t, "the first read's rows", func() bool { _, ok := a.chats.messageByID(4, "mid:new"); return ok })
	time.Sleep(200 * time.Millisecond)
	if calls.Load() != 1 {
		t.Fatalf("bumps inside the gap must wait for it, got %d reads", calls.Load())
	}
}

func contains(ids []string, id string) bool {
	for _, current := range ids {
		if current == id {
			return true
		}
	}
	return false
}

// What messagix passes on when its mailbox snapshot carries a conversation's newest text: the row and that message.
func previewOf(id string, at int64) *table.LSTable {
	tbl := movedRow(at)
	tbl.LSUpsertMessage = []*table.LSUpsertMessage{{ThreadKey: 4, MessageId: id, SenderId: 6, Text: id, TimestampMs: at}}
	return tbl
}

// A page of history as Facebook pushes it over the socket: its rows inside a database 1 transaction.
func socketPage(rows ...*table.LSUpsertMessage) *table.LSTable {
	return &table.LSTable{
		LSExecuteFirstBlockForSyncTransactionV4: []*table.LSExecuteFirstBlockForSyncTransactionV4{{DatabaseID: 1}},
		LSUpsertMessage:                         rows,
	}
}

func textRow(id string, at int64) *table.LSUpsertMessage {
	return &table.LSUpsertMessage{ThreadKey: 4, MessageId: id, SenderId: 6, Text: id, TimestampMs: at}
}

// Two reads for the skipped message brought no page, and a newer message was pushed while the second was waiting. That
// push isn't the page, so the third read still looks for what was skipped and announces it.
func TestActivityCatchUpKeepsLookingWhenAPushLandsDuringAnUnansweredRead(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		a, events := activityAdapter(t, table.GROUP_THREAD)
		var calls atomic.Int32
		a.fetch = func(context.Context, int64, pageAnchor) (*table.LSTable, error) {
			if calls.Add(1) == 3 {
				go a.handle(context.Background(), socketPage(textRow("skipped", 5000), textRow("second", 9000), textRow("third", 12000)))
			}
			return &table.LSTable{}, nil
		}
		a.handle(t.Context(), previewOf("second", 9000))
		time.Sleep(activityCatchUpAnswer + activityCatchUpGap + time.Second)
		if calls.Load() != 2 {
			t.Fatalf("expected the retry to be waiting for its page, calls=%d", calls.Load())
		}
		a.handle(t.Context(), previewOf("third", 12000))
		time.Sleep(4 * activityCatchUpGap)
		messages, history := changedFor4(t, events)
		if calls.Load() != 3 || liveCount(messages, history, "skipped") != 1 {
			t.Fatalf("the skipped message must arrive as new, calls=%d messages=%v history=%v", calls.Load(), messages, history)
		}
	})
}

// The one retry is spent, so nothing more is asked until the conversation moves again. That read still covers the gap.
func TestActivityCatchUpRemembersAGapNoReadClosed(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		a, events := activityAdapter(t, table.GROUP_THREAD)
		var calls atomic.Int32
		a.fetch = func(context.Context, int64, pageAnchor) (*table.LSTable, error) {
			if calls.Add(1) < 3 {
				return &table.LSTable{}, nil
			}
			return &table.LSTable{LSUpsertMessage: []*table.LSUpsertMessage{textRow("skipped", 5000), textRow("second", 9000)}}, nil
		}
		a.handle(t.Context(), previewOf("second", 9000))
		time.Sleep(20 * activityCatchUpGap)
		if calls.Load() != 2 {
			t.Fatalf("expected one read and one retry, calls=%d", calls.Load())
		}
		a.handle(t.Context(), previewOf("third", 12000))
		time.Sleep(4 * activityCatchUpGap)
		messages, history := changedFor4(t, events)
		if calls.Load() != 3 || liveCount(messages, history, "skipped") != 1 {
			t.Fatalf("the later read must still announce the skipped message, calls=%d messages=%v history=%v", calls.Load(), messages, history)
		}
	})
}

// Only the page asked for ends a read. Anything else that touches the conversation meanwhile leaves the retry due.
func TestActivityCatchUpIsAnsweredOnlyByItsPage(t *testing.T) {
	cases := map[string]struct {
		landing *table.LSTable
		reads   int32
	}{
		"newest page": {socketPage(textRow("mid:old", 1000), textRow("skipped", 5000), textRow("second", 9000)), 1},
		// A message can be held with a slightly later time than Facebook gives it.
		"newest page by its id": {socketPage(textRow("mid:old", 1000), textRow("second", 8999)), 1},
		"older page":            {socketPage(textRow("older", 400), textRow("mid:old", 1000)), 2},
		"live message": {&table.LSTable{
			LSExecuteFirstBlockForSyncTransactionV4: []*table.LSExecuteFirstBlockForSyncTransactionV4{{DatabaseID: 1}},
			LSInsertMessage:                         []*table.LSInsertMessage{{ThreadKey: 4, MessageId: "live", SenderId: 6, TimestampMs: 12000}},
		}, 2},
		"another conversation's page": {socketPage(&table.LSUpsertMessage{ThreadKey: 9, MessageId: "other", SenderId: 6, TimestampMs: 12000}), 2},
	}
	for name, test := range cases {
		t.Run(name, func(t *testing.T) {
			synctest.Test(t, func(t *testing.T) {
				a, _ := activityAdapter(t, table.GROUP_THREAD)
				var calls atomic.Int32
				a.fetch = func(context.Context, int64, pageAnchor) (*table.LSTable, error) {
					calls.Add(1)
					return &table.LSTable{}, nil
				}
				a.handle(t.Context(), previewOf("second", 9000))
				time.Sleep(500 * time.Millisecond)
				a.handle(t.Context(), test.landing)
				time.Sleep(10 * activityCatchUpGap)
				if calls.Load() != test.reads {
					t.Fatalf("expected %d reads, got %d", test.reads, calls.Load())
				}
			})
		})
	}
}

// A conversation read a moment ago, whose newest text came with a message before it skipped. The next read is due at 30
// seconds, past the time the last one's rows still count as its own.
func waitingGap(t *testing.T) (a *adapter, events *historyRecoveryBuffer, calls *atomic.Int32) {
	t.Helper()
	a, events = openStreamAdapter(t)
	calls = &atomic.Int32{}
	a.fetch = func(context.Context, int64, pageAnchor) (*table.LSTable, error) {
		if calls.Add(1) == 1 {
			return newestPage(4), nil
		}
		return socketPage(textRow("skipped", 6000), textRow("preview", 9000)), nil
	}
	a.handle(t.Context(), movedRow(5000))
	time.Sleep(activityCatchUpLanding + time.Second)
	a.handle(t.Context(), previewOf("preview", 9000))
	synctest.Wait()
	if calls.Load() != 1 {
		t.Fatalf("read %d pages, want the second one still waiting", calls.Load())
	}
	return a, events, calls
}

// Opening the conversation while its read waits brings the skipped message first. The read then finds it held, so the
// page that brought it has to announce it. The read still goes out when it was due.
func TestActivityCatchUpAnnouncesWhatAnotherReadBringsWhileItsOwnWaits(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		a, events, calls := waitingGap(t)
		own := textRow("own", 7000)
		own.SenderId = 5
		a.handle(t.Context(), socketPage(textRow("older", 500), textRow("before", 4000), textRow("skipped", 6000), own, textRow("preview", 9000)))
		want := map[string]int{"skipped": 1, "preview": 1, "own": 0, "older": 0, "before": 0}
		for id, count := range want {
			if got := announced(t, events, id); got != count {
				t.Errorf("announced %s %d times while the read waited, want %d", id, got, count)
			}
		}
		time.Sleep(activityCatchUpGap - activityCatchUpLanding - 2*time.Second)
		if calls.Load() != 1 {
			t.Error("the waiting read went out early")
		}
		time.Sleep(time.Hour)
		if calls.Load() != 2 {
			t.Errorf("read %d pages, want 2", calls.Load())
		}
		if got := announced(t, events, "skipped"); got != 1 {
			t.Errorf("announced %d times after the read", got)
		}
	})
}

// The newest message held is already past the gap, so the lookup's own boundary isn't enough.
func TestActivityCatchUpAnnouncesWhatASentLookupBringsWhileItsOwnWaits(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		a, events, calls := waitingGap(t)
		a.client = &messagix.Client{}
		a.chats.apply(&table.LSTable{
			LSReplaceOptimsiticMessage: []*table.LSReplaceOptimsiticMessage{{OfflineThreadingId: "777", MessageId: "mid:photo"}},
		})
		scheduled := a.fetch
		a.fetch = func(context.Context, int64, pageAnchor) (*table.LSTable, error) {
			return socketPage(textRow("skipped", 6000), textRow("preview", 9000), ownPhoto(10000)), nil
		}
		lookupSent(a, "777")
		a.fetch = scheduled
		if got := announced(t, events, "skipped"); got != 1 {
			t.Errorf("announced the skipped message %d times", got)
		}
		if got := announced(t, events, "mid:photo"); got != 0 {
			t.Errorf("announced this account's own message %d times", got)
		}
		time.Sleep(time.Hour)
		if calls.Load() != 2 || announced(t, events, "skipped") != 1 {
			t.Errorf("reads=%d skipped announced %d times", calls.Load(), announced(t, events, "skipped"))
		}
	})
}

// What came while the helper was closed isn't news, whatever gap is waiting.
func TestActivityCatchUpWaitingGapLeavesWhatCameBeforeTheConnection(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		a, events, _ := waitingGap(t)
		a.handle(t.Context(), &messagix.ConnectedEvent{})
		a.handle(t.Context(), socketPage(textRow("while closed", 6000)))
		if got := announced(t, events, "while closed"); got != 0 {
			t.Fatalf("announced %d times", got)
		}
	})
}

// Other reads can take the skipped message in from their own reply, and the waiting read then finds it held. They announce
// it too, and say nothing about a page with no skipped message in it.
func TestActivityCatchUpAnnouncesWhatAnyReplyBringsWhileItsOwnWaits(t *testing.T) {
	const expired, renewed = "https://scontent.xx.fbcdn.net/expired", "https://scontent.xx.fbcdn.net/fresh"
	photo := func(source string) []*table.LSInsertBlobAttachment {
		return []*table.LSInsertBlobAttachment{{ThreadKey: 4, MessageId: "mid:old", AttachmentFbid: "photo",
			AttachmentType: table.AttachmentTypeImage, AttachmentMimeType: "image/jpeg", PreviewUrl: source, PlayableUrl: source}}
	}
	reads := map[string]func(t *testing.T, a *adapter){
		"renewing an attachment": func(t *testing.T, a *adapter) {
			if source, ok := a.refreshMediaSource(t.Context(), "photo", expired); !ok || source != renewed {
				t.Error("the attachment wasn't renewed")
			}
		},
		"refreshing a page": func(t *testing.T, a *adapter) {
			if !a.refreshPage(t.Context(), 4, 0, 30) {
				t.Error("the page wasn't refreshed")
			}
		},
		"confirming a stall": func(t *testing.T, a *adapter) {
			a.historyConnectionInterrupted()
			a.historyConnectionResumed()
			a.chats.apply(&table.LSTable{
				LSDeleteThenInsertThread: []*table.LSDeleteThenInsertThread{{ThreadKey: 9, ThreadType: table.GROUP_THREAD}},
				LSUpsertMessage: []*table.LSUpsertMessage{{ThreadKey: 9, MessageId: "a", SenderId: 6, TimestampMs: 1000},
					{ThreadKey: 9, MessageId: "b", SenderId: 6, TimestampMs: 2000}}})
			a.historyUnanswered(t.Context(), 9, pageAnchor{id: "b", at: 2000}, a.historyRecoveryAttempt(), &table.LSTable{})
			a.historyUnanswered(t.Context(), 4, pageAnchor{id: "mid:new", at: 5000}, a.historyRecoveryAttempt(), &table.LSTable{})
			time.Sleep(historyRecoveryGrace + time.Second)
		},
	}
	for name, read := range reads {
		for _, skipped := range []bool{true, false} {
			t.Run(fmt.Sprintf("%s skipped=%v", name, skipped), func(t *testing.T) {
				synctest.Test(t, func(t *testing.T) {
					a, events, calls := waitingGap(t)
					a.chats.apply(&table.LSTable{LSInsertBlobAttachment: photo(expired)})
					scheduled, asked := a.fetch, 0
					a.fetch = func(context.Context, int64, pageAnchor) (*table.LSTable, error) {
						asked++
						page := socketPage(textRow("older", 500), textRow("mid:new", 5000), textRow("preview", 9000))
						if skipped {
							page.LSUpsertMessage = append(page.LSUpsertMessage, textRow("skipped", 6000))
						}
						page.LSInsertBlobAttachment = photo(renewed)
						return page, nil
					}
					before, _ := changedFor4(t, events)
					read(t, a)
					after, _ := changedFor4(t, events)
					want := 0
					if skipped {
						want = 1
					}
					if got := announced(t, events, "skipped"); got != want || announced(t, events, "older") != 0 {
						t.Errorf("announced the skipped message %d times, want %d", got, want)
					}
					if !skipped && name != "confirming a stall" && len(after) != len(before) {
						t.Error("a page with nothing skipped was reported")
					}
					if asked != 1 || calls.Load() != 1 {
						t.Errorf("asked %d times, and the waiting read ran %d times", asked, calls.Load()-1)
					}
					a.fetch = scheduled
					time.Sleep(time.Hour)
					if calls.Load() != 2 || announced(t, events, "skipped") != 1 {
						t.Errorf("reads=%d skipped announced %d times", calls.Load(), announced(t, events, "skipped"))
					}
				})
			})
		}
	}
}
