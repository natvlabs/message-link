package main

import (
	"errors"
	"math/rand/v2"
	"time"

	"go.mau.fi/mautrix-meta/pkg/messagix/httpclient"
	"go.mau.fi/mautrix-meta/pkg/messagix/types"
	wadevice "go.mau.fi/whatsmeow/store"
	"go.mau.fi/whatsmeow/types/events"
)

// whatsmeow brings the encrypted connection back by itself after a drop or while Facebook's service is busy. After any
// other refusal it stops for good, so the helper asks the same client to connect again, after waits that double from
// the first to the longest. Asking connects the device already stored: only startEncrypted can register one, and a
// client whose device was deleted refuses to connect. At most three attempts fall within an hour.
const (
	encryptedRetryFirst   = 5 * time.Minute
	encryptedRetryLongest = 4 * time.Hour
	// How long ago the connection must have come up for a refusal to start the waits over from the first.
	encryptedRetryLasted = time.Hour
)

// As many conversations as the app lists.
const encryptedBackChats = 200

// One client's wait. There is never more than one pending.
type encryptedRetry struct {
	asked int // Attempts since the waits last started over.
	up    time.Time
	due   time.Time
	timer *time.Timer
}

// Whether the client may be asked again after this event, and the least time to wait first. Not for a device that is
// gone, a client Facebook won't take, a connection something else took over or a sign-in that is over: asking again
// changes none of those.
func encryptedRetryAfter(raw any) (least time.Duration, again bool) {
	switch evt := raw.(type) {
	case *events.TemporaryBan:
		if evt.Expire <= 0 {
			return encryptedRetryLongest, true
		}
		return evt.Expire, true
	case *events.CATRefreshError:
		// A refusal inside Facebook's answer carries its own code and none of httpclient's errors.
		var answer *types.ErrorResponse
		if errors.Is(evt.Error, httpclient.ErrRateLimited) || errors.As(evt.Error, &answer) && answer.IsRateLimited() {
			return encryptedRetryLongest, true
		}
		return 0, !httpclient.IsPermanentRequestError(evt.Error) && !errors.Is(evt.Error, types.ErrPleaseLogIn) &&
			!errors.Is(evt.Error, types.ErrPleaseReloadPage)
	case *events.ConnectFailure:
		switch evt.Reason {
		case events.ConnectFailureLoggedOut, events.ConnectFailureMainDeviceGone, events.ConnectFailureUnknownLogout,
			events.ConnectFailureNotFound, events.ConnectFailureClientOutdated, events.ConnectFailureBadUserAgent,
			events.ConnectFailureClientUnknown:
			return 0, false
		}
		return 0, true
	}
	return 0, false
}

// Asks from to connect again once its next wait is over, and no sooner than least. A wait already running gives way
// only to a longer one.
func (a *adapter) retryEncrypted(from *encrypted, least time.Duration) {
	if a.observeReceipts {
		return
	}
	a.mu.Lock()
	defer a.mu.Unlock()
	if from == nil || from.line == nil || a.crypto != from {
		return
	}
	retry := &from.retry
	now := time.Now()
	if !retry.up.IsZero() && now.Sub(retry.up) >= encryptedRetryLasted {
		retry.asked = 0
	}
	retry.up = time.Time{}
	step := encryptedRetryLongest
	if doubled := encryptedRetryFirst << min(retry.asked, 16); doubled < step {
		step = doubled
	}
	// Chance is only ever added, so that computers refused together don't come back together.
	wait := max(step, least) + rand.N(step/4)
	due := now.Add(wait)
	if retry.timer != nil {
		if !due.After(retry.due) {
			return
		}
		retry.timer.Stop()
	}
	retry.due = due
	retry.timer = time.AfterFunc(wait, func() { a.askEncryptedAgain(from) })
	logf("e2ee asking again in %d minutes, attempts so far=%d", int(wait.Minutes()), retry.asked)
}

func (a *adapter) askEncryptedAgain(from *encrypted) {
	defer func() { _ = recover() }()
	up := a.encryptedReady()
	a.mu.Lock()
	// A wait replaced by a longer one can still have been on its way here.
	if a.crypto != from || a.lifetime.Err() != nil || time.Now().Before(from.retry.due) {
		a.mu.Unlock()
		return
	}
	from.retry.timer = nil
	if !up {
		from.retry.asked++
	}
	a.mu.Unlock()
	if up {
		return
	}
	// Ends whatever the library still had running on the old socket, so there is one connection and one set of waits.
	from.line.Disconnect()
	err := from.line.Connect()
	switch {
	case err == nil:
		logf("e2ee asked to connect again")
	case errors.Is(err, wadevice.ErrDeviceDeleted):
		logf("e2ee not asked again: the stored device was deleted")
	default:
		logf("e2ee socket would not open again")
		a.retryEncrypted(from, 0)
	}
}

// The connection came up. A refusal closed the encrypted conversations to replies, so they open again, and the app is
// told which of those it lists.
func (a *adapter) encryptedBack(from *encrypted) {
	a.mu.Lock()
	from.retry.up = time.Now()
	a.mu.Unlock()
	if !a.chats.setSecure(true) {
		return
	}
	var touched changes
	for _, chat := range a.chats.chats(encryptedBackChats) {
		if chat.Encrypted {
			touched.Chats = append(touched.Chats, chat.ID)
		}
	}
	if !touched.empty() {
		a.out.write(response{Event: "changed", Result: &touched})
	}
}
