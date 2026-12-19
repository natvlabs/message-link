package main

import (
	"context"
	"crypto/rand"
	"encoding/json"
	"errors"
	"io"
	"time"

	"go.mau.fi/mautrix-gmessages/pkg/libgm/gmproto"
)

// A live update can also be a reaction to a much older message. Never turn one
// into a download of history. The offer travels only on the live event.
func (a *adapter) offerVideos(m *gmproto.Message, media []viewMedia) {
	age := time.Since(time.UnixMicro(m.GetTimestamp()))
	if len(media) == 0 || age < -15*time.Minute || age > 15*time.Minute {
		return
	}
	a.mediaMu.Lock()
	defer a.mediaMu.Unlock()
	if a.messageRefs[m.GetMessageID()] != m {
		return
	}
	for i, ref := range media {
		if !eligibleVideo(m, a.mediaRefs[ref.ID], ref.ID, ref.Size) {
			continue
		}
		if a.videoOffers == nil {
			a.videoOffers = make(map[string]string)
		}
		media[i].VideoOffer = rand.Text()
		a.videoOffers[ref.ID] = media[i].VideoOffer
	}
}

func eligibleVideo(m *gmproto.Message, c *gmproto.MediaContent, id string, size int64) bool {
	return size > 0 && size <= 25*1024*1024 && size == c.GetSize() && ordinaryVideo(m, c, id)
}

// Unlike a foreground read, one offer may start at most one job. The first
// call owns its network request through cancellation. Later chunks can only
// read that job, never start another if it failed or was evicted.
func (a *adapter) videoAhead(ctx context.Context, r request) (any, string) {
	var p struct {
		ID, Offer string
		Size      int64
		Offset    int
	}
	if a.client == nil || json.Unmarshal(r.Params, &p) != nil || p.Offset < 0 || p.Offer == "" {
		return nil, "invalid_input"
	}
	a.mediaMu.Lock()
	c := a.mediaRefs[p.ID]
	target := a.fullSizeTargets[p.ID]
	m := a.messageRefs[target.messageID]
	valid := eligibleVideo(m, c, p.ID, p.Size)
	if p.Offset == 0 {
		valid = valid && a.videoOffers[p.ID] == p.Offer
		if valid {
			delete(a.videoOffers, p.ID)
		}
	}
	a.mediaMu.Unlock()
	if !valid {
		return nil, "media_unavailable"
	}

	a.downloads.Lock()
	job := a.mediaJobs[p.ID]
	if p.Offset == 0 && job == nil && a.mediaSizes[p.ID] <= int(p.Size) {
		job = a.mediaJobKind(p.ID, false, p.Size, true, func() ([]byte, error) {
			a.mediaMu.Lock()
			current := a.mediaRefs[p.ID] == c && a.messageRefs[target.messageID] == m && eligibleVideo(m, c, p.ID, p.Size)
			a.mediaMu.Unlock()
			if ctx.Err() != nil || !current {
				return nil, errors.New("video changed")
			}
			stream, err := a.downloadMedia(ctx, c.GetMediaID(), c.GetDecryptionKey())
			if err != nil {
				return nil, err
			}
			defer stream.Close()
			data, err := io.ReadAll(io.LimitReader(stream, p.Size+1))
			if err != nil || int64(len(data)) != p.Size || ctx.Err() != nil {
				return nil, errors.New("video incomplete")
			}
			return data, nil
		})
		if job != nil {
			job.original = c
			job.videoProof = p.Offer
		}
	}
	a.downloads.Unlock()
	if job == nil || job.original != c || job.videoProof != p.Offer {
		return nil, "media_unavailable"
	}
	<-job.done
	a.mediaMu.Lock()
	defer a.mediaMu.Unlock()
	a.downloads.Lock()
	defer a.downloads.Unlock()
	if ctx.Err() != nil || a.mediaJobs[p.ID] != job || a.mediaRefs[p.ID] != c || a.messageRefs[target.messageID] != m || !eligibleVideo(m, c, p.ID, p.Size) {
		return nil, "media_unavailable"
	}
	answer, code := a.serveMediaJob(job, p.Offset, time.Now())
	if chunk, ok := answer.(map[string]any); ok {
		chunk["videoProof"] = job.videoProof
	}
	return answer, code
}
