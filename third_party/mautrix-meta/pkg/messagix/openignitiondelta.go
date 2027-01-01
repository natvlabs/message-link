package messagix

import (
	"encoding/json"
	"errors"
	"slices"
	"strconv"
	"strings"
	"time"

	"github.com/tidwall/gjson"

	"go.mau.fi/mautrix-meta/pkg/messagix/table"
)

type openDelta struct {
	OpenStreamUpdateEvent
	seqID         int64
	unknownFolder bool
}

var (
	errOpenDeltaEnvelope = errors.New("no list of updates")
	errOpenDeltaSequence = errors.New("no sequence number")
)

// openInt is an id, a time or a count sent as a number or as text. Absent is 0 and anything unreadable is negative, so
// an unreadable limit on who may read a message for how long never passes for no limit.
type openInt int64

func (i *openInt) UnmarshalJSON(data []byte) error {
	text := strings.Trim(string(data), `"`)
	if text == "" || text == "null" {
		*i = 0
		return nil
	}
	value, err := strconv.ParseInt(text, 10, 64)
	if err != nil {
		value = -1
	}
	*i = openInt(value)
	return nil
}

type openPayload struct {
	Type      string  `json:"__typename"`
	SeqID     openInt `json:"uq_seq_id"`
	ThreadKey openInt `json:"thread_key"`

	Message *struct {
		ID        string  `json:"message_id"`
		Sender    openInt `json:"sender_fbid"`
		SentMs    openInt `json:"timestamp_ms"`
		OfflineID openInt `json:"offline_threading_id"`
		RepliedTo string  `json:"replied_to_message_id"`
		ExpiresMs openInt `json:"expiration_timestamp_ms"`
		ViewByMs  openInt `json:"view_expiration_timestamp_ms"`
	} `json:"message"`
	Bump *struct {
		Parent openInt `json:"parent_thread_key"`
	} `json:"bump_thread"`
	Lists []struct {
		Folder struct {
			System string `json:"system_folder"`
		} `json:"folder"`
	} `json:"thread_lists_by_folder"`

	Receipt struct {
		Person  openInt `json:"participant_fbid"`
		UpToMs  openInt `json:"watermark_timestamp_ms"`
		ActedMs openInt `json:"read_action_timestamp_ms"`
	} `json:"read_receipt"`

	MessageID string `json:"message_id"`
	RecallID  string `json:"recall_message_id"`
}

// decodeOpenDelta reads one update. An error means it named something that can't be told, so the caller must recover it
// another way. A payload it understands but can't carry safely is only reported as skipped: the main connection brings it.
func decodeOpenDelta(raw string, cursor int64, now time.Time) (*openDelta, error) {
	list := gjson.Get(raw, "data.mi_realtime_messaging_payloads")
	if !gjson.Valid(raw) || !list.IsArray() {
		return nil, errOpenDeltaEnvelope
	}
	delta := &openDelta{}
	for _, item := range list.Array() {
		var payload openPayload
		readable := json.Unmarshal([]byte(item.Raw), &payload) == nil
		var seqID openInt
		_ = seqID.UnmarshalJSON([]byte(item.Get("uq_seq_id").Raw))
		if seqID <= 0 {
			return nil, errOpenDeltaSequence
		}
		delta.seqID = max(delta.seqID, int64(seqID))
		if int64(seqID) < cursor {
			continue
		}
		reason := OpenStreamSkipUnreadable
		if readable && payload.ThreadKey <= 0 {
			reason = OpenStreamSkipIncomplete
		} else if readable {
			reason = delta.add(&payload, item, now)
		}
		if reason != "" {
			delta.Skips = append(delta.Skips, OpenStreamSkip{Kind: openKind(item), Reason: reason})
		}
	}
	return delta, nil
}

// openKinds is every type name that may be reported. Anything else is "other". The names come from mautrix/meta#859.
var openKinds = map[string]OpenStreamKind{
	"FBMessageTextContent":       "text",
	"FBMessageImagesContent":     "photo",
	"FBMessageVideosContent":     "video",
	"FBMessageMultiMediaContent": "album",
	"FBMessageAudiosContent":     "audio",
	"FBMessageFilesContent":      "file",
	"FBMessageGifsContent":       "gif",
	"FBMessageStickerContent":    "sticker",
	"FBMessageXMAContent":        "card",
	"FBMessageXMATContent":       "notice",

	"FBReadReceiptMessagingPayload":                    "receipt",
	"FBMarkReadMessagingPayload":                       "mark_read",
	"FBCreateReactionMessagingPayload":                 "reaction",
	"FBDeleteReactionMessagingPayload":                 "reaction_removed",
	"FBEditMessageMessagingPayload":                    "edit",
	"FBReplaceMessageMessagingPayload":                 "replacement",
	"FBRecallMessageMessagingPayload":                  "removal",
	"FBMessageDeleteMessagingPayload":                  "removal",
	"FBChangeThreadNameMessagingPayload":               "chat_name",
	"FBChangeThreadImageMessagingPayload":              "chat_picture",
	"FBChangeMuteSettingsMessagingPayload":             "mute",
	"FBParticipantLeftGroupThreadMessagingPayload":     "member_left",
	"FBParticipantsAddedToGroupThreadMessagingPayload": "member_added",
}

func openKind(raw gjson.Result) OpenStreamKind {
	name := raw.Get("__typename").Str
	if name == "FBNewMessageMessagingPayload" {
		name = raw.Get("message.content.__typename").Str
	}
	if kind, ok := openKinds[name]; ok {
		return kind
	}
	return OpenStreamOtherKind
}

// add returns why the payload was left out, or nothing if it was carried whole.
func (d *openDelta) add(p *openPayload, raw gjson.Result, now time.Time) OpenStreamSkipReason {
	// A time far ahead would outrank everything that follows it.
	latest := openInt(now.Add(24 * time.Hour).UnixMilli())
	switch p.Type {
	case "FBNewMessageMessagingPayload":
		for _, list := range p.Lists {
			switch strings.ToUpper(list.Folder.System) {
			case "INBOX":
			case "PENDING", "INTEROP", "ARCHIVED":
				return OpenStreamSkipFolder
			default:
				d.unknownFolder = true
				return OpenStreamSkipFolder
			}
		}
		text, plain := p.plainText(raw)
		if !plain || p.Message.SentMs > latest {
			reason := p.unshown(raw, latest)
			if reason == OpenStreamSkipNamed {
				d.Unshown = append(d.Unshown, OpenStreamUnshown{ThreadKey: int64(p.ThreadKey), SenderID: int64(p.Message.Sender),
					MessageID: p.Message.ID, SentMs: int64(p.Message.SentMs)})
			}
			return reason
		}
		d.Messages = append(d.Messages, &table.LSInsertMessage{
			Text:               text,
			ThreadKey:          int64(p.ThreadKey),
			TimestampMs:        int64(p.Message.SentMs),
			MessageId:          p.Message.ID,
			OfflineThreadingId: strconv.FormatInt(max(int64(p.Message.OfflineID), 0), 10),
			SenderId:           int64(p.Message.Sender),
			ReplySourceId:      p.Message.RepliedTo,
		})
	case "FBReadReceiptMessagingPayload":
		if p.Receipt.Person <= 0 || p.Receipt.UpToMs <= 0 || p.Receipt.UpToMs > latest {
			return OpenStreamSkipIncomplete
		}
		d.Receipts = append(d.Receipts, &table.LSUpdateReadReceipt{
			ReadWatermarkTimestampMs: int64(p.Receipt.UpToMs),
			ThreadKey:                int64(p.ThreadKey),
			ContactId:                int64(p.Receipt.Person),
			ReadActionTimestampMs:    max(int64(p.Receipt.ActedMs), 0),
		})
	case "FBRecallMessageMessagingPayload", "FBMessageDeleteMessagingPayload":
		id := p.RecallID
		if id == "" {
			id = p.MessageID
		}
		if id == "" {
			return OpenStreamSkipIncomplete
		}
		d.Removed = append(d.Removed, &table.LSDeleteMessage{ThreadKey: int64(p.ThreadKey), MessageId: id})
	default:
		return OpenStreamSkipUnsupported
	}
	return ""
}

// unshown says whether a message that isn't plain text may be named, and if not why.
func (p *openPayload) unshown(raw gjson.Result, latest openInt) OpenStreamSkipReason {
	m := p.Message
	if m == nil || raw.Get("message.content.__typename").Str == "" {
		return OpenStreamSkipUnreadable
	}
	if m.ID == "" || m.Sender <= 0 || m.SentMs <= 0 || m.SentMs > latest {
		return OpenStreamSkipIncomplete
	}
	if p.Bump != nil && p.Bump.Parent != 0 {
		return OpenStreamSkipParent
	}
	if limited(raw) {
		return OpenStreamSkipLimits
	}
	// Facebook's own lines, such as a new group name or a poll, aren't anyone's message.
	content := raw.Get("message.content")
	if openKind(raw) == "notice" || content.Get("admin_text_type").Str != "" || strings.Contains(raw.Get("message.message_rendering_type").Str, "ADMIN") {
		return OpenStreamSkipNotice
	}
	return OpenStreamSkipNamed
}

// plainText returns the text of a message that is nothing but text in the inbox, with no limit on how long it stays.
func (p *openPayload) plainText(raw gjson.Result) (string, bool) {
	m := p.Message
	if m == nil || m.ID == "" || m.Sender <= 0 || m.SentMs <= 0 || m.ExpiresMs != 0 || m.ViewByMs != 0 || p.Bump != nil && p.Bump.Parent != 0 {
		return "", false
	}
	message := raw.Get("message")
	content := message.Get("content")
	if restricted(raw) || restricted(message) || restricted(content) || content.Get("__typename").Str != "FBMessageTextContent" {
		return "", false
	}
	// Anything beside the text, such as a preview or a file, belongs to the whole message.
	extra := false
	content.ForEach(func(_, value gjson.Result) bool {
		extra = value.IsObject() && len(value.Map()) > 0 || value.IsArray() && len(value.Array()) > 0
		return !extra
	})
	text := content.Get("text_body")
	return text.Str, !extra && strings.TrimSpace(text.Str) != ""
}

// restricted looks for any sign that a message disappears, whatever Meta calls it.
func restricted(object gjson.Result) (found bool) {
	object.ForEach(func(key, value gjson.Result) bool {
		found = hintsAtLimit(key.Str) && !emptyValue(value)
		return !found
	})
	return found
}

// limited looks for the same signs at any depth, and for how often something may be seen.
func limited(value gjson.Result) (found bool) {
	value.ForEach(func(key, value gjson.Result) bool {
		name := plainName(key.Str)
		switch {
		case strings.Contains(name, "viewmode"): // 0 is Instagram's view once.
			found = value.Type != gjson.Null
		case value.IsObject() || value.IsArray():
			found = limited(value) || hintsAtLimit(name) && !emptyValue(value)
		case strings.HasSuffix(name, "urlexpirationtimestampseconds"): // When the link stops working, not the message.
		case hintsAtLimit(name):
			found = !emptyValue(value)
		case strings.Contains(name, "type"):
			found = hintsAtLimit(value.Str)
		}
		return !found
	})
	return found
}

func hintsAtLimit(name string) bool {
	name = plainName(name)
	return slices.ContainsFunc([]string{"expir", "ephemeral", "disappear", "viewonce", "viewlimit", "raven", "vanish"}, func(word string) bool { return strings.Contains(name, word) })
}

// plainName spells a name one way, since Meta writes both view_mode and viewMode.
func plainName(name string) string { return strings.ReplaceAll(strings.ToLower(name), "_", "") }

func emptyValue(value gjson.Result) bool {
	return value.Type == gjson.Null || value.Type == gjson.False || slices.Contains([]string{"0", `"0"`, `""`, "[]", "{}"}, value.Raw)
}
