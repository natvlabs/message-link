package main

import (
	"bytes"
	"context"
	"encoding/json"
	"fmt"
	"slices"
	"strings"
	"testing"

	"go.mau.fi/mautrix-meta/pkg/messagix/table"
)

// Ordinary photos probably carry the expiry nobody has named. 0.1.545 took it for the photo's own limit.
func TestTheUnnamedExpiryIsNotAPhotosLimit(t *testing.T) {
	ctx := context.Background()
	for name, unnamed := range map[string]func(*table.LSTable){
		"address row": func(r *table.LSTable) { r.LSInsertBlobAttachment[0].UnknownExpirationTimestamp = 99_000 },
		"attachment row": func(r *table.LSTable) {
			r.LSInsertAttachment = []*table.LSInsertAttachment{{AttachmentFbid: "photo", MessageId: "m1", UnknownExpirationTimestamp: 99_000,
				EphemeralMediaState: table.EphemeralMediaStatePermanent, EphemeralMediaViewMode: table.EphemeralMediaPermanent}}
		},
		"unreadable on the address row": func(r *table.LSTable) { r.LSInsertBlobAttachment[0].Unrecognized = map[int]any{12: "x"} },
		"unreadable on the attachment row": func(r *table.LSTable) {
			r.LSInsertAttachment = []*table.LSInsertAttachment{{AttachmentFbid: "photo", MessageId: "m1", Unrecognized: map[int]any{14: "x"},
				EphemeralMediaState: table.EphemeralMediaStatePermanent, EphemeralMediaViewMode: table.EphemeralMediaPermanent}}
		},
	} {
		t.Run(name, func(t *testing.T) {
			a, events, _ := expiryAdapter(t)
			rows := expiryRows()
			unnamed(rows)
			a.applyTable(ctx, rows)
			expectPhoto(t, a, true)
			if storedAddresses(t, a) != 1 {
				t.Fatal("an ordinary photo was not kept")
			}
			backupRelogin(a)
			a.applyTable(ctx, &table.LSTable{})
			expectPhoto(t, a, true)
			if told := picturesNamed(t, events); len(told) != 0 {
				t.Fatalf("the server was told %v", told)
			}
		})
	}
}

// A video is kept only on proof that it lasts, and the unnamed field still withholds that.
func TestTheUnnamedExpiryStillWithholdsAVideosProof(t *testing.T) {
	a, _, _ := expiryAdapter(t)
	rows := expiryRows()
	blob := rows.LSInsertBlobAttachment[0]
	blob.AttachmentType, blob.AttachmentMimeType, blob.PlayableUrlMimeType = table.AttachmentTypeVideo, "video/mp4", "video/mp4"
	a.applyTable(context.Background(), rows)
	if a.chats.ordinaryOriginal("photo", blob.PlayableUrl) == nil {
		t.Fatal("an ordinary video has no proof")
	}
	a.applyTable(context.Background(), &table.LSTable{LSInsertAttachment: []*table.LSInsertAttachment{{AttachmentFbid: "photo", MessageId: "m1",
		UnknownExpirationTimestamp: 99_000, EphemeralMediaState: table.EphemeralMediaStatePermanent, EphemeralMediaViewMode: table.EphemeralMediaPermanent}}})
	if a.chats.ordinaryOriginal("photo", blob.PlayableUrl) != nil {
		t.Fatal("the unnamed field no longer withholds a video's proof")
	}
}

// Until a sign has been seen on a photo that really expires, it stops new copies and takes none away. The server hears
// which pictures, now and at every start: a saved message would otherwise be given the copy it has.
func TestALateLimitLeavesWhatWasKept(t *testing.T) {
	ctx := context.Background()
	for name, late := range lateLimits {
		t.Run(name, func(t *testing.T) {
			a, events, _ := expiryAdapter(t)
			a.applyTable(ctx, expiryRows())
			before := storedRows(t, a, "message_attachment")
			events.Reset()
			a.applyTable(ctx, late())
			// Seen again with the limit known, as a history read brings it.
			again := expiryRows()
			again.LSInsertBlobAttachment[0].PlayableUrl += "-fresh"
			a.applyTable(ctx, again)
			for range 2 {
				expectPhoto(t, a, false)
				if after := storedRows(t, a, "message_attachment"); before != after {
					t.Fatalf("what was kept changed from\n%s\nto\n%s", before, after)
				}
				if told := picturesNamed(t, events); len(told) != 1 || !slices.Equal(told["mediaLimited"], []string{"photo", "photo:preview"}) {
					t.Fatalf("the server was told %v", told)
				}
				backupRelogin(a)
				a.applyTable(ctx, &table.LSTable{})
			}
			if _, _, held := a.chats.mediaSource("photo"); !held {
				t.Fatal("the photo is gone after a restart")
			}
		})
	}
}

// A card is written down again with every batch that touches its message, and then without its picture.
func TestALimitLeavesACardThatWasKept(t *testing.T) {
	ctx := context.Background()
	a, _, _ := expiryAdapter(t)
	rows := expiryRows()
	rows.LSInsertBlobAttachment = nil
	rows.LSInsertAttachmentItem = []*table.LSInsertAttachmentItem{{ThreadKey: 7, MessageId: "m1", AttachmentFbid: "card", TitleText: "Synthetic share",
		PreviewUrl: "https://scontent.xx.fbcdn.net/card", PreviewUrlMimeType: "image/jpeg", DefaultActionUrl: "https://example.test/post"}}
	a.applyTable(ctx, rows)
	before := storedRows(t, a, "message_attachment")
	a.applyTable(ctx, lateLimits["message"]())
	if before == "" || before != storedRows(t, a, "message_attachment") {
		t.Fatal("what was kept of the card changed")
	}
}

// A share and its pictures' keys come once. Of one already kept nothing goes, and of a new one only its words are kept.
func TestALimitLeavesAShareThatWasKept(t *testing.T) {
	ctx := context.Background()
	a, events, _ := expiryAdapter(t)
	share := retainedShareFixture(t)
	arrive := func(id string, timer chatTimer) {
		items, text := encryptedShare(share, id)
		a.addEncrypted(a.kept, author{9, 9}, arrival{id: id, text: text, at: 1000, timer: timer, share: share, files: items})
	}
	arrive("1", timerOff)
	shares, files := storedRows(t, a, "encrypted_share"), storedRows(t, a, "encrypted_media")
	events.Reset()
	arrive("1", timerOn)
	backupRelogin(a)
	a.applyTable(ctx, &table.LSTable{})
	if shares != storedRows(t, a, "encrypted_share") || files != storedRows(t, a, "encrypted_media") {
		t.Fatal("what was kept of the share changed")
	}
	if ids := announcedCopies(t, events); len(ids) != 0 {
		t.Fatalf("the server was told to let go of %v", ids)
	}
	arrive("2", timerOn)
	var sealed []byte
	backupMust(t, a.kept.db.QueryRowContext(ctx, `SELECT payload FROM encrypted_share WHERE message = '2'`).Scan(&sealed))
	plain, err := sharePayload.open(sealed)
	backupMust(t, err)
	if !bytes.Equal(plain, shareWithoutPictures(plain)) || files != storedRows(t, a, "encrypted_media") {
		t.Fatal("a picture of the new share was written down")
	}
}

// A limit can come between a page being planned and written. Nothing of its pictures is written down then, and the words
// are.
func TestAnImportHeedsALimitThatCameWhileItWasPlanned(t *testing.T) {
	ctx := context.Background()
	target, _, _ := expiryAdapter(t)
	var messages []backupMessage
	for _, page := range backupOfX(t, 7, 556) {
		var read backupPageIn
		backupMust(t, json.Unmarshal(page, &read))
		messages = append(messages, read.Messages...)
	}
	plans, err := planImport(ctx, target.kept.db, messages)
	backupMust(t, err)
	target.applyTable(ctx, &table.LSTable{LSInsertAttachment: []*table.LSInsertAttachment{{MessageId: "x", TargetExpiryTimestampMs: 1}}})
	tx, err := target.kept.db.BeginTx(ctx, nil)
	backupMust(t, err)
	var sections backupSections
	for _, plan := range plans {
		backupMust(t, target.importMessage(ctx, tx, plan, &sections))
	}
	backupMust(t, tx.Commit())
	if storedAddresses(t, target) != 0 || sections.Media != (backupCounts{Skipped: 1}) || sections.Attachments != (backupCounts{Skipped: 1}) {
		t.Fatalf("a picture was written down: media %+v, attachments %+v", sections.Media, sections.Attachments)
	}
	var sealed []byte
	backupMust(t, target.kept.db.QueryRowContext(ctx, `SELECT payload FROM encrypted_share WHERE message = 'x'`).Scan(&sealed))
	plain, err := sharePayload.open(sealed)
	backupMust(t, err)
	if len(plain) == 0 || !bytes.Equal(plain, shareWithoutPictures(plain)) || sections.Messages.Added != 1 {
		t.Fatal("the share came with its pictures, or the message did not come")
	}
}

// What 0.1.545 marked can't be told from what expires, so nothing it wrote down counts: not its table, and not a backup.
func TestWhatTheWithdrawnBuildMarkedIsOrdinaryAgain(t *testing.T) {
	ctx := context.Background()
	a, events, _ := expiryAdapter(t)
	a.applyTable(ctx, expiryRows())
	for _, statement := range []string{`CREATE TABLE expiring_photo (message TEXT NOT NULL, media TEXT NOT NULL, PRIMARY KEY (message, media))`,
		`INSERT INTO expiring_photo VALUES ('m1', ''), ('m1', 'photo'), ('', 'photo')`} {
		_, err := a.kept.db.ExecContext(ctx, statement)
		backupMust(t, err)
	}
	backupMust(t, ensureKeptSchema(ctx, a.kept.db))
	var left int
	backupMust(t, a.kept.db.QueryRowContext(ctx, `SELECT COUNT(*) FROM sqlite_master WHERE name = 'expiring_photo'`).Scan(&left))
	if left != 0 {
		t.Fatal("the withdrawn build's marks are still there")
	}
	events.Reset()
	backupRelogin(a)
	a.applyTable(ctx, &table.LSTable{})
	expectPhoto(t, a, true)

	pages := exportAll(t, a)
	for index, page := range pages {
		var fields map[string]json.RawMessage
		backupMust(t, json.Unmarshal(page, &fields))
		fields["expiring"] = json.RawMessage(`[{"message":"m1"},{"message":"m1","media":"photo"}]`)
		if raw, found := fields["messages"]; found {
			fields["messages"] = bytes.ReplaceAll(raw, []byte(`"id":"m1"`), []byte(`"id":"m1","expires":true`))
		}
		marked, err := json.Marshal(fields)
		backupMust(t, err)
		pages[index] = marked
	}
	target, _, _ := expiryAdapter(t)
	importAll(t, target, pages)
	expectPhoto(t, target, true)
	if storedAddresses(t, target) != 1 {
		t.Fatal("the photo did not come with the backup")
	}
}

// Every row of a table as it is stored, sealed cells and all: writing one again seals it afresh, so this changes too.
func storedRows(t *testing.T, a *adapter, name string) string {
	t.Helper()
	rows, err := a.kept.db.Query("SELECT * FROM " + name + " ORDER BY rowid")
	backupMust(t, err)
	defer rows.Close()
	columns, err := rows.Columns()
	backupMust(t, err)
	var all strings.Builder
	for rows.Next() {
		cells := make([]any, len(columns))
		into := make([]any, len(columns))
		for index := range cells {
			into[index] = &cells[index]
		}
		backupMust(t, rows.Scan(into...))
		fmt.Fprintf(&all, "%x\n", fmt.Sprint(cells...))
	}
	backupMust(t, rows.Err())
	return all.String()
}
