package hostpipe

import (
	"bytes"
	"encoding/json"
	"errors"
	"strings"
	"testing"
	"time"
)

type reply struct {
	ID     int    `json:"id,omitempty"`
	Event  string `json:"event,omitempty"`
	Result any    `json:"result,omitempty"`
}

func TestReplyTooLongForTheHostIsAnsweredWithACode(t *testing.T) {
	var out bytes.Buffer
	encoder := NewEncoder(&out)
	for _, r := range []reply{
		{ID: 41, Result: strings.Repeat("<", Limit/6)},
		{Event: "message", Result: strings.Repeat("x", Limit)}, // Nobody waits for an event.
		{ID: 42, Result: "after"},
	} {
		if err := Send(encoder, r.ID, r); err != nil {
			t.Fatal(err)
		}
	}
	if got, want := out.String(), `{"id":41,"error":"reply_too_long"}`+"\n"+`{"id":42,"result":"after"}`+"\n"; got != want {
		t.Fatalf("wrote %d bytes, want %q", len(got), want)
	}
}

// The longest line the app reads is one it is still given.
func TestReplyOfExactlyTheLimitIsWritten(t *testing.T) {
	var out bytes.Buffer
	empty := len(`{"id":1,"result":""}` + "\n")
	r := reply{ID: 1, Result: strings.Repeat("x", Limit-empty)}
	if err := Send(NewEncoder(&out), 1, r); err != nil || out.Len() != Limit {
		t.Fatalf("wrote %d of %d: %v", out.Len(), Limit, err)
	}
}

func TestReplyThatCannotBeEncodedFailsThatRequestAlone(t *testing.T) {
	var out bytes.Buffer
	encoder := NewEncoder(&out)
	never := time.UnixMicro(1 << 62)
	for _, r := range []reply{{ID: 7, Result: never}, {Event: "message", Result: never}, {ID: 8, Result: "after"}} {
		if err := Send(encoder, r.ID, r); err != nil {
			t.Fatalf("a reply that can't be encoded reads as a broken pipe: %v", err)
		}
	}
	if got, want := out.String(), `{"id":7,"error":"internal_error"}`+"\n"+`{"id":8,"result":"after"}`+"\n"; got != want {
		t.Fatalf("got %q want %q", got, want)
	}
}

type broken struct{}

func (broken) Write([]byte) (int, error) { return 0, errors.New("the pipe is gone") }

func TestBrokenPipeIsReported(t *testing.T) {
	if Send(NewEncoder(broken{}), 1, reply{ID: 1}) == nil {
		t.Fatal("a failed write must be reported")
	}
}

func TestTextIsCutAtACharacterAndSaysSo(t *testing.T) {
	whole := strings.Repeat("é", maxText)
	if Text(whole) != whole {
		t.Fatal("a text within the limit must stay whole")
	}
	if got := Text(whole + "é"); got != whole+cutMark {
		t.Fatalf("cut to %d bytes", len(got))
	}
}

func TestSqueezeKeepsEveryItemAndLeavesShortTextsAlone(t *testing.T) {
	type item struct{ Text string }
	items := make([]item, 80)
	for i := range items {
		items[i].Text = Text(strings.Repeat("<", maxText))
	}
	items[3].Text = "short"
	Squeeze(items, func(i *item) []*string { return []*string{&i.Text} })
	if size := Size(items); size > Room || size < Room/4 {
		t.Fatalf("squeezed to %d of %d", size, Room)
	}
	if len(items) != 80 || items[3].Text != "short" || !strings.HasPrefix(items[0].Text, "<") || !strings.HasSuffix(items[0].Text, cutMark) {
		t.Fatal("squeezing must shorten the long texts only, and mark them")
	}
	small := []item{{"one"}}
	Squeeze(small, func(i *item) []*string { t.Fatal("a page that fits is left alone"); return nil })
}

func TestTimeIsAlwaysOneJSONCanHold(t *testing.T) {
	ordinary := time.Date(2026, 1, 2, 3, 4, 5, 6000, time.UTC)
	if !Time(ordinary).Equal(ordinary) {
		t.Fatal("an ordinary time must stay as it is")
	}
	for _, micros := range []int64{-1 << 63, -1, 1 << 62, 1<<63 - 1} {
		if _, err := json.Marshal(Time(time.UnixMicro(micros))); err != nil {
			t.Fatal(err)
		}
	}
	if !Time(time.UnixMicro(1<<62)).After(ordinary) || !Time(time.UnixMicro(-1)).Before(ordinary) {
		t.Fatal("a time out of range must keep its side")
	}
}
