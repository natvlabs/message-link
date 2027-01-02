package main

import (
	"context"

	"go.mau.fi/whatsmeow/proto/waArmadilloXMA"
)

// One write on its own, for tests that set a store up. The helper writes a message and what hangs on it together
// (keepArrival).

func (m *messageStore) rememberChecked(ctx context.Context, thread int64, id string, sender int64, body, replyTo string, at int64, channel ...bool) error {
	return m.rememberCheckedOn(ctx, m.db, thread, id, sender, body, replyTo, at, channel...)
}

func (m *messageStore) remember(ctx context.Context, thread int64, id string, sender int64, body, replyTo string, at int64, channel ...bool) {
	_ = m.rememberChecked(ctx, thread, id, sender, body, replyTo, at, channel...)
}

func (m *messageStore) rememberMedia(ctx context.Context, thread int64, messageID string, at int64, item *attachment, held *secureMedia) {
	m.rememberMediaOn(ctx, m.db, thread, messageID, at, item, held)
}

func (m *messageStore) rememberShare(ctx context.Context, messageID string, content *waArmadilloXMA.ExtendedContentMessage) {
	m.rememberShareOn(ctx, m.db, messageID, content, false)
}
