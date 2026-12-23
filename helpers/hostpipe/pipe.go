// Package hostpipe is what a helper may write to the app that started it, shared by the four messaging helpers.
//
// The app reads one JSON reply per line and stops a helper whose line is too long (HelperConnection.OutputLine). A
// conversation is read again after every restart, so one line too long would keep a service offline. Text, Size and
// Squeeze keep a page within a line; NewEncoder is the last guard.
package hostpipe

import (
	"bytes"
	"encoding/json"
	"errors"
	"io"
	"strconv"
)

// Limit is the longest line the app reads, in characters there and in bytes here, which are never fewer.
const Limit = 8 << 20

// Answers a request in place of its reply. The request may have been a send that went, so neither code may be one the
// app takes for "not sent" (HelperErrorCodes).
type failure struct {
	ID    int    `json:"id"`
	Error string `json:"error"`
}

// NewEncoder writes a helper's replies, each a struct whose first field is its request's id. A reply longer than the
// app reads is answered with an error code instead, and an event that long is dropped: nobody waits for one, and what
// it said is read with the conversation.
func NewEncoder(out io.Writer) *json.Encoder { return json.NewEncoder(lines{out}) }

type lines struct{ out io.Writer }

// json.Encoder hands over each reply in one piece.
func (l lines) Write(line []byte) (int, error) {
	if len(line) > Limit {
		id := requestID(line)
		if id == 0 {
			return len(line), nil
		}
		short, err := json.Marshal(failure{ID: id, Error: "reply_too_long"})
		if err != nil {
			return 0, err
		}
		if _, err := l.out.Write(append(short, '\n')); err != nil {
			return 0, err
		}
		return len(line), nil
	}
	return l.out.Write(line)
}

func requestID(line []byte) int {
	rest, _ := bytes.CutPrefix(line, []byte(`{"id":`))
	digits, _, _ := bytes.Cut(rest[:min(len(rest), 32)], []byte(","))
	id, _ := strconv.Atoi(string(digits))
	return id
}

// Send writes one reply. An error means the pipe is gone. A reply that can't be encoded isn't that: only its own
// request fails.
func Send(encoder *json.Encoder, id int, reply any) error {
	err := encoder.Encode(reply)
	var marshaler *json.MarshalerError
	var value *json.UnsupportedValueError
	var kind *json.UnsupportedTypeError
	if !errors.As(err, &marshaler) && !errors.As(err, &value) && !errors.As(err, &kind) {
		return err
	}
	if id == 0 {
		return nil
	}
	return encoder.Encode(failure{ID: id, Error: "internal_error"})
}
