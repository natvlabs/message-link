package main

import (
	"context"
	"database/sql"
	"errors"
	"time"

	"go.mau.fi/whatsmeow/proto/waArmadilloXMA"
)

// Who may change an encrypted message: its author, in its own conversation, and nobody else. An edit, a take-back and a
// message under an id already held all name their message by an id the sender chose, and Facebook cannot read any of
// them, so nothing but this checks that it is theirs. A group admin has no say either: whatsmeow marks a take-back of
// somebody else's message as an admin's, but the sender chooses that mark and nothing shows Facebook checks it.
//
// The author is who the connection says sent it. This account's other devices send as this account.
//
// The rule is written twice, once for the conversations in memory (mayChange) and once for the kept store (authored),
// because a batch's statements must decide as they write: reading first inside a transaction makes SQLite refuse the
// write at once when another is under way, and the message would not be kept. authorship_test.go holds the two together.
type author struct{ thread, sender int64 }

func (by author) mayChange(held author, paired map[int64]int64) bool {
	return by.sender != 0 && by.sender == held.sender && by.sameConversation(held, paired)
}

// paired gives the conversation an encrypted number belongs to. A conversation can be held under that number until
// Facebook names its thread, and is the same one after.
func (by author) sameConversation(held author, paired map[int64]int64) bool {
	thread := func(key int64) int64 {
		if mapped := paired[key]; mapped != 0 {
			return mapped
		}
		return key
	}
	return thread(by.thread) == thread(held.thread)
}

// The same rule in SQL, over a row of encrypted_message and the expressions for who is asking.
func authored(thread, sender string) string {
	return `(encrypted_message.sender != 0 AND encrypted_message.sender = ` + sender + ` AND ` + sameConversation(thread) + `)`
}

func sameConversation(thread string) string {
	paired := func(key string) string {
		return `COALESCE((SELECT thread FROM thread_mapping WHERE jid = ` + key + `), ` + key + `)`
	}
	return paired("encrypted_message.thread") + ` = ` + paired(thread)
}

var errNotAuthor = errors.New("the id is held by another author's message")

// Call with the lock held. The message an id names and whose it is: in the conversation named if it is there, or
// wherever else it is, since attachments, reactions and the kept store know a message by its id alone.
func (s *store) heldMessage(key int64, id string) (author, *message) {
	current := s.messages[key][id]
	if current == nil {
		var found bool
		if key, current, found = s.messageAnywhere(id); !found {
			return author{}, nil
		}
	}
	return author{key, current.sender}, current
}

// Call with the lock held. Whether a message was taken back, before it came included.
func (s *store) takenBack(by author, id string) bool {
	if s.revoked[id] {
		return true
	}
	for waiting := range s.early[id] {
		if by.mayChange(waiting, s.hybrid) {
			return true
		}
	}
	return false
}

// Call with the lock held. A take-back that came before its message, which can happen after a reconnect. Whose message
// it is about is not known yet, so it is kept with who sent it and where, and counts only against a message of theirs
// there. It waits for as long, and among as many, as a receipt whose message has not come (receiptbook.go).
func (s *store) noteEarly(by author, id string, at int64) {
	if by.sender == 0 || s.takenBack(by, id) {
		return
	}
	s.holdEarly(by, id, at)
	count, oldest, first := 0, author{}, ""
	for message, waiting := range s.early {
		for who, since := range waiting {
			if since < at-waitingReceiptAge {
				s.dropEarly(who, message)
				continue
			}
			if count++; first == "" || since < s.early[first][oldest] {
				oldest, first = who, message
			}
		}
	}
	if count > maxWaitingReceipts {
		s.dropEarly(oldest, first)
	}
}

// Call with the lock held.
func (s *store) holdEarly(by author, id string, at int64) {
	if s.early[id] == nil {
		s.early[id] = map[author]int64{}
	}
	s.early[id][by] = at
}

// Call with the lock held.
func (s *store) dropEarly(by author, id string) {
	if delete(s.early[id], by); len(s.early[id]) == 0 {
		delete(s.early, id)
	}
}

// What the take-backs waiting for a message came to once it arrived.
type earlyOutcome int

const (
	earlyNone earlyOutcome = iota
	// Other people's, which can never count now that the message has its author.
	earlyDropped
	// Its author's: it is taken back like any other message from here on, a second delivery of it included.
	earlyTakenBack
)

// What the take-backs waiting for a message come to now that it is here. It changes nothing: what is kept is settled
// first (settleEarlyOn), and memory only once that is written (settleEarly), so a failed write leaves both waiting.
func (s *store) meetEarly(by author, id string) earlyOutcome {
	s.mu.Lock()
	defer s.mu.Unlock()
	switch {
	case len(s.early[id]) == 0:
		return earlyNone
	case s.takenBack(by, id):
		return earlyTakenBack
	}
	return earlyDropped
}

func (s *store) settleEarly(id string, outcome earlyOutcome) {
	if outcome == earlyNone {
		return
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	if outcome == earlyTakenBack {
		s.revokeID(id)
	}
	delete(s.early, id)
}

// The record first: a stop between the two leaves both, and either keeps the message out.
func settleEarlyOn(ctx context.Context, on execer, by author, id string, outcome earlyOutcome) error {
	if outcome == earlyTakenBack {
		if _, err := on.ExecContext(ctx, `INSERT INTO deleted_message (id, thread, at)
			SELECT ?, ?, ? WHERE NOT EXISTS (SELECT 1 FROM encrypted_message WHERE id = ?) ON CONFLICT(id) DO NOTHING`,
			id, by.thread, time.Now().UnixMilli(), id); err != nil {
			return err
		}
	}
	_, err := on.ExecContext(ctx, `DELETE FROM early_unsend WHERE message = ?`, id)
	return err
}

// An encrypted message as it came, or as it was sent from here, with what hangs on it.
type arrival struct {
	id, text, replyTo string
	at                int64
	share             *waArmadilloXMA.ExtendedContentMessage
	files             []encryptedShareMedia
	// What its metadata says of the conversation's timer (expiry.go).
	timer chatTimer
}

// The one way an encrypted message gets in. Whose its id is comes first: an id somebody else's message holds, in memory
// or only in the store, changes nothing and tells nobody. The answer is what to announce. Call with a.state held, which
// one sent from here takes in addSent.
//
// A store that fails is not a store that refuses. The message comes once, so it is shown whatever becomes of the write,
// which is tried again until the store has it. Should the store then say the id is somebody else's, which it could not
// say before, the message is taken away again. Showing it first replaced nothing: memory held no message under that id.
func (a *adapter) addEncrypted(kept *messageStore, by author, m arrival) *changes {
	ctx := context.Background()
	held, found, err := a.holder(ctx, kept, by.thread, m.id)
	if err != nil {
		logf("e2ee message owner could not be read chat=%s id=%s", tag(by.thread), tagOf(m.id))
	}
	if found && !a.chats.mayChange(by, held) {
		logf("e2ee message refused chat=%s id=%s reason=not_author", tag(by.thread), tagOf(m.id))
		return &changes{}
	}
	if a.chats.meetEarly(by, m.id) == earlyTakenBack {
		if kept != nil && settleEarlyOn(ctx, kept.db, by, m.id, earlyTakenBack) != nil {
			logf("a waiting take-back could not be settled")
		} else {
			a.chats.settleEarly(m.id, earlyTakenBack)
		}
		return &changes{}
	}
	touched := a.chats.addEncrypted(by.thread, m.id, by.sender, m.text, m.replyTo, m.at)
	if touched.empty() {
		return touched
	}
	for _, file := range m.files {
		if file.item != nil {
			a.chats.attachSecure(by.thread, m.id, m.at, file.item, file.held)
		}
	}
	if shareExpires(m.share) {
		a.chats.expireShare(m.id)
	}
	a.chats.noteTimer(by.thread, m.id, m.timer, m.at)
	defer a.withholdPhotos(ctx)
	switch err := a.keepArrival(ctx, kept, by, m); {
	case errors.Is(err, errNotAuthor):
		return a.chats.withdraw(by, m.id)
	case err != nil:
		logf("e2ee message could not be kept")
		a.keepTrying("a message", m.id, func() error { return a.keepArrivalLater(kept, by, m) })
	}
	return touched
}

// A message sent from here, once Facebook took it. It went out under the conversation's own timer.
func (a *adapter) addSent(kept *messageStore, by author, m arrival) *changes {
	a.state.Lock()
	defer a.state.Unlock()
	m.timer = timerFollows
	return a.addEncrypted(kept, by, m)
}

// Whose message an id is: memory's, or the store's where memory has none.
func (a *adapter) holder(ctx context.Context, kept *messageStore, key int64, id string) (author, bool, error) {
	a.chats.mu.Lock()
	held, current := a.chats.heldMessage(key, id)
	a.chats.mu.Unlock()
	if current != nil || kept == nil {
		return held, current != nil, nil
	}
	return kept.holder(ctx, id)
}

func (m *messageStore) holder(ctx context.Context, id string) (held author, found bool, err error) {
	err = m.db.QueryRowContext(ctx, `SELECT thread, sender FROM encrypted_message WHERE id = ?`, id).Scan(&held.thread, &held.sender)
	if errors.Is(err, sql.ErrNoRows) {
		return author{}, false, nil
	}
	return held, err == nil, err
}

var errPairingNotKept = errors.New("the store does not have the pairing that makes the message its author's")

// Writes a message memory took, with the take-backs it settles, and settles those in memory once it is written.
func (a *adapter) keepArrival(ctx context.Context, kept *messageStore, by author, m arrival) error {
	early := a.chats.meetEarly(by, m.id)
	if kept != nil {
		err := kept.keepArrival(ctx, by, m, early, a.chats)
		if errors.Is(err, errNotAuthor) {
			// The store goes by the pairings it has. Memory's are the later ones, so they decide.
			if held, found, asked := kept.holder(ctx, m.id); asked != nil || found && a.chats.mayChange(by, held) {
				return errPairingNotKept
			}
		}
		if err != nil {
			return err
		}
	}
	a.chats.settleEarly(m.id, early)
	return nil
}

// One transaction, the message first: nothing that hangs on it is written unless it was.
func (m *messageStore) keepArrival(ctx context.Context, by author, sent arrival, early earlyOutcome, from *store) error {
	assistant := by.sender == metaAIMessengerID && by.sender != from.viewer()
	tx, err := m.db.BeginTx(ctx, nil)
	if err != nil {
		return err
	}
	defer func() { _ = tx.Rollback() }()
	if assistant {
		err = m.rememberAIOn(ctx, tx, by.thread, sent.id, from)
	} else {
		err = m.rememberCheckedOn(ctx, tx, by.thread, sent.id, by.sender, sent.text, sent.replyTo, sent.at)
	}
	if err != nil {
		return err
	}
	m.rememberShareOn(ctx, tx, sent.id, sent.share, from.messageExpiring(sent.id))
	for _, file := range sent.files {
		if file.item != nil && from.keepsFile(sent.id, file.item) {
			m.rememberMediaOn(ctx, tx, by.thread, sent.id, sent.at, file.item, file.held)
		}
	}
	if err := m.rememberExpiresOn(ctx, tx, sent.id, from); err != nil {
		return err
	}
	if early != earlyNone {
		if err := settleEarlyOn(ctx, tx, by, sent.id, early); err != nil {
			return err
		}
	}
	return tx.Commit()
}

// A later try, of the message as it is by now: one taken back or deleted has nothing left to keep, one whose
// conversation was paired is kept there, and one edited, or read after all, has its later words.
func (a *adapter) keepArrivalLater(kept *messageStore, by author, m arrival) error {
	a.state.Lock()
	defer a.state.Unlock()
	ctx := context.Background()
	a.chats.mu.Lock()
	held, current := a.chats.heldMessage(by.thread, m.id)
	if current == nil || !by.mayChange(held, a.chats.hybrid) {
		a.chats.mu.Unlock()
		return nil
	}
	m.text, m.replyTo, m.at = current.text, current.replyTo, current.timestamp
	editedAt := current.editedAt
	a.chats.mu.Unlock()
	kept.saveIdentity(ctx, a.chats)
	err := a.keepArrival(ctx, kept, held, m)
	if errors.Is(err, errNotAuthor) {
		a.out.write(response{Event: "changed", Result: a.chats.withdraw(by, m.id)})
		return nil
	}
	if err == nil && editedAt > 0 {
		kept.rememberEdit(ctx, held, m.id, m.text, editedAt)
	}
	return err
}

// One person's reaction. Anyone in a conversation may react to a message in it, whoever's it is, and nobody from
// another conversation. A reaction the store fails to write is shown until the next start, as one was before.
func (a *adapter) addReaction(by author, id, emoji string, at int64) *changes {
	ctx := context.Background()
	a.mu.Lock()
	kept := a.kept
	a.mu.Unlock()
	held, found, err := a.holder(ctx, kept, by.thread, id)
	if err != nil {
		logf("e2ee message owner could not be read chat=%s id=%s", tag(by.thread), tagOf(id))
	}
	if found && !a.chats.sameConversation(by, held) || errors.Is(a.remember(ctx, by.thread, id, by.sender, emoji), errNotAuthor) {
		logf("e2ee reaction refused chat=%s about=%s reason=other_chat", tag(by.thread), tagOf(id))
		return &changes{}
	}
	return a.chats.react(by.thread, id, by.sender, emoji, at)
}

func (s *store) mayChange(by, held author) bool {
	s.mu.Lock()
	defer s.mu.Unlock()
	return by.mayChange(held, s.hybrid)
}

func (s *store) sameConversation(by, held author) bool {
	s.mu.Lock()
	defer s.mu.Unlock()
	return by.sameConversation(held, s.hybrid)
}

// Take-backs past their age are given up, and so is whatever does not fit beside the newest, as in memory.
func trimEarly(ctx context.Context, on execer) error {
	if _, err := on.ExecContext(ctx, `DELETE FROM early_unsend WHERE at < ?`, receiptClock()-waitingReceiptAge); err != nil {
		return err
	}
	_, err := on.ExecContext(ctx, `DELETE FROM early_unsend WHERE rowid NOT IN (SELECT rowid FROM early_unsend ORDER BY at DESC LIMIT ?)`,
		maxWaitingReceipts)
	return err
}

// Takes a message back for good, or keeps the take-back until its message comes. Nothing happens to anybody else's.
//
// The first statement is a write, so the transaction waits its turn instead of being refused at the second.
func (m *messageStore) unsend(ctx context.Context, by author, id string) error {
	if m == nil || id == "" || by.sender == 0 {
		return nil
	}
	err := func() error {
		tx, err := m.db.BeginTx(ctx, nil)
		if err != nil {
			return err
		}
		defer func() { _ = tx.Rollback() }()
		removed, err := tx.ExecContext(ctx, `DELETE FROM encrypted_message WHERE id = ? AND `+authored("?", "?"), id, by.sender, by.thread, by.thread)
		if err != nil {
			return err
		}
		if count, err := removed.RowsAffected(); err != nil {
			return err
		} else if count > 0 {
			if err := forgetOn(ctx, tx, by.thread, id); err != nil {
				return err
			}
		} else if _, err := tx.ExecContext(ctx, `INSERT INTO early_unsend (message, sender, thread, at)
			SELECT ?, ?, ?, ? WHERE NOT EXISTS (SELECT 1 FROM encrypted_message WHERE id = ?)
				AND NOT EXISTS (SELECT 1 FROM deleted_message WHERE id = ?)
			ON CONFLICT(message, sender, thread) DO NOTHING`,
			id, by.sender, by.thread, receiptClock(), id, id); err != nil {
			return err
		} else if err := trimEarly(ctx, tx); err != nil {
			return err
		}
		return tx.Commit()
	}()
	if err != nil {
		logf("a deleted message could not be removed from the store")
	}
	return err
}

func (m *messageStore) restoreEarly(ctx context.Context, into *store) {
	if trimEarly(ctx, m.db) != nil {
		logf("old take-backs could not be given up")
	}
	rows, err := m.db.QueryContext(ctx, `SELECT message, sender, thread, at FROM early_unsend`)
	if err != nil {
		logf("early take-backs could not be read")
		return
	}
	defer rows.Close()
	into.mu.Lock()
	defer into.mu.Unlock()
	for rows.Next() {
		var id string
		var by author
		var at int64
		if rows.Scan(&id, &by.sender, &by.thread, &at) == nil {
			into.holdEarly(by, id, at)
		}
	}
}
