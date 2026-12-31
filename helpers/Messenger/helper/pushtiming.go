package main

import (
	"crypto/sha256"
	"fmt"
	"sync/atomic"
	"time"
)

// Both streams belong to one account. Only an exact reference can join them.
// Neither a chat nor a timestamp identifies one particular message.
type pushSample struct {
	key      [32]byte
	received time.Time
	sentMs   int64 // zero on the push side
}

func pushSampleFor(id string, received time.Time, sentMs int64) pushSample {
	return pushSample{sha256.Sum256([]byte(id)), received, sentMs}
}

type pushPair struct {
	push, message time.Time
	sentMs        int64
}

const pushLimit = 2048
const pushWindow = time.Hour

type pushTiming struct {
	sinceMs                                      int64
	arrivals                                     chan pushSample
	dropped                                      atomic.Uint64
	pairs                                        map[[32]byte]pushPair
	messages, pushes, matched, earlier, rejected int
}

func (s *store) observePush(m *pushTiming, since time.Time) {
	s.mu.Lock()
	defer s.mu.Unlock()
	if m != nil {
		m.sinceMs = since.UnixMilli()
	}
	s.push = m
}

func newPushTiming() *pushTiming {
	return &pushTiming{arrivals: make(chan pushSample, 128), pairs: make(map[[32]byte]pushPair)}
}

func (m *pushTiming) expire(now time.Time) {
	for key, p := range m.pairs {
		if (!p.push.IsZero() && now.Sub(p.push) >= pushWindow) || (!p.message.IsZero() && now.Sub(p.message) >= pushWindow) {
			delete(m.pairs, key)
		}
	}
}

func (m *pushTiming) totals() string {
	return fmt.Sprintf("push timing messages=%d pushes=%d matched=%d earlier=%d rejected=%d dropped=%d", m.messages, m.pushes, m.matched, m.earlier, m.rejected, m.dropped.Load())
}

// Called only by the receiver loop. Keep matched pairs until expiry too, since the relay can redeliver.
func (m *pushTiming) record(sample pushSample) string {
	p, seen := m.pairs[sample.key]
	if !seen && len(m.pairs) >= pushLimit {
		m.dropped.Add(1)
		return ""
	}
	if sample.sentMs == 0 {
		if !p.push.IsZero() {
			return ""
		}
		p.push = sample.received
		m.pushes++
	} else {
		if !p.message.IsZero() {
			return ""
		}
		p.message, p.sentMs = sample.received, sample.sentMs
		m.messages++
	}
	m.pairs[sample.key] = p
	if p.push.IsZero() || p.message.IsZero() {
		return m.totals()
	}
	m.matched++
	lead := p.message.Sub(p.push)
	if lead > 0 {
		m.earlier++
	}
	return fmt.Sprintf("%s push_ms=%d message_ms=%d lead_ms=%d", m.totals(), p.push.UnixMilli()-p.sentMs, p.message.UnixMilli()-p.sentMs, lead.Milliseconds())
}
