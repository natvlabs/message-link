package main

import (
	"context"
	"encoding/json"
	"io"
	"os"
	"path/filepath"
	"strings"
	"sync"
	"time"

	receiver "github.com/beeper/push-receiver"
	"github.com/rs/zerolog"
	"go.mau.fi/mautrix-meta/pkg/messagix"
	"go.mau.fi/mautrix-meta/pkg/messagix/pushcrypto"
	"go.mau.fi/mautrix-meta/pkg/messagix/types"
)

// Public web application server key from the pinned Meta connector's pushCfg.
const facebookSender = "BIBn3E_rWTci8Xn6P9Xj3btShT85Wdtne0LtwNUyRQ5XjFNkuTq9j4MPAVLvAFhXrUU1A9UxyxBA7YIOjqDIDHI"

func (a *adapter) allowPush(server bool, platform types.Platform) bool {
	return server && platform == types.Facebook && os.Getenv("MESSAGELINK_MESSENGER_PUSH_TIMING") == "1" &&
		os.Getenv("MESSAGELINK_DATA_ROOT") != "" && !a.observeReceipts && !a.mediaCheck && !a.offline && !a.testReceipt
}

// zerolog skips attaching a disabled logger to an empty context. Attach a
// discard logger first so even a trace-enabled global default cannot be used.
func silentPush(ctx context.Context) context.Context {
	return zerolog.Nop().WithContext(zerolog.New(io.Discard).WithContext(ctx))
}

func (r *pushRegistration) messageID(ctx context.Context, event *receiver.MessageEvent) string {
	if event.AppID != r.AppID || event.From != facebookSender || len(event.RawData) > 8192 {
		return ""
	}
	packet := pushcrypto.WebPushData{Data: event.RawData}
	for _, field := range event.AppData {
		switch strings.ToLower(field.GetKey()) {
		case "content-encoding":
			packet.ContentEncoding = field.GetValue()
		case "encryption":
			packet.Encryption = field.GetValue()
		case "crypto-key":
			packet.CryptoKey = field.GetValue()
		}
	}
	raw, err := json.Marshal(packet)
	if err != nil {
		return ""
	}
	data, err := r.Keys.Decrypt(ctx, raw)
	if err != nil || data == nil {
		return ""
	}
	return data.MessageID
}

type pushObserver struct {
	once   sync.Once
	ctx    context.Context
	cancel context.CancelFunc
}

func (a *adapter) startPush() {
	if p := a.push; p != nil {
		p.once.Do(func() { go a.runPush(p.ctx) })
	}
}

func (a *adapter) stopPush() {
	if a.push != nil {
		a.push.cancel()
	}
}

func (a *adapter) runPush(ctx context.Context) {
	defer func() {
		if recover() != nil {
			logf("push observer stopped")
		}
	}()
	ctx = silentPush(ctx)
	viewer := a.chats.viewer()
	account, err := a.client.GetCurrentAccount()
	if err != nil || account.GetFBID() != viewer || movedAway(viewer) {
		return
	}
	path := filepath.Join(messengerStorageRoot(), "push-timing.protected")
	r := openPush(ctx, path, viewer, time.Now(), func(ctx context.Context, r *pushRegistration) bool {
		creds, err := receiver.CheckIn(ctx, &receiver.GCMCredentials{})
		if err != nil || creds.AndroidID == 0 || creds.SecurityToken == 0 {
			return false
		}
		registration, err := receiver.RegisterGCM(ctx, facebookSender, *creds, &receiver.GCMRegistrationOpts{Expiry: pushLifetime})
		if err != nil || registration.AppID == "" || registration.Token == "" || ctx.Err() != nil || a.client.GetCookies().GetUserID() != viewer {
			return false
		}
		r.GCM, r.AppID = *creds, registration.AppID
		keys := messagix.PushKeys{P256DH: r.Keys.P256DH, Auth: r.Keys.Auth}
		return a.client.Facebook.RegisterPushNotifications(ctx, "https://fcm.googleapis.com/fcm/send/"+registration.Token, keys) == nil
	})
	if r == nil {
		logf("push observer unavailable")
		return
	}
	ctx, cancel := context.WithDeadline(ctx, r.Until)
	defer cancel()
	r.observe(ctx, a.chats, newPushTiming(), func() <-chan receiver.Event {
		c := receiver.New(receiver.WithCreds(&r.GCM), receiver.WithRetry(false), receiver.WithMaxUnackedIDs(1))
		go func() {
			defer func() {
				if recover() != nil {
					cancel()
				}
			}()
			c.Listen(ctx)
		}()
		return c.Events
	})
}

// Back off only the receiving socket. Keep counting ordinary messages during
// outages, and never send a failed connection back through registration.
func (r *pushRegistration) observe(ctx context.Context, s *store, m *pushTiming, listen func() <-chan receiver.Event) {
	tick := time.NewTicker(time.Minute)
	defer tick.Stop()
	defer s.observePush(nil, time.Time{})
	defer func() { logf("push observer stopped %s", m.totals()) }()
	var events <-chan receiver.Event
	reconnect := time.After(0)
	delay := time.Minute
	var connected time.Time
	for {
		var line string
		select {
		case <-ctx.Done():
			// Listen sends even during shutdown. Drain through its final disconnect.
			if events != nil {
				for range events {
				}
			}
			return
		case <-reconnect:
			if ctx.Err() != nil {
				return
			}
			reconnect = nil
			events = listen()
		case now := <-tick.C:
			m.expire(now)
		case sample := <-m.arrivals:
			line = m.record(sample)
		case event, ok := <-events:
			if !ok {
				events = nil
				// A brief connection must not defeat backoff. Reset after a full heartbeat interval.
				if !connected.IsZero() && time.Since(connected) >= 10*time.Minute {
					delay = time.Minute
				}
				connected = time.Time{}
				logf("push receiver disconnected")
				reconnect = time.After(delay)
				delay = min(2*delay, 30*time.Minute)
				continue
			}
			switch v := event.(type) {
			case *receiver.UnauthorizedError:
				return
			case *receiver.ConnectedEvent:
				connected = time.Now()
				if m.sinceMs == 0 {
					s.observePush(m, connected)
				}
				logf("push receiver connected")
			case *receiver.MessageEvent:
				now := time.Now()
				if id := r.messageID(ctx, v); id != "" {
					line = m.record(pushSampleFor(id, now, 0))
				} else {
					m.rejected++
					line = m.totals()
				}
			}
		}
		if line != "" {
			logf("%s", line)
		}
	}
}
