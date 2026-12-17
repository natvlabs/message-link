package main

import (
	"context"
	"database/sql"
	"encoding/json"
	"errors"
	"io"
	"os"
	"path/filepath"
	"strings"
	"sync/atomic"
	"testing"
	"time"

	"github.com/rs/zerolog"
	"go.mau.fi/mautrix-meta/pkg/messagix"
	"go.mau.fi/mautrix-meta/pkg/messagix/cookies"
	"go.mau.fi/mautrix-meta/pkg/messagix/socket"
	"go.mau.fi/mautrix-meta/pkg/messagix/table"
	"go.mau.fi/mautrix-meta/pkg/messagix/types"
)

// The panics here are Go's own, never a nil dereference. Windows writes that one's record on the goroutine's stack, which on
// some processors doesn't hold it, and the Go runtime then ends the test process, recover or not (seen on a GitHub runner).

// A helper's request loop over pipes, as the app drives it. ask sends one request and waits for its answer.
func dispatchLoop(t *testing.T, call func(context.Context, request) (any, string)) (ask func(method, params string) response) {
	t.Helper()
	input, writer := io.Pipe()
	outputReader, outputWriter := io.Pipe()
	done := make(chan struct{})
	go func() {
		defer close(done)
		dispatch(input, &output{encoder: json.NewEncoder(outputWriter)}, call)
	}()
	replies := make(chan response, 16)
	go func() {
		decoder := json.NewDecoder(outputReader)
		for {
			var r response
			if decoder.Decode(&r) != nil {
				return
			}
			replies <- r
		}
	}()
	t.Cleanup(func() {
		writer.Close()
		waitDispatch(t, done)
		outputWriter.Close()
		outputReader.Close()
	})
	send, id := json.NewEncoder(writer), 0
	return func(method, params string) response {
		t.Helper()
		id++
		if err := send.Encode(request{ID: id, Method: method, Params: json.RawMessage(params)}); err != nil {
			t.Fatal(err)
		}
		select {
		case r := <-replies:
			if r.ID != id {
				t.Fatalf("%s was answered as request %d, not %d", method, r.ID, id)
			}
			return r
		case <-time.After(5 * time.Second):
			t.Fatalf("%s was never answered", method)
		}
		return response{}
	}
}

// One request that panics is answered, and the helper goes on serving: the changes queued behind it, reads, and a
// lifecycle call, which waits for every request before it. A send that panicked is internal_error, which the app takes
// as an unknown outcome and never sends again, so the send must not have been tried twice here either.
func TestAPanickingRequestIsAnsweredAndTheHelperGoesOn(t *testing.T) {
	const private = "Private words the panic carried"
	logPath := filepath.Join(t.TempDir(), "helper.log")
	t.Setenv("MESSAGELINK_MESSENGER_LOG", logPath)
	openLog()
	defer closeLog()
	a, _ := groupChangeAdapter(t, true)
	var sends atomic.Int32
	a.executeTasks = func(context.Context, ...socket.Task) (*table.LSTable, error) {
		if sends.Add(1) == 1 {
			panic(private)
		}
		return &table.LSTable{}, nil
	}
	ask := dispatchLoop(t, a.callContext)
	if r := ask("ui.renameGroup", `{"chatId":"40","title":"`+private+`"}`); r.Error != "internal_error" || r.Result != nil {
		t.Fatalf("the panicking request answered %q with a result=%v", r.Error, r.Result != nil)
	}
	if sends.Load() != 1 {
		t.Fatalf("the change was sent %d times", sends.Load())
	}
	if r := ask("ui.renameGroup", `{"chatId":"40","title":"Synthetic"}`); r.Error != "" {
		t.Fatalf("the change behind it answered %q", r.Error)
	}
	if r := ask("counts", `{}`); r.Error != "" {
		t.Fatalf("a read after it answered %q", r.Error)
	}
	if r := ask("hello", `{}`); r.Error != "" {
		t.Fatalf("a lifecycle call after it answered %q", r.Error)
	}
	closeLog()
	written, err := os.ReadFile(logPath)
	if err != nil {
		t.Fatal(err)
	}
	if !strings.Contains(string(written), "request panicked method=ui.renameGroup") {
		t.Fatal("the log does not say which request panicked")
	}
	if strings.Contains(string(written), "Private") {
		t.Fatal("the panic's value reached the log")
	}
}

// A lifecycle call runs on the loop itself, so one that panicked would end the helper with no worker between them.
func TestAPanickingLifecycleCallIsAnswered(t *testing.T) {
	ask := dispatchLoop(t, func(_ context.Context, r request) (any, string) {
		if r.Method == "login" {
			panic("synthetic")
		}
		return map[string]bool{"ok": true}, ""
	})
	if r := ask("login", `{}`); r.Error != "internal_error" {
		t.Fatalf("the panicking call answered %q", r.Error)
	}
	if r := ask("hello", `{}`); r.Error != "" {
		t.Fatalf("the call after it answered %q", r.Error)
	}
}

// A panic while a taken change is written down must let go of the state lock. Held, every later batch of rows, so every
// arriving message, would wait for it for the life of the helper.
func TestAPanicWhileKeepingIdentityReleasesTheStateLock(t *testing.T) {
	a, _ := groupChangeAdapter(t, true)
	ask := dispatchLoop(t, func(ctx context.Context, r request) (any, string) {
		if r.ID != 1 {
			return a.callContext(ctx, r)
		}
		// Run under the lock, with the write that follows it.
		return a.sendGroupChange(ctx, "rename", 40, &socket.RenameThreadTask{ThreadKey: 40}, func() { panic("synthetic") })
	})
	if r := ask("ui.renameGroup", `{"chatId":"40","title":"Synthetic"}`); r.Error != "internal_error" {
		t.Fatalf("the panicking change answered %q", r.Error)
	}
	if r := ask("ui.renameGroup", `{"chatId":"40","title":"Synthetic"}`); r.Error != "" {
		t.Fatalf("the change after it answered %q", r.Error)
	}
}

// A first history fetch that panicked leaves the conversation to be asked again, as one that failed does. Still marked
// asked, every later open would answer from memory with only the message the list had named.
func TestPanickedFirstHistoryFetchIsTriedAgain(t *testing.T) {
	a := newAdapter(silentOutput())
	defer a.stop()
	a.client = &messagix.Client{}
	a.chats.get(5).kind = table.ONE_TO_ONE
	a.chats.addEncrypted(5, "newest", 1, "synthetic", "", 1000)
	var asked atomic.Int32
	a.executeTasks = func(context.Context, ...socket.Task) (*table.LSTable, error) {
		if asked.Add(1) == 1 {
			panic("synthetic")
		}
		return nil, errors.New("synthetic failure")
	}
	ask := dispatchLoop(t, a.callContext)
	if r := ask("ui.messages", `{"chatId":"5"}`); r.Error != "internal_error" {
		t.Fatalf("the panicking fetch answered %q", r.Error)
	}
	if r := ask("ui.messages", `{"chatId":"5"}`); r.Error != "history_failed" || asked.Load() != 2 {
		t.Fatalf("the open after it answered %q after %d fetches instead of asking again", r.Error, asked.Load())
	}
}

// A start that panicked after the encrypted client was made leaves none behind. Its device store is closed by then, so
// the next start would otherwise answer that conversations are connected over a client that can carry nothing.
func TestPanickedEncryptedStartLeavesNoClient(t *testing.T) {
	path, devices, _ := logoutStore(t)
	_ = devices.Close()
	a := moveAdapter(t)
	a.chats.setSelf(moveViewer)
	a.client = messagix.NewClient(&cookies.Cookies{Platform: types.Facebook}, zerolog.Nop(), &messagix.Config{})
	// A message an old build kept beside the keys, with no map for its conversation to go into: copying it panics, before
	// the socket opens, so nothing here reaches the network.
	old, err := sql.Open("sqlite", sqliteFile(path, "_pragma=busy_timeout(5000)"))
	if err != nil {
		t.Fatal(err)
	}
	_, err = old.Exec(`CREATE TABLE encrypted_message (thread INTEGER, id TEXT, sender INTEGER, body TEXT, at INTEGER);
		INSERT INTO encrypted_message VALUES (7, 'synthetic', 42, 'Synthetic', 1000)`)
	if closed := old.Close(); err != nil || closed != nil {
		t.Fatal("the old copy could not be written")
	}
	if a.kept, err = openMessageStore(context.Background(), filepath.Join(t.TempDir(), "messages.db")); err != nil {
		t.Fatal(err)
	}
	a.chats.threads = nil
	ask := dispatchLoop(t, a.callContext)
	if r := ask("ui.encrypted", `{"restore":true}`); r.Error != "internal_error" {
		t.Fatalf("the panicking start answered %q", r.Error)
	}
	a.mu.Lock()
	left := a.crypto != nil
	a.mu.Unlock()
	if left {
		t.Fatal("the client of a start that panicked is still in use")
	}
}
