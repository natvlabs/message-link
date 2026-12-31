package main

import (
	"testing"
	"time"

	"go.mau.fi/mautrix-meta/pkg/messagix/table"
)

func TestPushTimingOnlyNewIncomingOrdinaryRowsDuringObservation(t *testing.T) {
	s := newStore()
	s.setSelf(9)
	s.get(7).kind = table.GROUP_THREAD
	s.get(8).kind = table.ENCRYPTED_OVER_WA_GROUP
	now := time.Now()
	m := newPushTiming()
	s.observePush(m, now.Add(-time.Minute))
	tbl := &table.LSTable{LSUpsertMessage: []*table.LSUpsertMessage{
		{ThreadKey: 7, SenderId: 1, MessageId: "incoming", TimestampMs: now.UnixMilli()},
		{ThreadKey: 7, SenderId: 9, MessageId: "self", TimestampMs: now.UnixMilli()},
		{ThreadKey: 7, SenderId: 1, MessageId: "history", TimestampMs: now.Add(-time.Hour).UnixMilli()},
		{ThreadKey: 7, SenderId: 1, MessageId: "notice", IsAdminMessage: true, TimestampMs: now.UnixMilli()},
		{ThreadKey: 8, SenderId: 1, MessageId: "secure", TimestampMs: now.UnixMilli()},
	}}
	s.apply(tbl)
	s.apply(tbl)
	s.observePush(nil, time.Time{})
	s.apply(&table.LSTable{LSInsertMessage: []*table.LSInsertMessage{{ThreadKey: 7, SenderId: 1, MessageId: "later", TimestampMs: now.UnixMilli()}}})
	if len(m.arrivals) != 1 || (<-m.arrivals).key != pushSampleFor("incoming", now, 0).key {
		t.Fatal("wrong coverage denominator")
	}
}

func TestPushTimingBounded(t *testing.T) {
	m := newPushTiming()
	now := time.Now()
	for i := range pushLimit + 1 {
		m.record(pushSampleFor(string(rune(i)), now, 0))
	}
	if len(m.pairs) != pushLimit || m.dropped.Load() != 1 {
		t.Fatal("missing capacity limit")
	}
	m.expire(now.Add(pushWindow))
	if len(m.pairs) != 0 {
		t.Fatal("reference outlived comparison window")
	}
}

func TestPushTimingMatchesExactMessagesInEitherOrderOnce(t *testing.T) {
	now := time.Now()
	m := newPushTiming()
	sample := func(id string, push bool, seconds int) string {
		sent := now.UnixMilli()
		if push {
			sent = 0
		}
		return m.record(pushSampleFor(id, now.Add(time.Duration(seconds)*time.Second), sent))
	}
	sample("first", true, 1)
	sample("second", false, 2)
	sample("first", true, 3)
	if got := sample("first", false, 5); got != "push timing messages=2 pushes=1 matched=1 earlier=1 rejected=0 dropped=0 push_ms=1000 message_ms=5000 lead_ms=4000" {
		t.Fatal(got)
	}
	if got := sample("second", true, 6); got != "push timing messages=2 pushes=2 matched=2 earlier=1 rejected=0 dropped=0 push_ms=6000 message_ms=2000 lead_ms=-4000" {
		t.Fatal(got)
	}
	if sample("second", true, 7) != "" || sample("first", false, 8) != "" {
		t.Fatal("duplicate counted")
	}
}
