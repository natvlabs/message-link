package main

import (
	"bytes"
	"context"
	"crypto/aes"
	"crypto/cipher"
	"crypto/ecdh"
	"crypto/hkdf"
	"crypto/rand"
	"crypto/sha256"
	"encoding/base64"
	"testing"
	"testing/synctest"
	"time"

	receiver "github.com/beeper/push-receiver"
	pb "github.com/beeper/push-receiver/pb/mcs"
	"github.com/rs/zerolog"
	"go.mau.fi/mautrix-meta/pkg/messagix/pushcrypto"
	"go.mau.fi/mautrix-meta/pkg/messagix/types"
	"google.golang.org/protobuf/proto"
)

func TestPushRequiresServerLoginAndOperatorOptIn(t *testing.T) {
	t.Setenv("MESSAGELINK_DATA_ROOT", t.TempDir())
	t.Setenv("MESSAGELINK_MESSENGER_PUSH_TIMING", "")
	a := newAdapter(nil)
	defer a.stop()
	if a.allowPush(true, types.Facebook) {
		t.Fatal("enabled by default")
	}
	t.Setenv("MESSAGELINK_MESSENGER_PUSH_TIMING", "1")
	if !a.allowPush(true, types.Facebook) || a.allowPush(false, types.Facebook) || a.allowPush(true, types.Instagram) {
		t.Fatal("server gate")
	}
	for _, flag := range []*bool{&a.observeReceipts, &a.mediaCheck, &a.offline, &a.testReceipt} {
		*flag = true
		if a.allowPush(true, types.Facebook) {
			t.Fatal("diagnostic enrolled")
		}
		*flag = false
	}
}

func TestPushObserverStopsDuringReconnectAndNeverChangesChats(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		r, event := syntheticPush()
		ctx, cancel := context.WithCancel(silentPush(t.Context()))
		defer cancel()
		s := newStore()
		m := newPushTiming()
		attempts := 0
		go r.observe(ctx, s, m, func() <-chan receiver.Event {
			attempts++
			events := make(chan receiver.Event, 2)
			events <- &receiver.ConnectedEvent{}
			events <- event
			close(events)
			return events
		})
		synctest.Wait()
		if s.push != m || m.pushes != 1 {
			t.Fatal("did not start listening")
		}
		m.arrivals <- pushSampleFor("synthetic-reference", time.Now(), time.Now().UnixMilli())
		synctest.Wait()
		if m.matched != 1 || s.threadCount() != 0 {
			t.Fatal("observer missed an arrival during reconnect or changed chats")
		}
		time.Sleep(time.Minute)
		synctest.Wait()
		if attempts != 2 || m.pushes != 1 {
			t.Fatal("retry or redelivery")
		}
		cancel()
		synctest.Wait()
		if s.push != nil {
			t.Fatal("observer stayed active after cancellation")
		}
	})
}

func TestPushReconnectBacksOffOnlyWhileUnstable(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		ctx, cancel := context.WithCancel(t.Context())
		defer cancel()
		var events chan receiver.Event
		var attempts int
		r := &pushRegistration{}
		go r.observe(ctx, newStore(), newPushTiming(), func() <-chan receiver.Event {
			attempts++
			events = make(chan receiver.Event, 1)
			events <- &receiver.ConnectedEvent{}
			return events
		})
		synctest.Wait()
		for i, wait := range []time.Duration{time.Minute, 2 * time.Minute, time.Minute} {
			if i == 2 {
				time.Sleep(time.Hour)
			}
			close(events)
			time.Sleep(wait - time.Second)
			synctest.Wait()
			if attempts != i+1 {
				t.Fatalf("reconnected early after drop %d", i+1)
			}
			time.Sleep(time.Second)
			synctest.Wait()
			if attempts != i+2 {
				t.Fatalf("no reconnect after %s on drop %d", wait, i+1)
			}
		}
		cancel()
		close(events)
		synctest.Wait()
	})
}

func TestPushDecodesOnlyOurSubscriptionWithoutLogging(t *testing.T) {
	var log bytes.Buffer
	loud := zerolog.New(&log).Level(zerolog.TraceLevel)
	before := zerolog.DefaultContextLogger
	zerolog.DefaultContextLogger = &loud
	defer func() { zerolog.DefaultContextLogger = before }()
	for _, parent := range []context.Context{t.Context(), loud.WithContext(t.Context())} {
		ctx := silentPush(parent)
		if zerolog.Ctx(ctx).GetLevel() != zerolog.Disabled {
			t.Fatal("upstream logs enabled")
		}
		r, event := syntheticPush()
		if r.messageID(ctx, event) != "synthetic-reference" {
			t.Fatal("reference lost")
		}
		event.From = "other"
		if r.messageID(ctx, event) != "" {
			t.Fatal("other sender")
		}
		event.From = facebookSender
		event.AppID = "other"
		if r.messageID(ctx, event) != "" {
			t.Fatal("other subscription")
		}
		event.AppID = r.AppID
		event.RawData[0] ^= 1
		if r.messageID(ctx, event) != "" || log.Len() != 0 {
			t.Fatal("exposed a payload or accepted corrupt data")
		}
	}
}

// An invented legacy aesgcm notification like the relay's MessageEvent.
func syntheticPush() (*pushRegistration, *receiver.MessageEvent) {
	client, _ := ecdh.P256().GenerateKey(rand.Reader)
	server, _ := ecdh.P256().GenerateKey(rand.Reader)
	salt, auth := make([]byte, 16), make([]byte, 16)
	rand.Read(salt)
	rand.Read(auth)
	dh, _ := server.ECDH(client.PublicKey())
	ikm, _ := hkdf.Key(sha256.New, dh, auth, "Content-Encoding: auth\x00", 32)
	derive := func(label string, n int) []byte {
		info := "Content-Encoding: " + label + "\x00P-256\x00\x00A" + string(client.PublicKey().Bytes()) + "\x00A" + string(server.PublicKey().Bytes())
		k, _ := hkdf.Key(sha256.New, ikm, salt, info, n)
		return k
	}
	block, _ := aes.NewCipher(derive("aesgcm", 16))
	gcm, _ := cipher.NewGCM(block)
	data := gcm.Seal(nil, derive("nonce", 12), []byte("\x00\x00{\"n\":\"synthetic-reference\",\"message\":\"private\"}"), nil)
	keys := pushcrypto.PushKeys{Private: client.Bytes(), Auth: auth, P256DH: client.PublicKey().Bytes()}
	b64 := base64.RawURLEncoding.EncodeToString
	return &pushRegistration{AppID: "test", Keys: keys}, &receiver.MessageEvent{AppID: "test", From: facebookSender, RawData: data, AppData: []*pb.AppData{
		{Key: proto.String("content-encoding"), Value: proto.String("aesgcm")},
		{Key: proto.String("crypto-key"), Value: proto.String("dh=" + b64(server.PublicKey().Bytes()))},
		{Key: proto.String("encryption"), Value: proto.String("salt=" + b64(salt))},
	}}
}
