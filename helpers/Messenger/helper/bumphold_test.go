package main

import (
	"context"
	"runtime"
	"slices"
	"testing"
	"testing/synctest"
	"time"

	"go.mau.fi/mautrix-meta/pkg/messagix"
	"go.mau.fi/mautrix-meta/pkg/messagix/socket"
	"go.mau.fi/mautrix-meta/pkg/messagix/table"
)

// A rig whose chat 7 is active, so an unexplained bump has somewhere to look.
func newHoldRig(t *testing.T) *namedRig {
	t.Helper()
	rig := newNamedRig(t)
	rig.addGroup(7)
	rig.chats.apply(&table.LSTable{LSUpsertMessage: []*table.LSUpsertMessage{{ThreadKey: 7, MessageId: "recent", SenderId: 6, TimestampMs: time.Now().Add(-time.Minute).UnixMilli()}}})
	return rig
}

func (rig *namedRig) receipt(people ...int64) {
	update := &messagix.OpenStreamUpdateEvent{}
	for _, person := range people {
		update.Receipts = append(update.Receipts, &table.LSUpdateReadReceipt{ThreadKey: 7, ContactId: person, ReadWatermarkTimestampMs: time.Now().UnixMilli(), ReadActionTimestampMs: time.Now().UnixMilli()})
	}
	rig.handle(rig.t.Context(), update)
}

func TestBumpWaitsForTheStreamToNameTheChat(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		rig := newHoldRig(t)
		rig.page = photoPage("photo")
		rig.bump()
		time.Sleep(120 * time.Millisecond)
		rig.want(0, "while the stream may still name it")
		rig.handle(t.Context(), photoIn(4, "photo"))
		time.Sleep(time.Minute)
		rig.want(1, "one read for one photo")
		if rig.reads[0] != 4 {
			t.Fatal("read the busy chat instead of the named one")
		}
	})
}

func TestUnexplainedBumpIsHintedAfterTheHold(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		rig := newHoldRig(t)
		rig.bump()
		time.Sleep(bumpHold - time.Millisecond)
		rig.want(0, "inside the hold")
		time.Sleep(time.Millisecond)
		rig.want(1, "after it")
		if rig.reads[0] != 7 {
			t.Fatal("expected the busy chat")
		}
	})
}

func TestHintThatWinsTheRace(t *testing.T) {
	for _, sameChat := range []bool{false, true} {
		synctest.Test(t, func(t *testing.T) {
			rig := newHoldRig(t)
			named, want := int64(4), []int64{7, 4}
			if sameChat {
				named, want = 7, []int64{7}
			}
			rig.page = func(key int64) *table.LSTable {
				if key == named {
					return photoPage("photo")(key)
				}
				return socketPage()
			}
			rig.bump()
			time.Sleep(bumpHold)
			rig.want(1, "the hint went first")
			rig.handle(t.Context(), photoIn(named, "photo"))
			time.Sleep(time.Hour)
			if !slices.Equal(rig.reads, want) {
				t.Fatalf("same chat %v: read %v, want %v", sameChat, rig.reads, want)
			}
		})
	}
}

func TestReceiptExplainsOneBump(t *testing.T) {
	for name, test := range map[string]struct {
		do   func(*namedRig)
		want int
	}{
		"receipt first":               {func(rig *namedRig) { rig.receipt(6); time.Sleep(30 * time.Millisecond); rig.bump() }, 0},
		"bump first":                  {func(rig *namedRig) { rig.bump(); time.Sleep(30 * time.Millisecond); rig.receipt(6) }, 0},
		"own, read on another device": {func(rig *namedRig) { rig.receipt(5); rig.bump() }, 0},
		"two readers, two bumps":      {func(rig *namedRig) { rig.receipt(6, 8); rig.bump(); rig.bump() }, 0},
		"a second bump":               {func(rig *namedRig) { rig.receipt(6); rig.bump(); rig.bump() }, 1},
		"a second bump, bumps first":  {func(rig *namedRig) { rig.bump(); rig.bump(); rig.receipt(6) }, 1},
		"long before":                 {func(rig *namedRig) { rig.receipt(6); time.Sleep(bumpHold + time.Millisecond); rig.bump() }, 1},
		"photo nobody names, then a receipt": {func(rig *namedRig) {
			rig.bump()
			time.Sleep(20 * time.Millisecond)
			rig.receipt(6)
			time.Sleep(20 * time.Millisecond)
			rig.bump()
		}, 1},
	} {
		t.Run(name, func(t *testing.T) {
			synctest.Test(t, func(t *testing.T) {
				rig := newHoldRig(t)
				test.do(rig)
				time.Sleep(time.Minute)
				rig.want(test.want, name)
			})
		})
	}
}

func TestReceiptAndPhotoInTheSameInstant(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		rig := newHoldRig(t)
		rig.page = photoPage("photo")
		rig.receipt(6)
		rig.bump()
		rig.bump()
		time.Sleep(100 * time.Millisecond)
		rig.handle(t.Context(), photoIn(4, "photo"))
		time.Sleep(time.Minute)
		if !slices.Equal(rig.reads, []int64{4}) {
			t.Fatalf("read %v, want only the photo's chat", rig.reads)
		}
	})
}

// The hint after a streamed text confirms it, so nothing may explain that bump away.
func TestStreamedTextKeepsItsHint(t *testing.T) {
	text := func(rig *namedRig) { rig.handle(rig.t.Context(), streamedText("text", time.Now().UnixMilli())) }
	short := func() { time.Sleep(20 * time.Millisecond) }
	for name, do := range map[string]func(*namedRig){
		"bump, text":              func(rig *namedRig) { rig.bump(); short(); text(rig) },
		"text, bump":              func(rig *namedRig) { text(rig); short(); rig.bump() },
		"receipt, one bump, text": func(rig *namedRig) { rig.receipt(6); short(); rig.bump(); short(); text(rig) },
		"bump, text, receipt":     func(rig *namedRig) { rig.bump(); short(); text(rig); short(); rig.receipt(6) },
		"receipt, text, one bump": func(rig *namedRig) { rig.receipt(6); short(); text(rig); short(); rig.bump() },
		"text, receipt, one bump": func(rig *namedRig) { text(rig); short(); rig.receipt(6); short(); rig.bump() },
		"text, receipt, both bumps": func(rig *namedRig) {
			text(rig)
			short()
			rig.receipt(6)
			rig.bump()
			short()
			rig.bump()
		},
		"receipt, its bump, text's bump": func(rig *namedRig) {
			rig.receipt(6)
			rig.bump()
			short()
			rig.bump()
			short()
			text(rig)
		},
	} {
		t.Run(name, func(t *testing.T) {
			synctest.Test(t, func(t *testing.T) {
				rig := newNamedRig(t)
				rig.page = func(int64) *table.LSTable { return socketPage(textRow("text", time.Now().UnixMilli())) }
				do(rig)
				time.Sleep(time.Minute)
				rig.want(1, name)
				if rig.chats.streamedOnly(4, "text") || announced(t, rig.events, "text") != 1 {
					t.Fatal("the hint must confirm the text, and announce it only once")
				}
			})
		})
	}
}

// This account's own reaction or read mark comes back as a bump, a little before or after Facebook accepts it.
func TestOwnActionExplainsOneBump(t *testing.T) {
	react := func(rig *namedRig) string {
		_, code := rig.reactTo(rig.t.Context(), 7, "recent", "x", false)
		return code
	}
	mark := func(rig *namedRig) string {
		return rig.writeThreadRead(rig.t.Context(), 7, time.Now().UnixMilli())
	}
	for name, act := range map[string]func(*namedRig) string{"reaction": react, "read mark": mark} {
		for _, test := range []struct {
			name                     string
			during, after, much, bad bool
			slow                     time.Duration // Before Facebook is heard from at all.
			want                     int
		}{
			{name: "before it is accepted", during: true},
			{name: "after it is accepted", after: true},
			{name: "one of each", during: true, after: true, want: 1},
			{name: "long after", much: true, want: 1},
			{name: "refused", after: true, bad: true, want: 1},
			{name: "refused after the bump", during: true, bad: true, want: 1},
			{name: "slowly accepted", during: true, slow: ownActionWait - time.Second},
			{name: "unanswered", during: true, slow: ownActionWait, want: 1},
		} {
			t.Run(name+" "+test.name, func(t *testing.T) {
				synctest.Test(t, func(t *testing.T) {
					rig := newHoldRig(t)
					rig.client = &messagix.Client{}
					rig.executeTasks = func(context.Context, ...socket.Task) (*table.LSTable, error) {
						time.Sleep(200*time.Millisecond + test.slow)
						if test.during {
							rig.bump()
						}
						time.Sleep(60 * time.Millisecond)
						if test.bad {
							return &table.LSTable{LSHandleFailedTask: []*table.LSHandleFailedTask{{}}}, nil
						}
						return &table.LSTable{}, nil
					}
					if code := act(rig); (code != "") != test.bad {
						t.Fatalf("answered %q", code)
					}
					if test.much {
						time.Sleep(bumpHold + time.Millisecond)
					} else {
						time.Sleep(10 * time.Millisecond)
					}
					if test.after || test.much {
						rig.bump()
					}
					time.Sleep(time.Minute)
					rig.want(test.want, test.name)
				})
			})
		}
	}
}

// Without the stream a bump is hinted at once, whatever was read or reacted to just before.
func TestBumpIsNotHeldWithoutTheStream(t *testing.T) {
	for _, state := range []messagix.OpenStreamState{messagix.OpenStreamRetrying, messagix.OpenStreamFallback, messagix.OpenStreamStopped, messagix.OpenStreamUnavailable} {
		synctest.Test(t, func(t *testing.T) {
			rig := newHoldRig(t)
			rig.receipt(6)
			rig.stream(state)
			rig.bump()
			rig.want(1, string(state))
		})
	}
	synctest.Test(t, func(t *testing.T) {
		rig := newHoldRig(t)
		rig.stream(messagix.OpenStreamSkipped) // Still subscribed: it met a folder it doesn't know.
		rig.bump()
		rig.want(0, "still subscribed")
	})
}

func TestHeldBumpWhenSomethingEnds(t *testing.T) {
	t.Run("stream", func(t *testing.T) {
		synctest.Test(t, func(t *testing.T) {
			rig := newHoldRig(t)
			rig.bump()
			time.Sleep(100 * time.Millisecond)
			rig.stream(messagix.OpenStreamRetrying)
			rig.want(1, "nothing will name it any more")
			time.Sleep(time.Minute)
			rig.want(1, "once")
		})
	})
	t.Run("connection", func(t *testing.T) {
		synctest.Test(t, func(t *testing.T) {
			rig := newHoldRig(t)
			rig.bump()
			rig.handle(t.Context(), &messagix.TransientDisconnectEvent{})
			time.Sleep(time.Minute)
			rig.want(0, "no read without a connection")
		})
	})
	t.Run("helper", func(t *testing.T) {
		synctest.Test(t, func(t *testing.T) {
			before := runtime.NumGoroutine()
			rig := newHoldRig(t)
			rig.bump()
			rig.stop()
			synctest.Wait()
			if left := runtime.NumGoroutine(); left > before {
				t.Fatalf("%d goroutines outlived the adapter", left-before)
			}
		})
	})
}

// The library names no bump during an inbox read or a rate limit wait. One held until then must not slip past that.
func TestHeldBumpYieldsToTheInboxRead(t *testing.T) {
	for name, state := range map[string]func() (<-chan struct{}, bool){
		"running":    func() (<-chan struct{}, bool) { return make(chan struct{}), false },
		"rate limit": func() (<-chan struct{}, bool) { return nil, true },
	} {
		synctest.Test(t, func(t *testing.T) {
			rig := newHoldRig(t)
			rig.bump()
			rig.mailboxRead = state
			time.Sleep(time.Minute)
			rig.want(0, name)
		})
	}
}
