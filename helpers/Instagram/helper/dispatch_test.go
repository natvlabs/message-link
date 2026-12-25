package main

import (
	"bytes"
	"context"
	"encoding/json"
	"fmt"
	"io"
	"slices"
	"sync"
	"sync/atomic"
	"testing"
	"testing/synctest"
	"time"
)

// A dispatcher on pipes, driven one line at a time, with its answers collected by id as they arrive.
type liveDispatch struct {
	t       *testing.T
	in      *io.PipeWriter
	replies chan response
	served  chan error
}

func startDispatch(t *testing.T, call func(context.Context, request) (any, string), side map[string]sideCall, cancelled func()) *liveDispatch {
	t.Helper()
	inRead, inWrite := io.Pipe()
	outRead, outWrite := io.Pipe()
	d := &liveDispatch{t: t, in: inWrite, replies: make(chan response, 64), served: make(chan error, 1)}
	go func() {
		err := dispatch(inRead, &output{encoder: json.NewEncoder(outWrite)}, call, side, cancelled)
		outWrite.Close()
		d.served <- err
	}()
	go func() {
		decoder := json.NewDecoder(outRead)
		for {
			var reply response
			if decoder.Decode(&reply) != nil {
				close(d.replies)
				return
			}
			d.replies <- reply
		}
	}()
	return d
}

func (d *liveDispatch) send(line string) {
	d.t.Helper()
	if _, err := d.in.Write([]byte(line + "\n")); err != nil {
		d.t.Fatal(err)
	}
}

func (d *liveDispatch) next() response {
	d.t.Helper()
	select {
	case reply, ok := <-d.replies:
		if !ok {
			d.t.Fatal("the dispatcher stopped answering")
		}
		return reply
	case <-time.After(5 * time.Second):
		d.t.Fatal("no answer")
	}
	return response{}
}

// Ends input and says how long the dispatcher took to return.
func (d *liveDispatch) end() time.Duration {
	d.t.Helper()
	started := time.Now()
	d.in.Close()
	select {
	case err := <-d.served:
		if err != nil {
			d.t.Fatal(err)
		}
	case <-time.After(5 * time.Second):
		d.t.Fatal("the dispatcher did not return at the end of input")
	}
	return time.Since(started)
}

// A call that stands still until it is released or its context ends, and says which it was.
type heldCall struct {
	mu       sync.Mutex
	started  map[int]chan struct{}
	release  map[int]chan struct{}
	finished map[int]string
}

func newHeldCall() *heldCall {
	return &heldCall{started: map[int]chan struct{}{}, release: map[int]chan struct{}{}, finished: map[int]string{}}
}

func (h *heldCall) channels(id int) (chan struct{}, chan struct{}) {
	h.mu.Lock()
	defer h.mu.Unlock()
	if h.started[id] == nil {
		h.started[id], h.release[id] = make(chan struct{}), make(chan struct{})
	}
	return h.started[id], h.release[id]
}

func (h *heldCall) call(ctx context.Context, r request) (any, string) {
	started, release := h.channels(r.ID)
	close(started)
	outcome := "released"
	select {
	case <-release:
	case <-ctx.Done():
		outcome = "cancelled"
	}
	h.mu.Lock()
	h.finished[r.ID] = outcome
	h.mu.Unlock()
	if outcome == "cancelled" {
		return nil, "request_cancelled"
	}
	return true, ""
}

func (h *heldCall) waitStarted(t *testing.T, id int) {
	t.Helper()
	started, _ := h.channels(id)
	select {
	case <-started:
	case <-time.After(5 * time.Second):
		t.Fatalf("call %d never started", id)
	}
}

func (h *heldCall) ran(id int) (string, bool) {
	h.mu.Lock()
	defer h.mu.Unlock()
	outcome, ok := h.finished[id]
	return outcome, ok
}

// The app cancels a read it has stopped waiting for. One still queued is answered without ever reaching Instagram,
// and one running is aborted, so clicking through conversations leaves no queue of reads for ones already gone from
// the screen. Each still gets exactly one answer.
func TestACancelledReadIsSkippedOrAborted(t *testing.T) {
	held := newHeldCall()
	var cancelled atomic.Int32
	d := startDispatch(t, held.call, nil, func() { cancelled.Add(1) })
	d.send(`{"id":1,"method":"ui.messages"}`)
	held.waitStarted(t, 1)
	d.send(`{"id":2,"method":"ui.chat"}`)
	d.send(`{"cancel":2}`)
	d.send(`{"cancel":1}`)
	first, second := d.next(), d.next()
	if first.ID != 1 || first.Error != "request_cancelled" || second.ID != 2 || second.Error != "request_cancelled" {
		t.Fatalf("cancelled reads were not answered in order as cancelled: %+v %+v", first, second)
	}
	if outcome, _ := held.ran(1); outcome != "cancelled" {
		t.Fatalf("the running read was not aborted: %q", outcome)
	}
	if _, ran := held.ran(2); ran {
		t.Fatal("a read cancelled while queued still ran")
	}
	if cancelled.Load() != 2 {
		t.Fatalf("cancelled answers were not counted: %d", cancelled.Load())
	}
	// A cancellation that names a mutation changes nothing: the app never sends one, and a send cut off halfway is
	// the uncertainty nothing here may create.
	d.send(`{"id":3,"method":"ui.sendText"}`)
	held.waitStarted(t, 3)
	d.send(`{"cancel":3}`)
	_, release := held.channels(3)
	close(release)
	if reply := d.next(); reply.ID != 3 || reply.Error != "" {
		t.Fatalf("a mutation was cut off by a cancellation: %+v", reply)
	}
	d.end()
}

// The end of input is seen at once, not after whatever is running: a read in progress is aborted and the helper
// returns promptly instead of waiting out the call's two-minute budget.
func TestEndOfInputAbortsARunningRead(t *testing.T) {
	held := newHeldCall()
	d := startDispatch(t, held.call, nil, nil)
	d.send(`{"id":1,"method":"ui.chats"}`)
	held.waitStarted(t, 1)
	if took := d.end(); took > 2*time.Second {
		t.Fatalf("the end of input waited for the read: %v", took)
	}
	if outcome, _ := held.ran(1); outcome != "cancelled" {
		t.Fatalf("the read kept running after the end of input: %q", outcome)
	}
}

// No read queued behind the one running is started once input has ended, and each is still answered once, in order.
// Ending input cancels the reads one after another, so the queue can move on before it has reached the next: the
// running read here gives up the moment it is told, and with this many behind it a few rounds are enough to show it.
func TestEndOfInputStartsNoQueuedRead(t *testing.T) {
	const queued = 200
	for round := range 100 {
		in, app := io.Pipe()
		running, served := make(chan struct{}), make(chan error, 1)
		var started []int
		var answers bytes.Buffer
		go func() {
			served <- dispatch(in, &output{encoder: json.NewEncoder(&answers)}, func(ctx context.Context, r request) (any, string) {
				started = append(started, r.ID)
				if r.ID == 1 {
					close(running)
					for ctx.Err() == nil {
					}
				}
				return nil, "request_cancelled"
			}, nil, nil)
		}()
		fmt.Fprintln(app, `{"id":1,"method":"ui.messages"}`)
		<-running
		for id := 2; id <= queued+1; id++ {
			fmt.Fprintf(app, `{"id":%d,"method":"ui.messages"}`+"\n", id)
		}
		app.Close()
		if err := <-served; err != nil {
			t.Fatal(err)
		}
		if len(started) != 1 {
			t.Fatalf("round %d: reads %v were started after the end of input", round, started[1:])
		}
		decoder := json.NewDecoder(&answers)
		for id := 1; id <= queued+1; id++ {
			var reply response
			if err := decoder.Decode(&reply); err != nil || reply.ID != id || reply.Error != "request_cancelled" {
				t.Fatalf("round %d: read %d was answered %+v (%v)", round, id, reply, err)
			}
		}
		if decoder.More() {
			t.Fatalf("round %d: a read was answered twice", round)
		}
	}
}

// A send already running when input ends finishes under its own budget, so it is never left uncertain because the
// pipe closed; one still queued behind it is never started.
func TestEndOfInputLetsARunningSendFinishAndStartsNoOther(t *testing.T) {
	held := newHeldCall()
	d := startDispatch(t, held.call, nil, nil)
	d.send(`{"id":1,"method":"ui.sendText"}`)
	held.waitStarted(t, 1)
	d.send(`{"id":2,"method":"ui.sendText"}`)
	d.in.Close()
	time.Sleep(100 * time.Millisecond)
	if _, done := held.ran(1); done {
		t.Fatal("the running send was cut off by the end of input")
	}
	_, release := held.channels(1)
	close(release)
	select {
	case err := <-d.served:
		if err != nil {
			t.Fatal(err)
		}
	case <-time.After(5 * time.Second):
		t.Fatal("the dispatcher did not return once the send finished")
	}
	if outcome, _ := held.ran(1); outcome != "released" {
		t.Fatalf("the running send did not finish: %q", outcome)
	}
	if _, ran := held.ran(2); ran {
		t.Fatal("a send queued at the end of input was started")
	}
	if first, second := d.next(), d.next(); first.ID != 1 || first.Error != "" || second.ID != 2 || second.Error != "request_cancelled" {
		t.Fatalf("each send was not answered once with what happened to it: %+v %+v", first, second)
	}
}

// Typing waiting beside the queue is not started at the end of input either, though a send still running keeps the
// helper up for the length of its budget.
func TestEndOfInputStartsNoWaitingTypingWhileASendFinishes(t *testing.T) {
	held, typing := newHeldCall(), newHeldCall()
	d := startDispatch(t, held.call, map[string]sideCall{"ui.typing": typing.call}, nil)
	d.send(`{"id":1,"method":"ui.sendText"}`)
	held.waitStarted(t, 1)
	d.send(`{"id":2,"method":"ui.typing","params":{"chatId":"a","typing":true}}`)
	typing.waitStarted(t, 2)
	d.send(`{"id":3,"method":"ui.typing","params":{"chatId":"b","typing":true}}`)
	d.in.Close()
	if reply := d.next(); reply.ID != 3 || reply.Error != "request_cancelled" {
		t.Fatalf("typing waiting at the end of input was not refused at once: %+v", reply)
	}
	for id, call := range map[int]*heldCall{2: typing, 1: held} {
		_, release := call.channels(id)
		close(release)
		if reply := d.next(); reply.ID != id || reply.Error != "" {
			t.Fatalf("call %d, running at the end of input, did not finish: %+v", id, reply)
		}
	}
	d.end()
	if _, ran := typing.ran(3); ran {
		t.Fatal("typing waiting at the end of input was started")
	}
}

// Typing is answered beside the queue: never behind a slow call, and a send never behind it. One runs at a time; a
// newer one for the same conversation replaces the one waiting, but a stop is never lost behind the start still
// being sent.
func TestTypingRunsBesideASlowCall(t *testing.T) {
	held := newHeldCall()
	typing := newHeldCall()
	var order []string
	var orderMu sync.Mutex
	side := map[string]sideCall{"ui.typing": func(ctx context.Context, r request) (any, string) {
		var p struct {
			Typing bool `json:"typing"`
		}
		_ = json.Unmarshal(r.Params, &p)
		orderMu.Lock()
		order = append(order, map[bool]string{true: "start", false: "stop"}[p.Typing])
		orderMu.Unlock()
		return typing.call(ctx, r)
	}}
	d := startDispatch(t, held.call, side, nil)
	d.send(`{"id":1,"method":"ui.messages"}`)
	held.waitStarted(t, 1)
	d.send(`{"id":2,"method":"ui.typing","params":{"chatId":"a","typing":true}}`)
	typing.waitStarted(t, 2)
	_, release := typing.channels(2)
	close(release)
	if reply := d.next(); reply.ID != 2 {
		t.Fatalf("typing waited behind the slow call: %+v", reply)
	}
	// A start in flight, then a start and a stop for the same conversation while it is: the start waiting is
	// replaced and answered skipped, and the stop runs once the first is done.
	d.send(`{"id":3,"method":"ui.typing","params":{"chatId":"a","typing":true}}`)
	typing.waitStarted(t, 3)
	d.send(`{"id":4,"method":"ui.typing","params":{"chatId":"a","typing":true}}`)
	d.send(`{"id":5,"method":"ui.typing","params":{"chatId":"a","typing":false}}`)
	if reply := d.next(); reply.ID != 4 || reply.Error != "" {
		t.Fatalf("the replaced start was not answered skipped: %+v", reply)
	} else if result, _ := reply.Result.(map[string]any); result["skipped"] != true {
		t.Fatalf("the replaced start did not say it was skipped: %+v", reply.Result)
	}
	_, release = typing.channels(3)
	close(release)
	typing.waitStarted(t, 5)
	_, release = typing.channels(5)
	close(release)
	got := map[int]bool{}
	for len(got) < 2 {
		got[d.next().ID] = true
	}
	if !got[3] || !got[5] {
		t.Fatalf("typing answers went missing: %v", got)
	}
	orderMu.Lock()
	if len(order) != 3 || order[2] != "stop" {
		t.Fatalf("the stop did not follow the start it replaced: %v", order)
	}
	orderMu.Unlock()
	_, release = held.channels(1)
	close(release)
	if reply := d.next(); reply.ID != 1 || reply.Error != "" {
		t.Fatalf("the slow call was disturbed: %+v", reply)
	}
	d.end()
}

// A send, or any other change, whose time went by behind a slow read is refused without being started, which the app
// words as nothing sent. So is one with too little time left to finish, since a send cut off part way may have gone.
// One with time enough runs, and is answered within the app's wait too.
func TestASendWhoseTurnCameTooLateIsNotStarted(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		begun := time.Now()
		var ran []int
		var left time.Duration
		d := startDispatch(t, func(ctx context.Context, r request) (any, string) {
			ran = append(ran, r.ID)
			if deadline, ok := ctx.Deadline(); ok {
				left = time.Until(deadline)
			}
			if r.ID != 1 {
				return true, ""
			}
			<-ctx.Done()
			return nil, "request_timeout"
		}, nil, nil)
		defer func() {
			d.in.Close()
			<-d.served
		}()
		d.send(`{"id":1,"method":"ui.messages"}`)
		time.Sleep(time.Second)
		d.send(`{"id":2,"method":"ui.sendText"}`)
		d.send(`{"id":3,"method":"ui.createGroup"}`)
		time.Sleep(59 * time.Second)
		d.send(`{"id":4,"method":"ui.sendText"}`)
		for at, want := range []string{"request_timeout", "request_cancelled", "request_cancelled", ""} {
			var reply response
			select {
			case reply = <-d.replies:
			case <-time.After(time.Hour):
				t.Fatal("no answer")
			}
			if reply.ID != at+1 || reply.Error != want {
				t.Fatalf("request %d was answered %+v, not %q", at+1, reply, want)
			}
		}
		if took := time.Since(begun); took != callBudget {
			t.Fatalf("the queue moved on after %v", took)
		}
		if !slices.Equal(ran, []int{1, 4}) || left != time.Minute {
			t.Fatalf("requests %v were started, the last with %v left", ran, left)
		}
	})
}
