package main

import (
	"context"
	"runtime"
	"strings"
	"testing"
	"testing/synctest"
	"time"

	"go.mau.fi/mautrix-meta/pkg/messagix"
	"go.mau.fi/mautrix-meta/pkg/messagix/table"
)

// Chat 4 (and 9, when a test adds it) is a group whose last message is ten minutes old, which is too quiet for an
// ordinary hint. The stream is subscribed, and every page asked for is counted.
type namedRig struct {
	*adapter
	t      *testing.T
	events *historyRecoveryBuffer
	reads  []int64
	// What the next page brings. Nil answers with nothing.
	page func(key int64) *table.LSTable
}

func newNamedRig(t *testing.T) *namedRig {
	t.Helper()
	a, events := openStreamAdapter(t)
	rig := &namedRig{adapter: a, t: t, events: events}
	rig.addGroup(4)
	a.fetch = func(_ context.Context, key int64, _ pageAnchor) (*table.LSTable, error) {
		rig.reads = append(rig.reads, key)
		if rig.page == nil {
			return &table.LSTable{}, nil
		}
		return rig.page(key), nil
	}
	rig.stream(messagix.OpenStreamSubscribed)
	return rig
}

func (rig *namedRig) addGroup(key int64) {
	hintChat(rig.adapter, key, table.GROUP_THREAD, 10*time.Minute)
	rig.chats.apply(&table.LSTable{LSAddParticipantIdToGroupThread: []*table.LSAddParticipantIdToGroupThread{
		{ThreadKey: key, ContactId: 5}, {ThreadKey: key, ContactId: 6}}})
}

func (rig *namedRig) stream(state messagix.OpenStreamState) {
	rig.handle(rig.t.Context(), &messagix.OpenStreamStatusEvent{State: state, Reason: messagix.OpenStreamNoReason})
}

func (rig *namedRig) bump() { rig.handle(rig.t.Context(), &messagix.MailboxChangeEvent{}) }

func photoIn(key int64, id string) *messagix.OpenStreamUpdateEvent {
	return &messagix.OpenStreamUpdateEvent{
		Unshown: []messagix.OpenStreamUnshown{{ThreadKey: key, SenderID: 6, MessageID: id, SentMs: time.Now().UnixMilli()}},
		Skips:   []messagix.OpenStreamSkip{{Kind: "photo", Reason: messagix.OpenStreamSkipNamed}},
	}
}

// The page that holds the named photos, each sent now.
func photoPage(ids ...string) func(int64) *table.LSTable {
	return func(key int64) *table.LSTable {
		page := socketPage()
		for _, id := range ids {
			page.LSUpsertMessage = append(page.LSUpsertMessage, &table.LSUpsertMessage{ThreadKey: key, MessageId: id, SenderId: 6, TimestampMs: time.Now().UnixMilli()})
		}
		return page
	}
}

func (rig *namedRig) want(reads int, why string) {
	rig.t.Helper()
	synctest.Wait()
	if len(rig.reads) != reads {
		rig.t.Fatalf("%s: read %d pages, want %d", why, len(rig.reads), reads)
	}
}

func (rig *namedRig) budget() (reads, misses int) {
	rig.activity.mu.Lock()
	defer rig.activity.mu.Unlock()
	return len(rig.activity.hints.reads), rig.activity.hints.misses
}

func TestNamedPhotoInAQuietChatIsReadAtOnce(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		rig := newNamedRig(t)
		rig.page = photoPage("photo")
		rig.bump()
		time.Sleep(100 * time.Millisecond)
		rig.handle(t.Context(), photoIn(4, "photo"))
		rig.want(1, "named")
		if got := announced(t, rig.events, "photo"); got != 1 {
			t.Fatalf("announced %d times", got)
		}
		time.Sleep(time.Minute)
		rig.want(1, "afterwards")
		if reads, misses := rig.budget(); reads != 1 || misses != 0 {
			t.Fatalf("budget reads=%d misses=%d", reads, misses)
		}
	})
}

func TestSecondNamedPhotoWaitsForTheSpacingOnce(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		rig := newNamedRig(t)
		rig.page = photoPage("one")
		rig.handle(t.Context(), photoIn(4, "one"))
		rig.want(1, "the first")
		rig.page = photoPage("one", "two", "three")
		time.Sleep(3 * time.Second)
		rig.handle(t.Context(), photoIn(4, "two"))
		time.Sleep(time.Second)
		rig.handle(t.Context(), photoIn(4, "three"))
		time.Sleep(6*time.Second - time.Millisecond)
		rig.want(1, "inside the spacing")
		time.Sleep(time.Millisecond)
		rig.want(2, "once the spacing passed")
		time.Sleep(time.Hour)
		rig.want(2, "nothing queued")
		for _, id := range []string{"one", "two", "three"} {
			if got := announced(t, rig.events, id); got != 1 {
				t.Errorf("announced %s %d times", id, got)
			}
		}
	})
}

func TestBurstOfNamedPhotosCostsOneRead(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		rig := newNamedRig(t)
		rig.page = photoPage("a", "b", "c")
		for _, id := range []string{"a", "b", "c"} {
			rig.handle(t.Context(), photoIn(4, id))
		}
		time.Sleep(time.Hour)
		rig.want(1, "the page held them all")
	})
}

// One request waits. A third conversation is left to the inbox.
func TestNamedPhotosInSeveralChats(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		rig := newNamedRig(t)
		rig.addGroup(9)
		rig.addGroup(11)
		rig.page = func(key int64) *table.LSTable {
			return photoPage(map[int64]string{4: "in4", 9: "in9", 11: "in11"}[key])(key)
		}
		rig.handle(t.Context(), photoIn(4, "in4"))
		rig.handle(t.Context(), photoIn(9, "in9"))
		rig.handle(t.Context(), photoIn(11, "in11"))
		rig.want(1, "at once")
		time.Sleep(hintGap)
		rig.want(2, "the one that waited")
		time.Sleep(time.Hour)
		rig.want(2, "the third is left alone")
		if rig.reads[0] != 4 || rig.reads[1] != 9 {
			t.Fatalf("read %v", rig.reads)
		}
	})
}

func TestWaitingPhotoThatArrivesMeanwhileIsNotRead(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		rig := newNamedRig(t)
		rig.page = photoPage("one")
		rig.handle(t.Context(), photoIn(4, "one"))
		rig.handle(t.Context(), photoIn(4, "two"))
		time.Sleep(4 * time.Second)
		rig.handle(t.Context(), photoPage("two")(4))
		time.Sleep(time.Hour)
		rig.want(1, "already held")
	})
}

func TestWaitingReadIsForTheNewestPhoto(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		rig := newNamedRig(t)
		rig.page = photoPage("one")
		rig.handle(t.Context(), photoIn(4, "one"))
		rig.want(1, "the first")
		time.Sleep(time.Second)
		second := photoPage("two")(4)
		rig.handle(t.Context(), photoIn(4, "two"))
		time.Sleep(time.Second)
		rig.handle(t.Context(), photoIn(4, "three"))
		rig.handle(t.Context(), second)
		rig.page = photoPage("three")
		time.Sleep(time.Hour)
		rig.want(2, "the second arrived by itself, the third didn't")
	})
}

func TestHintLeavesTheNextReadToAWaitingPhoto(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		rig := newNamedRig(t)
		rig.page = photoPage("photo")
		hintChat(rig.adapter, 9, table.GROUP_THREAD, time.Minute)
		running := make(chan struct{})
		rig.mailboxRead = func() (<-chan struct{}, bool) { return running, false }
		rig.handle(t.Context(), photoIn(4, "photo"))
		rig.stream(messagix.OpenStreamRetrying)
		rig.bump()
		rig.want(0, "the bump's hint")
		rig.mailboxRead = nil
		close(running)
		rig.want(1, "the photo's read")
		if rig.reads[0] != 4 {
			t.Fatalf("read chat %d", rig.reads[0])
		}
	})
}

func TestNamedMessageLeftToTheOrdinaryConnection(t *testing.T) {
	groupRow := func(change func(*table.LSDeleteThenInsertThread)) *table.LSTable {
		row := &table.LSDeleteThenInsertThread{ThreadKey: 4, ThreadType: table.GROUP_THREAD}
		change(row)
		return &table.LSTable{LSDeleteThenInsertThread: []*table.LSDeleteThenInsertThread{row}}
	}
	photo := func(change func(*messagix.OpenStreamUnshown)) func(*namedRig) *messagix.OpenStreamUpdateEvent {
		return func(*namedRig) *messagix.OpenStreamUpdateEvent {
			update := photoIn(4, "photo")
			if change != nil {
				change(&update.Unshown[0])
			}
			return update
		}
	}
	after := func(setup *table.LSTable) func(*namedRig) *messagix.OpenStreamUpdateEvent {
		return func(rig *namedRig) *messagix.OpenStreamUpdateEvent {
			for _, row := range setup.LSDeleteThenInsertThread {
				row.LastActivityTimestampMs = time.Now().Add(-10 * time.Minute).UnixMilli()
			}
			rig.handle(rig.t.Context(), setup)
			return photoIn(4, "photo")
		}
	}
	for name, update := range map[string]func(*namedRig) *messagix.OpenStreamUpdateEvent{
		"own":            photo(func(row *messagix.OpenStreamUnshown) { row.SenderID = 5 }),
		"unknown sender": photo(func(row *messagix.OpenStreamUnshown) { row.SenderID = 8 }),
		"unknown chat":   photo(func(row *messagix.OpenStreamUnshown) { row.ThreadKey = 99 }),
		"older":          photo(func(row *messagix.OpenStreamUnshown) { row.SentMs -= (20 * time.Minute).Milliseconds() }),
		"archived":       after(&table.LSTable{LSMoveThreadToArchivedFolder: []*table.LSMoveThreadToArchivedFolder{{ThreadKey: 4}}}),
		"pending":        after(groupRow(func(row *table.LSDeleteThenInsertThread) { row.FolderName = "pending" })),
		"marketplace":    after(groupRow(func(row *table.LSDeleteThenInsertThread) { row.ThreadType = table.MARKETPLACE })),
		"encrypted":      after(groupRow(func(row *table.LSDeleteThenInsertThread) { row.ThreadType = table.ENCRYPTED_OVER_WA_GROUP })),
		"disappearing":   after(groupRow(func(row *table.LSDeleteThenInsertThread) { row.IsDisappearingMode = true })),
		"paired":         after(&table.LSTable{LSVerifyHybridThreadExists: []*table.LSVerifyHybridThreadExists{{ThreadJID: 4, ThreadKey: 44}}}),
		"deleted":        after(&table.LSTable{LSDeleteThread: []*table.LSDeleteThread{{ThreadKey: 4}}}),
		"replayed": func(rig *namedRig) *messagix.OpenStreamUpdateEvent {
			rig.handle(rig.t.Context(), photoPage("photo")(4))
			rig.stream(messagix.OpenStreamRetrying)
			rig.stream(messagix.OpenStreamSubscribed)
			return photoIn(4, "photo")
		},
		"taken back": func(rig *namedRig) *messagix.OpenStreamUpdateEvent {
			rig.handle(rig.t.Context(), photoPage("photo")(4))
			rig.handle(rig.t.Context(), &table.LSTable{LSDeleteThenInsertMessage: []*table.LSDeleteThenInsertMessage{{ThreadKey: 4, MessageId: "photo", IsUnsent: true}}})
			return photoIn(4, "photo")
		},
	} {
		t.Run(name, func(t *testing.T) {
			synctest.Test(t, func(t *testing.T) {
				rig := newNamedRig(t)
				rig.handle(t.Context(), update(rig))
				rig.want(0, name)
				time.Sleep(time.Minute)
				if reads, _ := rig.budget(); reads != 0 {
					t.Fatalf("spent %d of the budget", reads)
				}
			})
		})
	}
}

func TestNamedReadsStopWithTheHints(t *testing.T) {
	for name, page := range map[string]func(int64) *table.LSTable{
		"five misses":  photoPage("something else"),
		"failed":       func(int64) *table.LSTable { return nil },
		"refused task": func(int64) *table.LSTable { return &table.LSTable{LSHandleFailedTask: []*table.LSHandleFailedTask{{}}} },
	} {
		t.Run(name, func(t *testing.T) {
			synctest.Test(t, func(t *testing.T) {
				rig := newNamedRig(t)
				rig.page = page
				for i := range 8 {
					rig.handle(t.Context(), photoIn(4, string(rune('a'+i))))
					time.Sleep(hintGap)
				}
				want := 1
				if name == "five misses" {
					want = 5
				}
				rig.want(want, name)
				// The rest of the session is the inbox's.
				time.Sleep(2 * time.Hour)
				rig.handle(t.Context(), photoIn(4, "later"))
				rig.want(want, "two hours later")
				rig.handle(t.Context(), movedRow(time.Now().UnixMilli()))
				rig.want(want+1, "a confirmed change")
			})
		})
	}
}

// The photo came by itself while the page that was asked for it didn't have it.
func TestPageWithoutThePhotoIsAMissEvenIfItCameAnotherWay(t *testing.T) {
	for name, onSocket := range map[string]bool{"reply": false, "socket": true} {
		t.Run(name, func(t *testing.T) {
			synctest.Test(t, func(t *testing.T) {
				rig := newNamedRig(t)
				for i := range 6 {
					id := string(rune('a' + i))
					rig.page = func(key int64) *table.LSTable {
						rig.handle(t.Context(), &table.LSTable{LSInsertMessage: []*table.LSInsertMessage{{ThreadKey: key, MessageId: id, SenderId: 6, TimestampMs: time.Now().UnixMilli()}}})
						if onSocket {
							return &table.LSTable{}
						}
						return photoPage("recent")(key)
					}
					rig.handle(t.Context(), photoIn(4, id))
					if onSocket {
						time.Sleep(time.Second)
						rig.handle(t.Context(), photoPage("recent")(4))
					}
					time.Sleep(hintGap)
				}
				rig.want(5, "five pages without their photo")
			})
		})
	}
}

// The stream starts again from the last position it was given, so it can name the same messages twice.
func TestReplayedNameIsNotReadTwice(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		rig := newNamedRig(t)
		at := time.Now().UnixMilli()
		name := func(ids ...string) {
			update := &messagix.OpenStreamUpdateEvent{}
			for i, id := range ids {
				update.Unshown = append(update.Unshown, messagix.OpenStreamUnshown{ThreadKey: 4, SenderID: 6, MessageID: id, SentMs: at + int64(i)})
			}
			rig.handle(t.Context(), update)
		}
		name("one")
		name("two", "three")
		time.Sleep(time.Minute)
		rig.want(2, "one for the first and one for both others")
		rig.stream(messagix.OpenStreamRetrying)
		rig.stream(messagix.OpenStreamSubscribed)
		name("one", "two", "three")
		time.Sleep(time.Minute)
		rig.want(2, "named again")
		name("four")
		rig.want(3, "another message at the same position")
	})
}

// A wait that ended without a read leaves the message to be named again.
func TestReplayedNameIsReadWhenItNeverWas(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		rig := newNamedRig(t)
		rig.page = photoPage("one")
		rig.handle(t.Context(), photoIn(4, "one"))
		rig.want(1, "the first")
		two := photoIn(4, "two")
		two.Unshown[0].SentMs++
		rig.handle(t.Context(), two)
		rig.handle(t.Context(), &messagix.TransientDisconnectEvent{})
		time.Sleep(time.Minute)
		rig.want(1, "no read without a connection")
		rig.handle(t.Context(), &messagix.ReconnectedEvent{})
		rig.page = photoPage("two")
		rig.handle(t.Context(), two)
		rig.want(2, "named again")
	})
}

func TestNamedReadsShareTheHourlyLimit(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		rig := newNamedRig(t)
		began := time.Now()
		for i := range 70 {
			id := time.Now().String()
			rig.page = photoPage(id)
			rig.handle(t.Context(), photoIn(4, id))
			if i < 60 {
				rig.want(i+1, "within the hour's limit")
			}
			time.Sleep(hintGap)
		}
		rig.want(60, "past it")
		time.Sleep(time.Hour - time.Since(began))
		rig.page = photoPage("fresh")
		rig.handle(t.Context(), photoIn(4, "fresh"))
		rig.want(61, "an hour after the first")
	})
}

func TestNamedReadLeavesTheInboxReadAlone(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		rig := newNamedRig(t)
		rig.page = photoPage("photo")
		running := make(chan struct{})
		rig.mailboxRead = func() (<-chan struct{}, bool) { return running, false }
		rig.handle(t.Context(), photoIn(4, "photo"))
		time.Sleep(20 * time.Second)
		rig.want(0, "while the inbox is read")
		rig.mailboxRead = func() (<-chan struct{}, bool) { return nil, false }
		close(running)
		rig.want(1, "once it ended")

		rig.mailboxRead = func() (<-chan struct{}, bool) { return nil, true }
		time.Sleep(time.Minute)
		rig.handle(t.Context(), photoIn(4, "limited"))
		rig.mailboxRead = nil
		time.Sleep(time.Minute)
		rig.want(1, "a rate limit wait must not be followed by a read of its own")
	})
}

// The inbox read that was waited out already scheduled the chat's own read.
func TestNamedReadDoesNotRepeatTheInboxCatchUp(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		rig := newNamedRig(t)
		rig.page = photoPage("photo")
		running := make(chan struct{})
		rig.mailboxRead = func() (<-chan struct{}, bool) { return running, false }
		rig.handle(t.Context(), photoIn(4, "photo"))
		synctest.Wait()
		rig.handle(t.Context(), movedRow(time.Now().UnixMilli()))
		close(running)
		time.Sleep(time.Minute)
		rig.want(1, "one page for both")
		if got := announced(t, rig.events, "photo"); got != 1 {
			t.Fatalf("announced %d times", got)
		}
	})
}

func TestNamedReadKeepsAConfirmedGap(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		rig := newNamedRig(t)
		rig.handle(t.Context(), movedRow(time.Now().UnixMilli()))
		rig.want(1, "the confirmed read, unanswered")
		time.Sleep(5 * time.Second)
		rig.page = photoPage("skipped", "photo")
		rig.handle(t.Context(), photoIn(4, "photo"))
		rig.want(1, "the gap has its own retry")
		time.Sleep(time.Minute)
		rig.want(2, "the retry")
		for _, id := range []string{"skipped", "photo"} {
			if got := announced(t, rig.events, id); got != 1 {
				t.Errorf("announced %s %d times", id, got)
			}
		}
	})
}

// Facebook can answer over the socket a moment after an empty reply.
// Both of the gap's reads went unanswered. It stays open for the next one the inbox asks for.
func TestNamedReadLeavesAnOpenGap(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		rig := newNamedRig(t)
		rig.handle(t.Context(), movedRow(time.Now().UnixMilli()))
		time.Sleep(5 * time.Minute)
		rig.want(2, "the confirmed read and its retry")
		rig.page = photoPage("skipped", "photo")
		rig.handle(t.Context(), photoIn(4, "photo"))
		time.Sleep(time.Minute)
		rig.want(2, "the gap isn't a named read's to close")
		rig.handle(t.Context(), movedRow(time.Now().UnixMilli()))
		rig.want(3, "the inbox's read")
		for _, id := range []string{"skipped", "photo"} {
			if got := announced(t, rig.events, id); got != 1 {
				t.Errorf("announced %s %d times", id, got)
			}
		}
	})
}

func TestNamedPageCanLandOnTheSocket(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		rig := newNamedRig(t)
		rig.handle(t.Context(), photoIn(4, "photo"))
		rig.want(1, "named")
		time.Sleep(500 * time.Millisecond)
		page := photoPage("photo")(4)
		page.LSDeleteThenInsertThread = movedRow(time.Now().UnixMilli()).LSDeleteThenInsertThread
		rig.handle(t.Context(), page)
		rig.handle(t.Context(), page)
		time.Sleep(time.Minute)
		rig.want(1, "the page asked for nothing more")
		if _, misses := rig.budget(); misses != 0 || announced(t, rig.events, "photo") != 1 {
			t.Fatalf("misses=%d announced=%d", misses, announced(t, rig.events, "photo"))
		}
	})
}

// A text streamed after the photo is no reason to leave the photo out, or to announce either twice.
func TestNamedPhotoBeforeAStreamedText(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		rig := newNamedRig(t)
		update := photoIn(4, "photo")
		time.Sleep(time.Second)
		rig.handle(t.Context(), streamedText("text", time.Now().UnixMilli()))
		rig.page = func(int64) *table.LSTable {
			return socketPage(textRow("photo", update.Unshown[0].SentMs), textRow("text", update.Unshown[0].SentMs+1000))
		}
		rig.handle(t.Context(), update)
		time.Sleep(time.Minute)
		rig.want(1, "one page confirms both")
		if announced(t, rig.events, "photo") != 1 || announced(t, rig.events, "text") != 1 {
			t.Fatalf("photo %d, text %d", announced(t, rig.events, "photo"), announced(t, rig.events, "text"))
		}
	})
}

func TestWaitingPhotoEndsWithItsConnection(t *testing.T) {
	waiting := func(t *testing.T) *namedRig {
		rig := newNamedRig(t)
		rig.page = photoPage("one")
		rig.handle(t.Context(), photoIn(4, "one"))
		rig.handle(t.Context(), photoIn(4, "two"))
		rig.want(1, "the second waits")
		return rig
	}
	t.Run("dropped", func(t *testing.T) {
		synctest.Test(t, func(t *testing.T) {
			rig := waiting(t)
			rig.handle(t.Context(), &messagix.TransientDisconnectEvent{})
			time.Sleep(time.Minute)
			rig.handle(t.Context(), &messagix.ReconnectedEvent{})
			time.Sleep(time.Minute)
			rig.want(1, "after the connection dropped")
			// The slot is free again.
			rig.page = photoPage("three")
			rig.handle(t.Context(), photoIn(4, "three"))
			rig.want(2, "a later photo")
		})
	})
	for _, inbox := range []bool{false, true} {
		t.Run("shutdown", func(t *testing.T) {
			synctest.Test(t, func(t *testing.T) {
				before := runtime.NumGoroutine()
				rig := waiting(t)
				if inbox {
					rig.mailboxRead = func() (<-chan struct{}, bool) { return make(chan struct{}), false }
					time.Sleep(hintGap)
				}
				rig.stop()
				synctest.Wait()
				if left := runtime.NumGoroutine(); left > before {
					t.Fatalf("%d goroutines outlived the adapter", left-before)
				}
				rig.want(1, "after the helper stopped")
			})
		})
	}
}

func TestNamedReadLogsNamesNothing(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		read := captureHelperLog(t)
		rig := newNamedRig(t)
		rig.page = photoPage("private-photo")
		update := photoIn(4, "private-photo")
		update.Skips = append(update.Skips, messagix.OpenStreamSkip{Kind: messagix.OpenStreamOtherKind, Reason: messagix.OpenStreamSkipLimits})
		time.Sleep(150 * time.Millisecond)
		rig.handle(t.Context(), update)
		synctest.Wait()
		rig.handle(t.Context(), update)
		time.Sleep(time.Millisecond)
		rig.handle(t.Context(), photoIn(4, "private-second"))
		rig.addGroup(9)
		rig.handle(t.Context(), photoIn(9, "private-third"))
		rig.handle(t.Context(), photoIn(987654, "private-fourth"))

		acted := time.Now().Add(-40 * time.Millisecond).UnixMilli()
		rig.handle(t.Context(), &messagix.OpenStreamUpdateEvent{Receipts: []*table.LSUpdateReadReceipt{
			{ThreadKey: 4, ContactId: 7, ReadWatermarkTimestampMs: acted, ReadActionTimestampMs: acted},
			{ThreadKey: 4, ContactId: 6, ReadWatermarkTimestampMs: acted}}})
		rig.bump()
		time.Sleep(bumpHold)
		rig.handle(t.Context(), &messagix.MailboxEchoEvent{})
		rig.handle(t.Context(), &messagix.MailboxReadEvent{Result: messagix.MailboxReadOK, Took: 900 * time.Millisecond})
		rig.handle(t.Context(), &messagix.MailboxReadEvent{Result: messagix.MailboxReadRateLimited, Chats: 0, Receipts: 0})
		synctest.Wait()

		text := read()
		for _, want := range []string{
			"open stream skipped kind=photo reason=named\n", "open stream skipped kind=other reason=limits\n",
			"named message chat=" + tag(4) + " outcome=read age_ms=150\n",
			"named read chat=" + tag(4) + " arrived=yes age_ms=150 reads_1h=1 successive_misses=0 errors=0 ms=0\n",
			"named message chat=" + tag(4) + " outcome=held age_ms=150\n",
			"named message chat=" + tag(4) + " outcome=waiting age_ms=0\n",
			"named message chat=" + tag(9) + " outcome=blocked limit=waiting age_ms=0\n",
			"named message chat=" + tag(987654) + " outcome=left reason=chat age_ms=0\n",
			"open stream receipt chat=" + tag(4) + " age_ms=40\n", "open stream receipt chat=" + tag(4) + " age_ms=unknown\n",
			"mailbox bump ignored reason=receipt\n", "mailbox bump ignored reason=resubscribe\n",
			"inbox read result=ok chats=0 receipts=0 ms=900\n", "inbox read result=rate_limited chats=0 receipts=0 ms=0\n",
		} {
			if !strings.Contains(text, want) {
				t.Errorf("missing %q", want)
			}
		}
		for _, private := range []string{"private", "987654"} {
			if strings.Contains(text, private) {
				t.Errorf("the log names %q", private)
			}
		}
		if t.Failed() {
			t.Log(text)
		}
	})
}
