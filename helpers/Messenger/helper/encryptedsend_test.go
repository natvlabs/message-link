package main

import (
	"bytes"
	"context"
	"encoding/json"
	"errors"
	"slices"
	"testing"
	"time"

	"go.mau.fi/mautrix-meta/pkg/messagix"
	"go.mau.fi/mautrix-meta/pkg/messagix/socket"
	"go.mau.fi/mautrix-meta/pkg/messagix/table"
	"go.mau.fi/whatsmeow"
	armadillo "go.mau.fi/whatsmeow/proto"
	"go.mau.fi/whatsmeow/proto/waMsgApplication"
	waTypes "go.mau.fi/whatsmeow/types"
)

// The encrypted connection, stood in for: up, and taking every file and message unless told otherwise. sending and
// uploading are given which send or upload this is, from 1.
type syntheticLine struct {
	sending, uploading func(int) error
	sends, uploads     int
	ids                []string // Of the messages it took, in order.
}

func (l *syntheticLine) IsConnected() bool { return true }
func (l *syntheticLine) IsLoggedIn() bool  { return true }
func (l *syntheticLine) Connect() error    { return nil }
func (l *syntheticLine) Disconnect()       {}

func (l *syntheticLine) Upload(context.Context, []byte, whatsmeow.MediaType) (whatsmeow.UploadResponse, error) {
	l.uploads++
	if l.uploading != nil {
		return whatsmeow.UploadResponse{}, l.uploading(l.uploads)
	}
	return whatsmeow.UploadResponse{}, nil
}

func (l *syntheticLine) SendFBMessage(_ context.Context, _ waTypes.JID, _ armadillo.RealMessageApplicationSub,
	_ *waMsgApplication.MessageApplication_Metadata, extra ...whatsmeow.SendRequestExtra) (whatsmeow.SendResponse, error) {
	l.sends++
	if l.sending != nil {
		if err := l.sending(l.sends); err != nil {
			return whatsmeow.SendResponse{}, err
		}
	}
	l.ids = append(l.ids, string(extra[0].ID))
	return whatsmeow.SendResponse{Timestamp: time.UnixMilli(5000 + int64(l.sends))}, nil
}

// An encrypted chat, 7, with one message of somebody else's (at 1000) not read yet and one of this account's. reads gets
// each read Facebook is told of.
type encryptedRig struct {
	a     *adapter
	line  *syntheticLine
	wire  *bytes.Buffer
	reads chan *socket.ThreadMarkReadTask
}

func newEncryptedRig(t *testing.T) *encryptedRig {
	t.Helper()
	a, wire := identityAdapter(t)
	rig := &encryptedRig{a: a, line: &syntheticLine{}, wire: wire, reads: make(chan *socket.ThreadMarkReadTask, 4)}
	a.client = &messagix.Client{}
	a.crypto.line = rig.line
	a.executeTasks = func(_ context.Context, tasks ...socket.Task) (*table.LSTable, error) {
		rig.reads <- tasks[0].(*socket.ThreadMarkReadTask)
		return &table.LSTable{}, nil
	}
	a.chats.encryptedIdentity(7, 555, waTypes.MessengerServer)
	a.chats.hybrid[555] = 7
	a.chats.addEncrypted(7, "mine", 1, "earlier", "", 900)
	a.chats.addEncrypted(7, "waiting", 555, "hello", "", 1000)
	a.chats.get(7).readAt = 500
	return rig
}

func (rig *encryptedRig) send(t *testing.T, name, extra string) (map[string]any, string) {
	t.Helper()
	stage := func(method, params string) {
		if _, code := call(rig.a, method, params); code != "" {
			t.Fatalf("%s answered %s", method, code)
		}
	}
	var result any
	var code string
	switch name {
	case "text":
		result, code = call(rig.a, "ui.sendText", `{"chatId":"7","text":"reply"`+extra+`}`)
	case "file":
		stage("ui.mediaStage", `{"offset":0,"data":"aGVsbG8="}`)
		result, code = call(rig.a, "ui.sendMedia", `{"chatId":"7","name":"x.jpg","mime":"image/jpeg"`+extra+`}`)
	case "photo set":
		stage("ui.mediaBatchStage", `{"index":0,"offset":0,"reset":true,"data":"aGVsbG8="}`)
		stage("ui.mediaBatchStage", `{"index":1,"offset":0,"data":"aGVsbG8="}`)
		stage("ui.mediaBatchStage", `{"index":2,"offset":0,"data":"aGVsbG8="}`)
		result, code = call(rig.a, "ui.sendMediaBatch", `{"chatId":"7","files":[{"name":"x.jpg","mime":"image/jpeg"},{"name":"y.jpg","mime":"image/jpeg"},{"name":"z.jpg","mime":"image/jpeg"}]`+extra+`}`)
	case "edit":
		result, code = call(rig.a, "ui.editMessage", `{"chatId":"7","messageId":"mine","text":"corrected"}`)
	case "unsend":
		result, code = call(rig.a, "ui.deleteMessage", `{"chatId":"7","messageId":"mine","everyone":true}`)
	case "reaction":
		result, code = call(rig.a, "ui.react", `{"chatId":"7","messageId":"waiting","key":"👍"}`)
	}
	answer, _ := result.(map[string]any)
	return answer, code
}

// The messages of chat 7 the app was told to read, in order.
func (rig *encryptedRig) announced(t *testing.T) []string {
	t.Helper()
	var ids []string
	for decoder := json.NewDecoder(bytes.NewReader(rig.wire.Bytes())); decoder.More(); {
		var event struct {
			Event  string
			Result struct{ Messages map[string][]string }
		}
		if err := decoder.Decode(&event); err != nil {
			t.Fatal(err)
		}
		if event.Event == "changed" {
			ids = append(ids, event.Result.Messages["7"]...)
		}
	}
	return ids
}

var errSynthetic = errors.New("synthetic")

// An encrypted chat's send tells Facebook the chat was read only when the app says so, whatever is sent.
func TestEachEncryptedSendPassesOnWhatTheAppSaysOfReading(t *testing.T) {
	for _, name := range []string{"text", "file", "photo set"} {
		for _, extra := range []string{"", `,"marksRead":false`, `,"marksRead":true`} {
			t.Run(name+extra, func(t *testing.T) {
				rig := newEncryptedRig(t)
				if _, code := rig.send(t, name, extra); code != "" {
					t.Fatalf("answered %s", code)
				}
				if extra != `,"marksRead":true` {
					select {
					case task := <-rig.reads:
						t.Fatalf("the send told Facebook the chat was read through %d", task.LastReadWatermarkTs)
					case <-time.After(50 * time.Millisecond):
					}
					return
				}
				select {
				case task := <-rig.reads:
					if want := int64(5000 + rig.line.sends); task.ThreadId != 7 || task.SyncGroup != 95 || task.LastReadWatermarkTs != want {
						t.Fatalf("the send's read was %+v, want through %d", task, want)
					}
				case <-time.After(5 * time.Second):
					t.Fatal("the send told Facebook nothing was read")
				}
			})
		}
	}
}

// Nothing is submitted before the upload is done, so a file whose upload failed was not sent.
func TestAnEncryptedFileWhoseUploadFailedWasNotSent(t *testing.T) {
	for _, name := range []string{"file", "photo set"} {
		t.Run(name, func(t *testing.T) {
			rig := newEncryptedRig(t)
			rig.line.uploading = func(int) error { return errSynthetic }
			if _, code := rig.send(t, name, ""); code != "upload_failed" {
				t.Fatalf("answered %q", code)
			}
			if rig.line.uploads != 1 || rig.line.sends != 0 || len(rig.announced(t)) != 0 {
				t.Fatalf("%d uploads, %d sends, announced %v", rig.line.uploads, rig.line.sends, rig.announced(t))
			}
		})
	}
}

// A chat Facebook has not named an address for yet: nothing can be submitted, and the answer says so.
func TestNothingGoesToAnEncryptedChatWithNoAddress(t *testing.T) {
	for _, name := range []string{"text", "file", "photo set", "edit", "unsend", "reaction"} {
		t.Run(name, func(t *testing.T) {
			rig := newEncryptedRig(t)
			delete(rig.a.chats.hybrid, 555)
			if _, code := rig.send(t, name, ""); code != "chat_unavailable" {
				t.Fatalf("answered %q", code)
			}
			if rig.line.uploads != 0 || rig.line.sends != 0 {
				t.Fatalf("%d uploads, %d sends", rig.line.uploads, rig.line.sends)
			}
		})
	}
}

// Once a message is handed over, a failure says nothing about whether it went. It is never handed over again.
func TestAnEncryptedSendThatFailedOnItsWayIsUnknown(t *testing.T) {
	for name, want := range map[string]string{"text": "send_failed", "file": "send_failed", "photo set": "send_failed",
		"edit": "edit_failed", "unsend": "delete_failed", "reaction": "react_failed"} {
		t.Run(name, func(t *testing.T) {
			rig := newEncryptedRig(t)
			rig.line.sending = func(int) error { return errSynthetic }
			if _, code := rig.send(t, name, `,"marksRead":true`); code != want {
				t.Fatalf("answered %q, want %q", code, want)
			}
			if rig.line.sends != 1 || len(rig.announced(t)) != 0 {
				t.Fatalf("%d sends, announced %v", rig.line.sends, rig.announced(t))
			}
		})
	}
}

// A photo set that stops partway is unknown as a whole, and the photos that went show in the conversation at once.
func TestTheSentPhotosOfAStoppedSetAreAnnounced(t *testing.T) {
	for _, private := range []bool{false, true} {
		rig := newEncryptedRig(t)
		rig.line.sending = func(send int) error {
			if send == 3 {
				return errSynthetic
			}
			return nil
		}
		extra := `,"marksRead":true`
		if private {
			extra = `,"marksRead":false`
		}
		result, code := rig.send(t, "photo set", extra)
		if code != "" || result["outcome"] != "unknown" {
			t.Fatalf("answered %v %q", result, code)
		}
		if ids, _ := result["ids"].([]string); len(ids) != 2 || !slices.Equal(ids, rig.line.ids) || !slices.Equal(rig.announced(t), ids) {
			t.Fatalf("answered %v and announced %v, sent %v", result["ids"], rig.announced(t), rig.line.ids)
		}
		if rig.line.sends != 3 {
			t.Fatalf("%d sends", rig.line.sends)
		}
		for _, id := range rig.line.ids {
			if !rig.a.chats.holdsMessage(7, id) {
				t.Fatalf("%s is not in the conversation", id)
			}
		}
		// The photos that went are a reply, so they read the chat as a whole set does.
		select {
		case task := <-rig.reads:
			if private || task.LastReadWatermarkTs != 5002 {
				t.Fatalf("private=%v read through %d", private, task.LastReadWatermarkTs)
			}
		case <-time.After(300 * time.Millisecond):
			if !private {
				t.Fatal("the photos that went told Facebook nothing was read")
			}
		}
	}
}
