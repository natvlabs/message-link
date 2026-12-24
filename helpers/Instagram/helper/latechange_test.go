package main

import (
	"slices"
	"strconv"
	"testing"
	"testing/synctest"
	"time"
)

const uploadPath = "/ajax/mercury/upload.php"

// A change that waited behind two slow reads and still started in time. The request that makes it is let finish for as
// long as the app waits, because cutting it off would leave nobody knowing whether it was made. An upload before it is
// not: it is tried again when it fails, and the extra time must buy no further try. A file whose upload ran out of time
// was never sent, and is answered so. Whatever happens, the answer comes while the app still waits.
func TestAChangeStartedLateIsLetFinish(t *testing.T) {
	const read, text, media = "IGDThreadDetailQuery", "IGDirectTextSendMutation", "IGDirectMediaSendMutation"
	const group, title = "useCreateOpenGroupThreadOffMsysMutation", "IGDEditThreadNameDialogOffMsysMutation"
	const taken, unreadable = `{"payload":{"metadata":[{"image_id":42}]}}`, `not an answer`
	const photo = `"method":"ui.sendMedia","params":{"chatId":"direct","name":"a.png","mime":"image/png"}}`
	const second = time.Second
	for _, late := range []struct {
		name, change, upload string
		starts               time.Duration // when the reads ahead are done, counted from when every call arrived
		takes                map[string]time.Duration
		asked                []string
		answer               string
		at                   time.Duration
	}{
		{"a message", `"method":"ui.sendText","params":{"chatId":"direct","text":"hello"}}`, "", 104 * second,
			map[string]time.Duration{text: 20 * second}, []string{text}, "", 124 * second},
		{"a message never answered", `"method":"ui.sendText","params":{"chatId":"direct","text":"hello"}}`, "", 104 * second,
			map[string]time.Duration{text: time.Hour}, []string{text}, "request_timeout", 130 * second},
		{"a photo", photo, taken, 104 * second,
			map[string]time.Duration{uploadPath: 4 * second, media: 19 * second}, []string{uploadPath, media}, "", 127 * second},
		{"a photo slow to upload", photo, taken, 104 * second,
			map[string]time.Duration{uploadPath: 30 * second}, []string{uploadPath}, "request_cancelled", 120 * second},
		{"a photo whose uploads fail", photo, unreadable, 95 * second,
			nil, slices.Repeat([]string{uploadPath}, 4), "request_cancelled", 125 * second},
		{"a group and its name", `"method":"ui.createGroup","params":{"personIds":["456","789"],"title":"Hikers"}}`, "", 104 * second,
			map[string]time.Duration{group: 18 * second, title: second}, []string{group, title}, "", 123 * second},
	} {
		t.Run(late.name, func(t *testing.T) {
			synctest.Test(t, func(t *testing.T) {
				h := startBusyHelper(t, true)
				defer func() {
					h.in.Close()
					<-h.served
				}()
				h.wire.takes, h.wire.upload = map[string]time.Duration{read: late.starts / 2}, late.upload
				for name, takes := range late.takes {
					h.wire.takes[name] = takes
				}
				if late.upload != "" {
					h.send(`{"id":9,"method":"ui.mediaStage","params":{"offset":0,"data":"AAEC"}}`)
					if reply := h.answer(); reply.ID != 9 || reply.Error != "" {
						t.Fatalf("the file was not staged: %+v", reply)
					}
				}
				for id := 1; id <= 2; id++ {
					h.send(`{"id":` + strconv.Itoa(id) + `,"method":"ui.messages","params":{"chatId":"direct"}}`)
				}
				h.send(`{"id":3,` + late.change)
				for id := 1; id <= 2; id++ {
					if reply := h.answer(); reply.ID != id || reply.Error != "" {
						t.Fatalf("a read ahead was answered %+v", reply)
					}
				}
				reply := h.answer()
				took := time.Since(h.wire.begun)
				if reply.ID != 3 || reply.Error != late.answer || took != late.at {
					t.Errorf("the change was answered %+v after %v, not %q after %v", reply, took, late.answer, late.at)
				}
				if took >= appPatience {
					t.Errorf("the change was answered after %v, when the app had ended the helper", took)
				}
				h.quiet()
				h.wantAsked(append([]string{read, read}, late.asked...)...)
			})
		})
	}
}
