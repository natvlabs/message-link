package main

import (
	"cmp"
	"slices"

	"go.mau.fi/mautrix-gmessages/pkg/libgm/gmproto"
	"messagelink.local/hostpipe"
)

// Interactive pages default to 20; search indexing may request up to 100 per phone round trip.
func pageCount(requested int) int64 {
	if requested < 1 {
		return 20
	}
	if requested > 100 {
		return 100
	}
	return int64(requested)
}

// Without a returned cursor, continue from the oldest message (microseconds to
// cursor milliseconds), matching the upstream connector.
func pageCursor(result *gmproto.ListMessagesResponse) *gmproto.Cursor {
	cursor := result.GetCursor()
	if cursor == nil && len(result.GetMessages()) > 0 {
		oldest := result.GetMessages()[0]
		for _, m := range result.GetMessages() {
			if m.GetTimestamp() < oldest.GetTimestamp() {
				oldest = m
			}
		}
		cursor = &gmproto.Cursor{LastItemID: oldest.GetMessageID(), LastItemTimestamp: oldest.GetTimestamp() / 1000}
	}
	return cursor
}

// The newest messages of a page that fit one reply, in the phone's order, and the cursor for what is older than them. The
// cursor names a millisecond and the phone's times are finer, so messages sharing one are kept or left together. The
// newest always stay: if they alone are too much, their long texts are shortened.
func fitPage(result *gmproto.ListMessagesResponse, view func(*gmproto.Message) viewMessage) ([]viewMessage, *gmproto.Cursor) {
	type sized struct {
		message *gmproto.Message
		view    viewMessage
	}
	page := make([]sized, 0, len(result.GetMessages()))
	for _, m := range result.GetMessages() {
		page = append(page, sized{m, view(m)})
	}
	newest := slices.Clone(page)
	slices.SortStableFunc(newest, func(a, b sized) int { return cmp.Compare(b.message.GetTimestamp(), a.message.GetTimestamp()) })
	kept, room := map[*gmproto.Message]bool{}, hostpipe.Room
	for from, to := 0, 0; from < len(newest); from = to {
		together := []viewMessage{}
		for ; to < len(newest) && newest[to].message.GetTimestamp()/1000 == newest[from].message.GetTimestamp()/1000; to++ {
			together = append(together, newest[to].view)
		}
		if room -= hostpipe.Size(together); room < 0 && from > 0 {
			break
		}
		for _, item := range newest[from:to] {
			kept[item.message] = true
		}
	}
	messages := make([]viewMessage, 0, len(kept))
	fitting := &gmproto.ListMessagesResponse{Cursor: result.GetCursor()}
	for _, item := range page {
		if kept[item.message] {
			messages = append(messages, item.view)
			fitting.Messages = append(fitting.Messages, item.message)
		}
	}
	if len(kept) < len(page) {
		// The phone's cursor is for what lies past the whole page.
		fitting.Cursor = nil
	}
	hostpipe.Squeeze(messages, func(message *viewMessage) []*string { return []*string{&message.Text} })
	return messages, pageCursor(fitting)
}

// The three folders the list and the Spam view read.
func listFolder(name string) (gmproto.ListConversationsRequest_Folder, bool) {
	switch name {
	case "", "inbox":
		return gmproto.ListConversationsRequest_INBOX, true
	case "archive":
		return gmproto.ListConversationsRequest_ARCHIVE, true
	case "spam":
		return gmproto.ListConversationsRequest_SPAM_BLOCKED, true
	}
	return gmproto.ListConversationsRequest_UNKNOWN, false
}
