package main

import (
	"bytes"
	"context"
	"os"
	"path/filepath"
	"testing"
	"time"

	receiver "github.com/beeper/push-receiver"
)

func TestPushRegistrationResumesOnlyConfirmedUnexpiredAccount(t *testing.T) {
	for _, success := range []bool{true, false} {
		path := filepath.Join(t.TempDir(), "push-timing.protected")
		now := time.Now()
		attempts := 0
		register := func(ctx context.Context, r *pushRegistration) bool {
			attempts++
			if ctx.Err() != nil || len(r.Keys.Auth) != 16 || len(r.Keys.Private) != 32 || len(r.Keys.P256DH) != 65 {
				t.Fatal("bad subscription")
			}
			r.GCM = receiver.GCMCredentials{AndroidID: 1, SecurityToken: 2}
			r.AppID = "invented-app"
			return success
		}
		open := func(viewer int64, at time.Time) *pushRegistration {
			return openPush(t.Context(), path, viewer, at, register)
		}
		first := open(7, now)
		again := open(7, now.Add(time.Hour))
		if (first != nil) != success || (again != nil) != success {
			t.Fatal("wrong registration state")
		}
		raw, err := os.ReadFile(path)
		if err != nil || !bytes.HasPrefix(raw, protectedPrefix) || bytes.Contains(raw, []byte("invented-app")) {
			t.Fatal("unprotected registration")
		}
		if success && (!bytes.Equal(first.Keys.Private, again.Keys.Private) || bytes.Contains(raw, first.Keys.Private) || again.GCM != first.GCM) {
			t.Fatal("keys or registration changed")
		}
		if open(8, now) != nil || open(7, now.Add(7*24*time.Hour)) != nil {
			t.Fatal("resumed wrong account or expired subscription")
		}
		if os.WriteFile(path, []byte("damaged"), 0600) != nil || open(7, now) != nil || attempts != 1 {
			t.Fatal("retried an unknown outcome")
		}
	}
}
