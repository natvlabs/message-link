package hostpipe

import (
	"encoding/json"
	"time"
	"unicode/utf8"
)

// Room is how much of a line the messages or conversations of one reply may take, encoded. The rest is for what a reply
// says around them.
const Room = Limit - 1<<20

// The longest text a reply carries whole, in characters. Longer than any service sends today, and at six bytes for a
// character JSON escapes, still a small part of a line.
const maxText = 100_000

// Ends a text that was cut. The app has no other sign for one, so the message says it itself.
const cutMark = "\n\n[The rest of this message is too long to show.]"

// Text is a message's text as the host is given it: whole, or cut and saying so.
func Text(text string) string { return cut(text, maxText) }

func cut(text string, limit int) string {
	if len(text) <= limit || utf8.RuneCountInString(text) <= limit {
		return text
	}
	end := 0
	for range limit {
		_, size := utf8.DecodeRuneInString(text[end:])
		end += size
	}
	return text[:end] + cutMark
}

// Size is how many bytes a value takes in a reply. JSON escapes <, > and & to six bytes each, so a text's own length
// says little. A value that can't be encoded takes none: Send answers for it.
func Size(value any) int {
	encoded, _ := json.Marshal(value)
	return len(encoded)
}

// Squeeze shortens the longest texts of a page that can't be asked for in smaller pieces, no more than it takes for
// the page to fit. Nothing is left out: an item always stays, with its beginning.
func Squeeze[T any](items []T, texts func(*T) []*string) {
	for limit := maxText / 2; limit > 0 && Size(items) > Room; limit /= 2 {
		for i := range items {
			for _, text := range texts(&items[i]) {
				*text = cut(*text, limit)
			}
		}
	}
}

// Time is a service's time as JSON and the app can hold it. encoding/json refuses a year past 9999, and with it the whole
// reply, so a time out of range becomes the nearest one in it: order among messages is kept.
func Time(at time.Time) time.Time {
	if first := time.UnixMilli(0); at.Before(first) {
		return first.UTC()
	}
	if last := time.Date(9999, 1, 1, 0, 0, 0, 0, time.UTC); at.After(last) {
		return last
	}
	return at.UTC()
}
