# Google sign-in renewal on Linux

Google rejected sessions copied from WebView2 after about two hours. With Chrome running on the Linux server,
the same limit did not appear. See the [Windows measurements](GOOGLE_MESSAGES_SESSION_AND_AVATARS.md) for
the cookie changes behind the two-hour clock.

## Tried and failed: a profile seeded from the client's sign-in

The server first kept a Chromium profile of its own, filled from the cookies of the client's WebView2 sign-in
(`ProfileKeepingGoogleAccount`, `ChromiumGoogleBrowser`). Only the original WebView2 profile could renew that sign-in.

## What works: the server's own Chrome

Official Chrome on the server, signed in by hand through the remote window. Google issued it no `__Secure-1PSIDTS`
(`sidts=none`), and accepted its sign-in past two hours (`sign_in check age_min=120 outcome=accepted`) and at seven days
(`connect starting sign_in_age_min=10264`, then `connect ok`).

## Startup with the server's own Chrome

A server log measured about 45 s between `browser recovery=starting cause=age` and `connect ok`, with
`recovery=unused reason=same`. This was the copied Windows session's 100-minute presumption applied to the server's own
Chrome, whose sign-in Google still accepted after 3.5 days. For Chrome alone the server skips that presumption; the
actual-refusal recovery, age clock, early renewal and Chrome's periodic cookie hand-over are unchanged. No wire change
was needed, and older clients work.

With the contract harness's Chrome fakes, an unchanged jar with a scaled 120 ms poll budget cost 123 ms on the old
blocking browser path; the age gate costs 0 ms and starts no browser. Production's poll budget is 50 s. These measure
the gate, not real phone connection latency. A four-day session and an actual refusal are covered separately.

## The sandbox

[Chrome's sandbox](../../docker/messages-server/README.md#chromes-sandbox) covers installation, preflight checks
and troubleshooting. The Unraid installer uses `chrome-seccomp.json` by default so Chrome can create user namespaces.
The Community Applications template uses `seccomp=unconfined`. Chrome's sandbox was verified on a live server.

A container that drops all capabilities and blocks user namespaces cannot start sandboxed Chrome. The image leaves
`MESSAGES_CHROMIUM_NO_SANDBOX` unset. Choosing `--no-chrome-sandbox` means a renderer escape could expose the
server account's keys volume. The browser permits sign-in pages from Facebook, Messenger and Instagram as well as Google.

Running Chrome as a separate user would have required `CAP_SETUID` and `CAP_SETGID` for the server account that
holds the secrets. The narrower seccomp rule avoided that. Another option was a sidecar reached over a Unix socket
on a shared volume.

To repeat the browser checks: build the solution, then from `tests/MessageLink.ContractTests`,
`dotnet bin/Debug/net10.0/MessageLink.ContractTests.dll --chromium-smoke "<chrome.exe>" --bridge node ChromiumSmoke/pipe-bridge.js`
on Windows, or `--chromium-smoke /usr/bin/chromium [--no-sandbox]` on Linux.
