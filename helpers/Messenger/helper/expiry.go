package main

import (
	"bytes"
	"cmp"
	"context"
	"database/sql"
	"errors"
	"maps"
	"reflect"
	"slices"
	"strconv"
	"strings"
	"time"

	"go.mau.fi/mautrix-meta/pkg/messagix/table"
	"go.mau.fi/whatsmeow/proto/waArmadilloXMA"
	"go.mau.fi/whatsmeow/proto/waMediaTransport"
	"go.mau.fi/whatsmeow/proto/waMsgApplication"
	"google.golang.org/protobuf/encoding/protowire"
	"google.golang.org/protobuf/proto"
	"google.golang.org/protobuf/reflect/protoreflect"
)

// Which pictures vanish, and that they are not saved once that is known. What a message that expires shows can be looked
// at but leaves nothing new behind: no address or key in messages.db (so none in a backup), and no copy in the server's
// media cache, which refuses a picture whose answer carries a videoProof (MediaDownloads.cs). What was kept before goes
// only with removal on (removesKept).
//
// The mark belongs to the message's id (store.expiring), whatever rows, copies or conversations it goes through and
// whether or not it is here yet. It is never cleared: a later row without the limit, a resend or the chat's timer being
// turned off doesn't change what the message was sent under. It is written down (photo_limit) with every id its
// pictures had, and never taken out, so what was once known to expire can't come back as ordinary after a restart. The
// server hears those ids again at every start: its own list is only in memory, and a copy can be there from a delete that
// failed or a backup put back.
//
// Videos and files are kept only on proof that they last (ordinaryOriginal). Pictures can't be: a message restored after
// a restart says nothing about its expiry, so that rule would end the keeping of every ordinary photo. A picture nothing
// is known against is kept. On a message that expires every picture goes, not only photos: a sticker, a GIF or a card
// can't be told from one in every form they come in.

// Whether a limit also takes away what was kept before it was known: the addresses and keys in messages.db and, by
// mediaExpired, the server's copies. Off, a limit only stops new ones, and the server hears mediaLimited. 0.1.545 had it
// on, took something ordinary photos carry for a limit, probably UnknownExpirationTimestamp, and deleted their copies
// within seconds. It stays off until `photo expires` lines have been
// seen for photos that really expire and for no others (docs/PROVIDERS.md). Tests turn it on.
var removesKept = false

// The columns of a row that limit what it describes. A value the decoder can't fit in its field stays among the row's
// unrecognized ones, by position.
var (
	messageLimits    = columnsOf[table.LSInsertMessage]("EphemeralDurationInSec", "MsUntilExpirationTs", "EphemeralExpirationTs")
	replacedLimits   = columnsOf[table.LSDeleteThenInsertMessage]("EphemeralDurationInSec", "MsUntilExpirationTs", "EphemeralExpirationTs")
	attachmentLimits = columnsOf[table.LSInsertAttachment]("EphemeralMediaState", "EphemeralMediaViewMode", "TargetExpiryTimestampMs", "AttachmentType")
	blobLimits       = columnsOf[table.LSInsertBlobAttachment]("AttachmentType")
	cardLimits       = columnsOf[table.LSInsertXmaAttachment]("TargetExpiryTimestampMs", "AttachmentType")
	threadLimits     = columnsOf[table.LSDeleteThenInsertThread]("IsDisappearingMode", "DisappearingSettingTtl")
	updatedLimits    = columnsOf[table.LSUpdateOrInsertThread]("IsDisappearingMode", "DisappearingSettingTtl")
)

func columnsOf[Row any](fields ...string) []int {
	positions := make([]int, 0, len(fields))
	for _, name := range fields {
		field, found := reflect.TypeFor[Row]().FieldByName(name)
		position, err := strconv.Atoi(field.Tag.Get("index"))
		if !found || err != nil {
			panic("no column for " + name)
		}
		positions = append(positions, position)
	}
	return positions
}

// Whether a limit is there that can't be read, which counts as one. Facebook's own ways of saying nothing don't.
func unreadLimit(unrecognized map[int]any, limits []int) bool {
	return slices.ContainsFunc(limits, func(position int) bool {
		switch unrecognized[position] {
		case nil, int64(0), float64(0), false, "":
			return false
		}
		return true
	})
}

// Whether a message's own row limits it.
func messageExpires(row *table.LSInsertMessage) bool {
	return row.EphemeralDurationInSec != 0 || row.MsUntilExpirationTs != 0 || row.EphemeralExpirationTs != 0 ||
		unreadLimit(row.Unrecognized, messageLimits)
}

func replacedExpires(row *table.LSDeleteThenInsertMessage) bool {
	return row.EphemeralDurationInSec != 0 || row.MsUntilExpirationTs != 0 || row.EphemeralExpirationTs != 0 ||
		unreadLimit(row.Unrecognized, replacedLimits)
}

func vanishingType(kind table.AttachmentType) bool {
	return kind == table.AttachmentTypeEphemeralImage || kind == table.AttachmentTypeEphemeralVideo
}

// Whether an attachment's row limits it. Only the exact permanent values don't: a value this build doesn't know does.
// UnknownExpirationTimestamp, here and on the address row, is not one: ordinary photos probably carry it.
func attachmentExpires(row *table.LSInsertAttachment) bool {
	return row.EphemeralMediaState != table.EphemeralMediaStatePermanent || row.EphemeralMediaViewMode != table.EphemeralMediaPermanent ||
		row.TargetExpiryTimestampMs != 0 || vanishingType(row.AttachmentType) || unreadLimit(row.Unrecognized, attachmentLimits)
}

// Whether the row that carries a photo's or a video's address limits it.
func blobExpires(row *table.LSInsertBlobAttachment) bool {
	return vanishingType(row.AttachmentType) || unreadLimit(row.Unrecognized, blobLimits)
}

// Whether a shared card stands for something that expires, such as a story.
func cardExpires(row *table.LSInsertXmaAttachment) bool {
	return row.TargetExpiryTimestampMs != 0 || vanishingType(row.AttachmentType) || unreadLimit(row.Unrecognized, cardLimits)
}

// The same of a share on the encrypted connection, as it came or as it was kept.
func shareExpires(share *waArmadilloXMA.ExtendedContentMessage) bool {
	return share.GetTargetExpiringAtSec() != 0 || holdsUnread(share.ProtoReflect(), 5)
}

// Whether a conversation's row says its messages disappear.
func chatExpires(kind table.ThreadType, disappearing bool, ttl int64, unread bool) bool {
	return disappearing || ttl != 0 || unread || kind == table.TINCAN_GROUP_DISAPPEARING || kind == table.TINCAN_ONE_TO_ONE_DISAPPEARING
}

// What an encrypted message says of its conversation's timer.
type chatTimer int

const (
	// Nothing is known, as of a message that could not be read.
	timerUnsaid chatTimer = iota
	// It went out under the conversation's own timer, which a message sent from here doesn't carry.
	timerFollows
	timerOff
	timerOn
	// The message is seen once, which is its own limit and not the conversation's.
	timerOnce
)

// Every encrypted message carries the timer it was sent under, and none when there is none. What can't be read counts
// as one: a field this build doesn't know the value or shape of ends up among the unknown ones.
func encryptedTimer(metadata *waMsgApplication.MessageApplication_Metadata) chatTimer {
	if metadata == nil {
		return timerOff
	}
	if metadata.GetThreadType() != waMsgApplication.MessageApplication_Metadata_DEFAULT || holdsUnread(metadata.ProtoReflect(), 1, 2, 3, 11) {
		return timerOn
	}
	switch limit := metadata.GetEphemeral().(type) {
	case *waMsgApplication.MessageApplication_Metadata_ChatEphemeralSetting:
		return settingTimer(limit.ChatEphemeralSetting)
	case *waMsgApplication.MessageApplication_Metadata_EphemeralSettingList:
		return settingTimer(limit.EphemeralSettingList.GetEphemeralSetting())
	case *waMsgApplication.MessageApplication_Metadata_EphemeralSharedSecret:
		if len(limit.EphemeralSharedSecret) > 0 {
			return timerOn
		}
	}
	return timerOff
}

// A setting of no seconds is the timer being off, except for a message that is seen once (as the upstream bridge reads
// it) or one of a kind this build has no name for.
func settingTimer(setting *waMsgApplication.MessageApplication_EphemeralSetting) chatTimer {
	if setting == nil || setting.GetEphemeralExpiration() != 0 || holdsUnread(setting.ProtoReflect(), 2, 5) {
		return timerOn
	}
	switch setting.GetEphemeralityType() {
	case waMsgApplication.MessageApplication_EphemeralSetting_UNKNOWN,
		waMsgApplication.MessageApplication_EphemeralSetting_SEEN_BASED_WITH_TIMER,
		waMsgApplication.MessageApplication_EphemeralSetting_SEND_BASED_WITH_TIMER:
		return timerOff
	case waMsgApplication.MessageApplication_EphemeralSetting_SEEN_ONCE:
		return timerOnce
	}
	return timerOn
}

func holdsUnread(message protoreflect.Message, fields ...protowire.Number) bool {
	for raw := message.GetUnknown(); len(raw) > 0; {
		number, _, size := protowire.ConsumeField(raw)
		if size < 0 || slices.Contains(fields, number) {
			return true
		}
		raw = raw[size:]
	}
	return false
}

// Whether the file itself is a picture: a photo, a sticker, a GIF, a card's, or a video Facebook gave only the still of.
// One of no type this build can name counts.
func (a *attachment) pictured() bool {
	mime := strings.ToLower(a.mime)
	return a.animated || a.gif || a.stillOnly() || !a.video && (a.picture || mime == "" || strings.HasPrefix(mime, "image/"))
}

// Call with the lock held. Many a GIF's row calls it a video, and a flag apart from it, often later, says it is a GIF. The
// flag is kept by id and for good (gif_video), like a limit: the limit can come after a restart, and the row again without
// the flag. On a message that expires the stored video goes now.
func (s *store) noteGIF(id string) {
	if s.gifs[id] {
		return
	}
	s.gifs[id] = true
	s.flagged = append(s.flagged, id)
	if item := s.media[id]; item != nil {
		item.gif = true
	}
	if owner := s.owners[id]; s.expiring[owner] {
		if _, waiting := s.marked[owner]; !waiting {
			s.marked[owner] = "gif"
		}
	}
}

// Whether what is read under this id may not be kept: it hangs on a message that expires. Pictures this PC made of a
// linked page are public. Call with the lock held.
func (s *store) pictureExpires(id string) bool {
	return !generatedLinkPreview(id) && (s.restricted[id] || s.withheld[id] || s.expiring[s.owners[id]])
}

func (s *store) expiringPicture(id string) bool {
	s.mu.Lock()
	defer s.mu.Unlock()
	return s.pictureExpires(id)
}

func (s *store) messageExpiring(id string) bool {
	s.mu.Lock()
	defer s.mu.Unlock()
	return s.expiring[id]
}

// Call with the lock held, whether or not the message is here.
func (s *store) markExpiring(id, reason string) {
	if id == "" || s.expiring[id] {
		return
	}
	s.expiring[id] = true
	s.marked[id] = reason
}

// Call with the lock held. A limit on one attachment, which can come before its photo and name no message: attach marks
// the message then, after a restart too.
func (s *store) restrict(attachmentID, messageID string) {
	if attachmentID != "" {
		if !s.restricted[attachmentID] {
			s.restricted[attachmentID] = true
			s.expired = append(s.expired, expiredPhotos{attachment: attachmentID, copies: withSmaller(attachmentID)})
		}
		s.markExpiring(s.owners[attachmentID], "attachment")
	}
	s.markExpiring(messageID, "attachment")
}

// A picture's id and that of its smaller copy, which a later row can have left out (applyLocked).
func withSmaller(id string) []string {
	if generatedLinkPreview(id) || strings.HasSuffix(id, smallerCopy) {
		return []string{id}
	}
	return []string{id, id + smallerCopy}
}

const smallerCopy = ":preview"

// One line of what is known to expire: a message, a message and an id one of its pictures had, or an attachment a limit
// named by itself.
type expiringPhoto struct {
	Message string `json:"message,omitempty"`
	Media   string `json:"media,omitempty"`
	// No limit, only that the media is a GIF (noteGIF).
	GIF bool `json:"gif,omitempty"`
}

// Call with the lock held. Learns what was known before this start, or where a backup was made.
func (s *store) learnExpiring(known expiringPhoto, reason string) {
	if known.GIF {
		s.noteGIF(known.Media)
		return
	}
	if known.Message == "" {
		s.restrict(known.Media, "")
		return
	}
	s.markExpiring(known.Message, reason)
	if known.Media != "" && !slices.Contains(s.mediaIDs[known.Message], known.Media) {
		s.mediaIDs[known.Message] = append(s.mediaIDs[known.Message], known.Media)
		// A message can have been marked already, and what it is marked with is settled once.
		if _, waiting := s.marked[known.Message]; !waiting {
			s.marked[known.Message] = reason
		}
	}
}

// Everything known to expire, in an order a backup can go through.
func (s *store) knownExpiring() []expiringPhoto {
	s.mu.Lock()
	defer s.mu.Unlock()
	var known []expiringPhoto
	for id := range s.expiring {
		known = append(known, expiringPhoto{Message: id})
		for _, mediaID := range s.mediaIDs[id] {
			if s.withheld[mediaID] {
				known = append(known, expiringPhoto{Message: id, Media: mediaID})
			}
		}
	}
	for id := range s.restricted {
		known = append(known, expiringPhoto{Media: id})
	}
	slices.SortFunc(known, func(a, b expiringPhoto) int {
		return cmp.Or(strings.Compare(a.Message, b.Message), strings.Compare(a.Media, b.Media))
	})
	for _, id := range slices.Sorted(maps.Keys(s.gifs)) {
		known = append(known, expiringPhoto{Media: id, GIF: true})
	}
	return known
}

// Call with the lock held. Whether a message of the ordinary connection was sent while its conversation made messages
// disappear. Messages from before it was turned on stay. When that was isn't always said, and then all of them count.
func (t *thread) expiresAt(at int64) bool { return t.disappearing && at >= t.disappearingSince }

// Call with the lock held. What another record of the same conversation says of its timer. The later word stands.
func (t *thread) adoptTimer(on bool, at int64) {
	if at > t.timerAt {
		t.timer, t.timerAt = on, at
	}
}

// Call with the lock held. What a conversation's row says of its timer. Only a whole row can say it is off.
func (s *store) noteChatLimit(key int64, on bool, since int64, whole bool) {
	current := s.threads[key]
	if current == nil {
		return
	}
	// Facebook doesn't name the field's unit. A start still to come was no time in milliseconds, and no message would count.
	if since > time.Now().Add(24*time.Hour).UnixMilli() {
		since = 0
	}
	if !on {
		if whole {
			current.disappearing, current.disappearingSince = false, 0
			// An encrypted conversation's own timer too, when this is the later word on it.
			current.adoptTimer(false, since)
		}
		return
	}
	// A later time while it is on is another length of time, not a start, and a missing one says nothing of the start.
	if !current.disappearing || since != 0 && since < current.disappearingSince {
		current.disappearingSince = since
	}
	current.disappearing = true
	s.expireChat(key)
}

// Call with the lock held. An encrypted photo's key comes once, and its own message says what it was sent under.
func (s *store) expireChat(key int64) {
	current := s.threads[key]
	if current == nil || !current.disappearing {
		return
	}
	for id, held := range s.messages[key] {
		if !held.encrypted && current.expiresAt(held.timestamp) {
			s.markExpiring(id, "chat")
		}
	}
}

// What an encrypted message, with its files already on it, says of its timer. Each carries its own, so the newest also
// says what one sent from here goes out under.
func (s *store) noteTimer(key int64, id string, timer chatTimer, at int64) {
	s.mu.Lock()
	defer s.mu.Unlock()
	current := s.threads[key]
	if current == nil {
		return
	}
	if (timer == timerOn || timer == timerOff) && at >= current.timerAt {
		current.timer, current.timerAt = timer == timerOn, at
	}
	if timer == timerOn || timer == timerOnce || timer == timerFollows && current.timer || current.expiresAt(at) {
		s.markExpiring(id, "encrypted")
	}
	s.settleExpiries(map[int64]map[string]bool{key: {id: true}})
}

// A share of something that expires, such as a story. Settled with its message's timer.
func (s *store) expireShare(id string) {
	s.mu.Lock()
	defer s.mu.Unlock()
	s.markExpiring(id, "card")
}

// What a message known to expire leaves to take away.
type expiredPhotos struct {
	message string
	// An attachment a limit named by itself, in place of a message.
	attachment string
	// What the rows of this run say is a picture, which one stored before them may not (stripPicturesOn). Not a video they
	// brought only the still of: what is stored can be the video itself.
	pictures []string
	// Every media id the server may hold a copy under.
	copies []string
}

// Call with the lock held, when the batch is in: the message, its photo and its limit may each have been in any row of it.
func (s *store) settleExpiry(id string) {
	reason, fresh := s.marked[id]
	delete(s.marked, id)
	if !s.expiring[id] {
		return
	}
	gone := expiredPhotos{message: id}
	for _, item := range s.attached[id] {
		if item.link == "" && item.pictured() && (item.animated || item.gif || !item.stillOnly()) && !generatedLinkPreview(item.id) {
			gone.pictures = append(gone.pictures, item.id)
		}
	}
	// Every id it ever had, whatever is under it now: the server may still hold a copy from before a later row, or from
	// before a card kept only its words. Said once a session.
	var ids []string
	for _, mediaID := range s.mediaIDs[id] {
		ids = append(ids, withSmaller(mediaID)...)
	}
	for _, mediaID := range ids {
		if s.withheld[mediaID] || generatedLinkPreview(mediaID) {
			continue
		}
		s.withheld[mediaID] = true
		gone.copies = append(gone.copies, mediaID)
	}
	// What an earlier run knew is counted in one line (withholdPhotos).
	if len(gone.copies) > 0 && reason != markKept {
		if reason == "" {
			reason = "known"
		}
		key, _, _ := s.messageAnywhere(id)
		logf("photo expires chat=%s message=%s pictures=%d reason=%s", tag(key), tagOf(id), len(gone.copies), reason)
	}
	// A new mark is written down whatever the message carries: its photo can come later, after a restart even. One read
	// back from the store is there already.
	if len(gone.copies) > 0 || fresh && reason != markKept {
		s.expired = append(s.expired, gone)
	}
}

const markKept = "kept"

// Call with the lock held. Settles every message this batch touched or limited.
func (s *store) settleExpiries(messages map[int64]map[string]bool) {
	for _, ids := range messages {
		for id := range ids {
			s.settleExpiry(id)
		}
	}
	for id := range s.marked {
		s.settleExpiry(id)
	}
}

// Call with the lock held. What may be written down of a message's attachment: all of it, or on one that expires a card's
// words, a video without its still, and nothing of a picture (nil).
func (s *store) keepable(messageID string, item attachment) *attachment {
	if s.expiring[messageID] && !generatedLinkPreview(item.id) {
		return withoutPicture(item)
	}
	return &item
}

func withoutPicture(item attachment) *attachment {
	switch {
	case item.link != "":
		// A card of no type is one with only words (pictureless).
		item.mime, item.source, item.preview, item.playable = "", "", "", ""
	case item.pictured():
		return nil
	default:
		item.preview = ""
	}
	return &item
}

// Whether an encrypted file's key may be written down. A card's words are kept with its share.
func (s *store) keepsFile(messageID string, item *attachment) bool {
	s.mu.Lock()
	defer s.mu.Unlock()
	return !s.expiring[messageID] || !item.pictured()
}

// Settles what a restore marked, and answers it without taking it from what the adapter says later.
func (s *store) settleRestored() []expiredPhotos {
	s.mu.Lock()
	defer s.mu.Unlock()
	// A message can have been written down before its conversation said that it disappears.
	for key := range s.threads {
		s.expireChat(key)
	}
	s.settleExpiries(nil)
	return slices.Clone(s.expired)
}

// What settleRestored answered is out of the store: the server is still to hear of it.
func (s *store) onlyAnnounce() {
	s.mu.Lock()
	defer s.mu.Unlock()
	for index, gone := range s.expired {
		s.expired[index] = expiredPhotos{copies: gone.copies}
	}
}

// What a backup brings of what expires, as far as it isn't known here.
func (s *store) adoptExpiring(known []expiringPhoto) {
	s.mu.Lock()
	defer s.mu.Unlock()
	for _, one := range known {
		if one != (expiringPhoto{}) {
			s.learnExpiring(one, "backup")
		}
	}
	s.settleExpiries(nil)
}

func (s *store) takeExpired() (photos []expiredPhotos, gifs []string) {
	s.mu.Lock()
	defer s.mu.Unlock()
	photos, gifs = s.expired, s.flagged
	s.expired, s.flagged = nil, nil
	return photos, gifs
}

// Whether a message in a backup expires, by its own word or by what is known here.
func (s *store) expiresOnImport(m *backupMessage) bool {
	key := s.canonicalThread(m.Thread, m.Encrypted)
	s.mu.Lock()
	defer s.mu.Unlock()
	current := s.threads[key]
	var share waArmadilloXMA.ExtendedContentMessage
	return m.Expires || s.expiring[m.ID] || len(m.Share) > 0 && proto.Unmarshal(m.Share, &share) == nil && shareExpires(&share) || !m.Encrypted && current != nil && current.expiresAt(m.At) ||
		slices.ContainsFunc(m.Media, func(item backupMedia) bool { return s.restricted[item.ID] }) ||
		slices.ContainsFunc(m.Attachments, func(item backupAttachment) bool { return s.restricted[item.ID] })
}

// Once the import has taken the message in. The server restored beside it can hold a copy of a picture left out of it.
func (s *store) expireImported(m *backupMessage) {
	s.mu.Lock()
	defer s.mu.Unlock()
	s.markExpiring(m.ID, "backup")
	for _, mediaID := range m.withheld {
		s.learnExpiring(expiringPhoto{Message: m.ID, Media: mediaID}, "backup")
	}
	s.settleExpiry(m.ID)
}

// Takes the pictures out of a message on its way to or from a backup, and answers how many parts went with them.
func (s *store) withholdPictures(m *backupMessage) (media, attachments int) {
	// By what is known now: an export reads an older copy, and a backup's own word on GIFs comes last in it.
	s.mu.Lock()
	for index := range m.Attachments {
		m.Attachments[index].gif = s.gifs[m.Attachments[index].ID]
	}
	s.mu.Unlock()
	m.Expires = true
	media, attachments = len(m.Media), len(m.Attachments)
	for index := range m.Media {
		if item := m.Media[index].attachment(); item.pictured() {
			m.withheld = append(m.withheld, item.id)
		}
	}
	for index := range m.Attachments {
		if item := m.Attachments[index].attachment(); item.pictured() {
			m.withheld = append(m.withheld, item.id)
		}
	}
	m.Media = slices.DeleteFunc(m.Media, func(item backupMedia) bool { return item.attachment().pictured() })
	for index := range m.Media {
		m.Media[index].Transport = withoutThumbnail(m.Media[index].Transport)
	}
	m.Attachments = slices.DeleteFunc(m.Attachments, func(item backupAttachment) bool {
		return !generatedLinkPreview(item.ID) && withoutPicture(*item.attachment()) == nil
	})
	for index := range m.Attachments {
		item := &m.Attachments[index]
		if !generatedLinkPreview(item.ID) {
			left := withoutPicture(*item.attachment())
			item.Mime, item.Source, item.Preview, item.Playable, item.PreviewSource = left.mime, left.source, left.preview, left.playable, ""
		}
	}
	m.Share = shareWithoutPictures(m.Share)
	return media - len(m.Media), attachments - len(m.Attachments)
}

// A file's directions without the small picture some carry inside them. Only an image's own is ever read (inlineJPEG).
func withoutThumbnail(raw []byte) []byte {
	var transport waMediaTransport.WAMediaTransport
	if proto.Unmarshal(raw, &transport) != nil || transport.GetAncillary().GetThumbnail() == nil {
		return raw
	}
	transport.Ancillary.Thumbnail = nil
	bare, err := proto.Marshal(&transport)
	if err != nil {
		return nil
	}
	return bare
}

// A share's payload with nothing but its words, its links and its own limit: a picture's key or address can be in any
// other field, such as the card's data. Nil for one that can't be read.
func shareWithoutPictures(payload []byte) []byte {
	if len(payload) == 0 {
		return nil
	}
	var content waArmadilloXMA.ExtendedContentMessage
	if proto.Unmarshal(payload, &content) != nil {
		return nil
	}
	words := &waArmadilloXMA.ExtendedContentMessage{
		TargetExpiringAtSec: content.TargetExpiringAtSec,
		TitleText:           content.TitleText, SubtitleText: content.SubtitleText,
		HeaderTitle: content.HeaderTitle, HeaderSubtitle: content.HeaderSubtitle,
		OverlayTitle: content.OverlayTitle, OverlayDescription: content.OverlayDescription,
		MessageText: content.MessageText,
	}
	for _, cta := range content.Ctas {
		words.Ctas = append(words.Ctas, &waArmadilloXMA.ExtendedContentMessage_CTA{Title: cta.Title, ActionURL: cta.ActionURL, NativeURL: cta.NativeURL})
	}
	bare, err := proto.Marshal(words)
	if err != nil {
		return nil
	}
	return bare
}

// Written with the message, so nothing of it is ever in the store without its mark.
func (m *messageStore) rememberExpiresOn(ctx context.Context, on *sql.Tx, id string, from *store) error {
	if !from.messageExpiring(id) {
		return nil
	}
	return markExpiresOn(ctx, on, id)
}

func rememberExpiringOn(ctx context.Context, on *sql.Tx, known expiringPhoto) error {
	_, err := on.ExecContext(ctx, `INSERT OR IGNORE INTO photo_limit (message, media) VALUES (?, ?)`, known.Message, known.Media)
	return err
}

func (m *messageStore) restoreExpiring(ctx context.Context, into *store) {
	rows, err := m.db.QueryContext(ctx, `SELECT message, media, 0 FROM photo_limit UNION ALL SELECT '', id, 1 FROM gif_video`)
	if err != nil {
		logf("what expires could not be read")
		return
	}
	defer rows.Close()
	into.mu.Lock()
	defer into.mu.Unlock()
	for rows.Next() {
		var known expiringPhoto
		switch {
		case rows.Scan(&known.Message, &known.Media, &known.GIF) != nil:
		case known.GIF:
			into.gifs[known.Media] = true
		default:
			into.learnExpiring(known, markKept)
		}
	}
	if rows.Err() != nil {
		logf("what expires could not be read through")
	}
}

// Marks a message in the store, whether or not it is there yet, and takes the pictures out of the files and the share
// kept with it (removesKept).
func markExpiresOn(ctx context.Context, on *sql.Tx, id string) error {
	if err := rememberExpiringOn(ctx, on, expiringPhoto{Message: id}); err != nil || !removesKept {
		return err
	}
	if err := stripThumbnailsOn(ctx, on, id); err != nil {
		return err
	}
	var sealed []byte
	err := on.QueryRowContext(ctx, `SELECT payload FROM encrypted_share WHERE message = ?`, id).Scan(&sealed)
	if errors.Is(err, sql.ErrNoRows) {
		return nil
	}
	if err != nil {
		return err
	}
	var bare []byte
	if payload, err := sharePayload.open(sealed); err == nil {
		bare = shareWithoutPictures(payload)
	}
	if bare == nil {
		_, err = on.ExecContext(ctx, `DELETE FROM encrypted_share WHERE message = ?`, id)
		return err
	}
	if sealed, err = sharePayload.seal(bare); err != nil {
		return err
	}
	_, err = on.ExecContext(ctx, `UPDATE encrypted_share SET payload = ? WHERE message = ?`, sealed, id)
	return err
}

// Takes every picture of a message out of its stored attachments and files, known by the message or by an id it is
// marked with. Each row says itself what it is: what memory lacks can be a video or a file that a restore never got to.
// One that can't be read names nothing and stays.
func stripPicturesOn(ctx context.Context, on *sql.Tx, gone expiredPhotos) error {
	const ofMessage = `WHERE message = ? OR id IN (SELECT media FROM photo_limit WHERE message = ?)`
	args := []any{gone.message, gone.message}
	attachments, files := slices.Clone(gone.pictures), slices.Clone(gone.pictures)
	var left []*attachment
	if err := eachAttachment(ctx, on, ofMessage, args, func(_ string, item *attachment, previewSource string) {
		if generatedLinkPreview(item.id) {
			return
		}
		switch bare := withoutPicture(*item); {
		case bare == nil:
			attachments = append(attachments, item.id)
		case *bare != *item || previewSource != "":
			left = append(left, bare)
		}
	}); err != nil {
		return err
	}
	if err := eachFile(ctx, on, ofMessage, args, func(_ int64, _ string, _ int64, item *attachment, _ *secureMedia) {
		if item.pictured() {
			files = append(files, item.id)
		}
	}); err != nil {
		return err
	}
	for _, id := range attachments {
		if _, err := on.ExecContext(ctx, `DELETE FROM message_attachment WHERE id = ?`, id); err != nil {
			return err
		}
	}
	for _, id := range files {
		if _, err := on.ExecContext(ctx, `DELETE FROM encrypted_media WHERE id = ?`, id); err != nil {
			return err
		}
	}
	for _, item := range left {
		sealed, err := attachmentTexts.seal(item.name, item.mime, item.source, item.preview, item.playable, "", item.link, item.description, item.actionTitle)
		if err != nil {
			return err
		}
		if _, err := on.ExecContext(ctx, `UPDATE message_attachment SET mime = ?, source = ?, preview = ?, playable = ?, previewSource = ? WHERE id = ?`,
			sealed[1], sealed[2], sealed[3], sealed[4], sealed[5], item.id); err != nil {
			return err
		}
	}
	return nil
}

// An older build kept a video's still inside the video's directions, which stay.
func stripThumbnailsOn(ctx context.Context, on *sql.Tx, message string) error {
	rows, err := on.QueryContext(ctx, `SELECT id, transport FROM encrypted_media WHERE message = ?`, message)
	if err != nil {
		return err
	}
	stripped := map[string][]byte{}
	for rows.Next() {
		var id string
		var sealed []byte
		if err := rows.Scan(&id, &sealed); err != nil {
			rows.Close()
			return err
		}
		raw, err := mediaTransport.open(sealed)
		if err != nil {
			continue
		}
		if bare := withoutThumbnail(raw); !bytes.Equal(bare, raw) {
			stripped[id] = bare
		}
	}
	if err := closeRows(rows); err != nil {
		return err
	}
	for id, bare := range stripped {
		sealed, err := mediaTransport.seal(bare)
		if err != nil {
			return err
		}
		if _, err := on.ExecContext(ctx, `UPDATE encrypted_media SET transport = ? WHERE id = ?`, sealed, id); err != nil {
			return err
		}
	}
	return nil
}

func (m *messageStore) rememberGIFs(ctx context.Context, ids []string) error {
	if m == nil || len(ids) == 0 {
		return nil
	}
	ctx = context.WithoutCancel(ctx)
	tx, err := m.db.BeginTx(ctx, nil)
	if err != nil {
		return err
	}
	defer func() { _ = tx.Rollback() }()
	for _, id := range ids {
		if _, err := tx.ExecContext(ctx, `INSERT OR IGNORE INTO gif_video (id) VALUES (?)`, id); err != nil {
			return err
		}
	}
	return tx.Commit()
}

// Marks these messages in the store, and takes what was kept of their pictures before the limit was known out of it
// (removesKept).
func (m *messageStore) dropExpired(ctx context.Context, photos []expiredPhotos) error {
	if m == nil || len(photos) == 0 {
		return nil
	}
	// The caller going away must not leave them there.
	ctx = context.WithoutCancel(ctx)
	tx, err := m.db.BeginTx(ctx, nil)
	if err != nil {
		return err
	}
	defer func() { _ = tx.Rollback() }()
	for _, gone := range photos {
		switch {
		case err != nil || gone.message == "" && gone.attachment == "":
			continue
		case gone.message == "":
			err = rememberExpiringOn(ctx, tx, expiringPhoto{Media: gone.attachment})
			continue
		}
		err = markExpiresOn(ctx, tx, gone.message)
		for _, id := range gone.copies {
			if err == nil {
				err = rememberExpiringOn(ctx, tx, expiringPhoto{Message: gone.message, Media: id})
			}
		}
		if err == nil && removesKept {
			err = stripPicturesOn(ctx, tx, gone)
		}
	}
	if err != nil {
		return err
	}
	return tx.Commit()
}

// Call with the conversations' lock (adapter.state) held, after the batch that found them is written down. The server
// hears which pictures not to keep: it may hold a copy from before the limit came or from an older build, which would be
// saved with a message without asking here. Said before the batch is announced, which can have it read them.
func (a *adapter) withholdPhotos(ctx context.Context) {
	photos, gifs := a.chats.takeExpired()
	if len(photos) == 0 && len(gifs) == 0 {
		return
	}
	a.mu.Lock()
	kept := a.kept
	a.mu.Unlock()
	if kept.rememberGIFs(ctx, gifs) != nil {
		logf("a GIF's flag could not be kept")
		a.keepTrying("a GIF's flag", gifs[0], func() error { return kept.rememberGIFs(context.Background(), gifs) })
	}
	if kept.dropExpired(ctx, photos) != nil {
		logf("an expiring photo could not be let go")
		a.keepTrying("that a photo expires", photos[0].message, func() error {
			a.state.Lock()
			defer a.state.Unlock()
			return kept.dropExpired(context.Background(), photos)
		})
	}
	var ids []string
	named := map[string]bool{}
	for _, gone := range photos {
		for _, id := range gone.copies {
			if !named[id] {
				named[id] = true
				ids = append(ids, id)
			}
		}
	}
	if len(ids) == 0 || a.out == nil || a.offline {
		return
	}
	event, copies := "mediaLimited", "left"
	if removesKept {
		event, copies = "mediaExpired", "removed"
	}
	logf("expiring photos named to the server messages=%d ids=%d kept_copies=%s", len(photos), len(ids), copies)
	for some := range slices.Chunk(ids, 500) {
		a.out.write(response{Event: event, Result: map[string]any{"ids": some}})
	}
}
