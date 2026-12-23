package main

import (
	"context"
	"encoding/json"
	"net/http"
	"sync/atomic"
	"testing"

	"go.mau.fi/mautrix-meta/pkg/messagix"

	"messagelink.local/webfetch/linkpreview"
)

func TestLinkPreviewExpiredImageRefreshesOnceThenKeepsLink(t *testing.T) {
	var requests atomic.Int32
	a, events := previewAdapter(t, func(context.Context, string) (*linkpreview.Preview, error) {
		requests.Add(1)
		return fixturePreview(), nil
	})
	const link = "https://example.test/reel"
	a.chats.addEncrypted(7, "synthetic-expiring", 4, link, "", 1700)
	a.loadLinkPreviews(7, []string{"synthetic-expiring"}, false)
	awaitPreviewSignal(t, events.changed)
	first := a.chats.history(7, 0)[0].Media[0].ID
	a.client = &messagix.Client{}
	previous := previews
	t.Cleanup(func() { previews = previous })
	previews = linkpreview.New(previewTestTransport(func(req *http.Request) (*http.Response, error) {
		if req.URL.String() != "https://example.test/cover.jpg" {
			t.Fatal("unexpected image address")
		}
		return previewTestResponse(req, http.StatusForbidden, "text/plain", "expired"), nil
	}))
	read := func(prefetch bool) {
		fields := map[string]any{"id": first}
		if prefetch {
			fields["prefetch"] = true
		}
		params, _ := json.Marshal(fields)
		if _, status := a.mediaRead(context.Background(), request{Params: params}); status != "media_unavailable" {
			t.Fatalf("expired picture returned %q", status)
		}
	}
	read(true)
	if row := a.chats.history(7, 0)[0]; len(row.Media) != 1 || row.Media[0].ID != first || row.Text != link ||
		len(events.changed) != 0 || requests.Load() != 1 {
		t.Fatal("prefetch changed the message or revisited the page")
	}
	read(false)
	awaitPreviewSignal(t, events.changed) // Removed stale picture.
	awaitPreviewSignal(t, events.changed) // Refreshed page supplied another picture.
	if requests.Load() != 2 {
		t.Fatal("an expired image must trigger one metadata refresh")
	}
	a.retryLinkPreview(first)
	awaitPreviewSignal(t, events.changed)
	a.loadLinkPreviews(7, []string{"synthetic-expiring"}, false)
	a.stop()
	a.previewJobs.wg.Wait()
	page := a.chats.history(7, 0)
	if requests.Load() != 2 || len(page) != 1 || page[0].Text != link || len(page[0].Media) != 0 {
		t.Fatal("repeated image failure must cool down and retain the original link without another fetch loop")
	}
}
