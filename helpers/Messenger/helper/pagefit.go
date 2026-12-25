package main

import "messagelink.local/hostpipe"

// The newest messages of a page that fit one reply. Older ones are left out by whole moments only,
// because the app asks for the next page by the time this one starts at. The newest always stays: if its messages alone
// are too much, their long texts are shortened.
func fitNewest(page []viewMessage) []viewMessage {
	start, room := len(page), hostpipe.Room
	for start > 0 {
		from := start - 1
		for from > 0 && page[from-1].At.Equal(page[from].At) {
			from--
		}
		size := hostpipe.Size(page[from:start])
		if size > room && start < len(page) {
			break
		}
		room -= size
		start = from
	}
	kept := page[start:]
	squeeze(kept)
	return kept
}

func squeeze(page []viewMessage) {
	hostpipe.Squeeze(page, func(message *viewMessage) []*string { return []*string{&message.Text} })
}
