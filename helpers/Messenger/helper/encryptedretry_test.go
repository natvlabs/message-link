package main

import (
	"bytes"
	"encoding/json"
	"errors"
	"fmt"
	"slices"
	"strings"
	"testing"
	"testing/synctest"
	"time"

	"go.mau.fi/mautrix-meta/pkg/messagix/httpclient"
	"go.mau.fi/mautrix-meta/pkg/messagix/types"
	wadevice "go.mau.fi/whatsmeow/store"
	waTypes "go.mau.fi/whatsmeow/types"
	"go.mau.fi/whatsmeow/types/events"
)

// An encrypted connection that is down, and what it was asked to do and when. answer stands in for Facebook, given
// which ask this is, from 1. The clock is the test's own, so days of waiting take no time and nothing is contacted.
type downLine struct {
	syntheticLine
	up     bool
	calls  []string
	asks   []time.Time
	answer func(ask int) error
}

func (l *downLine) IsConnected() bool { return l.up }
func (l *downLine) IsLoggedIn() bool  { return l.up }
func (l *downLine) Disconnect()       { l.calls = append(l.calls, "disconnect") }
func (l *downLine) Connect() error {
	l.calls = append(l.calls, "connect")
	l.asks = append(l.asks, time.Now())
	if l.answer == nil {
		return nil
	}
	return l.answer(len(l.asks))
}

func downAdapter(t *testing.T) (*adapter, *downLine, *bytes.Buffer) {
	t.Helper()
	var wire bytes.Buffer
	a := newAdapter(&output{encoder: json.NewEncoder(&wire)})
	line := &downLine{}
	a.crypto = &encrypted{line: line}
	t.Cleanup(a.stop)
	return a, line, &wire
}

// Lets the test's clock run, and whatever came due in it finish.
func pass(wait time.Duration) {
	time.Sleep(wait)
	synctest.Wait()
}

func gaps(from time.Time, asks []time.Time) []time.Duration {
	var between []time.Duration
	for _, at := range asks {
		between = append(between, at.Sub(from))
		from = at
	}
	return between
}

// After a refusal the library stops for good, so the same client is asked again: five minutes later, then after twice
// as long each time, up to four hours. Chance only ever makes a wait longer, by at most a quarter.
func TestARefusedEncryptedConnectionIsAskedAgainAfterGrowingWaits(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		a, line, _ := downAdapter(t)
		refuse := func() { a.encryptedEvent(a.crypto, &events.CATRefreshError{Error: errors.New("no answer")}) }
		line.answer = func(int) error { go refuse(); return nil }
		started := time.Now()
		refuse()
		pass(48 * time.Hour)
		want := []time.Duration{5 * time.Minute, 10 * time.Minute, 20 * time.Minute, 40 * time.Minute, 80 * time.Minute,
			160 * time.Minute, 4 * time.Hour, 4 * time.Hour, 4 * time.Hour}
		waited := gaps(started, line.asks)
		if len(waited) < len(want) {
			t.Fatalf("asked %d times in two days: %v", len(waited), waited)
		}
		for i, wait := range waited {
			least := want[min(i, len(want)-1)]
			if wait < least || wait > least+least/4 {
				t.Errorf("wait %d was %v, want %v to %v", i+1, wait, least, least+least/4)
			}
		}
		for i := range line.asks {
			within := 0
			for _, later := range line.asks[i:] {
				if later.Sub(line.asks[i]) < time.Hour {
					within++
				}
			}
			if within > 3 {
				t.Fatalf("%d attempts within an hour: %v", within, waited)
			}
		}
		// The old socket is let go of before each attempt, so there is never a second one beside it.
		for i, call := range line.calls {
			if want := []string{"disconnect", "connect"}[i%2]; call != want {
				t.Fatalf("call %d was %q: %v", i, call, line.calls[:i+1])
			}
		}
	})
}

// Which refusals are worth another attempt, and the soonest it may come. A block is waited out in full. A device that
// is gone, a client Facebook won't take and a sign-in that is over are never asked again: only the person can change
// those.
func TestWhichEncryptedRefusalsAreAskedAgain(t *testing.T) {
	const never = 0
	token := func(err error) any {
		return &events.CATRefreshError{Error: fmt.Errorf("failed to send request: %w", err)}
	}
	refused := func(reason events.ConnectFailureReason) any { return &events.ConnectFailure{Reason: reason} }
	signedOut := func(reason events.ConnectFailureReason) any {
		return &events.LoggedOut{OnConnect: true, Reason: reason}
	}
	for name, tc := range map[string]struct {
		event any
		first time.Duration
	}{
		"token not renewed":         {token(errors.New("no answer")), 5 * time.Minute},
		"token asked for too often": {token(httpclient.ErrRateLimited), 4 * time.Hour},
		"rate limit in the answer":  {token(&types.ErrorResponse{ErrorCode: types.GraphQLErrorCodeRateLimited}), 4 * time.Hour},
		"sign-in asked for":         {token(types.ErrPleaseLogIn), never},
		"blocked for a minute":      {&events.TemporaryBan{Expire: time.Minute}, 5 * time.Minute},
		"blocked for a day":         {&events.TemporaryBan{Expire: 24 * time.Hour}, 24 * time.Hour},
		"blocked, no end given":     {&events.TemporaryBan{}, 4 * time.Hour},
		"blocked, end already past": {&events.TemporaryBan{Expire: -time.Hour}, 4 * time.Hour},
		"refused without a reason":  {refused(events.ConnectFailureGeneric), 5 * time.Minute},
		"refused with a new code":   {refused(599), 5 * time.Minute},
		"sign-in over":              {token(httpclient.ErrTokenInvalidated), never},
		"challenge":                 {token(httpclient.ErrChallengeRequired), never},
		"checkpoint":                {token(httpclient.ErrCheckpointRequired), never},
		"consent":                   {token(httpclient.ErrConsentRequired), never},
		"suspended":                 {token(httpclient.ErrAccountSuspended), never},
		"page out of date":          {token(types.ErrPleaseReloadPage), never},
		"device removed":            {signedOut(events.ConnectFailureLoggedOut), never},
		"main device gone":          {signedOut(events.ConnectFailureMainDeviceGone), never},
		"signed out":                {signedOut(events.ConnectFailureUnknownLogout), never},
		"device not found":          {refused(events.ConnectFailureNotFound), never},
		"client not accepted":       {refused(events.ConnectFailureBadUserAgent), never},
		"client not known":          {refused(events.ConnectFailureClientUnknown), never},
		"client too old":            {&events.ClientOutdated{}, never},
		"in use somewhere else":     {&events.StreamReplaced{}, never},
	} {
		t.Run(name, func(t *testing.T) {
			synctest.Test(t, func(t *testing.T) {
				a, line, _ := downAdapter(t)
				started := time.Now()
				a.encryptedEvent(a.crypto, tc.event)
				pass(7 * 24 * time.Hour)
				if tc.first == never {
					if len(line.calls) != 0 {
						t.Fatalf("asked again: %v after %v", line.calls, gaps(started, line.asks))
					}
					return
				}
				// The stand-in takes the first attempt without a word, so there is exactly one.
				if len(line.asks) != 1 {
					t.Fatalf("asked %d times", len(line.asks))
				}
				if wait := line.asks[0].Sub(started); wait < tc.first || wait > tc.first+time.Hour {
					t.Fatalf("asked again after %v, want at least %v", wait, tc.first)
				}
			})
		})
	}
}

// An attempt that could not even open a socket counts like a refusal, and a device whose keys are gone ends it.
func TestAnEncryptedAttemptThatCannotStart(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		a, line, _ := downAdapter(t)
		line.answer = func(ask int) error {
			if ask < 3 {
				return errors.New("handshake failed")
			}
			return wadevice.ErrDeviceDeleted
		}
		started := time.Now()
		a.encryptedEvent(a.crypto, &events.CATRefreshError{Error: errors.New("no answer")})
		pass(7 * 24 * time.Hour)
		waited := gaps(started, line.asks)
		if len(waited) != 3 || waited[1] < 10*time.Minute || waited[2] < 20*time.Minute {
			t.Fatalf("asked after %v, want three growing waits and then nothing", waited)
		}
	})
}

// A block that arrives while a shorter wait is running is waited out all the same, and one attempt follows, not two.
func TestABlockOutlastsAShorterWait(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		a, line, _ := downAdapter(t)
		started := time.Now()
		a.encryptedEvent(a.crypto, &events.CATRefreshError{Error: errors.New("no answer")})
		a.encryptedEvent(a.crypto, &events.TemporaryBan{Expire: 12 * time.Hour})
		a.encryptedEvent(a.crypto, &events.CATRefreshError{Error: errors.New("no answer")})
		pass(7 * 24 * time.Hour)
		if len(line.asks) != 1 || line.asks[0].Sub(started) < 12*time.Hour {
			t.Fatalf("asked after %v", gaps(started, line.asks))
		}
	})
}

// Nothing is asked of a client that was given up on, one that is up again, or a helper that is closing.
func TestAWaitThatIsNoLongerNeededAsksNothing(t *testing.T) {
	for name, change := range map[string]func(*adapter, *downLine){
		"replaced": func(a *adapter, _ *downLine) { a.mu.Lock(); a.crypto = &encrypted{}; a.mu.Unlock() },
		"up again": func(_ *adapter, line *downLine) { line.up = true },
		"closing":  func(a *adapter, _ *downLine) { a.stop() },
	} {
		t.Run(name, func(t *testing.T) {
			synctest.Test(t, func(t *testing.T) {
				a, line, _ := downAdapter(t)
				a.encryptedEvent(a.crypto, &events.CATRefreshError{Error: errors.New("no answer")})
				pass(time.Minute)
				change(a, line)
				pass(24 * time.Hour)
				if len(line.calls) != 0 {
					t.Fatalf("asked anyway: %v", line.calls)
				}
			})
		})
	}
}

// A connection that came back and lasted starts over with the shortest wait. One Facebook drops again at once does not.
func TestOnlyALastingEncryptedConnectionStartsTheWaitsOver(t *testing.T) {
	for _, tc := range []struct{ lasted, next time.Duration }{
		{10 * time.Minute, 20 * time.Minute},
		{time.Hour, 5 * time.Minute},
	} {
		synctest.Test(t, func(t *testing.T) {
			a, line, _ := downAdapter(t)
			refuse := func() { a.encryptedEvent(a.crypto, &events.CATRefreshError{Error: errors.New("no answer")}) }
			line.answer = func(ask int) error {
				if ask == 1 {
					go refuse()
				} else if ask == 2 {
					line.up = true
					go a.encryptedEvent(a.crypto, &events.Connected{})
				}
				return nil
			}
			refuse()
			for waited := 0; len(line.asks) < 2; waited++ {
				if waited > 60 {
					t.Fatalf("asked %d times in an hour", len(line.asks))
				}
				pass(time.Minute)
			}
			time.Sleep(time.Until(line.asks[1].Add(tc.lasted)))
			line.up = false
			dropped := time.Now()
			refuse()
			pass(24 * time.Hour)
			if len(line.asks) != 3 {
				t.Fatalf("asked %d times", len(line.asks))
			}
			if wait := line.asks[2].Sub(dropped); wait < tc.next || wait > tc.next+tc.next/4 {
				t.Fatalf("after %v up the next wait was %v, want %v", tc.lasted, wait, tc.next)
			}
		})
	}
}

// What the helper told the app, in order: the connection's words, and the conversations it named as changed.
func toldOfConnection(t *testing.T, wire *bytes.Buffer) (words, chats []string) {
	t.Helper()
	decoder := json.NewDecoder(bytes.NewReader(wire.Bytes()))
	for decoder.More() {
		var line struct {
			Event  string `json:"event"`
			Result struct {
				Encrypted string   `json:"encrypted"`
				Chats     []string `json:"chats"`
			} `json:"result"`
		}
		if err := decoder.Decode(&line); err != nil {
			t.Fatal(err)
		}
		switch line.Event {
		case "encrypted":
			words = append(words, line.Result.Encrypted)
		case "changed":
			chats = append(chats, line.Result.Chats...)
		}
	}
	return words, chats
}

// Encrypted conversations close to replies when Facebook refuses the connection. They open again when it is back, and
// the app is told so without the helper starting again.
func TestEncryptedConversationsOpenAgainWhenTheConnectionIsBack(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		a, line, wire := downAdapter(t)
		a.chats.encryptedIdentity(7, 555, waTypes.MessengerServer)
		a.chats.hybrid[555] = 7
		a.chats.rememberSearchContact(555, "Alex", "")
		a.chats.addEncrypted(7, "earlier", 555, "hello", "", 1000)
		a.chats.setSecure(true)
		line.up = true
		a.announceEncrypted()
		line.up = false
		line.answer = func(int) error {
			line.up = true
			go a.encryptedEvent(a.crypto, &events.Connected{})
			return nil
		}
		a.encryptedEvent(a.crypto, &events.TemporaryBan{Expire: 2 * time.Hour})
		pass(time.Hour)
		readOnly := func() bool {
			listed := a.chats.chats(10)
			return len(listed) == 1 && listed[0].ReadOnly
		}
		if !readOnly() {
			t.Fatal("the conversation stayed open to replies during a block")
		}
		pass(3 * time.Hour)
		if readOnly() {
			t.Fatal("the conversation stayed closed after the connection came back")
		}
		words, chats := toldOfConnection(t, wire)
		if last := words[len(words)-1]; last != "ready" {
			t.Fatalf("the app was last told %q: %v", last, words)
		}
		if !slices.Contains(chats, "7") {
			t.Fatalf("the app was not told the conversation can take replies again: %v", chats)
		}
	})
}

// A connection Facebook stopped without a refusal event of its own is still called down, not left as it last was.
func TestAStoppedEncryptedConnectionIsReportedDown(t *testing.T) {
	for name, event := range map[string]any{
		"token not renewed":     &events.CATRefreshError{Error: errors.New("no answer")},
		"in use somewhere else": &events.StreamReplaced{},
	} {
		t.Run(name, func(t *testing.T) {
			synctest.Test(t, func(t *testing.T) {
				a, line, wire := downAdapter(t)
				line.up = true
				a.announceEncrypted()
				line.up = false
				a.encryptedEvent(a.crypto, event)
				pass(time.Minute)
				words, _ := toldOfConnection(t, wire)
				if got := strings.Join(words, ","); got != "ready,connecting,down" {
					t.Fatalf("the app was told %q", got)
				}
			})
		})
	}
}
