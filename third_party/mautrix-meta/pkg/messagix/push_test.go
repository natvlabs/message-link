package messagix

import (
	"bytes"
	"io"
	"net/http"
	"strings"
	"testing"

	"github.com/rs/zerolog"
	"go.mau.fi/mautrix-meta/pkg/messagix/cookies"
	"go.mau.fi/mautrix-meta/pkg/messagix/types"
)

func TestPushRegistrationDoesNotReplayOrLogResponses(t *testing.T) {
	for _, status := range []int{307, 200, 503} {
		var log bytes.Buffer
		client := NewClient(&cookies.Cookies{Platform: types.Facebook}, zerolog.New(&log), &Config{})
		calls := 0
		client.http.SetTransportOverride(roundTrip(func(r *http.Request) (*http.Response, error) {
			calls++
			return &http.Response{StatusCode: status, Header: http.Header{"Location": {"https://example.invalid/"}}, Body: io.NopCloser(strings.NewReader("private-response"))}, nil
		}))
		if client.Facebook.RegisterPushNotifications(t.Context(), "https://example.invalid/private", PushKeys{}) == nil || calls != 1 || log.Len() != 0 {
			t.Fatalf("status %d, calls %d, log bytes %d", status, calls, log.Len())
		}
	}
}
