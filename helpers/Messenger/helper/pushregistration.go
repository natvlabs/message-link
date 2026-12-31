package main

import (
	"bytes"
	"context"
	"crypto/ecdh"
	"crypto/rand"
	"encoding/json"
	"io"
	"os"
	"time"

	receiver "github.com/beeper/push-receiver"
	"go.mau.fi/mautrix-meta/pkg/messagix/pushcrypto"
)

const pushLifetime = 7 * 24 * time.Hour

// Only the receiver needs to resume. The endpoint token and the Facebook session
// are not part of this file. Bind the seal to the account as well as the machine.
type pushRegistration struct {
	Account string
	Until   time.Time
	GCM     receiver.GCMCredentials
	AppID   string
	Keys    pushcrypto.PushKeys
}

func (r *pushRegistration) valid(account string, now time.Time) bool {
	if r.Account != account || !now.Before(r.Until) || r.Until.Sub(now) > pushLifetime || r.AppID == "" || r.GCM.AndroidID == 0 || r.GCM.SecurityToken == 0 || len(r.Keys.Auth) != 16 {
		return false
	}
	private, err := ecdh.P256().NewPrivateKey(r.Keys.Private)
	return err == nil && bytes.Equal(private.PublicKey().Bytes(), r.Keys.P256DH)
}

func savePush(file *os.File, r *pushRegistration) bool {
	raw, err := json.Marshal(r)
	if err != nil {
		return false
	}
	defer clear(raw)
	sealed, err := protectLocal(raw)
	if err != nil {
		return false
	}
	_, err = file.WriteAt(sealed, 0)
	return err == nil && file.Truncate(int64(len(sealed))) == nil && file.Sync() == nil
}

// Reserve the one attempt before contacting either service. Even an interrupted
// write leaves a file, so a crash or lost answer never authorizes a second POST.
func openPush(ctx context.Context, path string, viewer int64, now time.Time, register func(context.Context, *pushRegistration) bool) *pushRegistration {
	if viewer <= 0 || ctx.Err() != nil {
		return nil
	}
	account := messengerAccountKey(viewer)
	file, err := os.OpenFile(path, os.O_CREATE|os.O_EXCL|os.O_WRONLY, 0600)
	if os.IsExist(err) {
		file, err := os.Open(path)
		if err != nil {
			return nil
		}
		defer file.Close()
		sealed, err := io.ReadAll(io.LimitReader(file, 16<<10))
		if err != nil {
			return nil
		}
		raw, err := unprotectLocal(sealed)
		if err != nil {
			return nil
		}
		defer clear(raw)
		var r pushRegistration
		if json.Unmarshal(raw, &r) == nil && r.valid(account, now) {
			return &r
		}
		return nil
	}
	if err != nil {
		return nil
	}
	defer file.Close()
	private, err := ecdh.P256().GenerateKey(rand.Reader)
	if err != nil {
		return nil
	}
	r := &pushRegistration{Account: account, Until: now.Add(pushLifetime)}
	if !savePush(file, r) {
		return nil
	}
	r.Keys = pushcrypto.PushKeys{Private: private.Bytes(), P256DH: private.PublicKey().Bytes(), Auth: make([]byte, 16)}
	rand.Read(r.Keys.Auth)
	deadline, cancel := context.WithTimeout(ctx, 45*time.Second)
	defer cancel()
	if deadline.Err() != nil || !register(deadline, r) || !r.valid(account, now) || !savePush(file, r) {
		return nil
	}
	return r
}
