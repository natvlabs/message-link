package main

import (
	"context"
	"encoding/json"
	"strings"
	"testing"

	"go.mau.fi/mautrix-meta/pkg/instameow/slidetypes"
)

// Received voice messages, GIFs and stickers, built from the fields the helper decodes (slidetypes messagecontent.go)
// and chosen between as upstream chooses (igconv). No real sample exists; a shape outside these stays text.
func TestVoiceMessagesAreRecordingsWithTheirLength(t *testing.T) {
	store := newMediaStore()
	voice := &slidetypes.MessageContentAudio{AudioAttachments: []*slidetypes.AudioAttachment{
		{AttachmentFBID: "audio-1", AttachmentCDNURL: "https://cdn.example/voice.mp4", PlayableDurationMS: 4200},
		// No address: not a recording that failed, not a recording.
		{AttachmentFBID: "audio-2"},
		nil,
	}}
	items := mapMedia(voice, "msg-v", store)
	if len(items) != 1 || !items[0].Audio || items[0].ID != "audio-1" || items[0].Duration != 4200 || items[0].Video || items[0].Preview != "" {
		t.Fatalf("a voice message was not one recording with its length: %+v", items)
	}
	if url, ok := store.address("audio-1"); !ok || url != "https://cdn.example/voice.mp4" {
		t.Fatal("the recording's address was not kept for the download")
	}
	// No id from Instagram: named after the message and its place, the same in every session.
	unnamed := mapMedia(&slidetypes.MessageContentAudio{AudioAttachments: []*slidetypes.AudioAttachment{{AttachmentCDNURL: "https://cdn.example/v2.mp4"}}}, "msg-w", store)
	if len(unnamed) != 1 || unnamed[0].ID != "voice:msg-w:0" {
		t.Fatalf("an unnamed recording got an unstable id: %+v", unnamed)
	}
	if mapMedia(&slidetypes.MessageContentAudio{}, "msg-x", store) != nil {
		t.Fatal("a voice message with nothing to play carried media")
	}
}

func TestGifsAndStickersFollowUpstreamsChoice(t *testing.T) {
	store := newMediaStore()
	animated := &slidetypes.MessageContentAnimatedMedia{AnimatedMedia: []*slidetypes.AnimatedAttachment{
		// A GIF with a clip: the clip, over its still.
		{AttachmentMP4URL: "https://cdn.example/g.mp4", AttachmentWebpURL: "https://cdn.example/g.webp", PreviewCDNURL: "https://cdn.example/g.jpg", PreviewWidth: 200, PreviewHeight: 150},
		// A sticker: its WebP picture even when a clip exists.
		{IsSticker: true, AttachmentMP4URL: "https://cdn.example/s.mp4", AttachmentWebpURL: "https://cdn.example/s.webp", PreviewWidth: 160, PreviewHeight: 160},
		// No clip: the WebP picture.
		{AttachmentWebpURL: "https://cdn.example/w.webp"},
		// Only a still: an ordinary picture.
		{PreviewCDNURL: "https://cdn.example/still.jpg"},
		// Nothing addressable.
		{AltText: "nothing"},
	}}
	items := mapMedia(animated, "msg-g", store)
	if len(items) != 4 {
		t.Fatalf("expected four animated parts, got %d", len(items))
	}
	clip, sticker, picture, still := items[0], items[1], items[2], items[3]
	if !clip.Gif || clip.Mime != "video/mp4" || clip.Preview == "" || clip.Sticker || clip.Width != 200 || clip.Height != 150 {
		t.Fatalf("a GIF clip is wrong: %+v", clip)
	}
	if url, _ := store.address(clip.ID); url != "https://cdn.example/g.mp4" {
		t.Fatal("a GIF clip does not lead to its clip")
	}
	if url, _ := store.address(clip.Preview); url != "https://cdn.example/g.jpg" {
		t.Fatal("a GIF clip's still does not lead to its preview")
	}
	if !sticker.Sticker || sticker.Gif || sticker.Mime != "image/webp" || sticker.Preview != "" {
		t.Fatalf("an animated sticker is wrong: %+v", sticker)
	}
	if url, _ := store.address(sticker.ID); url != "https://cdn.example/s.webp" {
		t.Fatal("a sticker does not lead to its WebP picture")
	}
	if !picture.Gif || picture.Mime != "image/webp" || picture.Sticker {
		t.Fatalf("a GIF with no clip is wrong: %+v", picture)
	}
	if still.Gif || still.Sticker || still.Mime != "" {
		t.Fatalf("a still-only GIF is not an ordinary picture: %+v", still)
	}
	// Each part its own stable name.
	seen := map[string]bool{}
	for _, item := range items {
		if seen[item.ID] || !strings.HasPrefix(item.ID, "animated") || strings.Contains(item.ID, "http") {
			t.Fatalf("an animated part has a clashing or leaking id: %q", item.ID)
		}
		seen[item.ID] = true
	}

	stuck := mapMedia(&slidetypes.MessageContentSticker{PreviewURL: "https://cdn.example/st.png", PreviewWidth: 120, PreviewHeight: 110}, "msg-s", store)
	if len(stuck) != 1 || !stuck[0].Sticker || stuck[0].ID != "sticker:msg-s" || stuck[0].Width != 120 {
		t.Fatalf("a store sticker is wrong: %+v", stuck)
	}
	if mapMedia(&slidetypes.MessageContentSticker{AltText: "no picture"}, "msg-t", store) != nil {
		t.Fatal("a sticker with no picture carried media")
	}
	// A shape this build does not decode stays on the text fallback.
	if mapMedia(slidetypes.MessageContentUnknown{"audio_attachments": []any{}}, "msg-u", store) != nil {
		t.Fatal("an unknown content shape was given media")
	}
	if mapMedia(&slidetypes.MessageContentMusicSticker{PreviewURL: "https://cdn.example/m.jpg"}, "msg-m", store) != nil {
		t.Fatal("a music sticker, which is not built, was given media")
	}
}

// A conversation holding one message whose content is this JSON, as the app reads it.
func readMixed(t *testing.T, content string) (uiMessage, *mediaStore) {
	t.Helper()
	a, client := chatFixture()
	a.media = newMediaStore()
	message := said("mix", "direct", 456, "", 3000)
	message.IGDSnippet = "Someone sent attachments."
	if err := json.Unmarshal([]byte(content), &message.Content); err != nil {
		t.Fatal(err)
	}
	client.details["direct"].SlideMessages = &slidetypes.SlideMessages{Edges: []slidetypes.Node[*slidetypes.Message]{{Node: message}}}
	result, code := a.uiMessages(context.Background(), json.RawMessage(`{"chatId":"direct"}`))
	if code != "" {
		t.Fatal(code)
	}
	page := result.(uiMessagePage)
	if len(page.Messages) != 1 {
		t.Fatalf("expected one message, got %d", len(page.Messages))
	}
	return page.Messages[0], a.media
}

// Photos and videos sent together come in one list, each naming its own kind.
func TestPhotosAndVideosSentTogetherAreEachShownInOrder(t *testing.T) {
	message, store := readMixed(t, `{"__typename":"SlideMessageMultiMediaContent","ordered_photo_video_attachments":[
		{"attachment_fbid":"photo-1","attachment_type":2,"attachment_cdn_url":"https://cdn.example/1.jpg","preview_cdn_url":"https://cdn.example/1s.jpg","preview_width":640,"preview_height":480},
		{"attachment_fbid":"clip-1","attachment_type":4,"attachment_cdn_url":"https://cdn.example/2.mp4","preview_cdn_url":"https://cdn.example/2s.jpg","preview_width":360,"preview_height":640},
		{"attachment_fbid":"photo-2","attachment_type":2,"attachment_cdn_url":"https://cdn.example/3.jpg","preview_cdn_url":"https://cdn.example/3s.jpg"}]}`)
	if message.Kind != "media" || message.Partial || len(message.Media) != 3 {
		t.Fatalf("expected three items and nothing left out: %+v", message)
	}
	for index, want := range []struct {
		id, full, preview string
		video             bool
	}{
		{"photo-1", "https://cdn.example/1.jpg", "https://cdn.example/1s.jpg", false},
		{"clip-1", "https://cdn.example/2.mp4", "https://cdn.example/2s.jpg", true},
		{"photo-2", "https://cdn.example/3.jpg", "https://cdn.example/3s.jpg", false},
	} {
		item := message.Media[index]
		if item.ID != want.id || item.Video != want.video || item.Play != want.video {
			t.Fatalf("item %d is wrong: %+v", index, item)
		}
		// Opening a photo and playing a video ask for the whole file; the conversation draws the smaller copy.
		if full, _ := store.address(item.ID); full != want.full {
			t.Fatalf("item %d opens %q", index, full)
		}
		if preview, _ := store.address(item.Preview); preview != want.preview {
			t.Fatalf("item %d draws %q", index, preview)
		}
	}
	if clip := message.Media[1]; clip.Width != 360 || clip.Height != 640 {
		t.Fatalf("a video's shape was not carried: %+v", clip)
	}
}

// An item that can't be shown is left out and said to be, so the app keeps the message's words beside the rest.
func TestAMixedMessageSaysWhenAnItemIsLeftOut(t *testing.T) {
	const photo = `{"attachment_fbid":"photo-1","attachment_type":2,"attachment_cdn_url":"https://cdn.example/1.jpg"}`
	for _, test := range []struct {
		name, items string
		shown       int
	}{
		{"a kind not known", photo + `,{"attachment_fbid":"other","attachment_type":99,"attachment_cdn_url":"https://cdn.example/other"}`, 1},
		{"no kind at all", `{"attachment_fbid":"other","attachment_cdn_url":"https://cdn.example/other"},` + photo, 1},
		{"no address", photo + `,{"attachment_fbid":"other","attachment_type":4}`, 1},
		{"nothing known", `{"attachment_fbid":"other","attachment_type":99,"attachment_cdn_url":"https://cdn.example/other"}`, 0},
	} {
		message, store := readMixed(t, `{"__typename":"SlideMessageMultiMediaContent","ordered_photo_video_attachments":[`+test.items+`]}`)
		if len(message.Media) != test.shown || !message.Partial || message.Snippet == "" {
			t.Fatalf("%s: %+v", test.name, message)
		}
		if test.shown == 1 && message.Media[0].ID != "photo-1" {
			t.Fatalf("%s: the photo was not the one shown", test.name)
		}
		if _, known := store.address("other"); known {
			t.Fatalf("%s: an item that isn't shown can be downloaded", test.name)
		}
	}
}

// A share whose primary preview is missing still has a picture: the fallback address, the one Instagram's own client
// would use.
func TestAShareFallsBackToItsPreviewsFallbackAddress(t *testing.T) {
	store := newMediaStore()
	for _, test := range []struct {
		name string
		xma  *slidetypes.XMAContent
		want string
	}{
		{"primary", &slidetypes.XMAContent{XMAPreviewImage: &slidetypes.XMAPreviewImage{URL: "https://cdn.example/a.jpg", FallbackURL: "https://cdn.example/b.jpg"}}, "https://cdn.example/a.jpg"},
		{"fallback", &slidetypes.XMAContent{XMAPreviewImage: &slidetypes.XMAPreviewImage{FallbackURL: "https://cdn.example/b.jpg", Width: 90, Height: 160}}, "https://cdn.example/b.jpg"},
		{"plain preview", &slidetypes.XMAContent{XMAPreviewImage: &slidetypes.XMAPreviewImage{}, PreviewImage: &slidetypes.XMAPreviewImage{URL: "https://cdn.example/c.jpg"}}, "https://cdn.example/c.jpg"},
		{"plain fallback", &slidetypes.XMAContent{PreviewImage: &slidetypes.XMAPreviewImage{FallbackURL: "https://cdn.example/d.jpg"}}, "https://cdn.example/d.jpg"},
		{"none", &slidetypes.XMAContent{XMAPreviewImage: &slidetypes.XMAPreviewImage{}}, ""},
	} {
		items := mapMedia(&slidetypes.MessageContentXMA{XMA: test.xma}, "msg-"+test.name, store)
		if test.want == "" {
			if items != nil {
				t.Fatalf("%s: a share with no address carried a picture", test.name)
			}
			continue
		}
		if len(items) != 1 || !items[0].Play {
			t.Fatalf("%s: no share picture", test.name)
		}
		if url, _ := store.address(items[0].ID); url != test.want {
			t.Fatalf("%s: the picture leads to %q", test.name, url)
		}
		if test.name == "fallback" && (items[0].Width != 90 || items[0].Height != 160) {
			t.Fatal("the fallback's size was not carried")
		}
	}
}

// Deltas are counted by kind and not acted on; the counts reach the app in the snapshot answer only.
func TestRealtimeDeltasAreCountedByKind(t *testing.T) {
	a, _ := chatFixture()
	incoming := &slidetypes.Delta{Data: &slidetypes.NewMessageEvent{Message: said("n1", "direct", 456, "synthetic-private-body", 1)}}
	own := &slidetypes.Delta{Data: &slidetypes.NewMessageEvent{Message: said("n2", "direct", 1234, "synthetic-private-body", 2)}}
	for _, delta := range []*slidetypes.Delta{incoming, own,
		{Data: &slidetypes.ReadReceiptEvent{}}, {Data: &slidetypes.MarkReadEvent{}},
		{Data: &slidetypes.CreateReactionEvent{}}, {Data: &slidetypes.DeleteMessageEvent{}},
		{Data: slidetypes.UnknownEvent{}}} {
		if err := a.handle(context.Background(), a.generation, delta); err != nil {
			t.Fatal(err)
		}
	}
	got := a.requests.deltas.counts()
	if got != (deltaCounts{Total: 7, Messages: 2, Incoming: 1, Reads: 2, Reactions: 1, Edits: 1, Other: 1}) {
		t.Fatalf("deltas miscounted: %+v", got)
	}
	result, _ := a.call(context.Background(), request{Method: "snapshot"})
	raw, _ := json.Marshal(result)
	if !strings.Contains(string(raw), `"realtime":{"total":7,"messages":2,"incoming":1,"reads":2,"reactions":1,"edits":1,"other":1}`) {
		t.Fatalf("snapshot does not carry the delta counts: %s", raw)
	}
	if strings.Contains(string(raw), "synthetic-private-body") {
		t.Fatal("a message body reached the snapshot")
	}
}

// A video Instagram gives no clip address for has its still as its only file. The app is told so: without it, asking for
// a still could bring a whole clip.
func TestAVideoWithNoClipSaysItsFileIsItsStill(t *testing.T) {
	video := func(attachment slidetypes.Attachment) uiMedia {
		attachment.AttachmentFBID = "fbid-v"
		items := mapMedia(&slidetypes.MessageContentVideo{Videos: []*slidetypes.Attachment{&attachment}}, "msg-v", newMediaStore())
		if len(items) != 1 || items[0].ID != "fbid-v" || !items[0].Video {
			t.Fatalf("the video was not mapped: %+v", items)
		}
		return items[0]
	}
	for name, still := range map[string]slidetypes.Attachment{
		"preview":          {PreviewCDNURL: "https://cdn.example/still.jpg"},
		"preview fallback": {PreviewCDNFallbackURL: "https://cdn.example/still.jpg"},
	} {
		// No Preview: the same picture under a second name would be fetched twice.
		if got := video(still); !got.StillOnly || got.Preview != "" {
			t.Errorf("%s: the still was not named as the only file: %+v", name, got)
		}
	}
	for name, clip := range map[string]slidetypes.Attachment{
		"clip":               {AttachmentCDNURL: "https://cdn.example/clip.mp4"},
		"clip and still":     {AttachmentCDNURL: "https://cdn.example/clip.mp4", PreviewCDNURL: "https://cdn.example/still.jpg"},
		"fallback and still": {AttachmentCDNFallbackURL: "https://cdn.example/clip.mp4", PreviewCDNURL: "https://cdn.example/still.jpg"},
	} {
		if video(clip).StillOnly {
			t.Errorf("%s: a clip was called a still", name)
		}
	}
	photo := mapMedia(&slidetypes.MessageContentImage{Attachments: []*slidetypes.Attachment{{AttachmentFBID: "p", PreviewCDNURL: "https://cdn.example/p.jpg"}}}, "msg-p", newMediaStore())
	if len(photo) == 1 && photo[0].StillOnly {
		t.Error("a photo was called a video's still")
	}
	// Sent together with a photo, each item is told apart the same way.
	message, _ := readMixed(t, `{"__typename":"SlideMessageMultiMediaContent","ordered_photo_video_attachments":[
		{"attachment_fbid":"p","attachment_type":2,"attachment_cdn_url":"https://cdn.example/p.jpg"},
		{"attachment_fbid":"v","attachment_type":4,"preview_cdn_url":"https://cdn.example/v.jpg"}]}`)
	if len(message.Media) != 2 || message.Media[0].StillOnly || !message.Media[1].StillOnly {
		t.Errorf("sent together, only the video is its still: %+v", message.Media)
	}
}
