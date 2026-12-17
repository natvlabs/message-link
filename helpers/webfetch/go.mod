module messagelink.local/webfetch

go 1.27.5

// The oldest versions this builds with. Each helper picks its own, the same or newer, and its go.mod is the one kept up
// to date.
require (
	golang.org/x/image v0.48.0
	golang.org/x/net v0.64.0
)
