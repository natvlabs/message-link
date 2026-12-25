//go:build windows

package main

import (
	"bytes"
	"errors"
	"os"
	"path/filepath"
	"testing"

	"tailscale.com/ipn"
)

// The node's state survives a restart sealed, and the file on disk never holds it in the clear.
func TestSealedStoreRoundTrip(t *testing.T) {
	dir := t.TempDir()
	store, err := newStateStore(dir)
	if err != nil {
		t.Fatal(err)
	}
	if _, err := store.ReadState("_machinekey"); !errors.Is(err, ipn.ErrStateNotExist) {
		t.Fatalf("an empty store answered %v", err)
	}
	secret := []byte(`privkey:0123456789abcdef-a-secret-the-file-must-not-show`)
	if err := store.WriteState("_machinekey", secret); err != nil {
		t.Fatal(err)
	}
	onDisk, err := os.ReadFile(filepath.Join(dir, sealedStateFile))
	if err != nil {
		t.Fatal(err)
	}
	if bytes.Contains(onDisk, []byte("a-secret-the-file-must-not-show")) || bytes.Contains(onDisk, []byte("_machinekey")) {
		t.Fatal("the state is on disk in the clear")
	}
	again, err := newStateStore(dir)
	if err != nil {
		t.Fatal(err)
	}
	if got, err := again.ReadState("_machinekey"); err != nil || !bytes.Equal(got, secret) {
		t.Fatalf("the state did not come back: %v", err)
	}
	// Deleting a key is kept too.
	if err := again.WriteState("_machinekey", nil); err != nil {
		t.Fatal(err)
	}
	third, err := newStateStore(dir)
	if err != nil {
		t.Fatal(err)
	}
	if _, err := third.ReadState("_machinekey"); !errors.Is(err, ipn.ErrStateNotExist) {
		t.Fatal("a deleted key came back")
	}
}

// A write that cannot replace the file is an error, and the state kept before it still opens; the next one goes through.
func TestSealedStoreKeepsTheLastWholeState(t *testing.T) {
	dir := t.TempDir()
	store, err := newStateStore(dir)
	if err != nil {
		t.Fatal(err)
	}
	if err := store.WriteState("_machinekey", []byte("first")); err != nil {
		t.Fatal(err)
	}
	// A folder where the temporary file goes: nothing can be written.
	temporary := filepath.Join(dir, sealedStateFile+".tmp")
	if err := os.Mkdir(temporary, 0o700); err != nil {
		t.Fatal(err)
	}
	if err := store.WriteState("_machinekey", []byte("second")); err == nil {
		t.Fatal("a state that could not be written was called kept")
	}
	if err := os.Remove(temporary); err != nil {
		t.Fatal(err)
	}
	// The file held open: the new one is written but cannot take its place.
	held, err := os.Open(filepath.Join(dir, sealedStateFile))
	if err != nil {
		t.Fatal(err)
	}
	err = store.WriteState("_machinekey", []byte("third"))
	held.Close()
	if err == nil {
		t.Fatal("a state that did not replace the old one was called kept")
	}
	again, err := newStateStore(dir)
	if err != nil {
		t.Fatal(err)
	}
	if got, err := again.ReadState("_machinekey"); err != nil || string(got) != "first" {
		t.Fatalf("the state before the refused writes did not come back: %q %v", got, err)
	}
	if err := store.WriteState("_machinekey", []byte("fourth")); err != nil {
		t.Fatal(err)
	}
	if _, err := os.Stat(temporary); !errors.Is(err, os.ErrNotExist) {
		t.Fatal("the temporary file was left beside the state")
	}
	if again, err = newStateStore(dir); err != nil {
		t.Fatal(err)
	}
	if got, err := again.ReadState("_machinekey"); err != nil || string(got) != "fourth" {
		t.Fatalf("the state after the refused writes did not come back: %q %v", got, err)
	}
}

// A file that cannot be unsealed is an error, never an empty node that would sign in beside the old one.
func TestSealedStoreRefusesDamage(t *testing.T) {
	dir := t.TempDir()
	if err := os.WriteFile(filepath.Join(dir, sealedStateFile), []byte("not sealed at all"), 0o600); err != nil {
		t.Fatal(err)
	}
	if _, err := newStateStore(dir); err == nil {
		t.Fatal("a damaged state opened")
	}
}
