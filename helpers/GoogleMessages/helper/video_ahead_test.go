package main

import (
	"context"
	"encoding/json"
	"io"
	"strings"
	"testing"
	"time"

	"go.mau.fi/mautrix-gmessages/pkg/libgm"
	"go.mau.fi/mautrix-gmessages/pkg/libgm/gmproto"
)

func arrivingVideo() *gmproto.Message {
	m := relearnMessage("chat", "message", "video")
	m.Type = 4
	m.Timestamp = time.Now().UnixMicro()
	m.MessageStatus = &gmproto.MessageStatus{Status: gmproto.MessageStatusType_INCOMING_COMPLETE}
	c := m.MessageInfo[0].GetMediaContent()
	c.Format = gmproto.MediaFormats_VIDEO_MP4
	c.DecryptionKey = make([]byte, 32)
	c.Size = 5
	return m
}

func offerVideo(a *adapter, m *gmproto.Message, old bool) string {
	var wire lockedBuffer
	a.out = &output{encoder: json.NewEncoder(&wire)}
	a.publishMessage(&libgm.WrappedMessage{Message: m, IsOld: old})
	fields := wire.Events()[0].Result.(map[string]any)["media"].([]any)[0].(map[string]any)
	offer, _ := fields["videoOffer"].(string)
	return offer
}

func askVideo(ctx context.Context, a *adapter, m *gmproto.Message, offer string, offset int) (any, string) {
	params, _ := json.Marshal(map[string]any{"id": relearnID(m), "offer": offer, "size": m.MessageInfo[0].GetMediaContent().GetSize(), "offset": offset})
	return a.callContext(ctx, request{Method: "ui.videoAhead", Params: params})
}

func TestVideoAheadRequiresLiveEvidence(t *testing.T) {
	calls := 0
	a := &adapter{client: &libgm.Client{}, fetchMedia: func(context.Context, string, []byte) (io.ReadCloser, error) {
		calls++
		return io.NopCloser(strings.NewReader("movie")), nil
	}}
	m := arrivingVideo()
	if offerVideo(a, m, true) != "" {
		t.Fatal("offered replay")
	}
	m.Type = 0
	if offerVideo(a, m, false) != "" {
		t.Fatal("offered uncertain media")
	}
	m.Type = 4
	offer := offerVideo(a, m, false)
	if offer == "" || calls != 0 {
		t.Fatal("expected a live offer without downloading")
	}
	if _, code := askVideo(context.Background(), a, m, "wrong", 0); code == "" || calls != 0 {
		t.Fatal("unverified start")
	}
	answer, code := askVideo(context.Background(), a, m, offer, 0)
	if code != "" || answer.(map[string]any)["videoProof"] != offer || calls != 1 {
		t.Fatal("missing original")
	}
}

func TestVideoAheadRefusals(t *testing.T) {
	for _, size := range []int64{-1, 0, 25*1024*1024 + 1} {
		m := arrivingVideo()
		m.MessageInfo[0].GetMediaContent().Size = size
		if offerVideo(&adapter{}, m, false) != "" {
			t.Fatal("offered invalid size")
		}
	}
	m := arrivingVideo()
	m.Timestamp = time.Now().Add(-time.Hour).UnixMicro()
	if offerVideo(&adapter{}, m, false) != "" {
		t.Fatal("offered old update")
	}
	m = arrivingVideo()
	m.MessageInfo[0].GetMediaContent().Size = 25 * 1024 * 1024
	if offerVideo(&adapter{}, m, false) == "" {
		t.Fatal("refused upper bound")
	}
	for _, body := range []string{"tiny", "longer"} {
		calls := 0
		a := &adapter{client: &libgm.Client{}, fetchMedia: func(context.Context, string, []byte) (io.ReadCloser, error) {
			calls++
			return io.NopCloser(strings.NewReader(body)), nil
		}}
		m = arrivingVideo()
		offer := offerVideo(a, m, false)
		for _, offset := range []int{0, 0, 1} {
			if _, code := askVideo(context.Background(), a, m, offer, offset); code == "" {
				t.Fatal("accepted mismatched size")
			}
		}
		if calls != 1 {
			t.Fatal("refetched with spent offer")
		}
	}
}

func TestVideoAheadStopsWithRequest(t *testing.T) {
	started, stopped := make(chan struct{}), make(chan struct{})
	a := &adapter{client: &libgm.Client{}, fetchMedia: func(ctx context.Context, _ string, _ []byte) (io.ReadCloser, error) {
		close(started)
		<-ctx.Done()
		close(stopped)
		return nil, ctx.Err()
	}}
	m := arrivingVideo()
	offer := offerVideo(a, m, false)
	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()
	done := make(chan string, 1)
	go func() { _, code := askVideo(ctx, a, m, offer, 0); done <- code }()
	select {
	case <-started:
	case <-time.After(time.Second):
		t.Fatal("no start")
	}
	cancel()
	select {
	case code := <-done:
		if code == "" {
			t.Fatal("download succeeded")
		}
	case <-time.After(time.Second):
		t.Fatal("download did not stop")
	}
	select {
	case <-stopped:
	default:
		t.Fatal("request left a job running")
	}
}

func TestVideoAheadReplacement(t *testing.T) {
	calls := 0
	a := &adapter{client: &libgm.Client{}, fetchMedia: func(context.Context, string, []byte) (io.ReadCloser, error) {
		calls++
		return io.NopCloser(strings.NewReader("movie")), nil
	}}
	m := arrivingVideo()
	offer := offerVideo(a, m, false)
	a.viewMessage(arrivingVideo())
	if _, code := askVideo(context.Background(), a, m, offer, 0); code == "" || calls != 0 {
		t.Fatal("started after replacement")
	}
	offer = offerVideo(a, m, false)
	if _, code := askVideo(context.Background(), a, m, offer, 0); code != "" {
		t.Fatal("eligible video refused")
	}
	a.viewMessage(arrivingVideo())
	if _, code := askVideo(context.Background(), a, m, offer, 1); code == "" || calls != 1 {
		t.Fatal("continued after replacement")
	}
}
