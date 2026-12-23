package main

import (
	"bytes"
	"encoding/json"
	"fmt"
	"strings"
	"testing"

	"go.mau.fi/mautrix-gmessages/pkg/libgm/gmproto"
	"messagelink.local/hostpipe"
)

func longMessage(id int, text string) *gmproto.Message {
	return &gmproto.Message{MessageID: fmt.Sprintf("m%02d", id), Timestamp: int64(id+1) * 1_000_000, MessageInfo: []*gmproto.MessageInfo{
		{Data: &gmproto.MessageInfo_MessageContent{MessageContent: &gmproto.MessageContent{Content: text}}}}}
}

// Fifty long messages are more than one reply may be. The page keeps the newest, in the order the phone gave them, and
// its cursor names the oldest one kept, so the next page goes on from there.
func TestLongPageKeepsTheNewestAndContinuesFromThem(t *testing.T) {
	result := &gmproto.ListMessagesResponse{Cursor: &gmproto.Cursor{LastItemID: "m00", LastItemTimestamp: 1000}}
	for i := 49; i >= 0; i-- { // The phone answers newest first.
		result.Messages = append(result.Messages, longMessage(i, strings.Repeat("<", 60_000)))
	}
	page, cursor := fitPage(result, mapMessage)
	if len(page) == 0 || len(page) >= 50 || page[0].ID != "m49" || hostpipe.Size(page) > hostpipe.Room {
		t.Fatalf("%d messages, %d bytes", len(page), hostpipe.Size(page))
	}
	oldest := page[len(page)-1]
	if cursor.GetLastItemID() != oldest.ID || cursor.GetLastItemTimestamp() != oldest.At.UnixMilli() || oldest.ID != fmt.Sprintf("m%02d", 50-len(page)) {
		t.Fatalf("a page ending at %s continues from %s", oldest.ID, cursor.GetLastItemID())
	}
}

// The cursor names a millisecond, and the phone's times are finer: messages sharing one stay on the same page, or the next
// page would start inside them. A millisecond that is too much alone keeps all its messages, their long texts shortened.
func TestLongPageIsCutBetweenWholeMilliseconds(t *testing.T) {
	for _, sharing := range []int{4, 50} {
		result := &gmproto.ListMessagesResponse{}
		for i := 49; i >= 0; i-- {
			message := longMessage(i, strings.Repeat("<", 60_000))
			message.Timestamp = int64(i/sharing+1)*1000 + int64(i%sharing)
			result.Messages = append(result.Messages, message)
		}
		page, cursor := fitPage(result, mapMessage)
		if hostpipe.Size(page) > hostpipe.Room || len(page) == 0 {
			t.Fatalf("sharing %d: %d messages, %d bytes", sharing, len(page), hostpipe.Size(page))
		}
		oldest := 50 - len(page)
		if oldest%sharing != 0 || cursor.GetLastItemID() != fmt.Sprintf("m%02d", oldest) || cursor.GetLastItemTimestamp() != int64(oldest/sharing+1) {
			t.Fatalf("sharing %d: the page starts at message %d, inside a millisecond", sharing, oldest)
		}
		if cut := strings.HasSuffix(page[0].Text, "too long to show.]"); cut != (sharing == 50) {
			t.Fatalf("sharing %d: shortened=%v", sharing, cut)
		}
	}
}

func TestPageThatFitsKeepsThePhonesOwnCursor(t *testing.T) {
	own := &gmproto.Cursor{LastItemID: "own", LastItemTimestamp: 1}
	page, cursor := fitPage(&gmproto.ListMessagesResponse{Cursor: own, Messages: []*gmproto.Message{longMessage(1, "a"), longMessage(0, "b")}}, mapMessage)
	if len(page) != 2 || cursor != own {
		t.Fatalf("%d messages, cursor %v", len(page), cursor)
	}
	if page, cursor := fitPage(&gmproto.ListMessagesResponse{}, mapMessage); page == nil || len(page) != 0 || cursor != nil {
		t.Fatal("an empty page must end pagination")
	}
}

// One message's text never fills a reply by itself, in a page or in the event that announces it.
func TestVeryLongMessageIsCutAndSaysSo(t *testing.T) {
	message := mapMessage(longMessage(1, strings.Repeat("<", 2_000_000)))
	if hostpipe.Size(message) > hostpipe.Room/4 || !strings.HasSuffix(message.Text, "too long to show.]") {
		t.Fatalf("%d bytes", hostpipe.Size(message))
	}
}

func TestLongPreviewsStillMakeAList(t *testing.T) {
	list := []*gmproto.Conversation{}
	for i := range 60 {
		list = append(list, &gmproto.Conversation{ConversationID: fmt.Sprint(i), LatestMessage: &gmproto.LatestMessage{DisplayContent: strings.Repeat("<", 60_000)}})
	}
	if chats := mapChats(list); len(chats) != 60 || hostpipe.Size(chats) > hostpipe.Room {
		t.Fatalf("%d conversations, %d bytes", len(chats), hostpipe.Size(chats))
	}
}

// A year past 9999 can't be written as JSON: one such time failed the whole reply, and with it the helper.
func TestTimeOutOfRangeIsStillAReply(t *testing.T) {
	for _, at := range []int64{1 << 62, -1 << 62} {
		if _, err := json.Marshal(mapMessage(&gmproto.Message{MessageID: "m", Timestamp: at})); err != nil {
			t.Fatal(err)
		}
		if _, err := json.Marshal(mapChat(&gmproto.Conversation{ConversationID: "c", LastMessageTimestamp: at})); err != nil {
			t.Fatal(err)
		}
	}
}

func TestReplyTooLongIsAnswered(t *testing.T) {
	var out bytes.Buffer
	(&output{encoder: hostpipe.NewEncoder(&out)}).write(response{ID: 3, Result: strings.Repeat("x", hostpipe.Limit)})
	if got := out.String(); got != `{"id":3,"error":"reply_too_long"}`+"\n" {
		t.Fatalf("wrote %d bytes", len(got))
	}
}
