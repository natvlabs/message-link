package libgm

// Added to the pinned libgm (see third_party/mautrix-gmessages/NATIVE_MESSAGES_PATCH.md).

import (
	"context"
	"errors"
	"io"
	"net/http"
	"strings"
	"testing"
	"time"

	"github.com/rs/zerolog"
	"go.mau.fi/util/exhttp"
	"go.mau.fi/util/pblite"

	"go.mau.fi/mautrix-gmessages/pkg/libgm/gmproto"
)

// A relay that announces each post's request id and answers it only when told to, or when the request is cancelled.
type heldRelay struct {
	posted chan string
	answer chan struct{}
}

func (r *heldRelay) RoundTrip(req *http.Request) (*http.Response, error) {
	body, _ := io.ReadAll(req.Body)
	var message gmproto.OutgoingRPCMessage
	if err := pblite.Unmarshal(body, &message); err != nil {
		return nil, err
	}
	r.posted <- message.GetData().GetRequestID()
	select {
	case <-r.answer:
	case <-req.Context().Done():
		return nil, context.Cause(req.Context())
	}
	return &http.Response{
		StatusCode: http.StatusOK,
		Header:     http.Header{"Content-Type": {ContentTypePBLite}},
		Body:       io.NopCloser(strings.NewReader("[]")),
		Request:    req,
	}, nil
}

func (r *heldRelay) next(t *testing.T) string {
	t.Helper()
	select {
	case id := <-r.posted:
		return id
	case <-time.After(5 * time.Second):
		t.Fatal("no session registration was posted")
		return ""
	}
}

func (r *heldRelay) quiet(t *testing.T) {
	t.Helper()
	select {
	case <-r.posted:
		t.Fatal("a session registration was posted while an earlier one was unanswered")
	case <-time.After(50 * time.Millisecond):
	}
}

func heldRelayClient() (*Client, *heldRelay) {
	relay := &heldRelay{posted: make(chan string, 4), answer: make(chan struct{})}
	settings := exhttp.ClientSettings{TransportOverride: func(exhttp.ClientSettings) http.RoundTripper { return relay }}
	return NewClient(NewAuthData(), nil, zerolog.Nop(), settings), relay
}

func finished(t *testing.T, done <-chan error) error {
	t.Helper()
	select {
	case err := <-done:
		return err
	case <-time.After(5 * time.Second):
		t.Fatal("the registration never returned")
		return nil
	}
}

// The phone sends updates to the session registered last. Two registrations in flight at once can reach it in either
// order and leave it on a session this client has replaced, connected but hearing nothing.
func TestSessionRegistrationsReachTheRelayInOrder(t *testing.T) {
	client, relay := heldRelayClient()
	first, second := make(chan error, 1), make(chan error, 1)
	go func() { first <- client.SetActiveSession(t.Context()) }()
	old := relay.next(t)
	go func() { second <- client.SetActiveSession(t.Context()) }()
	relay.quiet(t)
	if client.CurrentSessionID() != old {
		t.Fatal("the session changed while its registration was unanswered")
	}

	relay.answer <- struct{}{}
	if err := finished(t, first); err != nil {
		t.Fatal(err)
	}
	current := relay.next(t)
	if current == old || current != client.CurrentSessionID() {
		t.Fatal("the last registration must carry the client's current session")
	}
	// Catching up after a gap registers the session in use again, and waits its turn too.
	client.requestUpdatesAfterGap(&client.Logger, "synthetic gap")
	relay.quiet(t)
	relay.answer <- struct{}{}
	if err := finished(t, second); err != nil {
		t.Fatal(err)
	}
	if relay.next(t) != current || client.CurrentSessionID() != current {
		t.Fatal("catching up after a gap must keep the session")
	}
	relay.answer <- struct{}{}
}

// A disconnect ends the registration in flight and the one waiting behind it, so neither reaches the relay afterwards.
func TestDisconnectEndsWaitingSessionRegistrations(t *testing.T) {
	client, relay := heldRelayClient()
	done := make(chan error, 2)
	go func() { done <- client.SetActiveSession(context.Background()) }()
	relay.next(t)
	go func() { done <- client.SetActiveSession(context.Background()) }()
	for deadline := time.Now().Add(5 * time.Second); client.sessionHandler.getUpdatesWaiters.Len() < 2; time.Sleep(time.Millisecond) {
		if time.Now().After(deadline) {
			t.Fatal("the second registration never started waiting")
		}
	}
	client.Disconnect()
	for range 2 {
		if err := finished(t, done); !errors.Is(err, ErrConnectionClosed) && !errors.Is(err, context.Canceled) {
			t.Fatalf("a disconnect must end a registration as closed, got %v", err)
		}
	}
	relay.quiet(t)
}
