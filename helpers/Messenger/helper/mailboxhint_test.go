package main

import (
	"context"
	"testing"
	"testing/synctest"
	"time"

	"go.mau.fi/mautrix-meta/pkg/messagix"
	"go.mau.fi/mautrix-meta/pkg/messagix/socket"
	"go.mau.fi/mautrix-meta/pkg/messagix/table"
)

func hintChat(a *adapter, key int64, kind table.ThreadType, age time.Duration) {
	a.chats.apply(&table.LSTable{
		LSDeleteThenInsertThread: []*table.LSDeleteThenInsertThread{{ThreadKey: key, ThreadType: kind}},
		LSUpsertMessage:          []*table.LSUpsertMessage{{ThreadKey: key, MessageId: "anchor", SenderId: 6, TimestampMs: time.Now().Add(-age).UnixMilli()}},
	})
}

func TestMailboxHintNeverBlocksConfirmedGapOrItsRetry(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		a, events := activityAdapter(t, table.GROUP_THREAD)
		hintChat(a, 4, table.GROUP_THREAD, time.Minute)
		reads := 0
		now := time.Now().UnixMilli()
		a.fetch = func(context.Context, int64, pageAnchor) (*table.LSTable, error) {
			reads++
			if reads == 3 {
				return socketPage(textRow("skipped", now-1000), textRow("preview", now)), nil
			}
			return &table.LSTable{}, nil
		}
		a.handle(t.Context(), &messagix.MailboxChangeEvent{})
		synctest.Wait()
		a.handle(t.Context(), previewOf("preview", now))
		synctest.Wait()
		if reads != 1 {
			t.Fatal("overlapping reads of one chat")
		}
		time.Sleep(15 * time.Second)
		a.handle(t.Context(), &messagix.MailboxChangeEvent{})
		time.Sleep(15 * time.Second)
		if reads != 2 {
			t.Fatalf("expected one hint and one confirmed read before the retry, got %d", reads)
		}
		time.Sleep(time.Minute)
		messages, history := changedFor4(t, events)
		if reads != 3 || liveCount(messages, history, "skipped") != 1 {
			t.Fatalf("the confirmed retry must still announce the skipped message, reads=%d", reads)
		}
	})
}

func TestMailboxHintSocketPageResetsMissesWithoutReadingAgain(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		a, events := activityAdapter(t, table.GROUP_THREAD)
		hintChat(a, 4, table.GROUP_THREAD, time.Minute)
		reads := 0
		a.fetch = func(context.Context, int64, pageAnchor) (*table.LSTable, error) {
			reads++
			return &table.LSTable{}, nil
		}
		for range 4 {
			a.handle(t.Context(), &messagix.MailboxChangeEvent{})
			time.Sleep(10 * time.Second)
		}
		a.handle(t.Context(), &messagix.MailboxChangeEvent{})
		synctest.Wait()
		now := time.Now().UnixMilli()
		page := socketPage(textRow("new", now))
		page.LSDeleteThenInsertThread = movedRow(now).LSDeleteThenInsertThread
		a.handle(t.Context(), page)
		time.Sleep(time.Minute)
		messages, history := changedFor4(t, events)
		if reads != 5 || liveCount(messages, history, "new") != 1 {
			t.Fatalf("socket page should arrive once without another read, got %d reads", reads)
		}
		for range 6 {
			a.handle(t.Context(), &messagix.MailboxChangeEvent{})
			time.Sleep(10 * time.Second)
		}
		if reads != 10 {
			t.Fatalf("a new socket message should reset the five-miss limit, got %d reads", reads)
		}
	})
}

func TestMailboxHintDoesNotHideLaterPreview(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		a, events := activityAdapter(t, table.GROUP_THREAD)
		hintChat(a, 4, table.GROUP_THREAD, time.Minute)
		reads := 0
		a.fetch = func(context.Context, int64, pageAnchor) (*table.LSTable, error) {
			reads++
			if reads == 1 {
				return &table.LSTable{}, nil
			}
			now := time.Now().UnixMilli()
			return socketPage(textRow("photo", now-1000), textRow("preview", now)), nil
		}
		a.handle(t.Context(), &messagix.MailboxChangeEvent{})
		synctest.Wait()
		a.handle(t.Context(), socketPage(textRow("first", time.Now().UnixMilli())))
		time.Sleep(5 * time.Second)
		now := time.Now().UnixMilli()
		preview := socketPage(textRow("preview", now))
		preview.LSDeleteThenInsertThread = movedRow(now).LSDeleteThenInsertThread
		a.handle(t.Context(), preview)
		synctest.Wait()
		messages, history := changedFor4(t, events)
		if reads != 2 || liveCount(messages, history, "photo") != 1 {
			t.Fatalf("later preview must recover the skipped photo once, got %d reads", reads)
		}
	})
}

func TestMailboxHintUsesOnlyRecentIncomingTypingOrMessages(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		a, _ := activityAdapter(t, table.GROUP_THREAD)
		hintChat(a, 7, table.ONE_TO_ONE, 5*time.Minute+time.Millisecond)
		hintChat(a, 8, table.ENCRYPTED_OVER_WA_GROUP, time.Minute)
		var reads []int64
		a.fetch = func(_ context.Context, key int64, _ pageAnchor) (*table.LSTable, error) {
			reads = append(reads, key)
			return &table.LSTable{}, nil
		}
		typing := func(key, sender int64) {
			a.handle(t.Context(), &table.LSTable{LSUpdateTypingIndicator: []*table.LSUpdateTypingIndicator{
				{ThreadKey: key, SenderId: sender, IsTyping: true},
			}})
		}
		typing(8, 6)
		typing(4, 5)
		a.handle(t.Context(), &messagix.MailboxChangeEvent{})
		time.Sleep(time.Minute)
		if len(reads) != 0 {
			t.Fatal("self, encrypted or stale activity caused a read")
		}
		typing(4, 6)
		time.Sleep(time.Second)
		if len(reads) != 0 {
			t.Fatal("typing alone caused a read")
		}
		a.handle(t.Context(), &messagix.MailboxChangeEvent{})
		time.Sleep(5 * time.Minute)
		a.handle(t.Context(), &messagix.MailboxChangeEvent{})
		time.Sleep(10 * time.Second)
		if len(reads) != 1 || reads[0] != 4 {
			t.Fatalf("one hint while typing should read only chat 4, got %v", reads)
		}
	})
}

func TestMailboxHintStopsOnFetchOrFacebookError(t *testing.T) {
	for _, failure := range []string{"transport", "task", "socket"} {
		t.Run(failure, func(t *testing.T) {
			synctest.Test(t, func(t *testing.T) {
				a, _ := activityAdapter(t, table.GROUP_THREAD)
				hintChat(a, 4, table.GROUP_THREAD, time.Minute)
				reads := 0
				a.fetch = func(context.Context, int64, pageAnchor) (*table.LSTable, error) {
					reads++
					switch failure {
					case "transport":
						return nil, context.DeadlineExceeded
					case "task":
						return &table.LSTable{LSHandleFailedTask: []*table.LSHandleFailedTask{{}}}, nil
					default:
						return &table.LSTable{}, nil
					}
				}
				a.handle(t.Context(), &messagix.MailboxChangeEvent{})
				synctest.Wait()
				if failure == "socket" {
					a.handle(t.Context(), &table.LSTable{LSIssueNewError: []*table.LSIssueNewError{{}}})
				}
				time.Sleep(10 * time.Second)
				a.handle(t.Context(), &messagix.MailboxChangeEvent{})
				time.Sleep(time.Minute)
				if reads != 1 {
					t.Fatalf("expected no hint reads after an error, got %d total", reads)
				}
			})
		})
	}
}

func TestMailboxHintStopsAfterFiveMissesButConfirmedActivityStillReads(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		a, _ := activityAdapter(t, table.GROUP_THREAD)
		hintChat(a, 4, table.GROUP_THREAD, time.Minute)
		reads := 0
		a.fetch = func(context.Context, int64, pageAnchor) (*table.LSTable, error) {
			reads++
			return socketPage(textRow("old", 500)), nil
		}
		for range 6 {
			a.handle(t.Context(), &messagix.MailboxChangeEvent{})
			time.Sleep(10 * time.Second)
		}
		if reads != 5 {
			t.Fatalf("pages without new messages should stop after five reads, got %d", reads)
		}
		a.handle(t.Context(), movedRow(time.Now().UnixMilli()))
		synctest.Wait()
		if reads != 6 {
			t.Fatal("stopping speculative reads blocked the ordinary catch-up")
		}
	})
}

func TestMailboxHintReadBudgetSurvivesReconnect(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		time.Sleep(58 * time.Minute) // The 60 attempts straddle the top of the hour.
		a, _ := activityAdapter(t, table.GROUP_THREAD)
		reads := 0
		a.fetch = func(context.Context, int64, pageAnchor) (*table.LSTable, error) {
			reads++
			return socketPage(textRow(time.Now().String(), time.Now().UnixMilli())), nil
		}
		hint := func(want int) {
			a.handle(t.Context(), &messagix.MailboxChangeEvent{})
			synctest.Wait()
			if reads != want {
				t.Fatalf("got %d reads, want %d", reads, want)
			}
		}
		hintChat(a, 4, table.GROUP_THREAD, time.Minute)
		hint(1)
		time.Sleep(9 * time.Second)
		hint(1)
		time.Sleep(time.Second)
		for i := 2; i <= 60; i++ {
			hint(i)
			time.Sleep(10 * time.Second)
		}
		a.handle(t.Context(), &messagix.TransientDisconnectEvent{})
		hint(60)
		a.handle(t.Context(), &messagix.ReconnectedEvent{})
		time.Sleep(50*time.Minute - time.Second)
		hintChat(a, 7, table.ONE_TO_ONE, time.Minute)
		hint(60)
		time.Sleep(time.Second)
		hint(61)
	})
}

func TestMailboxHintAllowsSmallClockSkew(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		a, _ := activityAdapter(t, table.GROUP_THREAD)
		hintChat(a, 4, table.GROUP_THREAD, time.Minute)
		hintChat(a, 7, table.GROUP_THREAD, -2*time.Second)
		hintChat(a, 8, table.GROUP_THREAD, -time.Hour)
		var selected int64
		a.fetch = func(_ context.Context, key int64, _ pageAnchor) (*table.LSTable, error) {
			selected = key
			return &table.LSTable{}, nil
		}
		a.handle(t.Context(), &messagix.MailboxChangeEvent{})
		time.Sleep(3 * time.Second)
		if selected != 7 {
			t.Fatalf("expected the recent chat despite small clock skew, got %d", selected)
		}
	})
}

func TestMailboxHintFetchesOnlyTheNewestOrdinaryChat(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		a, events := activityAdapter(t, table.GROUP_THREAD)
		hintChat(a, 4, table.GROUP_THREAD, time.Minute)
		hintChat(a, 7, table.ONE_TO_ONE, 2*time.Minute)
		hintChat(a, 8, table.ENCRYPTED_OVER_WA_GROUP, time.Second)
		var tasks []socket.Task
		a.executeTasks = func(_ context.Context, batch ...socket.Task) (*table.LSTable, error) {
			tasks = append(tasks, batch...)
			return socketPage(textRow("history", 600), textRow("new", time.Now().UnixMilli())), nil
		}
		a.handle(t.Context(), &messagix.MailboxChangeEvent{})
		time.Sleep(2 * time.Minute)
		if len(tasks) != 1 {
			t.Fatalf("one hint should produce one task, got %d", len(tasks))
		}
		read, ok := tasks[0].(*socket.FetchMessagesTask)
		if !ok || read.ThreadKey != 4 || read.ReferenceMessageId != "anchor" || read.Direction != 0 {
			t.Fatal("expected only a newest-page fetch anchored in the most recent ordinary chat")
		}
		messages, history := changedFor4(t, events)
		if liveCount(messages, history, "new") != 1 || !contains(history, "history") {
			t.Fatal("only the new message should be announced as an arrival")
		}
	})
}
