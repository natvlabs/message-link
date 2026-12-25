package main

import (
	"context"
	"encoding/json"
	"io"
	"net/http"
	"strings"
	"testing"
	"time"

	"github.com/rs/zerolog"
	"go.mau.fi/mautrix-meta/pkg/messagix"
	"go.mau.fi/mautrix-meta/pkg/messagix/cookies"
	"go.mau.fi/mautrix-meta/pkg/messagix/socket"
	"go.mau.fi/mautrix-meta/pkg/messagix/table"
	"go.mau.fi/mautrix-meta/pkg/messagix/types"
)

// What a send tells Facebook was read. The helper is signed in as 1 and holds an ordinary chat, 7, whose one message (at
// 1000) is not read yet. Facebook is stood in for: it takes an upload and gives each send an id.
type sendRig struct {
	a     *adapter
	reads []*socket.ThreadMarkReadTask
	// Runs while a file is on its way up.
	uploading func()
}

func newSendRig(t *testing.T) *sendRig {
	t.Helper()
	rig := &sendRig{a: newAdapter(silentOutput())}
	t.Cleanup(rig.a.stop)
	rig.a.client = messagix.NewClient(&cookies.Cookies{Platform: types.Facebook}, zerolog.Nop(), &messagix.Config{})
	rig.a.client.GetHTTP().HTTP = &http.Client{Transport: mediaTestTransport(func(r *http.Request) (*http.Response, error) {
		if rig.uploading != nil {
			rig.uploading()
		}
		return &http.Response{StatusCode: http.StatusOK, Header: http.Header{}, Request: r,
			Body: io.NopCloser(strings.NewReader(`{"payload":{"metadata":[{"image_id":101}]}}`))}, nil
	})}
	rig.a.executeTasks = func(_ context.Context, tasks ...socket.Task) (*table.LSTable, error) {
		tbl := &table.LSTable{}
		for _, task := range tasks {
			switch task := task.(type) {
			case *socket.ThreadMarkReadTask:
				rig.reads = append(rig.reads, task)
			case *socket.SendMessageTask:
				tbl.LSReplaceOptimsiticMessage = append(tbl.LSReplaceOptimsiticMessage,
					&table.LSReplaceOptimsiticMessage{OfflineThreadingId: jsonNumber(task.Otid), MessageId: "mid.sent"})
			}
		}
		return tbl, nil
	}
	rig.a.chats.setSelf(1)
	current := rig.a.chats.get(7)
	current.kind, current.readAt = table.ONE_TO_ONE, 500
	rig.a.chats.addKept(7, "waiting", 2, "hello", "", 1000, false)
	return rig
}

func jsonNumber(value int64) string {
	raw, _ := json.Marshal(value)
	return string(raw)
}

// The three ways an ordinary chat is sent to, as the app asks for them. extra is added to the send's own parameters.
var ordinarySends = map[string]func(t *testing.T, a *adapter, extra string){
	"text": func(t *testing.T, a *adapter, extra string) {
		sendWith(t, a, "ui.sendText", `{"chatId":"7","text":"reply"`+extra+`}`)
	},
	"file": func(t *testing.T, a *adapter, extra string) {
		sendWith(t, a, "ui.mediaStage", `{"offset":0,"data":"aGVsbG8="}`)
		sendWith(t, a, "ui.sendMedia", `{"chatId":"7","name":"x.jpg","mime":"image/jpeg"`+extra+`}`)
	},
	"photo set": func(t *testing.T, a *adapter, extra string) {
		sendWith(t, a, "ui.mediaBatchStage", `{"index":0,"offset":0,"reset":true,"data":"aGVsbG8="}`)
		sendWith(t, a, "ui.mediaBatchStage", `{"index":1,"offset":0,"data":"aGVsbG8="}`)
		sendWith(t, a, "ui.sendMediaBatch", `{"chatId":"7","files":[{"name":"x.jpg","mime":"image/jpeg"},{"name":"y.jpg","mime":"image/jpeg"}]`+extra+`}`)
	},
}

func sendWith(t *testing.T, a *adapter, method, params string) {
	t.Helper()
	if _, code := a.callContext(t.Context(), request{ID: 1, Method: method, Params: json.RawMessage(params)}); code != "" {
		t.Fatalf("%s answered %s", method, code)
	}
}

func TestSendTellsNothingReadUnlessTheAppSaysSo(t *testing.T) {
	for name, send := range ordinarySends {
		for _, extra := range []string{"", `,"marksRead":false`} {
			t.Run(name+extra, func(t *testing.T) {
				rig := newSendRig(t)
				send(t, rig.a, extra)
				if len(rig.reads) != 0 {
					t.Fatalf("the send told Facebook the chat was read through %d", rig.reads[0].LastReadWatermarkTs)
				}
				if at := rig.a.chats.get(7).readAt; at != 500 {
					t.Fatalf("this copy moved its read position to %d", at)
				}
				// Answered, so the list doesn't call it unread.
				if chat, _ := rig.a.chats.chatByKey(7); chat.Unread || !chat.PreviewOutgoing {
					t.Fatal("the answered chat is listed as unread")
				}
			})
		}
	}
}

func TestSendReadsTheChatWhenTheAppSaysSo(t *testing.T) {
	for name, send := range ordinarySends {
		t.Run(name, func(t *testing.T) {
			rig := newSendRig(t)
			before := time.Now().UnixMilli()
			send(t, rig.a, `,"marksRead":true`)
			if len(rig.reads) != 1 || rig.reads[0].ThreadId != 7 || rig.reads[0].SyncGroup != 1 || rig.reads[0].LastReadWatermarkTs < before {
				t.Fatalf("the send's read was %+v", rig.reads)
			}
			if current := rig.a.chats.get(7); current.readAt < current.lastActivity {
				t.Fatalf("this copy is read through %d with activity at %d", current.readAt, current.lastActivity)
			}
		})
	}
}

// A file can take a while to go up. What arrives meanwhile came after the person sent it.
func TestSendDoesNotReadWhatArrivedWhileItWasGoing(t *testing.T) {
	for _, name := range []string{"file", "photo set"} {
		t.Run(name, func(t *testing.T) {
			rig := newSendRig(t)
			rig.uploading = func() { rig.a.chats.addKept(7, "newer", 2, "wait", "", time.Now().UnixMilli(), false) }
			ordinarySends[name](t, rig.a, `,"marksRead":true`)
			if len(rig.reads) != 1 || rig.reads[0].LastReadWatermarkTs != 1000 {
				t.Fatalf("the send's read was %+v, want through 1000", rig.reads)
			}
			if at := rig.a.chats.get(7).readAt; at != 1000 {
				t.Fatalf("this copy is read through %d, want 1000", at)
			}
		})
	}
}

// An encrypted send's read follows it, in the encrypted chats' own sync group.
func TestEncryptedSendReadsOnlyWhenTheAppSaysSo(t *testing.T) {
	const sent = 5000
	for name, c := range map[string]struct {
		marksRead bool
		arrived   int64 // Somebody else's message, after the send was asked for.
		readAt    int64
		want      int64
	}{
		"not said":                           {readAt: 500},
		"said":                               {marksRead: true, readAt: 500, want: sent},
		"said, a message before it went":     {marksRead: true, readAt: 500, arrived: sent - 1, want: 1000},
		"said, a message after it went":      {marksRead: true, readAt: 500, arrived: sent + 1, want: sent},
		"said, read already, a message came": {marksRead: true, readAt: 1000, arrived: sent - 1},
	} {
		t.Run(name, func(t *testing.T) {
			a := newAdapter(silentOutput())
			defer a.stop()
			a.client = &messagix.Client{}
			told := make(chan *socket.ThreadMarkReadTask, 1)
			a.executeTasks = func(_ context.Context, tasks ...socket.Task) (*table.LSTable, error) {
				told <- tasks[0].(*socket.ThreadMarkReadTask)
				return &table.LSTable{}, nil
			}
			a.chats.setSelf(1)
			a.chats.addEncrypted(7, "waiting", 2, "hello", "", 1000)
			current := a.chats.get(7)
			current.kind, current.readAt = table.ENCRYPTED_OVER_WA_ONE_TO_ONE, c.readAt
			read := a.chats.readForSend(7, c.marksRead)
			if c.arrived != 0 {
				a.chats.addEncrypted(7, "newer", 2, "wait", "", c.arrived)
			}
			a.chats.addEncrypted(7, "reply", 1, "reply", "", sent)
			a.readAfterSend(7, read, sent)
			if c.want == 0 {
				select {
				case task := <-told:
					t.Fatalf("the send told Facebook the chat was read through %d", task.LastReadWatermarkTs)
				case <-time.After(50 * time.Millisecond):
				}
			} else if task := <-told; task.LastReadWatermarkTs != c.want || task.SyncGroup != 95 {
				t.Fatalf("the send read through %d in group %d, want %d in 95", task.LastReadWatermarkTs, task.SyncGroup, c.want)
			}
			if at := a.chats.get(7).readAt; at != c.readAt {
				t.Fatalf("this copy moved its read position to %d", at)
			}
		})
	}
}

// The message names an upload Facebook took, so a file whose upload failed was not sent.
func TestAFileWhoseUploadFailedWasNotSent(t *testing.T) {
	for _, tc := range []struct{ name, method, params string }{
		{"file", "ui.sendMedia", `{"chatId":"7","name":"x.jpg","mime":"image/jpeg"}`},
		{"photo set", "ui.sendMediaBatch", `{"chatId":"7","files":[{"name":"x.jpg","mime":"image/jpeg"},{"name":"y.jpg","mime":"image/jpeg"}]}`},
	} {
		t.Run(tc.name, func(t *testing.T) {
			rig := newSendRig(t)
			rig.a.client.GetHTTP().HTTP = &http.Client{Transport: mediaTestTransport(func(r *http.Request) (*http.Response, error) {
				return &http.Response{StatusCode: http.StatusForbidden, Header: http.Header{}, Request: r, Body: io.NopCloser(strings.NewReader(""))}, nil
			})}
			rig.a.executeTasks = func(context.Context, ...socket.Task) (*table.LSTable, error) {
				t.Error("something was submitted")
				return &table.LSTable{}, nil
			}
			rig.a.upload, rig.a.batchUploads = []byte("synthetic"), [][]byte{[]byte("synthetic"), []byte("synthetic")}
			if _, code := call(rig.a, tc.method, tc.params); code != "upload_failed" {
				t.Fatalf("answered %q", code)
			}
		})
	}
}
