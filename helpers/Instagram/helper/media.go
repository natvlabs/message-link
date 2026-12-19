package main

import (
	"context"
	"crypto/rand"
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"errors"
	"net/http"
	"strings"
	"sync"
	"time"

	"go.mau.fi/mautrix-meta/pkg/messagix/httpclient"
)

// The helper downloads media itself, so the request carries the session's own cookies and headers, then hands it to
// the app in chunks the way the other two helpers do. The app never receives an Instagram url and never fetches one:
// it asks for an id, which is all it is given.
const mediaLimit = 25 << 20
const mediaChunk = 192 << 10

// The app asks for one chunk at a time and several pictures load at once, so holding only the newest download would
// make every picture fetch again for every chunk.
const mediaKeep = 6

// How long a finished download stays once nothing asks for it. The app reads one in chunks back to back, so a minute
// of quiet means it has what it wanted, and on the always-on server six of these could otherwise hold 150 MiB until
// later downloads happened to push them out.
const mediaIdle = 60 * time.Second

type mediaSource struct {
	url, message string
	video        bool
}

type mediaItem struct {
	source mediaSource
	proof  string
	id     string
	mime   string
	data   []byte
	// When it was last kept or read. Changed only under the store's lock.
	used time.Time
}

// What an id stands for. Ids are handed out by the helper and resolved only here, so a url cannot reach the app and
// the app cannot ask the helper to fetch an arbitrary address.
type mediaStore struct {
	mu    sync.Mutex
	urls  map[string]mediaSource
	items []*mediaItem
	// Whether a sweep of idle downloads is pending; and the clock they are aged by, nil but in tests.
	sweeping bool
	now      func() time.Time
}

func newMediaStore() *mediaStore { return &mediaStore{urls: map[string]mediaSource{}} }

// A stable, opaque name for a url. An attachment has an id of its own and keeps it, because it names the same picture
// across sessions and lets the app cache it; everything else is named by a digest of its address rather than by the
// address, which must not travel.
func mediaID(known, url string) string {
	if url == "" {
		return ""
	}
	if known != "" {
		return known
	}
	sum := sha256.Sum256([]byte(url))
	return hex.EncodeToString(sum[:16])
}

func (s *mediaStore) remember(known, url string) string {
	return s.record(known, mediaSource{url: url})
}

func (s *mediaStore) record(known string, source mediaSource) string {
	id := mediaID(known, source.url)
	if id == "" {
		return ""
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	// The newest address wins: Instagram's urls expire, and a conversation read again supplies fresh ones.
	s.urls[id] = source
	return id
}

func (s *mediaStore) address(id string) (string, bool) {
	s.mu.Lock()
	defer s.mu.Unlock()
	url, ok := s.urls[id]
	return url.url, ok
}

func (s *mediaStore) clock() time.Time {
	if s.now != nil {
		return s.now()
	}
	return time.Now()
}

// Call with the lock held.
func (s *mediaStore) dropIdle(now time.Time) {
	kept := s.items[:0]
	for _, item := range s.items {
		if now.Sub(item.used) < mediaIdle {
			kept = append(kept, item)
		}
	}
	clear(s.items[len(kept):]) // So the dropped buffers can be collected.
	s.items = kept
}

// A store nobody touches is never trimmed by a touch, so one sweep is pending while anything is held. Call with the
// lock held.
func (s *mediaStore) sweepLater() {
	if s.sweeping || len(s.items) == 0 {
		return
	}
	s.sweeping = true
	time.AfterFunc(mediaIdle, s.sweep)
}

func (s *mediaStore) sweep() {
	s.mu.Lock()
	defer s.mu.Unlock()
	s.sweeping = false
	s.dropIdle(s.clock())
	s.sweepLater()
}

// Newest first. An entry's id, mime and data never change once published.
func (s *mediaStore) cached(id string) *mediaItem {
	s.mu.Lock()
	defer s.mu.Unlock()
	now := s.clock()
	s.dropIdle(now)
	for index, item := range s.items {
		if item.id == id {
			if index > 0 {
				s.items = append(append([]*mediaItem{item}, s.items[:index]...), s.items[index+1:]...)
			}
			item.used = now
			return item
		}
	}
	return nil
}

func (s *mediaStore) keep(item *mediaItem) {
	s.mu.Lock()
	defer s.mu.Unlock()
	now := s.clock()
	s.dropIdle(now)
	item.used = now
	for index, old := range s.items {
		if old.id == item.id {
			s.items = append(s.items[:index], s.items[index+1:]...)
			break
		}
	}
	s.items = append([]*mediaItem{item}, s.items...)
	if len(s.items) > mediaKeep {
		clear(s.items[mediaKeep:])
		s.items = s.items[:mediaKeep]
	}
	s.sweepLater()
}

// Whether reading the conversation list again could give a failed picture a fresh address. Only avatars: the list
// names a person's picture and a group's, and nothing else — a message's pictures and previews are named only when
// that conversation is read, and search results only by a search. Forcing a list re-read for those paged the whole
// inbox again, about a dozen requests, for an answer it could never contain. Nor is a read that was abandoned or ran
// out of time evidence that an address expired, and one refused here would only be named the same again.
func listRefreshes(id string, err error) bool {
	if refusedMedia(err) || errors.Is(err, context.Canceled) || errors.Is(err, context.DeadlineExceeded) {
		return false
	}
	return strings.HasPrefix(id, "avatar:")
}

// A failed avatar makes the list stale unless it was read since the avatar was asked for: that read brought whatever
// newer address there is, and reading it again for each avatar that was already waiting would ask Instagram for more
// than one list.
func (s *chatStore) staleSince(asked time.Time) {
	s.mu.Lock()
	defer s.mu.Unlock()
	if !s.loadedAt.After(asked) {
		s.loadedAt = time.Time{}
	}
}

// What ends when the session does, and with it every download made for it. Called in the queue, as close is.
func (a *readOnlyAdapter) downloadLife() context.Context {
	a.mu.Lock()
	defer a.mu.Unlock()
	if a.downloads == nil {
		a.downloads, a.endDownloads = context.WithCancel(context.Background())
	}
	return a.downloads
}

// The chunk at an offset of a finished download.
func (s *mediaStore) chunk(m *mediaItem, offset int) (any, string) {
	if offset > len(m.data) {
		return nil, "invalid_params"
	}
	end := min(offset+mediaChunk, len(m.data))
	// A byte slice marshals as base64, matching what the app already expects from the other helpers.
	chunk := map[string]any{"total": len(m.data), "next": end, "mime": m.mime, "data": m.data[offset:end]}
	s.mu.Lock()
	current := s.urls[m.id]
	s.mu.Unlock()
	if current.video || m.source.video {
		chunk["videoProof"] = ""
		if current == m.source {
			chunk["videoProof"] = m.proof
		}
	}
	return chunk, ""
}

// Downloads through the session so the request looks like the one the account's own client would make.
type mediaClient interface {
	GetHTTP() *httpclient.HTTPClient
}

// A chunk of a picture already held is answered in its turn. Anything else is left as a download to run beside the queue,
// with all it needs of the session taken here.
func (a *readOnlyAdapter) mediaRead(_ context.Context, raw json.RawMessage) (any, string) {
	client, code := a.readClientFor()
	if code != "" {
		return nil, code
	}
	var p struct {
		ID     string `json:"id"`
		Offset int    `json:"offset"`
	}
	if json.Unmarshal(raw, &p) != nil || p.ID == "" || p.Offset < 0 {
		return nil, "invalid_params"
	}
	a.mu.Lock()
	if a.media == nil {
		a.media = newMediaStore()
	}
	store := a.media
	a.mu.Unlock()
	// An id this helper never handed out resolves to nothing. The app cannot name an address of its own.
	if _, known := store.address(p.ID); !known {
		return nil, "media_unavailable"
	}
	if held := store.cached(p.ID); held != nil {
		return store.chunk(held, p.Offset)
	}
	session, ok := client.(mediaClient)
	if !ok || session.GetHTTP() == nil {
		return nil, "unsupported"
	}
	signed, life, asked := signMedia(session.GetHTTP()), a.downloadLife(), time.Now()
	anonymous := a.anonymousMedia
	if anonymous == nil {
		anonymous = anonymousMedia
	}
	return download(func(ctx context.Context) (any, string) {
		ctx, stop := context.WithCancel(ctx)
		defer stop()
		defer context.AfterFunc(life, stop)()
		// The session ended while this one waited.
		if life.Err() != nil {
			return nil, "request_cancelled"
		}
		// The download before this one may have been of the same picture.
		if held := store.cached(p.ID); held != nil {
			return store.chunk(held, p.Offset)
		}
		store.mu.Lock()
		origin := store.urls[p.ID]
		store.mu.Unlock()
		source := origin.url
		if source == "" {
			return nil, "media_unavailable"
		}
		resp, body, unsigned, err := fetchMedia(ctx, signed, anonymous, source)
		failed := err != nil || resp == nil || resp.StatusCode != http.StatusOK || len(body) == 0
		// Only a Meta address is a request of Instagram's to count: anything else was refused or fetched elsewhere.
		if sessionMedia(source) {
			a.requests.note(ctx, &a.requests.media, failed)
		}
		if failed {
			// Given up on by the app or ended with the session, which says nothing about the picture.
			if errors.Is(ctx.Err(), context.Canceled) {
				return nil, "request_cancelled"
			}
			// Instagram's urls expire, so a stored one outlives its usefulness. A fresh address comes only from
			// reading again whatever named the picture, so that is made stale rather than the download retried here.
			if ctx.Err() == nil && listRefreshes(p.ID, err) {
				a.chats.staleSince(asked)
			}
			return nil, "media_unavailable"
		}
		held := &mediaItem{id: p.ID, mime: resp.Header.Get("Content-Type"), data: body}
		held.source = origin
		if origin.message != "" && !unsigned && strings.HasPrefix(held.mime, "video/") {
			held.proof = rand.Text()
		}
		store.keep(held)
		return store.chunk(held, p.Offset)
	}), ""
}
