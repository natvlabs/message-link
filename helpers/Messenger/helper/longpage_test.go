package main

import (
	"bytes"
	"context"
	"encoding/json"
	"fmt"
	"strings"
	"testing"
	"time"

	"go.mau.fi/mautrix-meta/pkg/messagix"
	"go.mau.fi/mautrix-meta/pkg/messagix/table"
	"google.golang.org/protobuf/proto"
	"messagelink.local/hostpipe"
)

type pageReply struct {
	Messages  []viewMessage `json:"messages"`
	More      bool          `json:"more"`
	MoreOlder bool          `json:"moreOlder"`
	MoreNewer bool          `json:"moreNewer"`
}

// What the app gets for a request: the reply as it is written, which must be a line the app reads.
func askPage(t *testing.T, a *adapter, method, params string) pageReply {
	t.Helper()
	result, code := a.call(request{Method: method, Params: json.RawMessage(params)})
	if code != "" {
		t.Fatalf("%s: %s", method, code)
	}
	var line bytes.Buffer
	if err := json.NewEncoder(&line).Encode(response{ID: 1, Result: result}); err != nil {
		t.Fatal(err)
	}
	if line.Len() > hostpipe.Limit {
		t.Fatalf("%s answered %d bytes, over the %d the app reads", method, line.Len(), hostpipe.Limit)
	}
	var reply struct {
		Result pageReply `json:"result"`
	}
	if err := json.Unmarshal(line.Bytes(), &reply); err != nil {
		t.Fatal(err)
	}
	return reply.Result
}

func longChat(count int, text string, at func(int) int64) *adapter {
	a := newAdapter(silentOutput())
	a.client = &messagix.Client{}
	a.fetch = func(context.Context, int64, pageAnchor) (*table.LSTable, error) { return &table.LSTable{}, nil }
	for i := range count {
		a.chats.addEncrypted(7, fmt.Sprintf("m%03d", i), 42, text, "", at(i))
	}
	a.asked[7] = time.Now()
	return a
}

// Fifty long messages are more than one reply may be. The page keeps the newest, says there is more, and the next one
// goes on from exactly there.
func TestLongPageIsCutAndTheNextOneGoesOnFromThere(t *testing.T) {
	a := longChat(130, strings.Repeat("<", 30_000), func(i int) int64 { return int64(i+1) * 1000 })
	defer a.stop()
	newest := askPage(t, a, "ui.messagePage", `{"chatId":"7","count":50}`)
	if len(newest.Messages) == 0 || len(newest.Messages) >= 50 || !newest.More || newest.Messages[len(newest.Messages)-1].ID != "m129" {
		t.Fatalf("newest page: %d messages, more=%v", len(newest.Messages), newest.More)
	}
	older := askPage(t, a, "ui.messagePage", fmt.Sprintf(`{"chatId":"7","count":50,"before":"%d"}`, newest.Messages[0].At.UnixMilli()))
	if last := older.Messages[len(older.Messages)-1].ID; last != fmt.Sprintf("m%03d", 129-len(newest.Messages)) {
		t.Fatalf("the next page ends at %s after a page of %d", last, len(newest.Messages))
	}
	if page := askPage(t, a, "ui.messagePage", `{"chatId":"7","count":5}`); len(page.Messages) != 5 || !page.More {
		t.Fatalf("a page of 5 of 130: %d messages, more=%v", len(page.Messages), page.More)
	}
}

// A page's cursor is a time, so messages sharing one can't be on two pages. They all stay, with their long texts shortened.
func TestLongMessagesSharingAMomentAllStay(t *testing.T) {
	a := longChat(80, strings.Repeat("<", 20_000), func(int) int64 { return 5000 })
	defer a.stop()
	a.chats.addEncrypted(7, "earlier", 42, "before them", "", 4000)
	page := askPage(t, a, "ui.messagePage", `{"chatId":"7","count":50}`)
	if len(page.Messages) != 80 {
		t.Fatalf("%d of 80 messages", len(page.Messages))
	}
	if text := page.Messages[0].Text; !strings.HasPrefix(text, "<<<") || !strings.HasSuffix(text, "too long to show.]") {
		t.Fatal("a shortened message must say so")
	}
	window := askPage(t, a, "ui.messageWindow", `{"chatId":"7","at":"5000","older":5,"newer":5}`)
	if len(window.Messages) != 81 || window.MoreOlder || window.MoreNewer {
		t.Fatalf("window: %d messages, older=%v newer=%v", len(window.Messages), window.MoreOlder, window.MoreNewer)
	}
}

// A window keeps every message asked for: the app joins it with those of a merged conversation's other members, where one
// left out would be missing with nothing to say so.
func TestLongWindowKeepsEveryMessage(t *testing.T) {
	a := longChat(200, strings.Repeat("<", 30_000), func(i int) int64 { return int64(i+1) * 1000 })
	defer a.stop()
	window := askPage(t, a, "ui.messageWindow", `{"chatId":"7","at":"100000","older":60,"newer":60}`)
	if len(window.Messages) != 120 || window.Messages[0].ID != "m039" || window.Messages[119].ID != "m158" || !window.MoreOlder || !window.MoreNewer {
		t.Fatalf("%d of 120 messages, older=%v newer=%v", len(window.Messages), window.MoreOlder, window.MoreNewer)
	}
	if !strings.HasSuffix(window.Messages[0].Text, "too long to show.]") {
		t.Fatal("a shortened message must say so")
	}
}

func TestLongPreviewsStillMakeAList(t *testing.T) {
	a := newAdapter(silentOutput())
	defer a.stop()
	a.client = &messagix.Client{}
	for key := range int64(60) {
		a.chats.apply(&table.LSTable{LSDeleteThenInsertThread: []*table.LSDeleteThenInsertThread{{ThreadKey: key + 1, ThreadType: table.ONE_TO_ONE,
			Snippet: strings.Repeat("<", 60_000), LastActivityTimestampMs: 1000 + key}}})
	}
	result, code := a.call(request{Method: "ui.chats"})
	if code != "" || len(result.([]viewChat)) != 60 || hostpipe.Size(result) > hostpipe.Room {
		t.Fatalf("%q: %d bytes", code, hostpipe.Size(result))
	}
}

func TestMessageTimeOutOfRangeIsStillAReply(t *testing.T) {
	a := longChat(1, "synthetic", func(int) int64 { return 1 << 60 })
	defer a.stop()
	if page := askPage(t, a, "ui.messagePage", `{"chatId":"7"}`); len(page.Messages) != 1 {
		t.Fatalf("%d messages", len(page.Messages))
	}
}

// The time of an encrypted edit is its sender's own word, and it is kept.
func TestEditTimeOutOfRangeIsStillRead(t *testing.T) {
	for _, at := range []int64{1 << 62, -1 << 62} {
		a := authorAdapter(t)
		a.applyEncrypted(deliver("100", "2", "m", 1000, wordsOf("first")))
		edit := editOf("m", "corrected")
		edit.GetPayload().GetContent().GetEditMessage().TimestampMS = proto.Int64(at)
		a.applyEncrypted(deliver("100", "2", "x", 2000, edit))
		for when, s := range a.heldNowAndAfterRestart() {
			view, ok := s.messageByID(100, "m")
			if !ok || view.Text != "corrected" || view.EditedAt <= 0 || view.EditedAt > 253402300799999 {
				t.Errorf("%s: %d reads %q, edited at %d", when, at, view.Text, view.EditedAt)
			}
		}
	}
	// One an earlier helper kept as it came.
	a := authorAdapter(t)
	a.applyEncrypted(deliver("100", "2", "m", 1000, wordsOf("first")))
	a.chats.messages[100]["m"].editedAt = 1 << 62
	if view, _ := a.chats.messageByID(100, "m"); view.EditedAt > 253402300799999 {
		t.Errorf("a kept edit is at %d", view.EditedAt)
	}
}

func TestReplyTooLongIsAnswered(t *testing.T) {
	var out bytes.Buffer
	(&output{encoder: hostpipe.NewEncoder(&out)}).write(response{ID: 3, Result: strings.Repeat("x", hostpipe.Limit)})
	if got := out.String(); got != `{"id":3,"error":"reply_too_long"}`+"\n" {
		t.Fatalf("wrote %d bytes", len(got))
	}
}
