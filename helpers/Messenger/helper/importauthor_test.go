package main

import (
	"context"
	"encoding/json"
	"testing"
)

// A backup whose message x is sender's, in thread, with one of everything hung on it.
func backupOfX(t *testing.T, thread, sender int64) [][]byte {
	t.Helper()
	ctx := context.Background()
	source, _ := backupAdapter(t, t.TempDir(), backupViewer)
	backupMust(t, source.kept.rememberChecked(ctx, thread, "x", sender, "backed up words", "", 1000))
	source.kept.rememberMedia(ctx, thread, "x", 1000, &attachment{id: "x:file", name: "synthetic.jpg", mime: "image/jpeg"},
		&secureMedia{transport: []byte{1, 2}, kind: "image"})
	source.kept.rememberAttachments(ctx, thread, "x", []*attachment{{id: "x:card", name: "synthetic card", source: "https://example.test/a.png"}}, nil)
	source.kept.rememberShare(ctx, "x", retainedShareFixture(t))
	source.kept.rememberReaction(ctx, thread, "x", sender, backupHeart)
	return exportAll(t, source)
}

var hungOnAMessage = []string{"encrypted_media", "message_attachment", "encrypted_share", "encrypted_reaction"}

func expectNothingHungOnX(t *testing.T, a *adapter, sections backupSections) {
	t.Helper()
	for name, count := range map[string]backupCounts{"message": sections.Messages, "media": sections.Media,
		"attachment": sections.Attachments, "share": sections.Shares, "reaction": sections.Reactions} {
		if count.Refused != 1 || count.Added != 0 || count.Skipped != 0 {
			t.Errorf("the %s was counted as %+v, want one refused", name, count)
		}
	}
	for _, name := range hungOnAMessage {
		if rows := tableCount(t, a.kept, name); rows != 0 {
			t.Errorf("%s gained %d rows", name, rows)
		}
	}
	for round := range 2 {
		if words := a.chats.messages[7]["x"]; words == nil || words.sender != 555 || words.text != "their words" {
			t.Errorf("round %d: the message here is %+v", round, words)
		}
		if len(a.chats.attached["x"]) != 0 || len(a.chats.reactions["x"]) != 0 {
			t.Errorf("round %d: another's files or reactions hang on it", round)
		}
		backupRelogin(a)
	}
}

// A backup's message under an id another's message holds here brings nothing of its own, now or after a restart.
func TestAnImportHangsNothingOnAnothersMessage(t *testing.T) {
	ctx := context.Background()
	for name, by := range map[string]author{"another sender": {7, 556}, "another conversation": {8, 555}} {
		t.Run(name, func(t *testing.T) {
			target, _ := backupAdapter(t, t.TempDir(), backupViewer)
			backupMust(t, target.kept.rememberChecked(ctx, 7, "x", 555, "their words", "", 1000))
			backupRelogin(target)
			expectNothingHungOnX(t, target, importAll(t, target, backupOfX(t, by.thread, by.sender)).Sections)
		})
	}
	t.Run("held only in memory", func(t *testing.T) {
		target, _ := backupAdapter(t, t.TempDir(), backupViewer)
		target.chats.addEncrypted(7, "x", 555, "their words", "", 1000)
		sections := importAll(t, target, backupOfX(t, 7, 556)).Sections
		if sections.Messages.Refused != 1 || sections.Media.Refused != 1 || tableCount(t, target.kept, "encrypted_message") != 0 ||
			len(target.chats.attached["x"]) != 0 {
			t.Errorf("another's message was taken: %+v", sections)
		}
	})
	// The same id taken here between the page being planned and written.
	t.Run("a lost race", func(t *testing.T) {
		target, _ := backupAdapter(t, t.TempDir(), backupViewer)
		var messages []backupMessage
		for _, page := range backupOfX(t, 7, 556) {
			var read backupPageIn
			backupMust(t, json.Unmarshal(page, &read))
			messages = append(messages, read.Messages...)
		}
		plans, err := planImport(ctx, target.kept.db, messages)
		backupMust(t, err)
		backupMust(t, target.kept.rememberChecked(ctx, 7, "x", 555, "their words", "", 1000))
		tx, err := target.kept.db.BeginTx(ctx, nil)
		backupMust(t, err)
		var sections backupSections
		for _, plan := range plans {
			backupMust(t, target.importMessage(ctx, tx, plan, &sections))
		}
		backupMust(t, tx.Commit())
		backupRelogin(target)
		expectNothingHungOnX(t, target, sections)
	})
}

// Its own author's message still gains what it was missing, and an ordinary one does by its id alone, which Facebook gives.
func TestAnImportFillsInItsAuthorsMessage(t *testing.T) {
	ctx := context.Background()
	target, _ := backupAdapter(t, t.TempDir(), backupViewer)
	backupMust(t, target.kept.rememberChecked(ctx, 7, "x", 555, "their words", "", 1000))
	backupRelogin(target)
	sections := importAll(t, target, backupOfX(t, 7, 555)).Sections
	if sections.Messages.Skipped != 1 || sections.Media.Added != 1 || sections.Attachments.Added != 1 || sections.Shares.Added != 1 {
		t.Errorf("the author's own message was not filled in: %+v", sections)
	}

	source, _ := backupAdapter(t, t.TempDir(), backupViewer)
	here, _ := backupAdapter(t, t.TempDir(), backupViewer)
	for _, a := range []*adapter{source, here} {
		backupMust(t, a.kept.rememberChecked(ctx, 8, "mid.x", 0, "a line of Facebook's", "", 1000, false))
	}
	source.kept.rememberAttachments(ctx, 8, "mid.x", []*attachment{{id: "a", name: "synthetic", source: "https://example.test/a.png"}}, nil)
	backupRelogin(here)
	if sections := importAll(t, here, exportAll(t, source)).Sections; sections.Attachments.Added != 1 {
		t.Errorf("an ordinary message was not filled in: %+v", sections)
	}
}

// A backed up message whose own take-back is waiting stays out for good.
func TestAnImportMeetsAWaitingTakeBack(t *testing.T) {
	target, _ := backupAdapter(t, t.TempDir(), backupViewer)
	target.chats.removeEncrypted(author{7, 555}, "x")
	backupMust(t, target.kept.unsend(context.Background(), author{7, 555}, "x"))
	if sections := importAll(t, target, backupOfX(t, 7, 555)).Sections; sections.Messages.Refused != 1 {
		t.Errorf("the message was not refused: %+v", sections.Messages)
	}
	if tableCount(t, target.kept, "early_unsend") != 0 || tableCount(t, target.kept, "deleted_message") != 1 {
		t.Error("the take-back did not become a deletion record")
	}
}

// A page that fails to save leaves every waiting take-back as it was, in memory and in the store. The page asked again
// settles them, and a restart in between changes nothing.
func TestAFailedImportKeepsWaitingTakeBacks(t *testing.T) {
	ctx := context.Background()
	for name, tc := range map[string]struct {
		waiting, imported      author
		recorded, held, refuse int
	}{
		"its author's":    {author{7, 555}, author{7, 555}, 1, 0, 1},
		"somebody else's": {author{7, 556}, author{7, 555}, 0, 1, 0},
	} {
		for _, restart := range []bool{false, true} {
			t.Run(name, func(t *testing.T) {
				target, _ := backupAdapter(t, t.TempDir(), backupViewer)
				target.chats.removeEncrypted(tc.waiting, "x")
				backupMust(t, target.kept.unsend(ctx, tc.waiting, "x"))
				page := backupOfX(t, tc.imported.thread, tc.imported.sender)
				// Refused as the page's last write, so everything before it is undone.
				target.execSynthetic(t, `CREATE TRIGGER refuse BEFORE INSERT ON receipt_watermark BEGIN SELECT RAISE(ABORT, 'synthetic'); END`)
				var last map[string]any
				backupMust(t, json.Unmarshal(page[len(page)-1], &last))
				last["receipts"] = []map[string]any{{"thread": "7", "contact": "555", "read": 1000, "readFrom": -1}}
				target.chats.mu.Lock()
				target.chats.get(7)
				target.chats.mu.Unlock()
				target.kept.saveIdentity(ctx, target.chats)
				raw, err := json.Marshal(last)
				backupMust(t, err)
				page[len(page)-1] = raw
				if _, code := target.backupImport(ctx, page[0]); code != "backup_failed" {
					t.Fatalf("the page answered %q, want a failure", code)
				}
				if len(target.chats.early["x"]) != 1 || target.chats.revoked["x"] || tableCount(t, target.kept, "early_unsend") != 1 ||
					tableCount(t, target.kept, "deleted_message") != 0 {
					t.Fatalf("the failed page changed the waiting take-back: %d in memory, revoked=%v",
						len(target.chats.early["x"]), target.chats.revoked["x"])
				}
				target.execSynthetic(t, `DROP TRIGGER refuse`)
				if restart {
					backupRelogin(target)
				}
				if refused := importAll(t, target, page).Sections.Messages.Refused; refused != tc.refuse {
					t.Errorf("%d messages were refused, want %d", refused, tc.refuse)
				}
				for range 2 {
					if len(target.chats.early) != 0 || tableCount(t, target.kept, "early_unsend") != 0 ||
						tableCount(t, target.kept, "deleted_message") != tc.recorded || target.chats.copiesOf("x") != tc.held {
						t.Errorf("settled wrongly: %d waiting, %d copies", len(target.chats.early), target.chats.copiesOf("x"))
					}
					backupRelogin(target)
				}
			})
		}
	}
}
