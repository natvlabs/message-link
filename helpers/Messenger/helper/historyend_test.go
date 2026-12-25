package main

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"os"
	"path/filepath"
	"strconv"
	"strings"
	"sync"
	"testing"
	"time"

	"go.mau.fi/mautrix-meta/pkg/messagix"
	"go.mau.fi/mautrix-meta/pkg/messagix/socket"
	"go.mau.fi/mautrix-meta/pkg/messagix/table"
)

// How the stand-in for Facebook answers one ask for older messages.
type historyAnswer int

const (
	overSocket  historyAnswer = iota // an empty acknowledgement, the rows over the socket a moment later
	inReply                          // the rows in the reply itself
	silence                          // an empty acknowledgement and nothing after it
	failed                           // the request fails
	failureRow                       // a reply that says the task failed
	droppedOnce                      // an empty acknowledgement, and the socket drops before anything follows
	cancelled                        // an empty acknowledgement, and the caller goes away
)

// Facebook's side of one conversation, for counting what it is asked. As the real one, it answers about twenty messages
// at a time, only for a message it can be named, and never the message named.
type fakeHistory struct {
	mu      sync.Mutex
	a       *adapter
	key     int64
	rows    []*table.LSUpsertMessage // oldest first
	answers []historyAnswer          // by ask; the last one goes on
	asks    []*socket.FetchMessagesTask
	cancel  context.CancelFunc
}

// A conversation of [total] messages a second apart, of which the helper holds the newest [held]. One in every [bare]
// has nothing to draw (0 for none).
func historyOf(t *testing.T, total, held, bare int, answers ...historyAnswer) *fakeHistory {
	t.Helper()
	a := newAdapter(silentOutput())
	t.Cleanup(a.stop)
	a.client = &messagix.Client{}
	a.chats.get(5).kind, a.chats.get(5).name = table.ONE_TO_ONE, "Synthetic"
	if len(answers) == 0 {
		answers = []historyAnswer{overSocket}
	}
	f := &fakeHistory{a: a, key: 5, answers: answers}
	for i := range total {
		text := "synthetic"
		if bare > 0 && i%bare == 0 {
			text = ""
		}
		f.rows = append(f.rows, &table.LSUpsertMessage{ThreadKey: 5, MessageId: fmt.Sprintf("m%04d", i), SenderId: 42, TimestampMs: historyTime(i), Text: text})
	}
	a.executeTasks = f.execute
	return f.holding(held)
}

// The helper holds the newest so many.
func (f *fakeHistory) holding(held int) *fakeHistory {
	if held > 0 {
		f.a.chats.apply(&table.LSTable{LSUpsertMessage: f.rows[len(f.rows)-held:]})
	}
	return f
}

func historyTime(i int) int64 { return int64(1_000_000 + i*1000) }

func (f *fakeHistory) execute(ctx context.Context, tasks ...socket.Task) (*table.LSTable, error) {
	ask, ok := tasks[0].(*socket.FetchMessagesTask)
	if !ok {
		return &table.LSTable{}, nil
	}
	f.mu.Lock()
	answer := f.answers[min(len(f.asks), len(f.answers)-1)]
	f.asks = append(f.asks, ask)
	page := &table.LSTable{}
	for i, row := range f.rows {
		if row.MessageId == ask.ReferenceMessageId {
			page.LSUpsertMessage = f.rows[max(0, i-20):i]
		}
	}
	f.mu.Unlock()
	switch answer {
	case failed:
		return nil, errors.New("synthetic failure")
	case failureRow:
		return &table.LSTable{LSHandleFailedTask: []*table.LSHandleFailedTask{{}}}, nil
	case droppedOnce:
		f.a.handle(ctx, &messagix.TransientDisconnectEvent{})
		return &table.LSTable{}, nil
	case cancelled:
		f.cancel()
		return &table.LSTable{}, nil
	case silence:
		return &table.LSTable{}, nil
	case inReply:
		return page, nil
	default:
		if len(page.LSUpsertMessage) > 0 {
			go func() {
				time.Sleep(20 * time.Millisecond)
				f.a.handle(context.Background(), page)
			}()
		}
		return &table.LSTable{}, nil
	}
}

func (f *fakeHistory) asked() int {
	f.mu.Lock()
	defer f.mu.Unlock()
	return len(f.asks)
}

// The page the server asks for, before a message's time (0 for the newest), and the code it was refused with.
func (f *fakeHistory) page(t *testing.T, before int64) (pageReply, string) {
	t.Helper()
	params := `{"chatId":"5","count":50}`
	if before != 0 {
		params = `{"chatId":"5","count":50,"before":"` + strconv.FormatInt(before, 10) + `"}`
	}
	result, code := f.a.call(request{Method: "ui.messagePage", Params: json.RawMessage(params)})
	if code != "" {
		return pageReply{}, code
	}
	line, err := json.Marshal(result)
	if err != nil {
		t.Fatal(err)
	}
	var reply pageReply
	if err := json.Unmarshal(line, &reply); err != nil {
		t.Fatal(err)
	}
	return reply, ""
}

// Reads a conversation back from a cursor, page after page, until the helper says there is nothing older or refuses, for
// at most so many pages. The rows it brought, and whether the last answer left more to read.
func (f *fakeHistory) scroll(t *testing.T, before int64, pages int) (rows int, more bool, code string) {
	t.Helper()
	for range pages {
		page, refused := f.page(t, before)
		if refused != "" {
			return rows, true, refused
		}
		rows += len(page.Messages)
		if !page.More {
			return rows, false, ""
		}
		before = page.Messages[0].At.UnixMilli()
	}
	return rows, true, ""
}

// Leaves some of the conversation with nothing to draw.
func (f *fakeHistory) bare(from, to int) *fakeHistory {
	for _, row := range f.rows[from:to] {
		row.Text = ""
	}
	return f
}

// The helper holds none of the conversation, but Facebook named its newest message.
func (f *fakeHistory) named() *fakeHistory {
	last := f.rows[len(f.rows)-1]
	f.a.chats.get(5).anchorAt, f.a.chats.get(5).anchorID = last.TimestampMs, last.MessageId
	return f
}

func (f *fakeHistory) encrypted() *fakeHistory {
	f.a.chats.get(5).kind = table.ENCRYPTED_OVER_WA_ONE_TO_ONE
	return f
}

// Scrolling up asks on until Facebook, asked from the oldest message there is, brings nothing. Anything else that ends a
// read early leaves the rest to be read, whatever the page's length. asks is what Facebook was asked in all, which no
// answer may push past four for a page.
func TestScrollingBackEndsOnlyWhereFacebookBringsNothing(t *testing.T) {
	t.Parallel()
	const pages = 12
	for _, c := range []struct {
		name string
		f    *fakeHistory
		from int // the message the scroll starts above
		rows int
		more bool
		code string
		asks int
	}{
		{"nothing older", historyOf(t, 60, 60, 0, silence), 0, 0, false, "", 1},
		{"240 older", historyOf(t, 300, 60, 0), 240, 240, false, "", 13},
		{"240 older in the replies", historyOf(t, 300, 60, 0, inReply), 240, 240, false, "", 13},
		{"half of them with nothing to draw", historyOf(t, 300, 60, 2), 240, 120, false, "", 13},
		{"the nearest 60 with nothing to draw", historyOf(t, 300, 60, 0).bare(180, 240), 240, 180, false, "", 13},
		{"the request fails", historyOf(t, 300, 60, 0, failed), 240, 0, true, "history_failed", 1},
		{"a later request fails", historyOf(t, 300, 60, 0, overSocket, failed), 240, 20, true, "history_failed", 3},
		{"Facebook says the task failed", historyOf(t, 300, 60, 0, failureRow), 240, 0, true, "history_failed", 1},
		{"a later task failed", historyOf(t, 300, 60, 0, overSocket, failureRow), 240, 20, true, "history_failed", 3},
		{"the socket drops, then answers", historyOf(t, 300, 60, 0, overSocket, droppedOnce, overSocket), 240, 240, false, "", 14},
		{"the message at the cursor is not held", historyOf(t, 300, 60, 0), 200, 200, false, "", 13},
		{"nothing held or named", historyOf(t, 300, 0, 0), 200, 0, true, "history_failed", 0},
		{"encrypted", historyOf(t, 300, 60, 0).encrypted(), 240, 0, false, "", 0},
	} {
		t.Run(c.name, func(t *testing.T) {
			t.Parallel()
			rows, more, code := c.f.scroll(t, historyTime(c.from), pages)
			if rows != c.rows || more != c.more || code != c.code || c.f.asked() != c.asks {
				t.Fatalf("%d rows, more=%v, %q after %d asks; want %d, %v, %q after %d", rows, more, code, c.f.asked(), c.rows, c.more, c.code, c.asks)
			}
			for _, ask := range c.f.asks {
				if ask.ReferenceMessageId == "" {
					t.Fatal("asked by a bare time, which Facebook ignores")
				}
			}
		})
	}
}

// A page that failed is asked for once each time it is read, and goes on where it stopped once Facebook answers.
func TestAPageThatFailedIsReadAgain(t *testing.T) {
	t.Parallel()
	f := historyOf(t, 300, 60, 0, droppedOnce, failureRow, failed, overSocket)
	for read := 1; read <= 3; read++ {
		if _, code := f.page(t, historyTime(240)); code != "history_failed" || f.asked() != read {
			t.Fatalf("read %d: %q after %d asks", read, code, f.asked())
		}
	}
	if page, code := f.page(t, historyTime(240)); code != "" || len(page.Messages) != 50 || !page.More || f.asked() != 6 {
		t.Fatalf("%d messages, more=%v, %q after %d asks", len(page.Messages), page.More, code, f.asked())
	}
}

// A page that found only messages with nothing to draw has nothing the app could go on from. It is refused, never called
// the start, and the next read goes on from where it stopped.
func TestAPageWithNothingToDrawIsNotTheStart(t *testing.T) {
	t.Parallel()
	f := historyOf(t, 300, 60, 0).bare(140, 240)
	if _, code := f.page(t, historyTime(240)); code != "history_failed" || f.asked() != 4 {
		t.Fatalf("%q after %d asks", code, f.asked())
	}
	if page, code := f.page(t, historyTime(240)); code != "" || len(page.Messages) != 20 || !page.More || f.asked() != 6 {
		t.Fatalf("%d messages, more=%v, %q after %d asks", len(page.Messages), page.More, code, f.asked())
	}
}

func TestTheNewestPageSaysWhetherMoreLiesBefore(t *testing.T) {
	t.Parallel()
	const reads = 6
	for _, c := range []struct {
		name string
		f    *fakeHistory
		rows int
		more bool
		asks int
	}{
		{"one of 300 held", historyOf(t, 300, 1, 0), 50, true, 3},
		{"all 30 held", historyOf(t, 30, 30, 0, silence), 30, false, 1},
		{"none held, one named", historyOf(t, 300, 0, 0).named(), 40, true, 2},
		{"nothing held or named", historyOf(t, 300, 0, 0), 0, false, 0},
		{"the socket drops", historyOf(t, 300, 30, 0, droppedOnce), 30, true, 1},
		{"Facebook says the task failed", historyOf(t, 300, 30, 0, failureRow), 30, true, 1},
		{"encrypted", historyOf(t, 30, 30, 0).encrypted(), 30, false, 0},
		{"10 of 60 held can be drawn", historyOf(t, 300, 0, 0).bare(240, 290).holding(60), 10, true, 0},
	} {
		t.Run(c.name, func(t *testing.T) {
			t.Parallel()
			for range reads {
				page, code := c.f.page(t, 0)
				if code != "" || len(page.Messages) != c.rows || page.More != c.more || c.f.asked() != c.asks {
					t.Fatalf("%d messages, more=%v, %q after %d asks; want %d, %v after %d", len(page.Messages), page.More, code, c.f.asked(), c.rows, c.more, c.asks)
				}
			}
		})
	}
}

// Silence is only as good as the message it was asked from: one older than that turning up, by whatever way, means
// there may be more before it.
func TestAnOlderMessageUndoesTheEnd(t *testing.T) {
	t.Parallel()
	f := historyOf(t, 300, 60, 0, silence, overSocket)
	if page, code := f.page(t, historyTime(240)); code != "" || page.More {
		t.Fatalf("more=%v, %q where Facebook brought nothing", page.More, code)
	}
	f.a.handle(context.Background(), &table.LSTable{LSUpsertMessage: f.rows[200:201]})
	if page, code := f.page(t, historyTime(240)); code != "" || len(page.Messages) != 50 || !page.More || f.asked() != 4 {
		t.Fatalf("%d messages, more=%v, %q after %d asks", len(page.Messages), page.More, code, f.asked())
	}
}

// The background walk finishes a conversation only where Facebook brought nothing, and never asks about it again, in
// this run or a later one. One cut short is walked on next time. starts are of the helper; asks are in all of them.
func TestTheWalkFinishesOnlyWhereFacebookBringsNothing(t *testing.T) {
	t.Parallel()
	const starts = 3
	for _, c := range []struct {
		name     string
		f        *fakeHistory
		held     int
		finished bool
		asks     int
	}{
		{"nothing older", historyOf(t, 20, 20, 0, silence), 20, true, 1},
		{"100 older", historyOf(t, 120, 20, 0), 120, true, 6},
		{"100 older in the replies", historyOf(t, 120, 20, 0, inReply), 120, true, 6},
		{"100 older with nothing to draw", historyOf(t, 120, 20, 1), 120, true, 6},
		{"more than it goes back for", historyOf(t, 1020, 20, 0, inReply), 500, false, 24},
		{"none held, one named", historyOf(t, 300, 0, 0, inReply).named(), 299, true, 16},
		{"nothing held or named", historyOf(t, 300, 0, 0), 0, false, 0},
		{"the request fails", historyOf(t, 300, 20, 0, failed), 20, false, 3},
		{"a later request fails", historyOf(t, 300, 20, 0, overSocket, failed), 40, false, 5},
		{"Facebook says the task failed", historyOf(t, 300, 20, 0, failureRow), 20, false, 3},
		{"the socket drops, then answers", historyOf(t, 120, 20, 0, droppedOnce, overSocket), 120, true, 7},
	} {
		t.Run(c.name, func(t *testing.T) {
			t.Parallel()
			ctx := context.Background()
			kept, err := openMessageStore(ctx, t.TempDir()+"/messages.db")
			if err != nil {
				t.Fatal(err)
			}
			defer kept.db.Close()
			c.f.a.kept = kept
			for range starts {
				c.f.a.archive(ctx, func(context.Context, time.Duration) bool { return true })
			}
			if held := c.f.a.chats.messageCount(5); held != c.held || kept.complete(ctx, 5) != c.finished || c.f.asked() != c.asks {
				t.Fatalf("%d held, finished=%v after %d asks; want %d, %v after %d", held, kept.complete(ctx, 5), c.f.asked(), c.held, c.finished, c.asks)
			}
		})
	}
}

// A conversation today's version finished with stays finished: it costs no ask, whatever is held of it.
func TestAConversationWalkedBeforeIsNotAskedAbout(t *testing.T) {
	t.Parallel()
	ctx := context.Background()
	kept, err := openMessageStore(ctx, t.TempDir()+"/messages.db")
	if err != nil {
		t.Fatal(err)
	}
	defer kept.db.Close()
	f := historyOf(t, 300, 20, 0)
	f.a.kept = kept
	kept.markComplete(ctx, 5)
	f.a.archive(ctx, func(context.Context, time.Duration) bool { return true })
	if f.asked() != 0 {
		t.Fatalf("%d asks", f.asked())
	}
}

// The app may have taken a conversation for read to its start, so it is told of what the walk brought before that, as
// history and not as news. Rows in a reply are announced by nothing else.
func TestTheWalkAnnouncesWhatItBrought(t *testing.T) {
	t.Parallel()
	var written strings.Builder
	f := historyOf(t, 120, 20, 0, inReply)
	f.a.out = &output{encoder: json.NewEncoder(&written)}
	f.a.archiveOne(context.Background(), 5, func(context.Context, time.Duration) bool { return true })
	if !strings.Contains(written.String(), `"messages":{"5":["m0000"]}`) || !strings.Contains(written.String(), `"history":{"5":["m0000"]}`) {
		t.Fatalf("written: %q", written.String())
	}
}

// What Facebook says of the stretch of messages it answered with is written down by the conversation's one-way tag and
// flags alone.
func TestRangesAreLoggedWithoutIdsOrTimes(t *testing.T) {
	path := filepath.Join(t.TempDir(), "helper.log")
	file, err := os.Create(path)
	if err != nil {
		t.Fatal(err)
	}
	diagnostics.mu.Lock()
	previous, previousWritten := diagnostics.file, diagnostics.written
	diagnostics.file, diagnostics.written = file, 0
	diagnostics.mu.Unlock()
	defer func() {
		diagnostics.mu.Lock()
		diagnostics.file, diagnostics.written = previous, previousWritten
		diagnostics.mu.Unlock()
		file.Close()
	}()
	a := newAdapter(silentOutput())
	defer a.stop()
	a.chats.apply(&table.LSTable{LSUpsertMessage: []*table.LSUpsertMessage{{ThreadKey: 700700700, MessageId: "synthetic-id", SenderId: 42, TimestampMs: 1_900_000, Text: "synthetic"}}})
	a.logRanges("socket", &table.LSTable{
		LSUpsertMessage: []*table.LSUpsertMessage{{ThreadKey: 700700700, MessageId: "synthetic-id", TimestampMs: 1_900_000}},
		LSInsertNewMessageRange: []*table.LSInsertNewMessageRange{{ThreadKey: 700700700, MinMessageId: "synthetic-id", MinTimestampMs: 1_900_000,
			MaxTimestampMs: 1_900_000, HasMoreBefore: true, Unrecognized: map[int]any{8: "synthetic-value"}}},
		LSUpdateExistingMessageRange: []*table.LSUpdateExistingMessageRange{{ThreadKey: 700700700, TimestampMS: 1_800_000, UnknownBool3: true}},
	})
	data, err := os.ReadFile(path)
	if err != nil {
		t.Fatal(err)
	}
	for _, private := range []string{"700700700", "synthetic", "1900000", "1800000"} {
		if strings.Contains(string(data), private) {
			t.Fatalf("the log holds %q: %s", private, data)
		}
	}
	for _, said := range []string{
		"row=insert moreBefore=true moreAfter=false unread7=false unread8=true atOldest=true messages=1",
		"row=update flag2=false flag3=true atOldest=false messages=1",
	} {
		if !strings.Contains(string(data), said) {
			t.Fatalf("the log lacks %q: %s", said, data)
		}
	}
}
