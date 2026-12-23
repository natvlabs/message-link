package main

import (
	"bytes"
	"context"
	"encoding/json"
	"fmt"
	"strings"
	"testing"

	"go.mau.fi/mautrix-gvoice/pkg/libgv"
	"go.mau.fi/mautrix-gvoice/pkg/libgv/gvproto"
	"messagelink.local/hostpipe"
)

// Google's own token is the only way to the next page, so a page can't be cut: every message stays, and long texts are
// shortened until the reply fits.
func TestLongPageKeepsEveryMessage(t *testing.T) {
	a := newAdapter(nil)
	defer a.stop()
	a.client = libgv.NewClient(map[string]string{"SID": "synthetic"})
	thread := &gvproto.Thread{ID: "t.+15550007", PaginationToken: "next"}
	for i := range 50 {
		thread.Messages = append(thread.Messages, &gvproto.Message{ID: fmt.Sprint(i), Type: gvproto.Message_SMS_IN, Text: strings.Repeat("<", 60_000), Timestamp: int64(50 - i)})
	}
	thread.Messages[0].Text = "short"
	a.getThread = func(context.Context, *libgv.Client, string, int, string) (*gvproto.RespGetThread, error) {
		return &gvproto.RespGetThread{Thread: thread}, nil
	}
	result, code := a.callContext(context.Background(), request{Method: "ui.messages", Params: json.RawMessage(`{"chatId":"t.+15550007"}`)})
	if code != "" || hostpipe.Size(result) > hostpipe.Limit {
		t.Fatalf("%q: %d bytes", code, hostpipe.Size(result))
	}
	page := result.(map[string]any)
	messages := page["messages"].([]voiceMessage)
	if len(messages) != 50 || page["next"] != "next" || messages[49].Text != "short" || !strings.HasSuffix(messages[0].Text, "too long to show.]") {
		t.Fatalf("%d messages", len(messages))
	}
}

func TestLongPreviewsStillMakeAList(t *testing.T) {
	var threads []*gvproto.Thread
	for i := range 40 {
		threads = append(threads, &gvproto.Thread{ID: fmt.Sprint(i), Messages: []*gvproto.Message{{ID: "m", Type: gvproto.Message_SMS_IN, Text: strings.Repeat("<", 100_000), Timestamp: 1}}})
	}
	a, _ := watchedAdapter(t, &threads)
	result, code := a.callContext(context.Background(), request{Method: "ui.chats"})
	if code != "" || len(result.([]voiceChat)) != 40 || hostpipe.Size(result) > hostpipe.Room {
		t.Fatalf("%q: %d bytes", code, hostpipe.Size(result))
	}
}

func TestReplyTooLongIsAnswered(t *testing.T) {
	var out bytes.Buffer
	(&output{encoder: hostpipe.NewEncoder(&out)}).write(response{ID: 3, Result: strings.Repeat("x", hostpipe.Limit)})
	if got := out.String(); got != `{"id":3,"error":"reply_too_long"}`+"\n" {
		t.Fatalf("wrote %d bytes", len(got))
	}
}
