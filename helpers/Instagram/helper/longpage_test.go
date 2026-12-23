package main

import (
	"bytes"
	"context"
	"encoding/json"
	"fmt"
	"strings"
	"testing"

	"go.mau.fi/mautrix-meta/pkg/instameow/slidetypes"
	"messagelink.local/hostpipe"
)

// Instagram's own cursor is the only way to the next page, so a page can't be cut: every message stays, and long texts
// are shortened until the reply fits.
func TestLongPageKeepsEveryMessage(t *testing.T) {
	a, client := chatFixture()
	page := client.details["direct"].SlideMessages
	page.Edges = nil
	for i := range 40 {
		page.Edges = append(page.Edges, slidetypes.Node[*slidetypes.Message]{Node: said(fmt.Sprint(i), "direct", 456, strings.Repeat("<", 60_000), int64(1000+i))})
	}
	page.Edges[0].Node.TextBody = "short"
	result, code := a.uiMessages(context.Background(), json.RawMessage(`{"chatId":"direct"}`))
	if code != "" || hostpipe.Size(result) > hostpipe.Limit {
		t.Fatalf("%q: %d bytes", code, hostpipe.Size(result))
	}
	answered := result.(uiMessagePage)
	if len(answered.Messages) != 40 || answered.Cursor != "back" || answered.Messages[0].Text != "short" || !strings.HasSuffix(answered.Messages[1].Text, "too long to show.]") {
		t.Fatalf("%d messages, cursor %q", len(answered.Messages), answered.Cursor)
	}
}

// The list answers from what is held, which keeps its words: a shorter list asked for next has room for them.
func TestLongPreviewsStillMakeAList(t *testing.T) {
	a, client := chatFixture()
	var threads []*slidetypes.ThreadInfo
	for i := range 40 {
		id := fmt.Sprint("long", i)
		threads = append(threads, &slidetypes.ThreadInfo{ID: id, ThreadFBID: id, ViewerID: "123", Viewer: person(1234, "The Account", "account"), LastActivityTimestampMS: at(1000),
			SlideMessages: &slidetypes.SlideMessages{Edges: []slidetypes.Node[*slidetypes.Message]{{Node: said("m", id, 456, strings.Repeat("<", 60_000), 1000)}}}})
	}
	client.initial.ThreadsByFolder = threadPage(threads...)
	result, code := a.uiChats(context.Background(), nil)
	if code != "" || len(result.([]*uiChat)) < 40 || hostpipe.Size(result) > hostpipe.Room {
		t.Fatalf("%q: %d bytes", code, hostpipe.Size(result))
	}
	if held, _ := a.chats.get("long0"); len(held.Preview) != 60_000 || len(held.Last.Text) != 60_000 {
		t.Fatal("shortening a reply must not change what is held")
	}
}

func TestReplyTooLongIsAnswered(t *testing.T) {
	var out bytes.Buffer
	if err := (&output{encoder: hostpipe.NewEncoder(&out)}).write(response{ID: 3, Result: strings.Repeat("x", hostpipe.Limit)}); err != nil {
		t.Fatal(err)
	}
	if got := out.String(); got != `{"id":3,"error":"reply_too_long"}`+"\n" {
		t.Fatalf("wrote %d bytes", len(got))
	}
}
