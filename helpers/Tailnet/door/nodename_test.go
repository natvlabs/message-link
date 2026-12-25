package main

import (
	"errors"
	"os"
	"path/filepath"
	"testing"
)

func TestDefaultNodeNameRetainedAcrossStateCreation(t *testing.T) {
	for _, old := range []string{"", "tailscaled.state", "tailscaled.state.sealed"} {
		t.Run(old, func(t *testing.T) {
			dir := t.TempDir()
			want := "messagelink-server"
			if old != "" {
				os.WriteFile(filepath.Join(dir, old), []byte("untouched"), 0600)
				want = "messages-server"
			}
			name, err := defaultNodeName(dir)
			if err != nil || name != want {
				t.Fatalf("first: %q %v", name, err)
			}
			os.WriteFile(filepath.Join(dir, "tailscaled.state"), []byte("untouched"), 0600)
			name, err = defaultNodeName(dir)
			if err != nil || name != want {
				t.Fatalf("restart: %q %v", name, err)
			}
			if data, _ := os.ReadFile(filepath.Join(dir, "tailscaled.state")); string(data) != "untouched" {
				t.Fatal("node state changed")
			}
		})
	}
}

// The name is kept whole with nothing beside it. One that cannot be kept is an error, and no half of it stands as the name.
func TestDefaultNodeNameKeptWhole(t *testing.T) {
	dir := t.TempDir()
	path := filepath.Join(dir, "node-name")
	if err := os.Mkdir(path+".tmp", 0o700); err != nil {
		t.Fatal(err)
	}
	if name, err := defaultNodeName(dir); err == nil {
		t.Fatalf("a name that could not be kept was used: %q", name)
	}
	if _, err := os.Stat(path); !errors.Is(err, os.ErrNotExist) {
		t.Fatal("a name was left behind")
	}
	if err := os.Remove(path + ".tmp"); err != nil {
		t.Fatal(err)
	}
	if name, err := defaultNodeName(dir); err != nil || name != "messagelink-server" {
		t.Fatalf("the next start: %q %v", name, err)
	}
	if kept, err := os.ReadFile(path); err != nil || string(kept) != "messagelink-server" {
		t.Fatalf("the kept name: %q %v", kept, err)
	}
	if _, err := os.Stat(path + ".tmp"); !errors.Is(err, os.ErrNotExist) {
		t.Fatal("the temporary file was left beside the name")
	}
}
