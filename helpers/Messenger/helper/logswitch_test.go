package main

import (
	"bufio"
	"io"
	"os"
	"path/filepath"
	"strings"
	"testing"
)

// The person's diagnostics switch, turned while the helper runs: off stops the writing at once, on starts it again in the same file, and neither needs a restart.
func TestTheLogFollowsTheDiagnosticsSwitch(t *testing.T) {
	path := filepath.Join(t.TempDir(), "helper.log")
	t.Setenv("MESSAGELINK_MESSENGER_LOG", path)
	previous := diagnostics
	diagnostics = &logger{}
	t.Cleanup(func() { closeLog(); diagnostics = previous })
	a := newAdapter(&output{})
	openLog()
	logf("first line")
	if _, code := call(a, "log.record", `{"on":false}`); code != "" {
		t.Fatalf("the switch was refused: %s", code)
	}
	logf("hidden line")
	if _, code := call(a, "log.record", `{"on":true}`); code != "" {
		t.Fatalf("the switch was refused: %s", code)
	}
	logf("last line")
	if _, code := call(a, "log.record", `{}`); code != "invalid_input" {
		t.Fatalf("a switch with no choice was answered %q", code)
	}
	written := readHelperLog(t, path)
	if !strings.Contains(written, "first line") || strings.Contains(written, "hidden line") || !strings.Contains(written, "last line") {
		t.Fatalf("the log did not follow the switch:\n%s", written)
	}
	if _, err := os.Stat(path + ".previous"); err == nil {
		t.Fatal("turning the switch replaced the run's own log")
	}
}

// Started with the switch off, the helper leaves the last run's log as it is and opens one only once asked to record.
func TestAHelperStartedWithDiagnosticsOffOpensNoLog(t *testing.T) {
	path := filepath.Join(t.TempDir(), "helper.log")
	if err := os.WriteFile(path, []byte("an earlier run\n"), 0o600); err != nil {
		t.Fatal(err)
	}
	t.Setenv("MESSAGELINK_MESSENGER_LOG", path)
	t.Setenv("MESSAGELINK_DATA_ROOT", t.TempDir())
	t.Setenv("MESSAGELINK_MESSENGER_OFFLINE", "1")
	t.Setenv("MESSAGELINK_DIAGNOSTICS", "off")
	previous := diagnostics
	t.Cleanup(func() { closeLog(); diagnostics = previous })
	// One request to a helper of its own, whose input ends once it has answered: an end before that calls the request off.
	run := func(frame string) string {
		diagnostics = &logger{}
		in, asks := io.Pipe()
		answers, out := io.Pipe()
		done := make(chan struct{})
		go func() { defer close(done); serve(in, out); _ = out.Close() }()
		_, _ = io.WriteString(asks, frame+"\n")
		answer, _ := bufio.NewReader(answers).ReadString('\n')
		_ = asks.Close()
		<-done
		return answer
	}
	run(`{"id":1,"method":"hello"}`)
	if kept, err := os.ReadFile(path); err != nil || string(kept) != "an earlier run\n" {
		t.Fatalf("a helper started with diagnostics off wrote its log: %q %v", kept, err)
	}
	// The switch works in every mode, an offline helper's included.
	if answered := run(`{"id":1,"method":"log.record","params":{"on":true}}`); !strings.Contains(answered, `"recording":true`) {
		t.Fatalf("the switch was refused: %s", answered)
	}
	if written := readHelperLog(t, path); !strings.Contains(written, "helper started") {
		t.Fatalf("the log was not opened when recording was turned on: %q", written)
	}
}
