package main

import (
	"context"
	"encoding/json"
	"fmt"
	"reflect"
	"sort"
	"strings"
	"testing"

	"go.mau.fi/mautrix-meta/pkg/messagix/table"
)

// A store holding one ordinary message edited twice on another device, as Facebook reports it.
func twiceEditedSource(t *testing.T) *adapter {
	t.Helper()
	ctx := context.Background()
	a, _ := backupAdapter(t, t.TempDir(), backupViewer)
	a.applyTable(ctx, &table.LSTable{
		LSDeleteThenInsertThread: []*table.LSDeleteThenInsertThread{{ThreadKey: 7, ThreadType: table.ONE_TO_ONE}},
		LSInsertMessage:          []*table.LSInsertMessage{{ThreadKey: 7, MessageId: "m", SenderId: 42, TimestampMs: 1000, Text: "first"}},
	})
	a.applyTable(ctx, &table.LSTable{LSEditMessage: []*table.LSEditMessage{{MessageID: "m", Text: "second", EditCount: 1}}})
	a.applyTable(ctx, &table.LSTable{LSEditMessage: []*table.LSEditMessage{{MessageID: "m", Text: "third", EditCount: 2}}})
	return a
}

// A history row of that message as Facebook sent it after so many edits.
func applyOlderRow(a *adapter, text string, edits int64) {
	a.applyTable(context.Background(), &table.LSTable{
		LSUpsertMessage: []*table.LSUpsertMessage{{ThreadKey: 7, MessageId: "m", SenderId: 42, TimestampMs: 1000, Text: text, EditCount: edits}},
	})
}

func restoredWords(t *testing.T, a *adapter) string {
	t.Helper()
	a.chats.mu.Lock()
	defer a.chats.mu.Unlock()
	held := a.chats.messages[7]["m"]
	if held == nil || held.editedAt == 0 {
		t.Fatal("the edited message or its mark did not come back")
	}
	return held.text
}

// The edit count goes with a message into a backup and back. Restored without it, a history row captured between two
// edits put the first edit's words back over the second's, in the running helper and after its next start.
func TestBackupKeepsHowManyTimesAMessageWasEdited(t *testing.T) {
	pages := exportAll(t, twiceEditedSource(t))
	target, _ := backupAdapter(t, t.TempDir(), backupViewer)
	importAll(t, target, pages)
	next, _ := backupAdapter(t, t.TempDir(), backupViewer)
	importAll(t, next, pages)
	backupRelogin(next)
	for when, a := range map[string]*adapter{"in the running helper": target, "after the next start": next} {
		applyOlderRow(a, "second", 1)
		if words := restoredWords(t, a); words != "third" {
			t.Errorf("%s a row naming the first edit left %q", when, words)
		}
	}
}

// A backup made before the count was in it restores as it always has: the words and the mark, with no count.
func TestBackupWithoutAnEditCountStillRestores(t *testing.T) {
	var pages [][]byte
	for _, raw := range exportAll(t, twiceEditedSource(t)) {
		var page map[string]any
		backupMust(t, json.Unmarshal(raw, &page))
		messages, _ := page["messages"].([]any)
		for _, message := range messages {
			delete(message.(map[string]any), "edits")
		}
		older, err := json.Marshal(page)
		backupMust(t, err)
		pages = append(pages, older)
	}
	target, _ := backupAdapter(t, t.TempDir(), backupViewer)
	if total := importAll(t, target, pages); total.Sections.Messages.Added != 1 || total.Refused != 0 {
		t.Fatalf("unexpected import counts %+v", total)
	}
	backupRelogin(target)
	var edits int64
	backupMust(t, target.kept.db.QueryRow(`SELECT edits FROM encrypted_message WHERE id = 'm'`).Scan(&edits))
	if edits != 0 {
		t.Fatalf("a count the backup did not have was kept as %d", edits)
	}
	// A row from before any edit still does not undo one, which the mark alone is enough for.
	applyOlderRow(target, "first", 0)
	if words := restoredWords(t, target); words != "third" {
		t.Fatalf("a row from before the edits left %q", words)
	}
}

// Every row of a kept table with its sealed cells opened, one line each.
func keptTableRows(t *testing.T, kept *messageStore, of *keptTable) []string {
	t.Helper()
	names := make([]string, len(of.columns))
	for index, column := range of.columns {
		names[index] = column.name
	}
	rows, err := kept.db.Query(`SELECT ` + strings.Join(names, ", ") + ` FROM ` + of.name)
	backupMust(t, err)
	defer rows.Close()
	var lines []string
	for rows.Next() {
		cells, into := make([]any, len(names)), make([]any, len(names))
		for index := range cells {
			into[index] = &cells[index]
		}
		backupMust(t, rows.Scan(into...))
		line := make([]string, len(names))
		for index, column := range of.columns {
			value := cells[index]
			if column.seal != cellPlain {
				plain, err := unprotectLocal(value.([]byte))
				backupMust(t, err)
				value = string(plain)
			}
			line[index] = fmt.Sprintf("%s=%v", column.name, value)
		}
		lines = append(lines, strings.Join(line, " "))
	}
	backupMust(t, rows.Err())
	sort.Strings(lines)
	return lines
}

// Every column of a message and of what hangs on it comes back from a backup, read from the schema itself, so a column
// added there and not to the backup fails here instead of being lost in every restore.
func TestBackupCarriesEveryKeptMessageColumn(t *testing.T) {
	source, _ := backupAdapter(t, t.TempDir(), backupViewer)
	// What a cell has to be for the rows to belong together or to be read as yes or no. Any other is made up, and never
	// the column's default, which a column left out would also come back as.
	fixed := map[string]any{"message": "m", "thread": 7, "encrypted": 1, "notice": 1, "video": 1, "animated": 1}
	tables := []*keptTable{&keptMessages, &keptMedia, &keptShares, &keptAttachments, &keptReactions}
	for _, of := range tables {
		var names, marks []string
		var values []any
		for index, column := range of.columns {
			var value any = 100 + index
			if strings.Contains(column.decl, "TEXT") || strings.Contains(column.decl, "BLOB") {
				value = "Synthetic " + of.name + " " + column.name
			}
			if given, ok := fixed[column.name]; ok {
				value = given
			}
			if of == &keptMessages && column.name == "id" {
				value = "m"
			}
			if column.seal != cellPlain {
				sealed, err := protectLocal([]byte(value.(string)))
				backupMust(t, err)
				value = sealed
			}
			names, marks, values = append(names, column.name), append(marks, "?"), append(values, value)
		}
		_, err := source.kept.db.Exec(`INSERT INTO `+of.name+` (`+strings.Join(names, ", ")+`) VALUES (`+strings.Join(marks, ", ")+`)`, values...)
		backupMust(t, err)
	}
	target, _ := backupAdapter(t, t.TempDir(), backupViewer)
	importAll(t, target, exportAll(t, source))
	for _, of := range tables {
		want, got := keptTableRows(t, source.kept, of), keptTableRows(t, target.kept, of)
		if len(want) != 1 || !reflect.DeepEqual(got, want) {
			t.Errorf("%s came back as\n%v\nnot\n%v", of.name, got, want)
		}
	}
}
