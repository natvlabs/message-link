module messagelink.local/googlemessages-helper

go 1.27.5

require (
	github.com/google/uuid v1.6.0
	github.com/rs/zerolog v1.35.1
	github.com/skip2/go-qrcode v0.0.0-20200617195104-da1b6568686e
	go.mau.fi/mautrix-gmessages v0.2611.1-0.20261214134003-58cb85221698
	go.mau.fi/util v0.11.2-0.20261208185107-21e4fb43c84a
	google.golang.org/protobuf v1.36.12
	messagelink.local/webfetch v0.0.0
)

require (
	github.com/mattn/go-colorable v0.1.14 // indirect
	github.com/mattn/go-isatty v0.0.20 // indirect
	golang.org/x/crypto v0.61.0 // indirect
	golang.org/x/exp v0.0.0-20261204235906-32bfc6760be1 // indirect
	golang.org/x/image v0.48.0 // indirect
	golang.org/x/net v0.65.0 // indirect
	golang.org/x/sys v0.51.0 // indirect
	golang.org/x/text v0.45.0 // indirect
)

replace go.mau.fi/mautrix-gmessages => ../../../third_party/mautrix-gmessages

// The helpers' shared web fetcher.
replace messagelink.local/webfetch => ../../webfetch
