package main

import (
	"bytes"
	"context"
	"encoding/json"
	"image"
	"image/jpeg"
	"io"
	"net/http"
	"slices"
	"strconv"
	"sync/atomic"
	"testing"
	"time"

	"github.com/rs/zerolog"
	"go.mau.fi/mautrix-meta/pkg/messagix"
	"go.mau.fi/mautrix-meta/pkg/messagix/cookies"
	"go.mau.fi/mautrix-meta/pkg/messagix/table"
	"go.mau.fi/mautrix-meta/pkg/messagix/types"
	"go.mau.fi/whatsmeow/proto/armadilloutil"
	"go.mau.fi/whatsmeow/proto/waArmadilloXMA"
	"go.mau.fi/whatsmeow/proto/waConsumerApplication"
	"go.mau.fi/whatsmeow/proto/waMediaTransport"
	"go.mau.fi/whatsmeow/proto/waMsgApplication"
	waTypes "go.mau.fi/whatsmeow/types"
	"go.mau.fi/whatsmeow/types/events"
	"google.golang.org/protobuf/encoding/protowire"
	"google.golang.org/protobuf/proto"
)

// A signed-in helper with its own store, whose every download answers with a picture and is counted.
func expiryAdapter(t *testing.T) (*adapter, *bytes.Buffer, *atomic.Int32) {
	t.Helper()
	a, events := backupAdapter(t, t.TempDir(), backupViewer)
	requests := &atomic.Int32{}
	a.client = messagix.NewClient(&cookies.Cookies{Platform: types.Facebook}, zerolog.Nop(), &messagix.Config{})
	a.client.GetHTTP().HTTP = &http.Client{Transport: mediaTestTransport(func(r *http.Request) (*http.Response, error) {
		requests.Add(1)
		return &http.Response{StatusCode: http.StatusOK, Header: http.Header{"Content-Type": {"image/jpeg"}},
			Body: io.NopCloser(bytes.NewReader([]byte("picture"))), Request: r}, nil
	})}
	return a, events, requests
}

// Has a limit take away what was kept before it was known, which the app does not do yet (removesKept).
func removing(t *testing.T) {
	t.Helper()
	before := removesKept
	removesKept = true
	t.Cleanup(func() { removesKept = before })
}

// One photo with a smaller copy, in an ordinary conversation.
func expiryRows() *table.LSTable {
	return &table.LSTable{
		LSDeleteThenInsertThread: []*table.LSDeleteThenInsertThread{{ThreadKey: 7, ThreadType: table.ONE_TO_ONE, ThreadName: "Synthetic"}},
		LSUpsertMessage:          []*table.LSUpsertMessage{{ThreadKey: 7, MessageId: "m1", SenderId: 1, TimestampMs: 1700}},
		LSInsertBlobAttachment: []*table.LSInsertBlobAttachment{{ThreadKey: 7, MessageId: "m1", AttachmentFbid: "photo",
			AttachmentType: table.AttachmentTypeImage, AttachmentMimeType: "image/jpeg",
			PlayableUrl: "https://scontent.xx.fbcdn.net/full", PlayableUrlMimeType: "image/jpeg",
			PreviewUrl: "https://scontent.xx.fbcdn.net/small", PreviewUrlMimeType: "image/jpeg"}},
	}
}

// Whether the server may keep what this read answers: it refuses a picture whose answer carries a videoProof.
func servedToKeep(t *testing.T, a *adapter, id string) bool {
	t.Helper()
	a.mediaMu.Lock()
	a.media = nil
	a.mediaMu.Unlock()
	params, _ := json.Marshal(map[string]any{"id": id})
	result, code := a.mediaRead(context.Background(), request{Params: params})
	if code != "" {
		t.Fatalf("%s could not be viewed: %s", id, code)
	}
	chunk := result.(map[string]any)
	if string(chunk["data"].([]byte)) != "picture" {
		t.Fatalf("%s was not served whole", id)
	}
	_, refused := chunk["videoProof"]
	return !refused
}

func expectPhoto(t *testing.T, a *adapter, kept bool) {
	t.Helper()
	for _, id := range []string{"photo", "photo:preview"} {
		if servedToKeep(t, a, id) != kept {
			t.Fatalf("%s: server may keep it = %v, want %v", id, !kept, kept)
		}
	}
}

func storedAddresses(t *testing.T, a *adapter) int {
	t.Helper()
	return tableCount(t, a.kept, "message_attachment") + tableCount(t, a.kept, "encrypted_media")
}

var photoLimits = map[string]func(*table.LSTable){
	"message duration":  func(r *table.LSTable) { r.LSUpsertMessage[0].EphemeralDurationInSec = 60 },
	"message countdown": func(r *table.LSTable) { r.LSUpsertMessage[0].MsUntilExpirationTs = 60_000 },
	"message expiry":    func(r *table.LSTable) { r.LSUpsertMessage[0].EphemeralExpirationTs = 99_000 },
	"ephemeral type": func(r *table.LSTable) {
		r.LSInsertBlobAttachment[0].AttachmentType = table.AttachmentTypeEphemeralImage
	},
	"view once":         func(r *table.LSTable) { r.LSInsertAttachment = limitRow() },
	"disappearing chat": func(r *table.LSTable) { r.LSDeleteThenInsertThread[0].IsDisappearingMode = true },
	"chat with a timer": func(r *table.LSTable) { r.LSDeleteThenInsertThread[0].DisappearingSettingTtl = 3600 },
	"replaced message": func(r *table.LSTable) {
		r.LSDeleteThenInsertMessage = []*table.LSDeleteThenInsertMessage{{ThreadKey: 7, MessageId: "m1", EphemeralDurationInSec: 60}}
	},
	"limit without fbid": func(r *table.LSTable) {
		r.LSInsertAttachment = []*table.LSInsertAttachment{{MessageId: "m1", TargetExpiryTimestampMs: 99_000}}
	},
	"disappearing kind of chat": func(r *table.LSTable) {
		r.LSDeleteThenInsertThread[0].ThreadType = table.TINCAN_ONE_TO_ONE_DISAPPEARING
	},
	"ephemeral type on the attachment": func(r *table.LSTable) {
		r.LSInsertAttachment = []*table.LSInsertAttachment{{AttachmentFbid: "photo", MessageId: "m1", EphemeralMediaViewMode: table.EphemeralMediaPermanent,
			AttachmentType: table.AttachmentTypeEphemeralImage}}
	},
	"ephemeral type on the card": func(r *table.LSTable) {
		r.LSInsertXmaAttachment = []*table.LSInsertXmaAttachment{{ThreadKey: 7, MessageId: "m1", AttachmentType: table.AttachmentTypeEphemeralVideo}}
	},
	"card that expires": func(r *table.LSTable) {
		r.LSInsertXmaAttachment = []*table.LSInsertXmaAttachment{{ThreadKey: 7, MessageId: "m1", TargetExpiryTimestampMs: 99_000}}
	},
	// A limit whose value the decoder could not fit in its field.
	"unread message limit": func(r *table.LSTable) { r.LSUpsertMessage[0].Unrecognized = map[int]any{61: "soon"} },
	// The decoder's own mark for a number it could not read.
	"unread message number": func(r *table.LSTable) { r.LSUpsertMessage[0].Unrecognized = map[int]any{60: 0} },
	"unread replaced limit": func(r *table.LSTable) {
		r.LSDeleteThenInsertMessage = []*table.LSDeleteThenInsertMessage{{ThreadKey: 7, MessageId: "m1", Unrecognized: map[int]any{59: "60"}}}
	},
	"unread attachment limit": func(r *table.LSTable) {
		r.LSInsertAttachment = []*table.LSInsertAttachment{{AttachmentFbid: "photo", EphemeralMediaViewMode: table.EphemeralMediaPermanent, Unrecognized: map[int]any{114: "x"}}}
	},
	"unread address limit": func(r *table.LSTable) { r.LSInsertBlobAttachment[0].Unrecognized = map[int]any{29: "x"} },
	"unread card limit": func(r *table.LSTable) {
		r.LSInsertXmaAttachment = []*table.LSInsertXmaAttachment{{ThreadKey: 7, MessageId: "m1", Unrecognized: map[int]any{118: "x"}}}
	},
	"unread chat mode": func(r *table.LSTable) { r.LSDeleteThenInsertThread[0].Unrecognized = map[int]any{57: int64(1)} },
	"unread chat update": func(r *table.LSTable) {
		r.LSUpdateOrInsertThread = []*table.LSUpdateOrInsertThread{{ThreadKey: 7, Unrecognized: map[int]any{29: "x"}}}
	},
}

// Facebook's ways of saying there is no limit, and a column that isn't one.
func TestNoLimitInAnUnexpectedShapeIsStillNone(t *testing.T) {
	a, _, _ := expiryAdapter(t)
	rows := expiryRows()
	nothing := func(limits []int) map[int]any {
		held := map[int]any{1000: "another column"}
		for index, position := range limits {
			held[position] = []any{int64(0), false, "", float64(0)}[index%4]
		}
		return held
	}
	rows.LSUpsertMessage[0].Unrecognized = nothing(messageLimits)
	rows.LSDeleteThenInsertThread[0].Unrecognized = nothing(threadLimits)
	rows.LSInsertBlobAttachment[0].Unrecognized = nothing(blobLimits)
	a.applyTable(context.Background(), rows)
	expectPhoto(t, a, true)
}

func limitRow() []*table.LSInsertAttachment {
	return []*table.LSInsertAttachment{{AttachmentFbid: "photo", MessageId: "m1", EphemeralMediaViewMode: table.EphemeralMediaViewOnce}}
}

func TestOrdinaryPhotoIsKeptBeforeAndAfterARestart(t *testing.T) {
	a, _, _ := expiryAdapter(t)
	a.applyTable(context.Background(), expiryRows())
	expectPhoto(t, a, true)
	backupRelogin(a)
	expectPhoto(t, a, true)
}

func TestExpiringPhotoIsViewedButNeverKept(t *testing.T) {
	for name, limit := range photoLimits {
		t.Run(name, func(t *testing.T) {
			a, _, _ := expiryAdapter(t)
			rows := expiryRows()
			limit(rows)
			a.applyTable(context.Background(), rows)
			expectPhoto(t, a, false)
			if count := storedAddresses(t, a); count != 0 {
				t.Fatalf("%d addresses were written down", count)
			}
		})
	}
}

func announcedCopies(t *testing.T, events *bytes.Buffer) []string {
	t.Helper()
	return picturesNamed(t, events)["mediaExpired"]
}

// The ids in each event the server was sent, by its name.
func picturesNamed(t *testing.T, events *bytes.Buffer) map[string][]string {
	t.Helper()
	ids := map[string][]string{}
	decoder := json.NewDecoder(events)
	for decoder.More() {
		var event struct {
			Event  string `json:"event"`
			Result struct {
				IDs []string `json:"ids"`
			} `json:"result"`
		}
		backupMust(t, decoder.Decode(&event))
		if len(event.Result.IDs) > 0 {
			ids[event.Event] = append(ids[event.Event], event.Result.IDs...)
		}
	}
	return ids
}

// The limit alone, in a batch of its own, in each form it can come in.
var lateLimits = map[string]func() *table.LSTable{
	"attachment": func() *table.LSTable { return &table.LSTable{LSInsertAttachment: limitRow()} },
	"attachment only": func() *table.LSTable {
		return &table.LSTable{LSInsertAttachment: []*table.LSInsertAttachment{{AttachmentFbid: "photo"}}}
	},
	"message": func() *table.LSTable {
		return &table.LSTable{LSUpsertMessage: []*table.LSUpsertMessage{{ThreadKey: 7, MessageId: "m1", SenderId: 1, TimestampMs: 1700, EphemeralExpirationTs: 99_000}}}
	},
	"replacement": func() *table.LSTable {
		return &table.LSTable{LSDeleteThenInsertMessage: []*table.LSDeleteThenInsertMessage{{ThreadKey: 7, MessageId: "m1", EphemeralDurationInSec: 60}}}
	},
	"chat": func() *table.LSTable {
		return &table.LSTable{LSUpdateOrInsertThread: []*table.LSUpdateOrInsertThread{{ThreadKey: 7, IsDisappearingMode: true}}}
	},
}

func TestALateLimitTakesAwayWhatWasKept(t *testing.T) {
	removing(t)
	ctx := context.Background()
	for name, late := range lateLimits {
		t.Run(name, func(t *testing.T) {
			a, events, _ := expiryAdapter(t)
			a.applyTable(ctx, expiryRows())
			expectPhoto(t, a, true)
			if storedAddresses(t, a) != 1 {
				t.Fatal("the ordinary photo was not kept")
			}
			events.Reset()
			a.applyTable(ctx, late())
			expectPhoto(t, a, false)
			if storedAddresses(t, a) != 0 {
				t.Fatal("the address stayed after the limit came")
			}
			if ids := announcedCopies(t, events); !slices.Equal(ids, []string{"photo", "photo:preview"}) {
				t.Fatalf("the server was told to let go of %v", ids)
			}
			// Said once: the same rows again change nothing.
			a.applyTable(ctx, late())
			if ids := announcedCopies(t, events); len(ids) != 0 {
				t.Fatalf("told again of %v", ids)
			}
		})
	}
}

func TestAnEarlyLimitWaitsForItsPhoto(t *testing.T) {
	ctx := context.Background()
	for name, limit := range map[string]*table.LSInsertAttachment{
		"both ids": limitRow()[0], "attachment": {AttachmentFbid: "photo"}, "message": {MessageId: "m1", TargetExpiryTimestampMs: 1},
	} {
		t.Run(name, func(t *testing.T) {
			a, _, _ := expiryAdapter(t)
			a.applyTable(ctx, &table.LSTable{LSInsertAttachment: []*table.LSInsertAttachment{limit}})
			a.applyTable(ctx, expiryRows())
			expectPhoto(t, a, false)
			if storedAddresses(t, a) != 0 {
				t.Fatal("the address was written down")
			}
		})
	}
	// The photo's own row can come before its message as well.
	a, _, _ := expiryAdapter(t)
	rows := expiryRows()
	message := rows.LSUpsertMessage
	rows.LSUpsertMessage, rows.LSInsertAttachment = nil, limitRow()
	a.applyTable(ctx, rows)
	a.applyTable(ctx, &table.LSTable{LSUpsertMessage: message})
	expectPhoto(t, a, false)
	if storedAddresses(t, a) != 0 {
		t.Fatal("the address was written down")
	}
}

// Once known to expire, a photo never comes back as an ordinary one: not after a restart, which forgets every limit, and
// not from rows that no longer carry it.
func TestAnExpiringPhotoIsNeverRestoredAsOrdinary(t *testing.T) {
	ctx := context.Background()
	for name, limit := range photoLimits {
		t.Run(name, func(t *testing.T) {
			a, _, _ := expiryAdapter(t)
			rows := expiryRows()
			limit(rows)
			a.applyTable(ctx, rows)
			backupRelogin(a)
			if _, _, held := a.chats.mediaSource("photo"); held {
				t.Fatal("the restart brought its address back")
			}
			// Reopening asks Facebook, whose rows bring it again, under a fresh address and without the limit.
			fresh := expiryRows()
			fresh.LSInsertBlobAttachment[0].PlayableUrl += "-fresh"
			a.applyTable(ctx, fresh)
			expectPhoto(t, a, false)
			if storedAddresses(t, a) != 0 {
				t.Fatal("the refreshed address was written down")
			}
		})
	}
}

// What a build without the mark wrote for it goes at the next start with it, and the server hears of it.
func TestARestartRemovesWhatAnOlderBuildKept(t *testing.T) {
	removing(t)
	ctx := context.Background()
	a, events, _ := expiryAdapter(t)
	rows := expiryRows()
	rows.LSInsertAttachment = limitRow()
	a.applyTable(ctx, rows)
	a.kept.rememberAttachments(ctx, 7, "m1", []*attachment{{id: "photo", mime: "image/jpeg", source: "https://example.test/full", preview: "photo:preview"}},
		map[string]string{"photo:preview": "https://example.test/small"})
	if storedAddresses(t, a) != 1 {
		t.Fatal("the older build's row is missing")
	}
	backupRelogin(a)
	if storedAddresses(t, a) != 0 {
		t.Fatal("the older build's row stayed")
	}
	events.Reset()
	a.applyTable(ctx, &table.LSTable{})
	if ids := announcedCopies(t, events); !slices.Equal(ids, []string{"photo", "photo:preview"}) {
		t.Fatalf("the server was told to let go of %v", ids)
	}
}

func TestADisappearingChatCoversWhatIsSentWhileItIsOn(t *testing.T) {
	ctx := context.Background()
	chat := func(on bool, since int64) *table.LSTable {
		return &table.LSTable{LSDeleteThenInsertThread: []*table.LSDeleteThenInsertThread{{ThreadKey: 7, ThreadType: table.ONE_TO_ONE,
			ThreadName: "Synthetic", IsDisappearingMode: on, DisappearingSettingUpdatedTs: since}}}
	}
	photo := func(id string, at int64) *table.LSTable {
		rows := expiryRows()
		rows.LSDeleteThenInsertThread = nil
		rows.LSUpsertMessage[0].MessageId, rows.LSUpsertMessage[0].TimestampMs = "m-"+id, at
		rows.LSInsertBlobAttachment[0].MessageId, rows.LSInsertBlobAttachment[0].AttachmentFbid = "m-"+id, id
		return rows
	}
	expect := func(a *adapter, id string, kept bool) {
		t.Helper()
		if servedToKeep(t, a, id) != kept || servedToKeep(t, a, id+":preview") != kept {
			t.Fatalf("%s kept = %v, want %v", id, !kept, kept)
		}
	}
	a, _, _ := expiryAdapter(t)
	a.applyTable(ctx, chat(false, 0))
	a.applyTable(ctx, photo("before", 1000))
	a.applyTable(ctx, chat(true, 2000))
	a.applyTable(ctx, photo("while", 3000))
	// A change of length while it is on is not a new start, and a partial row can't say it is off.
	a.applyTable(ctx, chat(true, 5000))
	a.applyTable(ctx, photo("late", 2500))
	a.applyTable(ctx, &table.LSTable{LSUpdateOrInsertThread: []*table.LSUpdateOrInsertThread{{ThreadKey: 7}}})
	backupRelogin(a)
	a.applyTable(ctx, photo("restarted", 6000))
	a.applyTable(ctx, chat(false, 7000))
	a.applyTable(ctx, photo("after", 8000))
	for _, id := range []string{"while", "late"} {
		a.applyTable(ctx, photo(id, 3000))
		expect(a, id, false)
	}
	expect(a, "restarted", false)
	expect(a, "before", true)
	expect(a, "after", true)
	if storedAddresses(t, a) != 2 {
		t.Fatalf("%d addresses are written down, want the two ordinary ones", storedAddresses(t, a))
	}
}

// An update row can leave out when the mode was turned on. That doesn't undo what an earlier row said of it.
func TestAMissingStartDoesNotReachOlderPhotos(t *testing.T) {
	ctx := context.Background()
	a, _, _ := expiryAdapter(t)
	a.applyTable(ctx, expiryRows())
	for range 2 {
		a.applyTable(ctx, &table.LSTable{LSUpdateOrInsertThread: []*table.LSUpdateOrInsertThread{{ThreadKey: 7, IsDisappearingMode: true,
			DisappearingSettingUpdatedTs: expiryRows().LSUpsertMessage[0].TimestampMs + 1}}})
		a.applyTable(ctx, &table.LSTable{LSUpdateOrInsertThread: []*table.LSUpdateOrInsertThread{{ThreadKey: 7, IsDisappearingMode: true}}})
		expectPhoto(t, a, true)
		backupRelogin(a)
	}
}

// The field's unit is Facebook's to say and it doesn't. Read wrongly, it must not let a photo through.
func TestADisappearingChatWithAnUnreadableStart(t *testing.T) {
	for name, since := range map[string]int64{"seconds": time.Now().Unix(), "microseconds": time.Now().UnixMicro(), "nanoseconds": time.Now().UnixNano()} {
		t.Run(name, func(t *testing.T) {
			a, _, _ := expiryAdapter(t)
			rows := expiryRows()
			rows.LSUpsertMessage[0].TimestampMs = time.Now().UnixMilli()
			rows.LSDeleteThenInsertThread[0].IsDisappearingMode = true
			rows.LSDeleteThenInsertThread[0].DisappearingSettingUpdatedTs = since
			a.applyTable(context.Background(), rows)
			expectPhoto(t, a, false)
			if stored := storedAddresses(t, a); stored != 0 {
				t.Fatalf("%d addresses are written down", stored)
			}
		})
	}
}

// A sticker, a GIF or a card can't be told from a photo in every form they come in, so none of their pictures is kept.
func TestNoPictureOfAnExpiringMessageIsKept(t *testing.T) {
	ctx := context.Background()
	for name, change := range map[string]func(*table.LSInsertBlobAttachment){
		"sticker": func(r *table.LSInsertBlobAttachment) { r.AttachmentType = table.AttachmentTypeSticker },
		"gif": func(r *table.LSInsertBlobAttachment) {
			r.AttachmentType, r.AttachmentMimeType, r.PlayableUrlMimeType = table.AttachmentTypeAnimatedImage, "image/gif", "image/gif"
		},
		"gif as a clip": func(r *table.LSInsertBlobAttachment) {
			r.AttachmentType, r.AttachmentMimeType, r.PlayableUrlMimeType = table.AttachmentTypeAnimatedImage, "video/mp4", "video/mp4"
		},
		"of no type": func(r *table.LSInsertBlobAttachment) {
			r.AttachmentType, r.AttachmentMimeType, r.PlayableUrlMimeType, r.PreviewUrlMimeType = 0, "", "", ""
		},
	} {
		t.Run(name, func(t *testing.T) {
			a, _, _ := expiryAdapter(t)
			rows := expiryRows()
			change(rows.LSInsertBlobAttachment[0])
			rows.LSUpsertMessage[0].EphemeralDurationInSec = 60
			a.applyTable(ctx, rows)
			if servedToKeep(t, a, "photo") {
				t.Fatal("it may be kept")
			}
			if storedAddresses(t, a) != 0 {
				t.Fatal("its address was written down")
			}
		})
	}
	card := func() *table.LSTable {
		rows := expiryRows()
		rows.LSInsertBlobAttachment = nil
		rows.LSInsertAttachmentItem = []*table.LSInsertAttachmentItem{{ThreadKey: 7, MessageId: "m1", AttachmentFbid: "card", TitleText: "Synthetic share",
			PreviewUrl: "https://scontent.xx.fbcdn.net/card", PreviewUrlMimeType: "image/jpeg", DefaultActionUrl: "https://example.test/post"}}
		return rows
	}
	limit := &table.LSTable{LSUpsertMessage: []*table.LSUpsertMessage{{ThreadKey: 7, MessageId: "m1", SenderId: 1, TimestampMs: 1700, EphemeralDurationInSec: 60}}}
	for name, batches := range map[string][]*table.LSTable{
		"card at once": {limit, card()}, "card limited late": {card(), limit},
		"card limited by another row": {card(), {LSInsertAttachment: []*table.LSInsertAttachment{{MessageId: "m1"}}}},
	} {
		t.Run(name, func(t *testing.T) {
			removing(t)
			a, events, _ := expiryAdapter(t)
			for _, rows := range batches {
				a.applyTable(ctx, rows)
			}
			shown := a.chats.history(7, 0)[0].Media
			if len(shown) != 1 || servedToKeep(t, a, shown[0].ID) {
				t.Fatal("the card's picture may be kept")
			}
			// Its words and where it leads are no picture, and stay.
			backupRelogin(a)
			again := a.chats.history(7, 0)
			if len(again) != 1 || len(again[0].Media) != 1 || again[0].Media[0].Name != "Synthetic share" || again[0].Media[0].Link != "https://example.test/post" {
				t.Fatalf("the card's words were lost: %+v", again)
			}
			if source, _, _ := a.chats.mediaSource(shown[0].ID); source != "" {
				t.Fatal("the card's picture was written down")
			}
			// Only words are left under its id, and the server can still hold the picture that was.
			events.Reset()
			a.applyTable(ctx, &table.LSTable{})
			if ids := announcedCopies(t, events); !slices.Contains(ids, shown[0].ID) {
				t.Fatalf("the next start named %v", ids)
			}
			target, events, _ := expiryAdapter(t)
			importAll(t, target, exportAll(t, a))
			if ids := announcedCopies(t, events); !slices.Contains(ids, shown[0].ID) {
				t.Fatalf("its backup named %v", ids)
			}
		})
	}
}

// The mark is the message's, not that of the row which happens to carry its photo.
func TestTheMarkOutlivesTheRowsThatSaidIt(t *testing.T) {
	ctx := context.Background()
	for name, step := range map[string]func(a *adapter){
		// The message is written down before its photo is here, and the helper starts again in between.
		"a restart before the photo": func(a *adapter) {
			rows := expiryRows()
			rows.LSUpsertMessage[0].EphemeralDurationInSec = 60
			rows.LSInsertBlobAttachment = nil
			a.applyTable(ctx, rows)
			backupRelogin(a)
			a.applyTable(ctx, expiryRows())
		},
		"a limit, its message, a restart, the photo": func(a *adapter) {
			rows := expiryRows()
			rows.LSInsertBlobAttachment = nil
			a.applyTable(ctx, &table.LSTable{LSInsertAttachment: []*table.LSInsertAttachment{{MessageId: "m1"}}})
			a.applyTable(ctx, rows)
			backupRelogin(a)
			a.applyTable(ctx, expiryRows())
		},
		"a limit on the message, a restart, the message": func(a *adapter) {
			a.applyTable(ctx, &table.LSTable{LSInsertAttachment: []*table.LSInsertAttachment{{MessageId: "m1"}}})
			backupRelogin(a)
			a.applyTable(ctx, expiryRows())
		},
		"a limit on the photo, a restart, the message": func(a *adapter) {
			a.applyTable(ctx, &table.LSTable{LSInsertAttachment: []*table.LSInsertAttachment{{AttachmentFbid: "photo"}}})
			backupRelogin(a)
			backupRelogin(a)
			a.applyTable(ctx, expiryRows())
		},
		// The helper stopped after the chat's mode was written down and before its messages were marked.
		"a stop halfway": func(a *adapter) {
			a.applyTable(ctx, expiryRows())
			a.chats.threads[7].disappearing = true
			a.kept.saveIdentity(ctx, a.chats)
			backupRelogin(a)
			a.applyTable(ctx, expiryRows())
		},
		// A chat's mode reached a message that had no photo yet.
		"a restart after the chat's mode": func(a *adapter) {
			rows := expiryRows()
			rows.LSInsertBlobAttachment = nil
			a.applyTable(ctx, rows)
			a.applyTable(ctx, lateLimits["chat"]())
			a.applyTable(ctx, &table.LSTable{LSDeleteThenInsertThread: expiryRows().LSDeleteThenInsertThread})
			backupRelogin(a)
			a.applyTable(ctx, expiryRows())
		},
		// Rows for a message from before the conversation was deleted here are passed over, and their limit isn't.
		"a message passed over": func(a *adapter) {
			a.applyTable(ctx, &table.LSTable{LSDeleteThenInsertThread: expiryRows().LSDeleteThenInsertThread})
			a.chats.threads[7].deletedAt = 5000
			rows := expiryRows()
			rows.LSUpsertMessage[0].EphemeralDurationInSec = 60
			a.applyTable(ctx, rows)
		},
		"the same file as a card": func(a *adapter) {
			rows := expiryRows()
			rows.LSInsertAttachment = limitRow()
			a.applyTable(ctx, rows)
			a.applyTable(ctx, &table.LSTable{LSInsertXmaAttachment: []*table.LSInsertXmaAttachment{{ThreadKey: 7, MessageId: "m1", AttachmentFbid: "photo",
				PlayableUrl: "https://scontent.xx.fbcdn.net/full", PlayableUrlMimeType: "image/gif", ShouldAutoplayVideo: true}}})
		},
		"a chat whose photo comes first": func(a *adapter) {
			rows := expiryRows()
			rows.LSDeleteThenInsertThread[0].IsDisappearingMode = true
			rows.LSUpsertMessage = nil
			a.applyTable(ctx, rows)
		},
		"a pairing that moves it": func(a *adapter) {
			rows := expiryRows()
			rows.LSInsertAttachment = limitRow()
			a.applyTable(ctx, rows)
			a.applyTable(ctx, &table.LSTable{LSVerifyHybridThreadExists: []*table.LSVerifyHybridThreadExists{{ThreadKey: 8, ThreadJID: 7}}})
			a.applyTable(ctx, expiryRows())
		},
		"a pairing with a disappearing chat": func(a *adapter) {
			a.applyTable(ctx, expiryRows())
			a.applyTable(ctx, &table.LSTable{
				LSDeleteThenInsertThread:   []*table.LSDeleteThenInsertThread{{ThreadKey: 8, ThreadType: table.ENCRYPTED_OVER_WA_ONE_TO_ONE, IsDisappearingMode: true}},
				LSVerifyHybridThreadExists: []*table.LSVerifyHybridThreadExists{{ThreadKey: 8, ThreadJID: 7}}})
		},
	} {
		t.Run(name, func(t *testing.T) {
			// Both had kept the photo before the limit was known.
			if name == "a stop halfway" || name == "a pairing with a disappearing chat" {
				removing(t)
			}
			a, _, _ := expiryAdapter(t)
			step(a)
			if servedToKeep(t, a, "photo") || storedAddresses(t, a) != 0 {
				t.Fatalf("the photo is kept as an ordinary one, %d addresses written down", storedAddresses(t, a))
			}
		})
	}
}

// The server may hold a copy under an id a later row no longer names.
func TestALateLimitNamesEveryIdThePhotoHad(t *testing.T) {
	removing(t)
	ctx := context.Background()
	a, events, _ := expiryAdapter(t)
	a.applyTable(ctx, expiryRows())
	rows := expiryRows()
	rows.LSInsertBlobAttachment[0].PreviewUrl = ""
	a.applyTable(ctx, rows)
	events.Reset()
	a.applyTable(ctx, lateLimits["attachment"]())
	if ids := announcedCopies(t, events); !slices.Equal(ids, []string{"photo", "photo:preview"}) {
		t.Fatalf("the server was told to let go of %v", ids)
	}
	expectPhoto(t, a, false)

	// The smaller copy was left out before a restart, and the limit comes after it.
	a, events, _ = expiryAdapter(t)
	a.applyTable(ctx, expiryRows())
	a.applyTable(ctx, rows)
	backupRelogin(a)
	events.Reset()
	a.applyTable(ctx, lateLimits["attachment"]())
	if ids := announcedCopies(t, events); !slices.Equal(ids, []string{"photo", "photo:preview"}) {
		t.Fatalf("after a restart the server was told to let go of %v", ids)
	}
}

// A copy can be on the server from a delete that failed or a backup put back, so each start names every id again.
func TestEveryStartNamesWhatExpires(t *testing.T) {
	removing(t)
	ctx := context.Background()
	a, events, _ := expiryAdapter(t)
	rows := expiryRows()
	rows.LSUpsertMessage[0].EphemeralDurationInSec = 60
	a.applyTable(ctx, rows)
	a.applyTable(ctx, &table.LSTable{LSInsertAttachment: []*table.LSInsertAttachment{{AttachmentFbid: "unseen"}}})
	for range 2 {
		events.Reset()
		backupRelogin(a)
		a.applyTable(ctx, &table.LSTable{})
		ids := announcedCopies(t, events)
		slices.Sort(ids)
		if !slices.Equal(ids, []string{"photo", "photo:preview", "unseen", "unseen:preview"}) {
			t.Fatalf("a start named %v", ids)
		}
		a.applyTable(ctx, &table.LSTable{})
		if ids := announcedCopies(t, events); len(ids) != 0 {
			t.Fatalf("named again in the same run: %v", ids)
		}
	}
	// A message taken back takes its rows with it, and what its copies were called stays known.
	backupMust(t, a.kept.forget(ctx, 7, "m1"))
	events.Reset()
	backupRelogin(a)
	a.applyTable(ctx, &table.LSTable{})
	if ids := announcedCopies(t, events); !slices.Contains(ids, "photo") {
		t.Fatalf("after the message was taken back a start named %v", ids)
	}
}

// A video can come with its still alone first, which is then a picture under the video's own id. Its clip comes later.
func TestAStillIsNamedOnceItsVideoPlays(t *testing.T) {
	removing(t)
	ctx := context.Background()
	video := func(playable string) *table.LSTable {
		rows := expiryRows()
		row := rows.LSInsertBlobAttachment[0]
		row.AttachmentType, row.AttachmentMimeType, row.PlayableUrlMimeType, row.PlayableUrl = table.AttachmentTypeVideo, "video/mp4", "video/mp4", playable
		return rows
	}
	limit := &table.LSTable{LSInsertAttachment: []*table.LSInsertAttachment{{MessageId: "m1", TargetExpiryTimestampMs: 1}}}
	const clip = "https://scontent.xx.fbcdn.net/clip"
	for name, batches := range map[string][]*table.LSTable{
		"limited late": {video(""), video(clip), limit}, "limited first": {limit, video(""), video(clip)},
	} {
		t.Run(name, func(t *testing.T) {
			a, events, _ := expiryAdapter(t)
			for _, rows := range batches {
				a.applyTable(ctx, rows)
			}
			for range 2 {
				if ids := announcedCopies(t, events); !slices.Equal(ids, []string{"photo", "photo:preview"}) {
					t.Fatalf("the server was told to let go of %v", ids)
				}
				if shown := a.chats.history(7, 0); len(shown) != 1 || len(shown[0].Media) != 1 || storedAddresses(t, a) != 1 {
					t.Fatal("the video itself is gone")
				}
				events.Reset()
				backupRelogin(a)
				a.applyTable(ctx, &table.LSTable{})
			}
		})
	}
}

// What is stored of a message that expires goes by its rows, whether memory holds them or not, and by memory where a row
// was written before Facebook said what it is.
func TestEveryStoredPictureOfAnExpiringMessageGoes(t *testing.T) {
	removing(t)
	ctx := context.Background()
	limit := &table.LSTable{LSInsertAttachment: []*table.LSInsertAttachment{{MessageId: "m1", TargetExpiryTimestampMs: 1}}}
	keep := func(a *adapter, message string, item *attachment) {
		a.kept.rememberAttachmentsOn(ctx, a.kept.db, 7, message, []*attachment{item}, nil, false)
	}
	const address = "https://scontent.xx.fbcdn.net/stored"
	video := func(clip string) *table.LSTable {
		rows := expiryRows()
		row := rows.LSInsertBlobAttachment[0]
		row.AttachmentType, row.AttachmentMimeType, row.PlayableUrlMimeType, row.PlayableUrl = table.AttachmentTypeVideo, "video/mp4", "video/mp4", clip
		return rows
	}
	gif := &table.LSTable{LSUpdateExtraAttachmentColumns: []*table.LSUpdateExtraAttachmentColumns{
		{MessageID: "m1", AttachmentFBID: "photo", ShouldAutoplayVideo: true}}}
	for name, check := range map[string]struct {
		before func(a *adapter)
		left   int
	}{
		"a GIF stored as a video": {func(a *adapter) {
			a.applyTable(ctx, video(address))
			a.applyTable(ctx, gif)
			a.applyTable(ctx, limit)
		}, 0},
		"a GIF flagged before a restart": {func(a *adapter) {
			a.applyTable(ctx, video(address))
			a.applyTable(ctx, gif)
			backupRelogin(a)
			a.applyTable(ctx, limit)
		}, 0},
		"a GIF whose row came again without its flag": {func(a *adapter) {
			a.applyTable(ctx, video(address))
			a.applyTable(ctx, gif)
			a.applyTable(ctx, video(address))
			backupRelogin(a)
			a.applyTable(ctx, video(address))
			a.applyTable(ctx, limit)
		}, 0},
		"a GIF flagged after its limit": {func(a *adapter) {
			a.applyTable(ctx, video(address))
			a.applyTable(ctx, limit)
			backupRelogin(a)
			a.applyTable(ctx, gif)
		}, 0},
		"a GIF flagged before its row": {func(a *adapter) {
			a.applyTable(ctx, gif)
			a.applyTable(ctx, video(address))
			a.applyTable(ctx, limit)
		}, 0},
		"a GIF already gone, whose row came again without its flag": {func(a *adapter) {
			a.applyTable(ctx, video(address))
			a.applyTable(ctx, gif)
			a.applyTable(ctx, limit)
			backupRelogin(a)
			a.applyTable(ctx, video(address))
		}, 0},
		"a GIF already gone where its backup was made": {func(a *adapter) {
			source, _, _ := expiryAdapter(t)
			source.applyTable(ctx, video(address))
			source.applyTable(ctx, gif)
			source.applyTable(ctx, limit)
			backupRelogin(source)
			importAll(t, a, exportAll(t, source))
			backupRelogin(a)
			a.applyTable(ctx, video(address))
		}, 0},
		"a GIF stored as a video, its still and its limit at once": {func(a *adapter) {
			a.applyTable(ctx, video(address))
			rows := video("")
			rows.LSInsertAttachment, rows.LSUpdateExtraAttachmentColumns = limit.LSInsertAttachment, gif.LSUpdateExtraAttachmentColumns
			a.applyTable(ctx, rows)
		}, 0},
		"a GIF stored as a video, then its still and its limit at once": {func(a *adapter) {
			a.applyTable(ctx, video(address))
			a.applyTable(ctx, gif)
			rows := video("")
			rows.LSInsertAttachment = limit.LSInsertAttachment
			a.applyTable(ctx, rows)
		}, 0},
		"a GIF from a backup, limited since": {func(a *adapter) {
			source, _, _ := expiryAdapter(t)
			source.applyTable(ctx, video(address))
			source.applyTable(ctx, gif)
			importAll(t, a, exportAll(t, source))
			a.applyTable(ctx, limit)
		}, 0},
		"a GIF in a backup from before its limit": {func(a *adapter) {
			source, _, _ := expiryAdapter(t)
			source.applyTable(ctx, video(address))
			source.applyTable(ctx, gif)
			a.applyTable(ctx, limit)
			importAll(t, a, exportAll(t, source))
		}, 0},
		"a GIF already gone, brought by a backup without its flag": {func(a *adapter) {
			source, _, _ := expiryAdapter(t)
			source.applyTable(ctx, video(address))
			for _, rows := range []*table.LSTable{video(address), gif, limit} {
				a.applyTable(ctx, rows)
			}
			importAll(t, a, exportAll(t, source))
		}, 0},
		"a GIF by its own row, a video by another": {func(a *adapter) {
			a.applyTable(ctx, video(address))
			named := video(address)
			named.LSInsertBlobAttachment[0].AttachmentType = table.AttachmentTypeAnimatedImage
			a.applyTable(ctx, named)
			backupRelogin(a)
			a.applyTable(ctx, limit)
			a.applyTable(ctx, video(address))
		}, 0},
		"a GIF by its card's row, a video by another": {func(a *adapter) {
			a.applyTable(ctx, video(address))
			a.applyTable(ctx, &table.LSTable{LSInsertXmaAttachment: []*table.LSInsertXmaAttachment{{ThreadKey: 7, MessageId: "m1", AttachmentFbid: "photo",
				ShouldAutoplayVideo: true, PlayableUrl: address, PlayableUrlMimeType: "video/mp4"}}})
			a.applyTable(ctx, video(address))
			backupRelogin(a)
			a.applyTable(ctx, limit)
		}, 0},
		"a GIF memory doesn't hold": {func(a *adapter) {
			a.applyTable(ctx, video(address))
			a.applyTable(ctx, gif)
			backupMust(t, a.kept.dropExpired(ctx, []expiredPhotos{{message: "m1"}}))
		}, 0},
		"a picture stored as a video": {func(a *adapter) {
			a.applyTable(ctx, video(address))
			a.applyTable(ctx, expiryRows())
			a.applyTable(ctx, limit)
		}, 0},
		"a video that is no GIF": {func(a *adapter) {
			a.applyTable(ctx, video(address))
			backupRelogin(a)
			a.applyTable(ctx, limit)
		}, 1},
		"a video whose still came again with another picture": {func(a *adapter) {
			still := expiryRows()
			row := still.LSInsertBlobAttachment[0]
			row.AttachmentType, row.AttachmentMimeType, row.PlayableUrlMimeType, row.PlayableUrl = table.AttachmentTypeVideo, "video/mp4", "video/mp4", ""
			video, clip := expiryRows(), *row
			clip.PlayableUrl = address
			video.LSInsertBlobAttachment = []*table.LSInsertBlobAttachment{&clip}
			video.LSUpsertMessage[0].EphemeralDurationInSec = 60
			a.applyTable(ctx, video)
			another := *expiryRows().LSInsertBlobAttachment[0]
			another.AttachmentFbid = "another"
			still.LSInsertBlobAttachment = append(still.LSInsertBlobAttachment, &another)
			a.applyTable(ctx, still)
		}, 1},
		"a row memory doesn't hold": {func(a *adapter) {
			a.applyTable(ctx, expiryRows())
			keep(a, "m1", &attachment{id: "unheld", mime: "image/jpeg", source: address})
			a.applyTable(ctx, limit)
		}, 0},
		"a picture's row under another message": {func(a *adapter) {
			keep(a, "before", &attachment{id: "photo", mime: "image/jpeg", source: address})
			backupMust(t, a.kept.dropExpired(ctx, []expiredPhotos{{message: "m1", copies: []string{"photo"}}}))
		}, 0},
		"another message's row": {func(a *adapter) {
			keep(a, "before", &attachment{id: "other", mime: "image/jpeg", source: address})
			backupMust(t, a.kept.dropExpired(ctx, []expiredPhotos{{message: "m1", copies: []string{"photo"}}}))
		}, 1},
		// Made here from a public page.
		"a linked page's picture": {func(a *adapter) {
			keep(a, "m1", &attachment{id: linkPreviewPrefix + "m1", mime: "image/jpeg", source: address, link: "https://example.test/page"})
			a.applyTable(ctx, limit)
		}, 1},
	} {
		t.Run(name, func(t *testing.T) {
			a, _, _ := expiryAdapter(t)
			check.before(a)
			stored := 0
			backupMust(t, eachAttachment(ctx, a.kept.db, "", nil, func(_ string, item *attachment, _ string) {
				if item.source != "" || item.playable != "" {
					stored++
				}
			}))
			if stored != check.left {
				t.Fatalf("%d addresses are left, want %d", stored, check.left)
			}
		})
	}
}

// An export reads a copy of the store, and what Facebook says while it runs is in it all the same.
func TestAGIFNamedDuringAnExportIsLeftOut(t *testing.T) {
	ctx := context.Background()
	a, _, _ := expiryAdapter(t)
	rows := expiryRows()
	row := rows.LSInsertBlobAttachment[0]
	row.AttachmentType, row.AttachmentMimeType, row.PlayableUrlMimeType, row.PlayableUrl = table.AttachmentTypeVideo, "video/mp4", "video/mp4", "https://scontent.xx.fbcdn.net/clip"
	rows.LSUpsertMessage[0].EphemeralDurationInSec = 60
	a.applyTable(ctx, rows)
	kept, account := a.backupStore()
	export, code := openExport(ctx, kept, account)
	if code != "" {
		t.Fatal(code)
	}
	t.Cleanup(func() { _ = export.db.Close() })
	export.chats = a.chats
	a.applyTable(ctx, &table.LSTable{LSUpdateExtraAttachmentColumns: []*table.LSUpdateExtraAttachmentColumns{
		{MessageID: "m1", AttachmentFBID: "photo", ShouldAutoplayVideo: true}}})
	units, _, err := export.messageBatch(ctx, 0)
	backupMust(t, err)
	if len(units) != 1 || bytes.Contains(units[0].data, []byte("fbcdn.net")) {
		t.Fatalf("%d messages, or the GIF's address is in the backup", len(units))
	}
}

// The ordinary connection says it too when an encrypted conversation's timer is turned off. A photo sent next, which
// carries no word of its own, is ordinary. Word from before the timer says nothing.
func TestATimerTurnedOffIsHeardFromEitherConnection(t *testing.T) {
	for since, kept := range map[int64]bool{1500: true, 500: false, 0: false} {
		a, _, _ := expiryAdapter(t)
		a.applyEncrypted(encryptedPhoto(t, "1", 1000, timerOf(86400, waMsgApplication.MessageApplication_EphemeralSetting_SEND_BASED_WITH_TIMER)))
		a.applyTable(context.Background(), &table.LSTable{LSDeleteThenInsertThread: []*table.LSDeleteThenInsertThread{{ThreadKey: 9,
			ThreadType: table.ENCRYPTED_OVER_WA_ONE_TO_ONE, ThreadName: "Synthetic", DisappearingSettingUpdatedTs: since}}})
		items, _ := encryptedContents(encryptedPhoto(t, "2", 2000, nil))
		a.addSent(a.kept, author{9, backupViewer}, arrival{id: "2", at: 2000, files: items})
		if encryptedKept(t, a, "2") != kept {
			t.Fatalf("turned off at %d: the photo sent after it kept = %v, want %v", since, !kept, kept)
		}
	}
}

// The flag is no change to a card: the same card coming again is still nothing new.
func TestAFlaggedCardComingAgainChangesNothing(t *testing.T) {
	ctx := context.Background()
	a, _, _ := expiryAdapter(t)
	a.applyTable(ctx, expiryRows())
	card := func() *table.LSTable {
		return &table.LSTable{LSInsertXmaAttachment: []*table.LSInsertXmaAttachment{{ThreadKey: 7, MessageId: "m1", AttachmentFbid: "card",
			PreviewUrl: "https://scontent.xx.fbcdn.net/card", PreviewUrlMimeType: "image/jpeg", TitleText: "Synthetic", ActionUrl: "https://example.test/page"}}}
	}
	a.applyTable(ctx, card())
	a.applyTable(ctx, &table.LSTable{LSUpdateExtraAttachmentColumns: []*table.LSUpdateExtraAttachmentColumns{
		{MessageID: "m1", AttachmentFBID: "card", ShouldAutoplayVideo: true}}})
	a.applyTable(ctx, card())
	if again := a.applyTable(ctx, card()); len(again.Messages) != 0 {
		t.Fatalf("the same card changed %v", again.Messages)
	}
}

// A restore can stop halfway, as when the login beside it fails. What it didn't get to read is no picture for that, and a
// video or a file is only gone for good.
func TestAnUnfinishedRestoreTakesNoVideo(t *testing.T) {
	removing(t)
	ctx := context.Background()
	a, _, _ := expiryAdapter(t)
	rows := expiryRows()
	row := rows.LSInsertBlobAttachment[0]
	row.AttachmentType, row.AttachmentMimeType, row.PlayableUrlMimeType, row.PlayableUrl = table.AttachmentTypeVideo, "video/mp4", "video/mp4", "https://scontent.xx.fbcdn.net/clip"
	rows.LSUpsertMessage[0].EphemeralDurationInSec = 60
	a.applyTable(ctx, rows)
	clip := describe("e2ee:2", "Clip", carrier("/synthetic", "video/mp4", 7))
	clip.video = true
	a.addEncrypted(a.kept, author{9, 9}, arrival{id: "2", at: 2000, timer: timerOn,
		files: []encryptedShareMedia{{clip, directions(carrier("/synthetic", "video/mp4", 7), "video")}}})
	// The marks and nothing of the attachments.
	partial := newStore()
	a.kept.restoreExpiring(ctx, partial)
	backupMust(t, a.kept.dropExpired(ctx, partial.settleRestored()))
	if videos, encrypted := tableCount(t, a.kept, "message_attachment"), tableCount(t, a.kept, "encrypted_media"); videos != 1 || encrypted != 1 {
		t.Fatalf("%d and %d videos are left, want both", videos, encrypted)
	}
	backupRelogin(a)
	for key, id := range map[int64]string{7: "photo", 9: "e2ee:2"} {
		shown := a.chats.history(key, 0)
		if len(shown) != 1 || len(shown[0].Media) != 1 || shown[0].Media[0].ID != id {
			t.Fatalf("the video in chat %d is gone: %+v", key, shown)
		}
	}
	// A photo an older build kept goes all the same.
	older, _, _ := expiryAdapter(t)
	older.applyTable(ctx, expiryRows())
	older.applyEncrypted(encryptedPhoto(t, "1", 1000, nil))
	for _, known := range []expiringPhoto{{Message: "m1"}, {Message: "m1", Media: "photo"}, {Message: "1"}, {Message: "1", Media: "e2ee:1"}} {
		tx, err := older.kept.db.BeginTx(ctx, nil)
		backupMust(t, err)
		backupMust(t, rememberExpiringOn(ctx, tx, known))
		backupMust(t, tx.Commit())
	}
	partial = newStore()
	older.kept.restoreExpiring(ctx, partial)
	backupMust(t, older.kept.dropExpired(ctx, partial.settleRestored()))
	if photos, encrypted := tableCount(t, older.kept, "message_attachment"), tableCount(t, older.kept, "encrypted_media"); photos != 0 || encrypted != 0 {
		t.Fatalf("%d and %d photos are left", photos, encrypted)
	}
}

// A store that fails to let a photo go is asked until it does, and a request that was given up doesn't stop it.
func TestAPhotoIsLetGoHoweverItGoes(t *testing.T) {
	removing(t)
	previous := forgetRetryDelay
	forgetRetryDelay = 10 * time.Millisecond
	t.Cleanup(func() { forgetRetryDelay = previous })
	t.Run("a write that fails", func(t *testing.T) {
		ctx := context.Background()
		a, _, _ := expiryAdapter(t)
		a.applyTable(ctx, expiryRows())
		_, err := a.kept.db.ExecContext(ctx, `CREATE TRIGGER stuck BEFORE DELETE ON message_attachment BEGIN SELECT RAISE(ABORT, 'synthetic'); END`)
		backupMust(t, err)
		a.applyTable(ctx, lateLimits["attachment only"]())
		if storedAddresses(t, a) != 1 {
			t.Fatal("the write did not fail")
		}
		_, err = a.kept.db.ExecContext(ctx, `DROP TRIGGER stuck`)
		backupMust(t, err)
		for deadline := time.Now().Add(5 * time.Second); storedAddresses(t, a) != 0; time.Sleep(5 * time.Millisecond) {
			if time.Now().After(deadline) {
				t.Fatal("the address was never let go")
			}
		}
	})
	t.Run("a request given up", func(t *testing.T) {
		a, _, _ := expiryAdapter(t)
		a.applyTable(context.Background(), expiryRows())
		ctx, cancel := context.WithCancel(context.Background())
		cancel()
		a.applyTable(ctx, lateLimits["attachment only"]())
		if storedAddresses(t, a) != 0 {
			t.Fatal("the address stayed")
		}
	})
}

// A video goes on being judged by its own rule. Its still is a picture, and leaves with the message.
func TestAnExpiringVideosStillIsNotKept(t *testing.T) {
	removing(t)
	ctx := context.Background()
	a, events, _ := expiryAdapter(t)
	rows := expiryRows()
	blob := rows.LSInsertBlobAttachment[0]
	blob.AttachmentType, blob.AttachmentMimeType, blob.PlayableUrlMimeType = table.AttachmentTypeVideo, "video/mp4", "video/mp4"
	a.applyTable(ctx, rows)
	if !servedToKeep(t, a, "photo:preview") {
		t.Fatal("an ordinary video's still was refused")
	}
	events.Reset()
	a.applyTable(ctx, &table.LSTable{LSInsertAttachment: limitRow()})
	if servedToKeep(t, a, "photo:preview") {
		t.Fatal("an expiring video's still may be kept")
	}
	if ids := announcedCopies(t, events); !slices.Contains(ids, "photo:preview") {
		t.Fatalf("the server was told to let go of %v", ids)
	}
	backupRelogin(a)
	if _, _, held := a.chats.mediaSource("photo:preview"); held {
		t.Fatal("the still's address was written down")
	}
	if _, _, held := a.chats.mediaSource("photo"); !held {
		t.Fatal("the video's own address went with it")
	}
}

// However many limits come before their photos, each is remembered and no other photo pays for it.
func TestEveryEarlyLimitIsRemembered(t *testing.T) {
	const many = 5000
	ctx := context.Background()
	a, _, _ := expiryAdapter(t)
	rows := make([]*table.LSInsertAttachment, 0, many)
	for index := range many {
		rows = append(rows, &table.LSInsertAttachment{AttachmentFbid: "other-" + strconv.Itoa(index)})
	}
	a.applyTable(ctx, &table.LSTable{LSInsertAttachment: rows})
	for id, kept := range map[string]bool{"ordinary": true, "other-0": false, "other-" + strconv.Itoa(many-1): false} {
		rows := expiryRows()
		rows.LSUpsertMessage[0].MessageId, rows.LSInsertBlobAttachment[0].MessageId = "m-"+id, "m-"+id
		rows.LSInsertBlobAttachment[0].AttachmentFbid = id
		a.applyTable(ctx, rows)
		if servedToKeep(t, a, id) != kept {
			t.Fatalf("%s kept = %v", id, !kept)
		}
	}
}

// A photo in an encrypted conversation, held whole in its message so that reading it asks nobody.
func encryptedPhoto(t *testing.T, id string, at int64, metadata *waMsgApplication.MessageApplication_Metadata) *events.FBMessage {
	t.Helper()
	var picture bytes.Buffer
	backupMust(t, jpeg.Encode(&picture, image.NewGray(image.Rect(0, 0, 1, 1)), nil))
	transport := carrier("", "image/jpeg", 1)
	transport.Ancillary.Thumbnail = &waMediaTransport.WAMediaTransport_Ancillary_Thumbnail{JPEGThumbnail: picture.Bytes()}
	sealed, err := armadilloutil.Marshal(&waMediaTransport.ImageTransport{
		Integral: &waMediaTransport.ImageTransport_Integral{Transport: transport}, Ancillary: &waMediaTransport.ImageTransport_Ancillary{},
	}, waConsumerApplication.ImageTransportVersion)
	backupMust(t, err)
	return &events.FBMessage{
		Info: waTypes.MessageInfo{ID: id, Timestamp: time.UnixMilli(at), MessageSource: waTypes.MessageSource{
			Chat: waTypes.JID{User: "9", Server: waTypes.MessengerServer}, Sender: waTypes.JID{User: "9", Server: waTypes.MessengerServer}}},
		Message: &waConsumerApplication.ConsumerApplication{Payload: &waConsumerApplication.ConsumerApplication_Payload{
			Payload: &waConsumerApplication.ConsumerApplication_Payload_Content{Content: contentOf(&waConsumerApplication.ConsumerApplication_Content_ImageMessage{
				ImageMessage: &waConsumerApplication.ConsumerApplication_ImageMessage{Image: sealed}})}}},
		FBApplication: &waMsgApplication.MessageApplication{Metadata: metadata},
	}
}

func timerOf(seconds uint32, kind waMsgApplication.MessageApplication_EphemeralSetting_EphemeralityType) *waMsgApplication.MessageApplication_Metadata {
	return &waMsgApplication.MessageApplication_Metadata{Ephemeral: &waMsgApplication.MessageApplication_Metadata_ChatEphemeralSetting{
		ChatEphemeralSetting: &waMsgApplication.MessageApplication_EphemeralSetting{EphemeralExpiration: proto.Uint32(seconds), EphemeralityType: kind.Enum()}}}
}

// The metadata as it would arrive with a field whose value this build can't read.
func unreadField(t *testing.T, number protowire.Number, value uint64) *waMsgApplication.MessageApplication_Metadata {
	t.Helper()
	var metadata waMsgApplication.MessageApplication_Metadata
	backupMust(t, proto.Unmarshal(protowire.AppendVarint(protowire.AppendTag(nil, number, protowire.VarintType), value), &metadata))
	return &metadata
}

func TestEncryptedTimer(t *testing.T) {
	type setting = waMsgApplication.MessageApplication_EphemeralSetting
	type metadata = waMsgApplication.MessageApplication_Metadata
	list := func(value *setting) *metadata {
		return &metadata{Ephemeral: &waMsgApplication.MessageApplication_Metadata_EphemeralSettingList{
			EphemeralSettingList: &waMsgApplication.MessageApplication_Metadata_EphemeralSettingMap{EphemeralSetting: value}}}
	}
	badKind := &metadata{}
	raw := protowire.AppendVarint(protowire.AppendTag(nil, 5, protowire.VarintType), 99)
	backupMust(t, proto.Unmarshal(protowire.AppendBytes(protowire.AppendTag(nil, 1, protowire.BytesType), raw), badKind))
	for name, check := range map[string]struct {
		metadata *metadata
		want     chatTimer
	}{
		"none":             {nil, timerOff},
		"empty":            {&metadata{}, timerOff},
		"ordinary thread":  {&metadata{ThreadType: waMsgApplication.MessageApplication_Metadata_DEFAULT.Enum(), GroupID: proto.String("group")}, timerOff},
		"no seconds":       {timerOf(0, waMsgApplication.MessageApplication_EphemeralSetting_SEND_BASED_WITH_TIMER), timerOff},
		"a day":            {timerOf(86400, waMsgApplication.MessageApplication_EphemeralSetting_SEND_BASED_WITH_TIMER), timerOn},
		"a day, unnamed":   {timerOf(86400, waMsgApplication.MessageApplication_EphemeralSetting_UNKNOWN), timerOn},
		"seen once":        {timerOf(0, waMsgApplication.MessageApplication_EphemeralSetting_SEEN_ONCE), timerOnce},
		"seen once, timed": {timerOf(60, waMsgApplication.MessageApplication_EphemeralSetting_SEEN_ONCE), timerOn},
		"vanish thread":    {&metadata{ThreadType: waMsgApplication.MessageApplication_Metadata_VANISH_MODE.Enum()}, timerOn},
		"disappearing":     {&metadata{ThreadType: waMsgApplication.MessageApplication_Metadata_DISAPPEARING_MESSAGES.Enum()}, timerOn},
		"listed":           {list(&setting{EphemeralExpiration: proto.Uint32(60)}), timerOn},
		"listed, off":      {list(&setting{}), timerOff},
		"listed, unsaid":   {list(nil), timerOn},
		"secret":           {&metadata{Ephemeral: &waMsgApplication.MessageApplication_Metadata_EphemeralSharedSecret{EphemeralSharedSecret: []byte{1}}}, timerOn},
		"unknown thread":   {unreadField(t, 11, 99), timerOn},
		"unreadable limit": {unreadField(t, 1, 1), timerOn},
		"unknown kind":     {badKind, timerOn},
		"another field":    {unreadField(t, 999, 1), timerOff},
	} {
		if got := encryptedTimer(check.metadata); got != check.want {
			t.Errorf("%s: %d, want %d", name, got, check.want)
		}
	}
}

func encryptedKept(t *testing.T, a *adapter, id string) bool {
	t.Helper()
	params, _ := json.Marshal(map[string]any{"id": "e2ee:" + id})
	result, code := a.mediaRead(context.Background(), request{Params: params})
	if code != "" {
		t.Fatalf("%s could not be viewed: %s", id, code)
	}
	_, refused := result.(map[string]any)["videoProof"]
	return !refused
}

func TestAnEncryptedPhotoIsKeptOnlyWithoutATimer(t *testing.T) {
	const day = waMsgApplication.MessageApplication_EphemeralSetting_SEND_BASED_WITH_TIMER
	a, _, _ := expiryAdapter(t)
	a.applyEncrypted(encryptedPhoto(t, "1", 1000, &waMsgApplication.MessageApplication_Metadata{}))
	a.applyEncrypted(encryptedPhoto(t, "2", 2000, timerOf(86400, day)))
	// One sent from here carries no timer of its own: it follows the conversation's, which a restart must not forget.
	send := func(id string, at int64) {
		items, _ := encryptedContents(encryptedPhoto(t, id, at, nil))
		a.addSent(a.kept, author{9, backupViewer}, arrival{id: id, at: at, files: items})
	}
	send("3", 2500)
	expect := func(want map[string]bool) {
		t.Helper()
		for id, kept := range want {
			if encryptedKept(t, a, id) != kept {
				t.Fatalf("photo %s kept = %v, want %v", id, !kept, kept)
			}
		}
	}
	expect(map[string]bool{"1": true, "2": false, "3": false})
	if tableCount(t, a.kept, "encrypted_media") != 1 {
		t.Fatal("an expiring photo's key was written down")
	}
	backupRelogin(a)
	expect(map[string]bool{"1": true})
	for _, id := range []string{"2", "3"} {
		if _, held := a.chats.secureFor("e2ee:" + id); held {
			t.Fatalf("the restart brought back the key of photo %s", id)
		}
	}
	send("4", 2600)
	// Delivered late, from before the timer: it says nothing of the conversation now.
	a.applyEncrypted(encryptedPhoto(t, "5", 1500, nil))
	send("6", 2700)
	a.applyEncrypted(encryptedPhoto(t, "7", 3000, timerOf(0, day)))
	send("8", 3100)
	// The same message again without its timer is still the one sent under it.
	a.applyEncrypted(encryptedPhoto(t, "2", 2000, nil))
	expect(map[string]bool{"2": false, "4": false, "5": true, "6": false, "7": true, "8": true})
	if count := tableCount(t, a.kept, "encrypted_media"); count != 4 {
		t.Fatalf("%d keys are written down, want the four ordinary ones", count)
	}
}

// A photo seen once is that photo's own limit. The conversation's timer stays what it was, on or off.
func TestAPhotoSeenOnceLeavesTheConversationsTimer(t *testing.T) {
	const day, once = waMsgApplication.MessageApplication_EphemeralSetting_SEND_BASED_WITH_TIMER, waMsgApplication.MessageApplication_EphemeralSetting_SEEN_ONCE
	for _, seconds := range []uint32{0, 86400} {
		a, _, _ := expiryAdapter(t)
		a.applyEncrypted(encryptedPhoto(t, "1", 1000, timerOf(seconds, day)))
		a.applyEncrypted(encryptedPhoto(t, "2", 2000, timerOf(0, once)))
		items, _ := encryptedContents(encryptedPhoto(t, "3", 3000, nil))
		a.addSent(a.kept, author{9, backupViewer}, arrival{id: "3", at: 3000, files: items})
		if encryptedKept(t, a, "2") || encryptedKept(t, a, "3") != (seconds == 0) {
			t.Fatalf("with a timer of %d seconds: seen once kept = %v, sent after it kept = %v", seconds, encryptedKept(t, a, "2"), encryptedKept(t, a, "3"))
		}
	}
}

// The line that stands for a message that could not be read says nothing of its timer, and the message says it after all.
func TestAnUnreadMessageSaysNothingOfItsTimer(t *testing.T) {
	a, _, _ := expiryAdapter(t)
	a.applyEncrypted(encryptedPhoto(t, "1", 1000, timerOf(86400, waMsgApplication.MessageApplication_EphemeralSetting_SEND_BASED_WITH_TIMER)))
	a.addEncrypted(a.kept, author{9, 9}, arrival{id: "2", text: unreadableText, at: 2000})
	a.applyEncrypted(encryptedPhoto(t, "2", 2000, nil))
	if !encryptedKept(t, a, "2") || tableCount(t, a.kept, "encrypted_media") != 1 {
		t.Fatal("an ordinary photo was taken for one that expires")
	}
}

// What an encrypted message says its file is can be missing or wrong. That it is an image message isn't.
func TestAnEncryptedPhotoOfAnyTypeIsNotKept(t *testing.T) {
	for _, mime := range []string{"", "application/octet-stream"} {
		a, _, _ := expiryAdapter(t)
		item := describe("e2ee:1", "Photo", carrier("/synthetic", mime, 7))
		a.addEncrypted(a.kept, author{9, 9}, arrival{id: "1", at: 1000, timer: timerOn,
			files: []encryptedShareMedia{{item, directions(carrier("/synthetic", mime, 7), "image")}}})
		if !a.chats.expiringPicture("e2ee:1") || storedAddresses(t, a) != 0 {
			t.Fatalf("a photo of type %q was kept", mime)
		}
	}
}

// A video's directions stay as they were, without the still some carry inside them in the clear.
func TestAnEncryptedVideosStillIsNotWrittenDown(t *testing.T) {
	transport := carrier("/synthetic", "video/mp4", 7)
	transport.Ancillary.Thumbnail = &waMediaTransport.WAMediaTransport_Ancillary_Thumbnail{JPEGThumbnail: []byte("synthetic still")}
	a, _, _ := expiryAdapter(t)
	a.addEncrypted(a.kept, author{9, 9}, arrival{id: "1", at: 1000, timer: timerOn,
		files: []encryptedShareMedia{{&attachment{id: "e2ee:1", mime: "video/mp4", video: true}, directions(transport, "video")}}})
	backupRelogin(a)
	held, found := a.chats.secureFor("e2ee:1")
	if !found || bytes.Contains(held.transport, []byte("synthetic still")) || !bytes.Contains(held.transport, []byte("/synthetic")) {
		t.Fatal("the video lost its directions or kept its still")
	}
}

// An older build kept a video's still inside its directions. It goes when the limit comes, and the directions stay.
func TestALateLimitTakesAStillOutOfWhatAnOlderBuildKept(t *testing.T) {
	removing(t)
	ctx := context.Background()
	transport := carrier("/synthetic", "video/mp4", 7)
	transport.Ancillary.Thumbnail = &waMediaTransport.WAMediaTransport_Ancillary_Thumbnail{JPEGThumbnail: []byte("synthetic still")}
	raw, err := proto.Marshal(transport)
	backupMust(t, err)
	a, _, _ := expiryAdapter(t)
	a.addEncrypted(a.kept, author{9, 9}, arrival{id: "1", at: 1000, timer: timerOff,
		files: []encryptedShareMedia{{&attachment{id: "e2ee:1", mime: "video/mp4", video: true}, &secureMedia{transport: raw, kind: "video"}}}})
	kept := func() []byte {
		var sealed []byte
		backupMust(t, a.kept.db.QueryRowContext(ctx, `SELECT transport FROM encrypted_media`).Scan(&sealed))
		plain, err := mediaTransport.open(sealed)
		backupMust(t, err)
		return plain
	}
	if !bytes.Contains(kept(), []byte("synthetic still")) {
		t.Fatal("the older build's row is missing")
	}
	a.applyTable(ctx, &table.LSTable{LSInsertAttachment: []*table.LSInsertAttachment{{MessageId: "1"}}})
	if held := kept(); bytes.Contains(held, []byte("synthetic still")) || !bytes.Contains(held, []byte("/synthetic")) {
		t.Fatal("the video lost its directions or kept its still")
	}
}

// What an older build kept of a share that says itself that it expires, in its store or in a backup from it.
func TestAnOlderBuildsExpiringShareLosesItsPictures(t *testing.T) {
	removing(t)
	ctx := context.Background()
	older, _, _ := expiryAdapter(t)
	share := retainedShareFixture(t)
	items, text := encryptedShare(share, "1")
	older.addEncrypted(older.kept, author{9, 9}, arrival{id: "1", text: text, at: 1000, timer: timerOff, share: share, files: items})
	share.TargetExpiringAtSec = proto.Int64(99)
	older.kept.rememberShareOn(ctx, older.kept.db, "1", share, false)
	pages := exportAll(t, older)
	// A limit this build can't read is one all the same.
	share.TargetExpiringAtSec = nil
	if shareExpires(share) || shareExpires(nil) {
		t.Fatal("an ordinary share is said to expire")
	}
	share.ProtoReflect().SetUnknown(protowire.AppendString(protowire.AppendTag(nil, 5, protowire.BytesType), "soon"))
	if !shareExpires(share) {
		t.Fatal("an unreadable limit counted as none")
	}
	bare := func(a *adapter) {
		t.Helper()
		var sealed []byte
		backupMust(t, a.kept.db.QueryRowContext(ctx, `SELECT payload FROM encrypted_share`).Scan(&sealed))
		plain, err := sharePayload.open(sealed)
		backupMust(t, err)
		var held waArmadilloXMA.ExtendedContentMessage
		backupMust(t, proto.Unmarshal(plain, &held))
		if len(held.GetPreviews()) != 0 || tableCount(t, a.kept, "encrypted_media") != 0 {
			t.Fatal("a picture's key is still written down")
		}
	}
	t.Run("imported", func(t *testing.T) {
		target, _, _ := expiryAdapter(t)
		importAll(t, target, pages)
		bare(target)
	})
	backupRelogin(older)
	bare(older)
}

// A share is kept as it came, pictures' keys and all. Of one that expires only its words and its link are.
func TestAnExpiringSharesPicturesAreNotKept(t *testing.T) {
	ctx := context.Background()
	payload := func(a *adapter) []byte {
		var sealed []byte
		backupMust(t, a.kept.db.QueryRowContext(ctx, `SELECT payload FROM encrypted_share`).Scan(&sealed))
		plain, err := sharePayload.open(sealed)
		backupMust(t, err)
		return plain
	}
	add := func(a *adapter, timer chatTimer, change func(*waArmadilloXMA.ExtendedContentMessage)) {
		share := retainedShareFixture(t)
		share.TitleText = proto.String("Synthetic title")
		// The whole card can come once more as data, its picture's address included.
		share.XmaDataclass = proto.String(syntheticTemplate(t, syntheticListing))
		share.ContentRef = proto.String("https://example.test/listing.jpg")
		share.Ctas[0].ActionContentBlob = proto.String("https://example.test/listing.jpg")
		if change != nil {
			change(share)
		}
		items, text := encryptedShare(share, "1")
		a.addEncrypted(a.kept, author{9, 9}, arrival{id: "1", text: text, at: 1000, timer: timer, share: share, files: items})
	}
	for name, limit := range map[string]func(a *adapter){
		"with a timer": func(a *adapter) { add(a, timerOn, nil) },
		"of something that expires": func(a *adapter) {
			add(a, timerOff, func(share *waArmadilloXMA.ExtendedContentMessage) { share.TargetExpiringAtSec = proto.Int64(99) })
		},
		"limited late": func(a *adapter) { add(a, timerOff, nil); add(a, timerOn, nil) },
	} {
		t.Run(name, func(t *testing.T) {
			if name == "limited late" {
				removing(t)
			}
			a, _, _ := expiryAdapter(t)
			limit(a)
			if bytes.Contains(payload(a), []byte("listing.jpg")) {
				t.Fatal("a picture's address was written down")
			}
			var held waArmadilloXMA.ExtendedContentMessage
			backupMust(t, proto.Unmarshal(payload(a), &held))
			if len(held.GetPreviews()) != 0 || tableCount(t, a.kept, "encrypted_media") != 0 {
				t.Fatal("a picture's key was written down")
			}
			backupRelogin(a)
			again := a.chats.history(9, 0)
			if len(again) != 1 || len(again[0].Media) != 1 || again[0].Media[0].Name != "Synthetic title" || again[0].Media[0].Link == "" {
				t.Fatalf("its words were lost: %+v", again)
			}
		})
	}
	a, _, _ := expiryAdapter(t)
	add(a, timerOff, nil)
	var held waArmadilloXMA.ExtendedContentMessage
	backupMust(t, proto.Unmarshal(payload(a), &held))
	if len(held.GetPreviews()) == 0 || tableCount(t, a.kept, "encrypted_media") != 1 {
		t.Fatal("an ordinary share lost its picture")
	}
}

// What is sent from here goes in between batches, as what arrives does.
func TestASentMessageWaitsForTheBatchBeforeIt(t *testing.T) {
	a, _, _ := expiryAdapter(t)
	a.state.Lock()
	done := make(chan struct{})
	go func() {
		defer close(done)
		a.addSent(a.kept, author{9, backupViewer}, arrival{id: "1", text: "synthetic", at: 1000})
	}()
	select {
	case <-done:
		t.Error("it went in during another batch")
	case <-time.After(50 * time.Millisecond):
	}
	a.state.Unlock()
	<-done
}

// The ordinary connection can say a conversation's messages disappear as well. What the encrypted one delivered before
// that keeps its key: it is delivered once, and its own message said it was ordinary.
func TestAChatRowCoversEncryptedPhotosFromThenOn(t *testing.T) {
	ctx := context.Background()
	a, _, _ := expiryAdapter(t)
	a.applyEncrypted(encryptedPhoto(t, "1", 1000, nil))
	a.applyTable(ctx, &table.LSTable{LSUpdateOrInsertThread: []*table.LSUpdateOrInsertThread{{ThreadKey: 9, IsDisappearingMode: true}}})
	a.applyEncrypted(encryptedPhoto(t, "2", 2000, nil))
	if !encryptedKept(t, a, "1") || encryptedKept(t, a, "2") || tableCount(t, a.kept, "encrypted_media") != 1 {
		t.Fatal("the row did not cover just what came after it")
	}
}

// A backup carries that a photo expires and nothing to fetch it by, whichever end knows it.
func TestABackupNeverCarriesAnExpiringPhoto(t *testing.T) {
	removing(t)
	ctx := context.Background()
	limited := expiryRows()
	limited.LSUpsertMessage[0].EphemeralDurationInSec = 60
	limited.LSInsertBlobAttachment[0].PlayableUrl = "https://scontent.xx.fbcdn.net/vanishing"
	limited.LSInsertBlobAttachment[0].PreviewUrl = "https://scontent.xx.fbcdn.net/vanishing-small"
	lasting := func(a *adapter) {
		rows := expiryRows()
		rows.LSUpsertMessage[0].MessageId, rows.LSInsertBlobAttachment[0].MessageId = "m2", "m2"
		rows.LSInsertBlobAttachment[0].AttachmentFbid = "lasting"
		a.applyTable(ctx, rows)
	}
	expect := func(a *adapter) {
		t.Helper()
		if storedAddresses(t, a) != 1 {
			t.Fatalf("%d addresses are kept after the import, want the ordinary photo's", storedAddresses(t, a))
		}
		// Shown at once and after a restart alike, and refused when Facebook's rows bring it back without the limit.
		for range 2 {
			if _, _, held := a.chats.mediaSource("photo"); held {
				t.Fatal("the import brought an expiring photo's address back")
			}
			if !servedToKeep(t, a, "lasting") {
				t.Fatal("the ordinary photo is refused after the import")
			}
			backupRelogin(a)
		}
		a.applyTable(ctx, expiryRows())
		expectPhoto(t, a, false)
	}
	source, _, _ := expiryAdapter(t)
	lasting(source)
	source.applyTable(ctx, limited)
	pages := exportAll(t, source)
	for _, page := range pages {
		if bytes.Contains(page, []byte("vanishing")) || !bytes.Contains(page, []byte("lasting")) {
			t.Fatal("the export carries the expiring photo's address")
		}
	}
	// The server restored beside it can hold a copy, so what it was called comes with the backup.
	t.Run("into an empty store", func(t *testing.T) {
		target, events, _ := expiryAdapter(t)
		importAll(t, target, pages)
		if ids := announcedCopies(t, events); !slices.Equal(ids, []string{"photo", "photo:preview"}) {
			t.Fatalf("the server was told to let go of %v", ids)
		}
		expect(target)
	})

	// A backup from before the limit came, or from a build that did not look for it.
	older, _, _ := expiryAdapter(t)
	lasting(older)
	older.applyTable(ctx, expiryRows())
	early := exportAll(t, older)
	t.Run("an older backup into a store that knows", func(t *testing.T) {
		target, _, _ := expiryAdapter(t)
		lasting(target)
		target.applyTable(ctx, limited)
		result := importAll(t, target, early)
		if result.Sections.Attachments.Added != 0 || result.Sections.Attachments.Skipped != 2 {
			t.Fatalf("attachments counted %+v", result.Sections.Attachments)
		}
		// Until the restart it can still be looked at, from the address in memory alone.
		backupRelogin(target)
		expect(target)
	})
	t.Run("into a store that had kept it", func(t *testing.T) {
		target, events, _ := expiryAdapter(t)
		lasting(target)
		target.applyTable(ctx, expiryRows())
		events.Reset()
		importAll(t, target, pages)
		if ids := announcedCopies(t, events); !slices.Equal(ids, []string{"photo", "photo:preview"}) {
			t.Fatalf("the server was told to let go of %v", ids)
		}
		backupRelogin(target)
		expect(target)
	})
}

// A conversation can be here before its backup is. What is sent into it still goes out under the timer the backup knows,
// unless this PC has heard of it since.
func TestAnImportBringsAConversationsTimer(t *testing.T) {
	const day = waMsgApplication.MessageApplication_EphemeralSetting_SEND_BASED_WITH_TIMER
	source, _, _ := expiryAdapter(t)
	source.applyEncrypted(encryptedPhoto(t, "1", 2000, timerOf(86400, day)))
	pages := exportAll(t, source)
	row := func(a *adapter, key int64) {
		a.applyTable(context.Background(), &table.LSTable{
			LSDeleteThenInsertThread:   []*table.LSDeleteThenInsertThread{{ThreadKey: key, ThreadType: table.ENCRYPTED_OVER_WA_ONE_TO_ONE, ThreadName: "Synthetic"}},
			LSVerifyHybridThreadExists: []*table.LSVerifyHybridThreadExists{{ThreadKey: key, ThreadJID: 9}}})
	}
	for name, check := range map[string]struct {
		before func(a *adapter)
		kept   bool
	}{
		"not here":      {func(*adapter) {}, false},
		"here":          {func(a *adapter) { row(a, 9) }, false},
		"paired here":   {func(a *adapter) { row(a, 8) }, false},
		"heard earlier": {func(a *adapter) { a.applyEncrypted(encryptedPhoto(t, "0", 1000, nil)) }, false},
		"heard since":   {func(a *adapter) { a.applyEncrypted(encryptedPhoto(t, "0", 3000, nil)) }, true},
	} {
		t.Run(name, func(t *testing.T) {
			a, _, _ := expiryAdapter(t)
			check.before(a)
			importAll(t, a, pages)
			backupRelogin(a)
			items, _ := encryptedContents(encryptedPhoto(t, "4", 4000, nil))
			key := int64(9)
			if name == "paired here" {
				key = 8
			}
			a.addSent(a.kept, author{key, backupViewer}, arrival{id: "4", at: 4000, files: items})
			if encryptedKept(t, a, "4") != check.kept {
				t.Fatalf("kept = %v, want %v", !check.kept, check.kept)
			}
		})
	}
}

// A backup reads a snapshot, and a limit can come while it does.
func TestALimitDuringAnExportIsHeeded(t *testing.T) {
	ctx := context.Background()
	a, _, _ := expiryAdapter(t)
	a.applyTable(ctx, expiryRows())
	kept, account := a.backupStore()
	export, code := openExport(ctx, kept, account)
	if code != "" {
		t.Fatal(code)
	}
	t.Cleanup(func() { _ = export.db.Close() })
	export.chats = a.chats
	a.applyTable(ctx, lateLimits["attachment only"]())
	page, err := export.nextPage(ctx, sectionContacts, 0)
	backupMust(t, err)
	raw, err := json.Marshal(page)
	backupMust(t, err)
	if bytes.Contains(raw, []byte("fbcdn.net")) || !bytes.Contains(raw, []byte(`"limited":true`)) {
		t.Fatal("the export carries the photo")
	}
}

// One that comes once its message has been handed out is in the list at the end, which goes out in pages too.
func TestABackupEndsWithAllThatExpires(t *testing.T) {
	removing(t)
	ctx := context.Background()
	source, _, _ := expiryAdapter(t)
	source.applyTable(ctx, expiryRows())
	kept, account := source.backupStore()
	export, code := openExport(ctx, kept, account)
	if code != "" {
		t.Fatal(code)
	}
	export.chats = source.chats
	messages, _, err := export.messageBatch(ctx, 0)
	backupMust(t, err)
	if len(messages) != 1 || !bytes.Contains(messages[0].data, []byte("fbcdn.net")) {
		t.Fatal("the message was not handed out with its photo")
	}
	const many = backupBatch + 20
	limits := []*table.LSInsertAttachment{{AttachmentFbid: "photo"}}
	for index := range many {
		limits = append(limits, &table.LSInsertAttachment{MessageId: "early-" + strconv.Itoa(index)})
	}
	source.applyTable(ctx, &table.LSTable{LSInsertAttachment: limits})
	target, _, _ := expiryAdapter(t)
	take := func(page *backupPageOut) {
		t.Helper()
		raw, err := json.Marshal(page)
		backupMust(t, err)
		if _, code := target.backupImport(ctx, raw); code != "" {
			t.Fatal(code)
		}
	}
	take(&backupPageOut{Format: backupFormat, Version: backupVersion, Account: account, Export: export.id, Messages: []json.RawMessage{messages[0].data}})
	if storedAddresses(t, target) != 1 {
		t.Fatal("the photo did not come with its message")
	}
	budget := backupPageBudget
	backupPageBudget = 8 << 10
	t.Cleanup(func() { backupPageBudget = budget })
	pages := 0
	for after := int64(0); ; pages++ {
		page, err := export.nextPage(ctx, sectionExpiring, after)
		backupMust(t, err)
		take(page)
		if page.Next == "" {
			break
		}
		_, _, next, ok := parseBackupCursor(page.Next)
		if !ok || next <= after {
			t.Fatal("the list does not move on")
		}
		after = next
	}
	backupMust(t, export.db.Close())
	if pages == 0 {
		t.Fatal("the list was to go out in pages")
	}
	if storedAddresses(t, target) != 0 {
		t.Fatal("the photo stayed")
	}
	backupRelogin(target)
	target.applyTable(ctx, expiryRows())
	expectPhoto(t, target, false)
	if !target.chats.messageExpiring("early-"+strconv.Itoa(many-1)) || target.chats.messageExpiring("another") {
		t.Fatal("the early limits did not come with the backup")
	}
}

// The server restored beside a backup can hold a saved copy of a picture the import itself leaves out, so its ids are
// named. Of a message the import refuses nothing is taken.
func TestAnImportNamesThePicturesItLeavesOut(t *testing.T) {
	removing(t)
	ctx := context.Background()
	older, _, _ := expiryAdapter(t)
	older.applyTable(ctx, expiryRows())
	pages := exportAll(t, older)
	limit := func(a *adapter) {
		a.applyTable(ctx, &table.LSTable{LSInsertAttachment: []*table.LSInsertAttachment{{MessageId: "m1", TargetExpiryTimestampMs: 1}}})
	}
	for name, check := range map[string]struct {
		before func(a *adapter)
		want   []string
	}{
		"its message expires": {limit, []string{"photo", "photo:preview"}},
		"its chat disappears": {func(a *adapter) {
			a.applyTable(ctx, &table.LSTable{LSDeleteThenInsertThread: []*table.LSDeleteThenInsertThread{{ThreadKey: 7,
				ThreadType: table.ONE_TO_ONE, ThreadName: "Synthetic", IsDisappearingMode: true}}})
		}, []string{"photo", "photo:preview"}},
		// Its photo was never here, so nothing else has named it.
		"its message was deleted here": {func(a *adapter) {
			limit(a)
			backupMust(t, a.kept.forget(ctx, 7, "m1"))
		}, nil},
	} {
		t.Run(name, func(t *testing.T) {
			a, events, _ := expiryAdapter(t)
			check.before(a)
			events.Reset()
			importAll(t, a, pages)
			if ids := announcedCopies(t, events); !slices.Equal(ids, check.want) {
				t.Fatalf("the server was told to let go of %v, want %v", ids, check.want)
			}
			if storedAddresses(t, a) != 0 {
				t.Fatal("the address came in")
			}
			events.Reset()
			backupRelogin(a)
			a.applyTable(ctx, &table.LSTable{})
			if ids := announcedCopies(t, events); !slices.Equal(ids, check.want) {
				t.Fatalf("the next start named %v, want %v", ids, check.want)
			}
		})
	}
}

// A limit this PC heard before the message it belongs to reaches the copy a backup brings.
func TestAnImportHeedsALimitThatCameFirst(t *testing.T) {
	ctx := context.Background()
	source, _, _ := expiryAdapter(t)
	source.applyTable(ctx, expiryRows())
	pages := exportAll(t, source)
	for name, limit := range map[string]func() *table.LSTable{
		"attachment": lateLimits["attachment only"],
		"message": func() *table.LSTable {
			return &table.LSTable{LSInsertAttachment: []*table.LSInsertAttachment{{MessageId: "m1"}}}
		},
	} {
		t.Run(name, func(t *testing.T) {
			target, _, _ := expiryAdapter(t)
			target.applyTable(ctx, limit())
			importAll(t, target, pages)
			if storedAddresses(t, target) != 0 {
				t.Fatal("the import wrote the address down")
			}
			backupRelogin(target)
			target.applyTable(ctx, expiryRows())
			expectPhoto(t, target, false)
		})
	}
}

// Preparing a photo nobody asked for may not fetch one that can't be kept: it would be fetched again every time.
func TestAnExpiringPhotoIsNotFetchedAhead(t *testing.T) {
	ctx := context.Background()
	a, _, requests := expiryAdapter(t)
	read := func(id string, ahead bool) string {
		params, _ := json.Marshal(map[string]any{"id": id, "ahead": ahead})
		_, code := a.mediaRead(ctx, request{Params: params})
		return code
	}
	a.applyTable(ctx, expiryRows())
	if code := read("photo:preview", true); code != "" || requests.Load() != 1 {
		t.Fatalf("an ordinary photo was not prepared: %s", code)
	}
	a.applyTable(ctx, &table.LSTable{LSInsertAttachment: limitRow()})
	for _, id := range []string{"photo", "photo:preview"} {
		if code := read(id, true); code != "media_expiring" {
			t.Fatalf("%s prepared ahead answered %q", id, code)
		}
	}
	if requests.Load() != 1 {
		t.Fatal("a refused preparation asked Facebook")
	}
	if code := read("photo", false); code != "" || requests.Load() != 2 {
		t.Fatalf("opening it did not fetch it once: %s", code)
	}
	// Held in memory for the moment it is being looked at, so its chunks and a second look ask for nothing more.
	if code := read("photo", false); code != "" || requests.Load() != 2 {
		t.Fatalf("looking again straight away fetched it again: %s", code)
	}
}

// A limit that comes while the photo is downloading is in that download's answer.
func TestALimitDuringTheDownloadRefusesKeepingIt(t *testing.T) {
	ctx := context.Background()
	a, _, _ := expiryAdapter(t)
	a.applyTable(ctx, expiryRows())
	a.client.GetHTTP().HTTP = &http.Client{Transport: mediaTestTransport(func(r *http.Request) (*http.Response, error) {
		a.applyTable(ctx, &table.LSTable{LSInsertAttachment: limitRow()})
		return &http.Response{StatusCode: http.StatusOK, Header: http.Header{"Content-Type": {"image/jpeg"}},
			Body: io.NopCloser(bytes.NewReader([]byte("picture"))), Request: r}, nil
	})}
	if servedToKeep(t, a, "photo") {
		t.Fatal("the photo may be kept")
	}
}
