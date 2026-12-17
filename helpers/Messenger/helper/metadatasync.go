package main

import (
	"context"
	"strconv"
	"strings"
	"time"

	"go.mau.fi/whatsmeow/proto/waArmadilloApplication"
	waTypes "go.mau.fi/whatsmeow/types"
	"go.mau.fi/whatsmeow/types/events"
)

// What the account did on another device, as Messenger tells the account's other encrypted devices (mautrix/meta#512).
// Deleting an encrypted conversation there sends no deletion row on the ordinary connection, only this. The other
// actions are counted in the log and nothing more. Call with a.state held.
func (a *adapter) applyMetadataSyncLocked(evt *events.FBMessage, notice *waArmadilloApplication.Armadillo_ApplicationData_MetadataSyncNotification) {
	var deletes, archives, reads, messages, other int
	for _, action := range notice.GetActions() {
		chat := action.GetChatAction()
		switch {
		case chat.GetChatDelete() != nil:
			deletes++
		case chat.GetChatArchive() != nil:
			archives++
		case chat.GetChatRead() != nil:
			reads++
		case action.GetMessageAction() != nil:
			messages++
		default:
			other++
		}
	}
	logf("e2ee metadata sync id=%s own=%v chatDelete=%d chatArchive=%d chatRead=%d message=%d other=%d",
		tagOf(evt.Info.ID), evt.Info.IsFromMe, deletes, archives, reads, messages, other)
	// Only this account's own devices can say what it deleted.
	if !evt.Info.IsFromMe {
		return
	}
	for _, action := range notice.GetActions() {
		deleted := action.GetChatAction().GetChatDelete()
		if deleted == nil {
			continue
		}
		last := deleted.GetMessageRange().GetLastMessageTimestamp()
		units := "action=" + timestampUnit(action.GetActionTimestamp()) + " range=" + timestampUnit(last)
		key, known := a.chats.encryptedThreadAt(action.GetChatAction().GetChatID())
		if !known {
			logf("e2ee chat delete notice outcome=unknown_chat %s", units)
			continue
		}
		outcome := a.forgetChatThroughLocked(context.Background(), key, deletionMoment(action.GetActionTimestamp(), last, evt.Info.Timestamp))
		logf("e2ee chat delete notice chat=%s outcome=%s %s", tag(key), outcome, units)
	}
}

// When a conversation was deleted on another device, in Unix ms, or 0 when the notice gives no time. The device's own
// clock says when, the newest message it deleted is the least that can mean, and the notice itself was sent no earlier.
// Facebook's time for the notice is the cap, so a fast clock there can't reach messages sent since.
func deletionMoment(action, lastMessage int64, sent time.Time) int64 {
	moment := max(noticeMillis(action), noticeMillis(lastMessage))
	if sent.IsZero() {
		return moment
	}
	// whatsmeow reads a message's time in whole seconds.
	took := noticeMillis(sent.Unix())
	if moment == 0 {
		return took
	}
	return min(moment, took)
}

// The schema names no unit, and no notice has been seen with its times: WhatsApp's own message range counts seconds and
// its action times milliseconds. Below this a value is seconds (as milliseconds it would be before 1973).
const secondsBelow = 100_000_000_000

// Unix ms. A time in seconds stands for its whole second, since the messages it is held against may be finer.
func noticeMillis(value int64) int64 {
	switch {
	case value <= 0:
		return 0
	case value < secondsBelow:
		return value*1000 + 999
	}
	return value
}

func timestampUnit(value int64) string {
	switch {
	case value <= 0:
		return "none"
	case value < secondsBelow:
		return "s"
	}
	return "ms"
}

// The encrypted conversation a notice names by its address there. An ordinary conversation can be held under the same
// number (the other person's id), so the kind has to agree.
func (s *store) encryptedThreadAt(address string) (int64, bool) {
	if !strings.ContainsRune(address, '@') {
		address += "@" + waTypes.MessengerServer
	}
	parsed, err := waTypes.ParseJID(address)
	if err != nil {
		return 0, false
	}
	jid, err := strconv.ParseInt(parsed.User, 10, 64)
	if err != nil {
		return 0, false
	}
	key, known := s.threadForJID(jid)
	if !known {
		return 0, false
	}
	encrypted, group := s.encryptedThread(key)
	return key, encrypted && group == (parsed.Server == waTypes.GroupServer)
}
