package main

import (
	"bufio"
	"context"
	"encoding/json"
	"io"
	"sync"
	"sync/atomic"
	"time"

	"go.mau.fi/mautrix-meta/pkg/messagix/httpclient"
)

func lifecycleMethod(method string) bool {
	switch method {
	case "hello", "login", "connect", "disconnect", "session", "snapshot",
		"ui.chats", "ui.chat", "ui.messages", "ui.mediaRead", "ui.sendText", "ui.markRead", "ui.react", "ui.editMessage", "ui.deleteMessage", "ui.mediaStage", "ui.sendMedia",
		"ui.searchUsers", "ui.startDirect", "ui.startDirectWithText", "ui.createGroup":
		return true
	}
	return false
}

// Calls that change the account, or stage a file for one that will. Once started, one runs to the end under its own
// budget whatever happens to the pipe: cutting it short would leave a message that may or may not have gone, which
// is exactly the uncertainty nothing here may create. One still waiting when input ends is never started — the end of
// input is teardown, not permission to finish somebody's queued message. Nor is one whose turn comes too late for it to
// finish (mutationReserve).
func mutationMethod(method string) bool {
	switch method {
	case "ui.sendText", "ui.sendMedia", "ui.mediaStage", "ui.markRead", "ui.react", "ui.editMessage", "ui.deleteMessage",
		"ui.startDirectWithText", "ui.createGroup":
		return true
	}
	return false
}

// How long one call may take, counted from when it arrived: the time it waits its turn, in one queue or both, is part of
// it. The app counts the same way, and ends a helper that has not answered within 135 seconds (HelperRequests). Only the
// request that makes a change may outlast it (changeBudget).
const callBudget = 2 * time.Minute

// The least of callBudget a mutation is started with. One cut off part way may or may not have gone, so with less than
// this left it is answered as never started instead.
const mutationReserve = 15 * time.Second

// How long after its call arrived the request that makes a change may still be answered. Cut off, it may or may not have
// been made, so it gets nearly all of the app's wait, less a few seconds for the answer to get there.
const changeBudget = 130 * time.Second

// A mutation's own request of Instagram, or requests, as against the upload or lookup before it.
type change struct {
	ctx   context.Context // ends with changeBudget
	begun bool
}

type changeKey struct{}

// The context every request that changes something on Instagram is made with. One attempt: upstream would otherwise post
// it again after a lost answer (httpclient.SendOnce). That is also why only these get changeBudget. An upload or a lookup
// is tried again when it fails, and upstream waits up to 15 seconds between two uploads whatever its context says, so
// there more time would buy more requests and an answer later than the app waits.
func changing(ctx context.Context) context.Context {
	if c, ok := ctx.Value(changeKey{}).(*change); ok && (c.begun || ctx.Err() == nil) {
		c.begun = true
		ctx = c.ctx
	}
	return httpclient.SendOnce(ctx)
}

// A call answered beside the serial queue rather than in it. Only typing is one: it is worth nothing late, so it must
// never wait behind a send or a history read, and a send must never wait behind it.
type sideCall func(context.Context, request) (any, string)

// How long a call beside the queue may take. Opening the typing socket alone may wait five seconds.
const sideBudget = 6 * time.Second

// The rest of a call, answered beside the queue: one photo or video download. A call returns one once it has had its
// turn, in which it did everything that reads the session or depends on what came before it, so a send or another
// conversation never waits out a download and a download never reads what they are changing. One runs at a time, in the
// order their calls had their turns: several at once would ask more of Instagram than the queue ever did.
type download func(context.Context) (any, string)

// Runs a call beside the queue. A panic is answered like any other failure, and ends nothing else: the session belongs
// to the queue.
func contained(ctx context.Context, call func(context.Context) (any, string)) (result any, code string) {
	defer func() {
		if recover() != nil {
			result, code = nil, "internal_error"
		}
	}()
	return call(ctx)
}

type job struct {
	r       request
	run     func(context.Context) (any, string)
	ctx     context.Context
	cancel  context.CancelFunc
	change  *change // set for a mutation, and only for one
	refusal string  // answered without calling anything: a malformed frame or a method this helper does not have
}

// Whether the job's turn came in time to start it. By the clock as well as the context: calls that arrived together run
// out together, and the one before may end a moment before this one's context does.
func (j *job) startable() bool {
	deadline, _ := j.ctx.Deadline()
	left := time.Until(deadline)
	if j.change != nil {
		return left >= mutationReserve
	}
	return left > 0 && j.ctx.Err() == nil
}

// Calls execute one at a time and in the order they arrived, so a.op and every ordering the app relies on hold, but
// the pipe is read while one runs, and one download may run beside them (download). A read the app has stopped waiting
// for (it sends {"cancel":id} for exactly those) is aborted if it is running and never started if it is queued, instead
// of still asking Instagram and holding the conversation actually on screen behind it; and the end of input is seen at
// once, instead of after up to two minutes of whatever was running. Every request still gets exactly one reply.
// cancelled, when set, counts each request answered request_cancelled, however it came to be, from either queue.
func dispatch(in io.Reader, out *output, call func(context.Context, request) (any, string), side map[string]sideCall, cancelled func()) error {
	root, stop := context.WithCancel(context.Background())
	defer stop()
	var closing atomic.Bool
	var failed atomic.Pointer[error]
	var pending sync.Map // request ID -> *job, until its reply is written
	work, downloads := make(chan *job, 256), make(chan *job, 256)
	// Both queues answer each of their jobs once, in order. Only a job in work leaves a download for the other.
	serve := func(jobs <-chan *job, finished chan<- struct{}) {
		defer close(finished)
		for j := range jobs {
			if failed.Load() != nil {
				pending.Delete(j.r.ID) // The app is gone; draining only keeps the reader from blocking.
				continue
			}
			reply := response{ID: j.r.ID, Error: j.refusal}
			if reply.Error == "" {
				// closing as well as the context: a read ended at teardown brings the next one here before its own is ended.
				if !j.startable() || closing.Load() {
					reply.Error = "request_cancelled"
				} else {
					reply.Result, reply.Error = j.run(j.ctx)
					// Its time ran out on the upload or lookup before its change, so it changed nothing.
					if j.change != nil && !j.change.begun && reply.Error == "request_timeout" {
						reply.Error = "request_cancelled"
					}
				}
			}
			if rest, ok := reply.Result.(download); ok {
				j.run = func(ctx context.Context) (any, string) { return contained(ctx, rest) }
				downloads <- j
				continue
			}
			j.cancel()
			pending.Delete(j.r.ID)
			if reply.Error == "request_cancelled" && cancelled != nil {
				cancelled()
			}
			if err := out.write(reply); err != nil {
				failed.CompareAndSwap(nil, &err)
				stop()
			}
		}
	}
	worked, downloaded := make(chan struct{}), make(chan struct{})
	go serve(work, worked)
	go serve(downloads, downloaded)
	beside := newSideQueue(out)
	scanner := bufio.NewScanner(in)
	scanner.Buffer(make([]byte, 4096), 1024*1024)
	for scanner.Scan() {
		var cancellation struct {
			Cancel int `json:"cancel"`
		}
		if json.Unmarshal(scanner.Bytes(), &cancellation) == nil && cancellation.Cancel > 0 {
			// Only a read is ever cancelled, whatever the frame names. The app never cancels a mutation, and one that
			// said so would still be answered with what happened rather than cut off halfway.
			if found, ok := pending.Load(cancellation.Cancel); ok && found.(*job).change == nil {
				found.(*job).cancel()
			}
			continue
		}
		// Unmarshal copies what it keeps, so the scanner's buffer may be reused by the next line.
		var r request
		j := &job{}
		if json.Unmarshal(scanner.Bytes(), &r) != nil || r.ID <= 0 || r.Method == "" {
			j.refusal = "invalid_request"
			r = request{}
		} else if handler, ok := side[r.Method]; ok {
			beside.submit(r, handler)
			continue
		} else if !lifecycleMethod(r.Method) {
			j.refusal = "unknown_method"
		}
		j.r = r
		j.run = func(ctx context.Context) (any, string) { return call(ctx, r) }
		if mutationMethod(r.Method) {
			// Never cut off by the end of input once started; see mutationMethod.
			longer, release := context.WithTimeout(context.Background(), changeBudget)
			j.change = &change{ctx: longer}
			ctx, cancel := context.WithTimeout(context.WithValue(longer, changeKey{}, j.change), callBudget)
			j.ctx, j.cancel = ctx, func() { cancel(); release() }
		} else {
			j.ctx, j.cancel = context.WithTimeout(root, callBudget)
		}
		if r.ID > 0 {
			pending.Store(r.ID, j)
		}
		work <- j
	}
	// Teardown: reads stop now, queued work is answered without being started, and a mutation already running
	// finishes under its own budget.
	closing.Store(true)
	stop()
	close(work)
	beside.close()
	<-worked
	close(downloads)
	<-downloaded
	if err := failed.Load(); err != nil {
		return *err
	}
	if scanner.Err() != nil {
		if err := out.write(response{Error: "input_failed"}); err != nil {
			return err
		}
		return scanner.Err()
	}
	return nil
}

// Calls beside the queue: one runs at a time, and at most one more waits per conversation. A newer one for the same
// conversation replaces the one waiting, which is answered skipped, because only the latest state is worth sending —
// but it is never dropped in favour of an older one, so a "stopped typing" cannot be lost behind the "started typing"
// still being sent, which would leave the other person watching dots until Instagram's own timeout.
type sideQueue struct {
	mu      sync.Mutex
	out     *output
	order   []string
	waiting map[string]sideItem
	busy    bool
	closed  bool
	idle    sync.WaitGroup
}

type sideItem struct {
	r       request
	handler sideCall
}

func newSideQueue(out *output) *sideQueue {
	return &sideQueue{out: out, waiting: map[string]sideItem{}}
}

func sideKey(r request) string {
	var params struct {
		ChatID string `json:"chatId"`
	}
	_ = json.Unmarshal(r.Params, &params)
	return r.Method + "\x00" + params.ChatID
}

func (q *sideQueue) submit(r request, handler sideCall) {
	key := sideKey(r)
	q.mu.Lock()
	defer q.mu.Unlock()
	if earlier, ok := q.waiting[key]; ok {
		_ = q.out.write(response{ID: earlier.r.ID, Result: map[string]any{"sent": false, "skipped": true}})
	} else {
		q.order = append(q.order, key)
	}
	q.waiting[key] = sideItem{r, handler}
	if !q.busy && !q.closed {
		q.busy = true
		q.idle.Add(1)
		go q.drain()
	}
}

func (q *sideQueue) drain() {
	defer q.idle.Done()
	for {
		q.mu.Lock()
		if len(q.order) == 0 || q.closed {
			q.busy = false
			q.mu.Unlock()
			return
		}
		key := q.order[0]
		q.order = q.order[1:]
		item := q.waiting[key]
		delete(q.waiting, key)
		q.mu.Unlock()
		ctx, cancel := context.WithTimeout(context.Background(), sideBudget)
		result, code := contained(ctx, func(ctx context.Context) (any, string) { return item.handler(ctx, item.r) })
		cancel()
		_ = q.out.write(response{ID: item.r.ID, Result: result, Error: code})
	}
}

// At the end of input the one running finishes, within its budget, and nothing waiting is started.
func (q *sideQueue) close() {
	q.mu.Lock()
	q.closed = true
	for _, key := range q.order {
		_ = q.out.write(response{ID: q.waiting[key].r.ID, Error: "request_cancelled"})
	}
	q.order, q.waiting = nil, map[string]sideItem{}
	q.mu.Unlock()
	q.idle.Wait()
}
