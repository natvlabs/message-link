package main

import (
	"fmt"
	"strings"
	"testing"

	"github.com/rs/zerolog"
	"go.mau.fi/mautrix-meta/pkg/messagix"
	"go.mau.fi/mautrix-meta/pkg/messagix/httpclient"
	"go.mau.fi/mautrix-meta/pkg/messagix/socket"
	"go.mau.fi/mautrix-meta/pkg/messagix/types"
)

func TestOpenIgnitionLogOnlyReportsFiveAnswers(t *testing.T) {
	read := captureHelperLog(t)
	client := &messagix.Client{Platform: types.Facebook, Logger: zerolog.Nop()}
	parser := httpclient.NewModuleParser(client, nil, httpclient.NewConfigs(client))
	if err := parser.SSJSHandle([]byte(`[
		["cr:1",[],{"__rc":["WmiMessengerOpenIgnition"]},0],
		["WmiIgnitionDeviceID",[],{"openDeviceID":"private-device\nsecond line"},1],
		["ServerAppID",[],{"app_id":"private-app"},2]
	]`)); err != nil {
		t.Fatal(err)
	}
	logOpenIgnition(*parser.OpenIgnition)
	_, line, _ := strings.Cut(read(), " ")
	if line != "open ignition open_write=no start=no ignition=yes device_id=yes app_id=yes\n" {
		t.Fatalf("unexpected diagnostic %q", line)
	}
}

func TestOpenIgnitionSupplementalFlagsAreDiagnosticOnly(t *testing.T) {
	for _, flag := range []string{"30559", "30561"} {
		page := fmt.Sprintf(`{"__bbox":{"require":[["HasteSupportData","handle",[],[{},{"gkxData":{"%s":{"result":true}}}]]]}}`, flag)
		for _, platform := range []types.Platform{types.Messenger, types.Instagram, types.MessengerLiteIOS, types.FacebookTor} {
			client := &messagix.Client{Platform: platform, Logger: zerolog.Nop()}
			configs := httpclient.NewConfigs(client)
			parser := httpclient.NewModuleParser(client, nil, configs)
			if err := parser.SSJSHandle([]byte(page)); err != nil {
				t.Fatal(err)
			}
			if configs.MessengerOpenWrite {
				t.Fatalf("%s flag %s enabled open write", platform, flag)
			}
			if platform == types.Messenger {
				if *parser.OpenIgnition != (httpclient.OpenIgnitionInputs{OpenWrite: true}) {
					t.Errorf("flag %s: %+v", flag, parser.OpenIgnition)
				}
			} else if parser.OpenIgnition != nil {
				t.Errorf("unexpected diagnostic on %s", platform)
			}
		}
	}
}

func TestOpenIgnitionIgnoresMalformedOrMissingInputs(t *testing.T) {
	const page = `{"__bbox":{
		"require":[["HasteSupportData","handle",[],[{"gkxData":{"30559":{"result":"true"},"30561":{"result":false}}}]]],
		"define":[
			["cr:1",[],{"__rc":{"0":"WmiMessengerOpenIgnitionStart"}},0],
			["cr:2",[],{"__rc":["Other","WmiMessengerOpenIgnition"]},1],
			["other",[],{"__rc":["WmiMessengerOpenIgnition"]},1],
			["cr:3",[],{"__rc":["WmiMessengerOpenIgnition"]}],
			["WmiIgnitionDeviceID",[],{"openDeviceID":42},1],
			["ServerAppID",[],{"app_id":""},2],
			["WmiIgnitionDeviceID",[],{"openDeviceID":"ignored"},0],
			["ServerAppID",[],{"app_id":"ignored"},-1]
		]}}`
	client := &messagix.Client{Platform: types.Facebook, Logger: zerolog.Nop()}
	parser := httpclient.NewModuleParser(client, nil, httpclient.NewConfigs(client))
	if err := parser.SSJSHandle([]byte(page)); err != nil {
		t.Fatal(err)
	}
	if *parser.OpenIgnition != (httpclient.OpenIgnitionInputs{}) {
		t.Fatalf("invalid inputs counted: %+v", parser.OpenIgnition)
	}
}

func TestOpenIgnitionInputsArePerWebPage(t *testing.T) {
	const page = `{"__bbox":{
		"require":[["HasteSupportData","handle",[],[{"qexData":{"2933":{"r":true}}}]]],
		"define":[
			["cr:1",[],{"__rc":["WmiMessengerOpenIgnitionStart"]},0],
			["cr:2",[],{"__rc":["WmiMessengerOpenIgnition"]},0],
			["WmiIgnitionDeviceID",[],{"openDeviceID":"fake-device"},1],
			["ServerAppID",[],{"app_id":"fake-app"},2]
		]}}`
	client := &messagix.Client{Platform: types.Facebook, Logger: zerolog.Nop()}
	configs := httpclient.NewConfigs(client)
	parser := httpclient.NewModuleParser(client, nil, configs)
	if err := parser.SSJSHandle([]byte(page)); err != nil {
		t.Fatal(err)
	}
	want := httpclient.OpenIgnitionInputs{OpenWrite: true, Start: true, Ignition: true, DeviceID: true, AppID: true}
	if !configs.MessengerOpenWrite || *parser.OpenIgnition != want {
		t.Fatalf("open write %v, inputs %+v", configs.MessengerOpenWrite, parser.OpenIgnition)
	}
	// LoadMessagesPage creates a new parser for each page but reuses configs.
	next := httpclient.NewModuleParser(client, nil, configs)
	if err := next.SSJSHandle([]byte(`[]`)); err != nil {
		t.Fatal(err)
	}
	if *next.OpenIgnition != (httpclient.OpenIgnitionInputs{}) {
		t.Fatalf("previous page carried over: %+v", next.OpenIgnition)
	}
	// Without cookies the next load must fail before any request.
	client.OpenIgnition = parser.OpenIgnition
	if _, _, err := client.LoadMessagesPage(t.Context()); err == nil || client.OpenIgnition != nil {
		t.Fatal("failed load left previous inputs available")
	}
}

// Upstream's first list request reuses the ordinary list's position for the encrypted one (mautrix/meta#825).
func TestLoginSaysWhetherTheEncryptedListHasItsOwnPosition(t *testing.T) {
	started := socket.KeyStoreData{ParentThreadKey: -1, MinLastActivityTimestampMs: endOfTime}
	moved := started
	moved.MinThreadKey, moved.MinLastActivityTimestampMs = 987654, 1234567
	for want, position := range map[string]*socket.KeyStoreData{"no": &started, "yes": &moved} {
		read := captureHelperLog(t)
		logEncryptedListPosition(position)
		if _, line, _ := strings.Cut(read(), " "); line != "login encrypted list own_position="+want+"\n" {
			t.Errorf("unexpected diagnostic %q", line)
		}
	}
	read := captureHelperLog(t)
	logEncryptedListPosition(nil)
	if _, line, _ := strings.Cut(read(), " "); line != "login encrypted list own_position=no\n" {
		t.Errorf("unexpected diagnostic %q", line)
	}
}
