package main

import (
	"context"
	"encoding/json"
	"errors"
	"sync"
	"sync/atomic"
	"testing"
	"testing/synctest"
	"time"

	"go.mau.fi/mautrix-meta/pkg/messagix"
	"go.mau.fi/mautrix-meta/pkg/messagix/table"
)

// A group photo sent on the ordinary connection: Facebook paired the id and sent no row.
func sentWithoutRow(t *testing.T, kind table.ThreadType) *adapter {
	t.Helper()
	a := recentTestAdapter(t)
	a.client = &messagix.Client{}
	a.chats.setSelf(5)
	a.chats.apply(&table.LSTable{
		LSDeleteThenInsertThread:   []*table.LSDeleteThenInsertThread{{ThreadKey: 4, ThreadType: kind}},
		LSUpsertMessage:            []*table.LSUpsertMessage{{ThreadKey: 4, MessageId: "mid:old", SenderId: 6, Text: "earlier", TimestampMs: 1000}},
		LSReplaceOptimsiticMessage: []*table.LSReplaceOptimsiticMessage{{OfflineThreadingId: "777", MessageId: "mid:photo"}},
	})
	return a
}

func lookupSent(a *adapter, id string) (any, string) {
	raw, _ := json.Marshal(map[string]any{"chatId": "4", "id": id})
	return a.callContext(context.Background(), request{Method: "ui.message", Params: raw})
}

func photoRow(key int64) *table.LSTable {
	return &table.LSTable{
		LSUpsertMessage: []*table.LSUpsertMessage{{ThreadKey: key, MessageId: "mid:photo", OfflineThreadingId: "777", SenderId: 5, TimestampMs: 2000}},
	}
}

// The app confirms a send by asking for the message; with the pairing but no row it would get unknown_message for
// ever. The lookup reads the newest page once, anchored past the present so the newest message is inside it.
func TestLookupOfSentMessageWithoutRowReadsTheNewestPage(t *testing.T) {
	// Either form of the id the app may hold: the offline threading id or Facebook's.
	for _, id := range []string{"777", "mid:photo"} {
		a := sentWithoutRow(t, table.GROUP_THREAD)
		var calls atomic.Int32
		var seen pageAnchor
		a.fetch = func(ctx context.Context, key int64, anchor pageAnchor) (*table.LSTable, error) {
			calls.Add(1)
			seen = anchor
			return photoRow(key), nil
		}
		got, code := lookupSent(a, id)
		if code != "" {
			t.Fatalf("looking up %q: %s", id, code)
		}
		if msg, ok := got.(viewMessage); !ok || msg.ID != "mid:photo" || !msg.Outgoing {
			t.Fatalf("looking up %q: unexpected message %+v", id, got)
		}
		if calls.Load() != 1 {
			t.Fatalf("looking up %q: one read expected, got %d", id, calls.Load())
		}
		if seen.id != "mid:photo" || seen.at <= time.Now().UnixMilli() {
			t.Fatalf("the read must be anchored past now at the sent id: %+v", seen)
		}
	}
}

// Nothing may become a storm of reads: one per gap per id, three in all, and none for ids that were never sent.
func TestLookupOfSentMessageWithoutRowIsBounded(t *testing.T) {
	a := sentWithoutRow(t, table.GROUP_THREAD)
	var calls atomic.Int32
	a.fetch = func(ctx context.Context, key int64, anchor pageAnchor) (*table.LSTable, error) {
		calls.Add(1)
		return &table.LSTable{}, nil // Facebook still has nothing to give.
	}
	for range 6 {
		if _, code := lookupSent(a, "777"); code != "unknown_message" {
			t.Fatalf("expected unknown_message, got %q", code)
		}
	}
	if calls.Load() != 1 {
		t.Fatalf("lookups inside the gap must not read again, got %d", calls.Load())
	}
	for range 5 {
		a.sentLooks["mid:photo"].last = time.Now().Add(-2 * sentRowGap)
		lookupSent(a, "mid:photo") // the other form of the id shares the same budget
	}
	if calls.Load() != sentRowAsks {
		t.Fatalf("a message gets %d reads in all, got %d", sentRowAsks, calls.Load())
	}
	// An id this account never sent is not looked for.
	before := calls.Load()
	if _, code := lookupSent(a, "mid:stranger"); code != "unknown_message" || calls.Load() != before {
		t.Fatalf("an unpaired id must not read: %q calls=%d", code, calls.Load())
	}
}

// A failed read is just "not yet": nothing is resent, and the app asks again later.
func TestLookupOfSentMessageSurvivesAFailedRead(t *testing.T) {
	a := sentWithoutRow(t, table.GROUP_THREAD)
	a.fetch = func(ctx context.Context, key int64, anchor pageAnchor) (*table.LSTable, error) {
		return nil, errors.New("synthetic failure")
	}
	if _, code := lookupSent(a, "777"); code != "unknown_message" {
		t.Fatalf("expected unknown_message, got %q", code)
	}
}

// An encrypted conversation's messages are drawn by the helper from its own connection; the ordinary read has nothing
// to bring for it (pageRefreshable), so it is not asked.
func TestLookupOfSentMessageInEncryptedChatDoesNotRead(t *testing.T) {
	a := sentWithoutRow(t, table.ENCRYPTED_OVER_WA_GROUP)
	var calls atomic.Int32
	a.fetch = func(ctx context.Context, key int64, anchor pageAnchor) (*table.LSTable, error) {
		calls.Add(1)
		return photoRow(key), nil
	}
	if _, code := lookupSent(a, "777"); code != "unknown_message" || calls.Load() != 0 {
		t.Fatalf("encrypted chat must not read: %q calls=%d", code, calls.Load())
	}
}

// The group held up to 1000, live, with a photo this account sent paired but its row missing.
func sentInLiveGroup(t *testing.T) (*adapter, *historyRecoveryBuffer) {
	t.Helper()
	a, events := openStreamAdapter(t)
	a.client = &messagix.Client{}
	a.chats.apply(&table.LSTable{
		LSReplaceOptimsiticMessage: []*table.LSReplaceOptimsiticMessage{{OfflineThreadingId: "777", MessageId: "mid:photo"}},
	})
	return a, events
}

func ownPhoto(at int64) *table.LSUpsertMessage {
	return &table.LSUpsertMessage{ThreadKey: 4, MessageId: "mid:photo", OfflineThreadingId: "777", SenderId: 5, TimestampMs: at}
}

// The lookup's page can carry someone else's message that Facebook never pushed. It is then held, so no later read
// would announce it: this one must, once, whether the page comes in the reply or over the socket.
func TestSentLookupAnnouncesTheSkippedMessageItsPageBrings(t *testing.T) {
	page := func() *table.LSTable {
		return socketPage(textRow("older", 500), textRow("mid:old", 1000), textRow("skipped", 5000), ownPhoto(6000))
	}
	for _, way := range []string{"reply", "socket"} {
		t.Run(way, func(t *testing.T) {
			synctest.Test(t, func(t *testing.T) {
				a, events := sentInLiveGroup(t)
				calls := 0
				a.fetch = func(context.Context, int64, pageAnchor) (*table.LSTable, error) {
					calls++
					if way == "reply" {
						return page(), nil
					}
					go func() {
						time.Sleep(500 * time.Millisecond)
						a.handle(context.Background(), page())
					}()
					return &table.LSTable{}, nil
				}
				if _, code := lookupSent(a, "777"); code != "" {
					t.Fatalf("the sent photo wasn't found: %s", code)
				}
				a.handle(t.Context(), page())
				time.Sleep(time.Hour)
				for id, want := range map[string]int{"skipped": 1, "mid:photo": 0, "older": 0} {
					if got := announced(t, events, id); got != want {
						t.Errorf("announced %s %d times, want %d", id, got, want)
					}
				}
				if calls != 1 {
					t.Errorf("read %d pages, want the lookup's one", calls)
				}
			})
		})
	}
}

// The first page never came and a newer text was pushed before the next lookup. What was skipped is still news.
func TestSentLookupRemembersWhatWasHeldWhenItBegan(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		a, events := sentInLiveGroup(t)
		calls := 0
		a.fetch = func(context.Context, int64, pageAnchor) (*table.LSTable, error) {
			if calls++; calls == 1 {
				return &table.LSTable{}, nil
			}
			return socketPage(textRow("skipped", 5000), ownPhoto(6000), textRow("pushed", 9000)), nil
		}
		lookupSent(a, "777")
		a.handle(t.Context(), liveRow("pushed", 9000))
		time.Sleep(sentRowGap)
		lookupSent(a, "777")
		if calls != 2 || announced(t, events, "skipped") != 1 || announced(t, events, "pushed") != 1 {
			t.Fatalf("calls=%d skipped=%d pushed=%d", calls, announced(t, events, "skipped"), announced(t, events, "pushed"))
		}
	})
}

func TestSentLookupDoesNotAnnounceWhatIsNotNews(t *testing.T) {
	cases := map[string]struct {
		before func(t *testing.T, a *adapter)
		want   int
	}{
		"came while the helper was closed": {func(t *testing.T, a *adapter) { a.handle(t.Context(), &messagix.ConnectedEvent{}) }, 0},
		"older than what was held":         {func(t *testing.T, a *adapter) { a.handle(t.Context(), liveRow("newer", 9000)) }, 0},
		"nothing was held": {func(t *testing.T, a *adapter) {
			a.chats.apply(&table.LSTable{LSDeleteMessage: []*table.LSDeleteMessage{{ThreadKey: 4, MessageId: "mid:old"}}})
		}, 0},
		"before the connection is live": {func(t *testing.T, a *adapter) { a.socketLive.Store(false) }, 0},
		"pushed already":                {func(t *testing.T, a *adapter) { a.handle(t.Context(), liveRow("message", 5000)) }, 1},
		"streamed already":              {func(t *testing.T, a *adapter) { a.handle(t.Context(), streamedText("message", 5000)) }, 1},
	}
	for name, test := range cases {
		t.Run(name, func(t *testing.T) {
			synctest.Test(t, func(t *testing.T) {
				a, events := sentInLiveGroup(t)
				test.before(t, a)
				a.fetch = func(context.Context, int64, pageAnchor) (*table.LSTable, error) {
					return socketPage(textRow("message", 5000), ownPhoto(10000)), nil
				}
				lookupSent(a, "777")
				if _, held := a.chats.messageByID(4, "message"); !held {
					t.Fatal("the page wasn't applied")
				}
				if got := announced(t, events, "message"); got != test.want {
					t.Fatalf("announced %d times, want %d", got, test.want)
				}
			})
		})
	}
}

// A page that comes long after the lookup isn't its answer.
func TestSentLookupEndsWithItsPage(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		a, events := sentInLiveGroup(t)
		a.fetch = func(context.Context, int64, pageAnchor) (*table.LSTable, error) { return &table.LSTable{}, nil }
		lookupSent(a, "777")
		time.Sleep(time.Minute)
		a.handle(t.Context(), socketPage(textRow("message", 5000)))
		if got := announced(t, events, "message"); got != 0 {
			t.Fatalf("announced %d times", got)
		}
	})
}

// Just after a catch-up read, rows past its boundary count as its arrivals. The message looked up still isn't news. One
// this account sent from another device goes on as before.
func TestSentLookupRightAfterACatchUpAnnouncesOnlyOthers(t *testing.T) {
	for _, way := range []string{"reply", "socket"} {
		t.Run(way, func(t *testing.T) {
			synctest.Test(t, func(t *testing.T) {
				a, events := sentInLiveGroup(t)
				a.fetch = func(context.Context, int64, pageAnchor) (*table.LSTable, error) { return newestPage(4), nil }
				a.handle(t.Context(), movedRow(5000))
				synctest.Wait()
				elsewhere := textRow("from the phone", 6500)
				elsewhere.SenderId = 5
				page := socketPage(textRow("skipped", 6000), elsewhere, ownPhoto(7000))
				a.fetch = func(context.Context, int64, pageAnchor) (*table.LSTable, error) {
					if way == "reply" {
						return page, nil
					}
					go a.handle(context.Background(), page)
					return &table.LSTable{}, nil
				}
				if _, code := lookupSent(a, "777"); code != "" {
					t.Fatalf("the sent photo wasn't found: %s", code)
				}
				for id, want := range map[string]int{"skipped": 1, "from the phone": 1, "mid:photo": 0} {
					if got := announced(t, events, id); got != want {
						t.Errorf("announced %s %d times, want %d", id, got, want)
					}
				}
			})
		})
	}
}

// The lookup's reply and the same page over the socket can come together. Holding the apply lock makes both wait at it.
func TestSentLookupAndSocketPageTogetherAnnounceOnce(t *testing.T) {
	a, events := sentInLiveGroup(t)
	page := func() *table.LSTable { return socketPage(textRow("skipped", 5000), ownPhoto(6000)) }
	a.fetch = func(context.Context, int64, pageAnchor) (*table.LSTable, error) { return page(), nil }
	a.state.Lock()
	var done sync.WaitGroup
	done.Go(func() { lookupSent(a, "777") })
	waitFor(t, "the lookup to begin", func() bool {
		a.activity.mu.Lock()
		defer a.activity.mu.Unlock()
		return a.activity.chats[4] != nil
	})
	done.Go(func() { a.handle(context.Background(), page()) })
	time.Sleep(100 * time.Millisecond)
	a.state.Unlock()
	done.Wait()
	if got := announced(t, events, "skipped"); got != 1 {
		t.Fatalf("announced %d times", got)
	}
}

// A message from while the helper was closed and one from after it connected, in the same page.
func TestSentLookupAnnouncesOnlyWhatCameSinceTheHelperConnected(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		a, events := sentInLiveGroup(t)
		a.socketLive.Store(false)
		at := func(offset time.Duration) int64 { return time.Now().Add(offset).UnixMilli() }
		a.chats.apply(&table.LSTable{LSUpsertMessage: []*table.LSUpsertMessage{textRow("restored", at(-time.Hour))}})
		closed := textRow("while closed", at(-time.Minute))
		a.handle(t.Context(), &messagix.ConnectedEvent{})
		time.Sleep(time.Minute)
		skipped := textRow("skipped", at(-2*time.Second))
		// A later reconnect doesn't move the line.
		a.handle(t.Context(), &messagix.ReconnectedEvent{})
		a.fetch = func(context.Context, int64, pageAnchor) (*table.LSTable, error) {
			return socketPage(closed, skipped, ownPhoto(at(-time.Second))), nil
		}
		lookupSent(a, "777")
		if announced(t, events, "while closed") != 0 || announced(t, events, "skipped") != 1 {
			t.Fatalf("while closed=%d skipped=%d", announced(t, events, "while closed"), announced(t, events, "skipped"))
		}
	})
}
