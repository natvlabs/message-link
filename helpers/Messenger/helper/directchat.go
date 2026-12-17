package main

import (
	"maps"
	"slices"
	"strconv"
	"strings"

	"go.mau.fi/mautrix-meta/pkg/messagix/table"
)

// Which conversation New chat opens for one person.
//
// Facebook can hold several with the same person: an ordinary one, the encrypted one it was moved to, and an empty one
// started beside them. This is the one place that chooses between them. The list carries the choice to the server
// (viewChat.DirectWith), which holds only the newest conversations and so can't make it itself.
//
// A conversation that can be written to comes first, then one with history, then the most recently active. Whether
// this helper's own encrypted connection is up doesn't count: it comes back, and taking its absence for a conversation
// that can't be written to had Facebook asked for another one.
type directStanding int

const (
	// Nothing can be sent in it: Facebook takes no messages there, never named its address, or gave the person's address
	// to another conversation.
	directClosed directStanding = iota
	// An ordinary conversation Facebook moved to encryption, which it keeps only as history.
	directMoved
	directOpen
)

func (d directStanding) String() string { return [...]string{"closed", "moved", "open"}[d] }

// How sure it is that two people have written in a conversation.
type directHistory int

const (
	noHistory directHistory = iota
	// Not read yet. Facebook names words or a message in it, which can be a line of its own.
	likelyHistory
	heldHistory
)

type directChoice struct {
	thread   *thread
	standing directStanding
	history  directHistory
	// An encrypted conversation held with the person whose address Facebook never named, or 0. It can only be read. One
	// numbered by the person's own address comes first, since that one can be written to at it (activateDirect).
	unnamed int64
	// Facebook has to be asked although there is a conversation.
	asks bool
	// How many conversations with the person it was chosen from.
	among int
}

func (c directChoice) before(other directChoice) bool {
	switch {
	case c.standing != other.standing:
		return c.standing > other.standing
	case c.history != other.history:
		return c.history > other.history
	case c.thread.lastActivity != other.thread.lastActivity:
		return c.thread.lastActivity > other.thread.lastActivity
	}
	return c.thread.key > other.thread.key
}

// The choice for one person, or for everybody when only is 0, by person. Call with the lock held.
func (s *store) directChoicesLocked(only int64) map[int64]directChoice {
	addressed := map[int64]bool{}
	for _, key := range s.hybrid {
		addressed[key] = true
	}
	// How far a deletion of each person's ordinary messages reached. Facebook can have numbered their encrypted one anew
	// since, so a deleted one counts too.
	cut := map[int64]int64{}
	for _, current := range s.threads {
		if current.cutOrdinary == 0 || current.kind != table.ENCRYPTED_OVER_WA_ONE_TO_ONE {
			continue
		}
		for _, person := range s.directPeopleLocked(current) {
			cut[person] = max(cut[person], current.cutOrdinary)
		}
	}
	choices := map[int64]directChoice{}
	for _, current := range s.threads {
		if current.deleted || !current.kind.IsOneToOne() {
			continue
		}
		for _, person := range s.directPeopleLocked(current) {
			if only != 0 && person != only {
				continue
			}
			next := directChoice{thread: current, standing: directOpen, history: s.historyLocked(current)}
			if current.kind == table.ENCRYPTED_OVER_WA_ONE_TO_ONE {
				switch {
				case addressed[current.key]:
				case s.hybrid[person] == 0:
					next.standing = directClosed
					if !current.cannotReply {
						next.unnamed = current.key
					}
				case s.directGoneLocked(person):
					// Superseded by one that was deleted since, so starting again is what reaches the person.
					continue
				default:
					next.standing = directClosed
				}
			} else if movedToEncryption(current.folder) {
				next.standing = directMoved
			}
			if current.cannotReply {
				next.standing = directClosed
			}
			// Facebook's own copy of an ordinary one whose messages were deleted here, as part of the encrypted one.
			if cut[person] > 0 && current.lastActivity <= cut[person] && current.kind != table.ENCRYPTED_OVER_WA_ONE_TO_ONE {
				next.history = noHistory
			}
			held, exists := choices[person]
			among, unnamed := held.among+1, held.unnamed
			if next.unnamed != 0 && unnamed != person {
				unnamed = next.unnamed
			}
			if exists && held.before(next) {
				next = held
			}
			next.among, next.unnamed = among, unnamed
			choices[person] = next
		}
	}
	for person, choice := range choices {
		choice.asks = !s.unanswered[person] &&
			(choice.unnamed != 0 && choice.standing != directOpen || choice.standing == directClosed && s.directGoneLocked(person))
		choices[person] = choice
	}
	return choices
}

// Whether the person's address belongs to a conversation that can't be opened: it was deleted here, or Facebook hasn't
// said yet what kind it is. Call with the lock held.
func (s *store) directGoneLocked(person int64) bool {
	paired := s.hybrid[person]
	if paired == 0 {
		return false
	}
	current := s.threads[paired]
	return current == nil || current.deleted || !current.kind.IsOneToOne()
}

// The ids Facebook gives the other person of a one-to-one, lowest first; none when it can't be told. There is one, unless
// an encrypted one is paired with another address than its participant row names. An ordinary one is numbered by the
// person and an encrypted one is paired with them, which says who it is with when no participant row came. Call with the
// lock held.
func (s *store) directPeopleLocked(current *thread) []int64 {
	var people []int64
	for id := range current.participants {
		people = append(people, id)
	}
	mine := func(id int64) bool { return id == 0 || id == s.self }
	people = slices.DeleteFunc(people, mine)
	switch {
	case current.kind == table.ONE_TO_ONE && len(people) != 1:
		people = []int64{current.key}
	case current.kind == table.ENCRYPTED_OVER_WA_ONE_TO_ONE && len(people) == 0:
		for jid, key := range s.hybrid {
			if key == current.key {
				people = append(people, jid)
			}
		}
	}
	people = slices.DeleteFunc(people, mine)
	slices.Sort(people)
	return people
}

// Whether two people have written in it, as far as this helper can tell. Facebook's own lines don't count. Facebook
// serves an ordinary conversation's messages when it is opened, so one not read yet is known by its list line or by
// the message Facebook names in it. An encrypted one has only what is kept here. Call with the lock held.
func (s *store) historyLocked(current *thread) directHistory {
	for _, held := range s.messages[current.key] {
		if !held.notice {
			return heldHistory
		}
	}
	if current.kind != table.ENCRYPTED_OVER_WA_ONE_TO_ONE && len(s.messages[current.key]) == 0 &&
		(current.snippet != "" || current.anchorID != "") {
		return likelyHistory
	}
	return noHistory
}

// The person New chat would open this conversation for, as the list names them; empty when it would open another, or
// when the helper has something to do first (startDirect). Call with the lock held.
func (s *store) directWithLocked(choices map[int64]directChoice, current *thread) string {
	for _, person := range s.directPeopleLocked(current) {
		choice, ok := choices[person]
		if _, listed := current.participants[person]; ok && listed && choice.thread == current && !choice.asks {
			return strconv.FormatInt(person, 10)
		}
	}
	return ""
}

// Opens the conversation already held with this person, if there is one and Facebook needn't be asked. Who it is with
// goes in its participants when Facebook left that out, or it would have no name.
//
// askedAt is 0 until Facebook has been asked to start one. After that, only a conversation Facebook already held counts:
// it can be written to, has history, and was last active before the asking. The helper's list goes back only so far, so
// an old archived conversation can be unknown to it until then. Call inside changeIdentity.
func (s *store) openDirect(person, askedAt int64) (viewChat, bool) {
	s.mu.Lock()
	defer s.mu.Unlock()
	choice, ok := s.directChoicesLocked(person)[person]
	if !ok || choice.asks {
		return viewChat{}, false
	}
	// A minute, since the two clocks differ and a conversation made just now is not an earlier one.
	if askedAt != 0 && (choice.standing != directOpen || choice.history == noHistory || choice.thread.lastActivity > askedAt-60_000) {
		return viewChat{}, false
	}
	current := choice.thread
	if _, listed := current.participants[person]; !listed {
		current.participants[person] = struct{}{}
		if s.self != 0 {
			current.participants[s.self] = struct{}{}
		}
	}
	current.unresolved = false
	logf("start direct existing chat=%s encrypted=%t standing=%s history=%d among=%d unnamed=%t asked=%t", tag(current.key),
		current.kind == table.ENCRYPTED_OVER_WA_ONE_TO_ONE, choice.standing, choice.history, choice.among, choice.unnamed != 0, askedAt != 0)
	return s.viewDirect(current), true
}

// Whether an encrypted conversation is held with the person whose address Facebook still hasn't named, and none at the
// address itself, so that writing there would start another.
func (s *store) directUnnamed(person int64) bool {
	s.mu.Lock()
	defer s.mu.Unlock()
	unnamed := s.directChoicesLocked(person)[person].unnamed
	return unnamed != 0 && unnamed != person
}

// Whether any conversation with this person is held, if only to be read.
func (s *store) holdsDirect(person int64) bool {
	s.mu.Lock()
	defer s.mu.Unlock()
	_, held := s.directChoicesLocked(person)[person]
	return held
}

// Facebook was asked and named nowhere to write to this person, with a conversation held that can be read. It isn't asked
// again until the helper restarts or Facebook names another address.
func (s *store) directUnanswered(person int64) {
	s.mu.Lock()
	defer s.mu.Unlock()
	s.unanswered[person] = true
}

// One conversation with who it is the direct conversation of. Call with the lock held.
func (s *store) viewDirect(current *thread) viewChat {
	chat := s.view(current)
	if !current.kind.IsOneToOne() {
		return chat
	}
	choices := map[int64]directChoice{}
	for _, person := range s.directPeopleLocked(current) {
		maps.Copy(choices, s.directChoicesLocked(person))
	}
	chat.DirectWith = s.directWithLocked(choices, current)
	return chat
}

// The folders of a conversation Facebook moved to encryption: its messages now travel on the encrypted connection, and
// the ordinary conversation stays as history.
func movedToEncryption(folder string) bool { return strings.HasPrefix(folder, "e2ee_cutover") }
