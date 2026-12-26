module messagelink.local/googlevoice-helper

go 1.27.5

require (
	go.mau.fi/mautrix-gvoice v0.2612.1-0.20261223225718-a7ba598d36c4
	go.mau.fi/util v0.12.0
	google.golang.org/protobuf v1.36.12
	messagelink.local/hostpipe v0.0.0
)

require (
	github.com/google/uuid v1.6.0 // indirect
	github.com/mattn/go-colorable v0.1.14 // indirect
	github.com/mattn/go-isatty v0.0.20 // indirect
	github.com/rs/zerolog v1.35.1 // indirect
	golang.org/x/net v0.65.0 // indirect
	golang.org/x/sys v0.51.0 // indirect
	golang.org/x/text v0.45.0 // indirect
)

// What a helper may write to the app.
replace messagelink.local/hostpipe => ../../hostpipe
