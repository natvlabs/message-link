package main

import (
	"encoding/json"
	"slices"
	"testing"

	"go.mau.fi/mautrix-gmessages/pkg/libgm/gmproto"
)

func deleteCall(t *testing.T, a *adapter, params map[string]any) (any, string) {
	raw, _ := json.Marshal(params)
	return a.deleteMessage(shortCall(t), request{Method: "ui.deleteMessage", Params: raw})
}

// A helper just started, or one whose message map was cleared at 5000 entries, has drawn none of the messages the
// server still shows. Google's request names only the message, so an older one is deleted all the same.
func TestDeleteOfAMessageThisHelperHasNotDrawn(t *testing.T) {
	a, relay, _, _ := sendingAdapter(t, true)
	result, code := deleteCall(t, a, map[string]any{"chatId": "chat", "messageId": "older"})
	posts := relay.takePosts()
	if got := actionsOf(posts); !slices.Equal(got, []gmproto.ActionType{gmproto.ActionType_DELETE_MESSAGE}) {
		t.Fatalf("deleting a message not drawn asked the phone for %v (%q)", got, code)
	}
	var asked gmproto.DeleteMessageRequest
	posts[0].open(t, a.client, &asked)
	if answer, _ := result.(map[string]any); code != "" || answer["outcome"] != "accepted" || asked.GetMessageID() != "older" {
		t.Fatalf("deleting a message not drawn answered %v %q for %q", result, code, asked.GetMessageID())
	}
}

// What the phone cannot be asked for never reaches it, and a delete it does not answer is a failure, never a success.
func TestDeleteRefusalsAndSilence(t *testing.T) {
	a, relay, _, _ := sendingAdapter(t, false)
	if _, code := deleteCall(t, a, map[string]any{"chatId": "chat"}); code != "invalid_input" {
		t.Fatalf("a delete without a message answered %q", code)
	}
	if _, code := deleteCall(t, a, map[string]any{"messageId": "older", "everyone": true}); code != "delete_everyone_unsupported" {
		t.Fatalf("a delete for everyone answered %q", code)
	}
	if got := relay.take(); len(got) != 0 {
		t.Fatalf("a refused delete reached the phone: %v", got)
	}
	if result, code := deleteCall(t, a, map[string]any{"messageId": "older"}); code != "delete_failed" || result != nil {
		t.Fatalf("a delete the phone never answered came back %v %q", result, code)
	}
	if got := relay.take(); !slices.Equal(got, []gmproto.ActionType{gmproto.ActionType_DELETE_MESSAGE}) {
		t.Fatalf("a delete the phone never answered was asked as %v", got)
	}
}
