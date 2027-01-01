# Pinned Messenger library source

This is the source of `go.mau.fi/mautrix-meta v0.2612.1-0.20261223023547-fcd011b4fe66` (upstream `main` at fcd011b,
2026-12-22), exported from the upstream repository. It remains AGPL-3.0; upstream `LICENSE` and `LICENSE.exceptions`
are retained, and `go.mod` and `go.sum` are upstream's own except that they ask for the brotli and compress releases that fix
GO-2026-6888 and GO-2026-6865, which the helpers build with. The helpers' `go.mod` files replace that module with this
directory so fresh clones build the same patched source.

## Local changes

Limited to `pkg/messagix/syncManager.go`, `pkg/messagix/client.go`, `pkg/messagix/socket.go`,
`pkg/messagix/mailboxresnapshot.go`, `pkg/messagix/facebook.go`, `pkg/messagix/push_test.go`, `pkg/messagix/sync_concurrency_test.go`,
`pkg/messagix/mailboxresnapshot_test.go`, `pkg/messagix/openignition.go`, `pkg/messagix/openignitiondelta.go`,
`pkg/messagix/openignition_test.go`, `pkg/messagix/dgw/socket.go`, `pkg/messagix/httpclient/http.go`, `pkg/messagix/httpclient/js_module_parser.go`,
`pkg/messagix/httpclient/modules.go`, `pkg/instameow/client.go`,
`pkg/instameow/graphql.go` and `pkg/instameow/streamcontroller.go`:

- On Facebook and Messenger web, `LoadMessagesPage` reports the five Open Ignition inputs checked by
  mautrix/meta#859 at `298175d15daf` as booleans. The parser counts `cr:` references even with a zero config ID
  and checks for nonempty device and app ID strings. Web flags 30559 and 30561 count only for this report and the
  stream below. They do not change `MessengerOpenWrite`. The Messenger helper's `openignition_test.go` checks the
  parser and log output offline.
- With `Config.OpenStream` set and all five inputs present, `openignition.go` keeps one more dgw socket subscribed to
  database 237 and reports what it brings as `OpenStreamUpdateEvent`. Only the Messenger helper sets it. The payload
  shapes, subscription fields and document ID come from mautrix/meta#859 at `298175d15daf`. The rest is this copy's own:
  - `ModuleParser.OpenTarget` holds the page's device ID, app ID, region and open mailbox position. They stay out of
    `Configs` and state dumps, are never logged or saved, and are replaced by each page load. The position is read from
    the page's `FBMessengerOpenMailboxQuery` preload, with no request of its own.
  - The stream has its own cursor, request numbers and worker. It starts only after database 1 is subscribed. A second
    `Connect` waits for the earlier worker to end.
  - `openignitiondelta.go` passes on plain text, read receipts and removals. #859 maps attachments without their viewing
    limits, so attachments and anything that hints at expiry are left to database 1.
  - A new inbox message that isn't plain text is named in `OpenStreamUpdateEvent.Unshown` by conversation, sender, id
    and time only, so the helper can read its page. Notices and anything with a sign of expiry or a viewing limit at any
    depth aren't. That Facebook names photos here is unconfirmed live. `Skips` lists everything left out by an
    allowlisted kind and a fixed reason.
  - A gap, a refused session or repeated failures ask the existing mailbox snapshot scheduler for one read at its usual
    pace (`oweMailboxResnapshot`). A read owed while database 1 is down, or one that fails, is kept for the reconnect.
  - `dgw.SocketOptions.Strict` ends the socket on a deauth frame or anything unreadable, and `RegionHint` adds one
    query field. Every other socket leaves both unset and behaves as before.
  - Unlike #859, the stream never moves ahead to the inbox position after a gap or renews after 12 quiet hours.
    A snapshot can omit removals or receipts. If Meta requires a new position, the helper asks for an inbox read
    and uses the main connection alone until the next login.
  - This patch omits #859's HTTP, cookie and login changes and its attachment, edit, reaction and thread decoding.
  `openignition_test.go` checks this offline with in-memory sockets. Drop it for upstream's version once #859 lands
  and covers the same limits.
- Facebook web push registration makes one request without redirects and never logs the response. A lost reply
  leaves the subscription uncertain. Its request number can overlap ordinary traffic, so the counter is atomic.
- `httpclient.SendOnce(ctx)` makes `makeRequest` give up after its first attempt. Upstream otherwise re-posts a request
  up to five times after a lost answer or a 5xx, which for a send or a group creation can act twice. The Instagram
  helper marks every call that changes the account with it (sends, media, first message, group creation and naming,
  reactions, edits, unsends, read markers); reads keep upstream's retries. The same mark also stops upstream's one
  retry through a new proxy after a 429 (neither helper sets a proxy, so that retry never runs here anyway). instameow's
  one reload-and-retry after "please reload page" (`instameow/graphql.go`) is left as it is: that answer is Instagram
  refusing the request before acting on it, so the retry cannot act twice. The Instagram helper's `sendonce_test.go`
  proves both on the real client, offline; its control fails if upstream's first retry no longer comes within the
  test's 4 s budget.
- Cursor metadata and thread ranges use a library-owned mutex. Internal sync workers and callers use the same lock.
  Upstream's own thread-range generation counter (`threadRangeLock`) is separate and never takes this one.
- Network sync workers receive owned metadata snapshots, including an owned cursor string. Locks do not span network
  requests or event callbacks, which deliver the answers those requests await.
- Thread-range getters and state dumps return owned snapshots. Received transaction cursors do not alias table fields,
  including the resync after a sync reset on the live connection (`handleLiveSyncResets`). `ResyncDatabase` (upstream
  #764) takes its resubscribe cursor through `databaseSnapshot`; upstream copies the store entry without the lock.
- A mailbox snapshot's rows are passed on once Meta has answered the database 1 resubscribe, on the frame handler and so
  before any later live update. Upstream passes them on first, and a history request made in answer to them can then
  lose its page. If the resubscribe fails on a live connection, the rows are still passed on. If the connection
  ends first, they are left unrecorded for the snapshot after the reconnect. This is the ordering part of upstream's
  open mautrix/meta#872. Take upstream's version instead once it lands. `mailboxresnapshot_test.go` proves the order offline.
- A mailbox snapshot also passes on read receipts that moved since the last one. Upstream passes on only the threads whose
  last activity moved, which reading doesn't do. A snapshot with nothing but receipts brings no other rows and still
  expects the resubscribe's echo, so it causes no further snapshot. Drop this once upstream reads receipts live (its open
  mautrix/meta#859) or passes them on itself.
- A genuine follow-up can start at the same cursor as a resubscribe echo. After a snapshot with changed chats,
  ignore only the first bump within five seconds when the cursor matches and both sequence numbers repeat the
  snapshot's positive sequence. Keep the existing quiet-snapshot guard. Echo frequency, ordering and sequence
  values after changed snapshots are unverified live on this pin. Tests use synthetic frames. For live open-write
  bumps, pass a `MailboxChangeEvent` to the helper even if an inbox read is already
  queued. Skip the event during a snapshot or rate-limit backoff. The reconnect catch-up and inbox timers are unchanged.
- `Client.MailboxRead` tells the helper whether a mailbox snapshot or its resubscribe is running, as a channel closed
  when it ends, and whether snapshots are in rate-limit backoff. `MailboxReadEvent` reports each finished snapshot in
  counts and `MailboxEchoEvent` each bump ignored as an echo. None of them changes when a snapshot runs.
- Synthetic regressions cover snapshot ownership and overlapping cursor/range updates, readers and JSON state snapshots.
- Two upstream page reloads are left out, because each is an Instagram read nobody asked for, outside the owner's read
  budget:
  - `checkAccountNotice` (upstream `0b3104d`, #476): after a "content unavailable" answer (1357031) upstream reloads the
    inbox page to look for an account notice. Here the answer is returned as the error it is.
  - upstream `90e5fa1` (#596): when the typing stream fails and the inbox page carried no logged-in viewer, upstream
    reloads the page. Here the typing stream only backs off.
- Upstream `5efdbf5` (#692) is left out of `loadIndex` and `ReloadIndex`. It makes an inbox page without the signed-in
  viewer an error, for the bridge's own reconnect loop, which the helpers do not run. Here it would skip the
  conversation list request that reports an account check, so a checked account read as signed out, and it would
  allow the next reload after a minute instead of 15. Such a page loads as before; the Instagram helper answers a
  sign-in that met one, with no account check, as `connection_failed`, which the app retries within its own limits.

## Syncing

2026-12-23, from 3fd0a30 to fcd011b. Three files conflicted, each beside a local change: `graphql.go` (no account
notice reload), `http.go` (`SendOnce`) and `syncManager.go` (`databaseSnapshot`). The local changes are the same as
before, and `go.mod` is unchanged.

When Facebook rate-limits a mailbox read, messagix now waits 1 minute and doubles the wait up to 15 minutes. It used to
drop the update, and the next sequence bump could read again after 30 s. It now tries the read again by itself once the
wait is over, and a read stops when its connection ends. A conversation is marked up to date only after its rows were
passed on, so a connection that ends in between no longer hides that change.

messagix also reports changed cookies with `CookiesUpdatedEvent`. The Messenger helper ignores it, because the server
already saves the session each time it connects. instameow does not report them. The shorter life of cached connection
state (#847), the Messenger Lite user agent, Instagram header cards and the bridge's own connect retries are in paths
the helpers do not run.

The Messenger helper pins `whatsmeow` at 64f7de6 for new protocol definitions, WhatsApp scheduled messages and an event
buffer cleanup limited to the signed-in device. The device store schema is unchanged.

2026-12-19, from 3cf90c9 to 3fd0a30. Both helpers use the updated page parser, which checks bitmap indexes before
allocating space for them. Instagram's typing stream now decodes patch values sent as either JSON or a JSON string.
The helper still uses web cookies, so the native inbox, send and polling paths stay off. The merge kept the local
viewerless page handling and typing backoff, and kept compress at v1.20.2 when it became a direct dependency.

Messenger loads the messages page on sign-in and does not restore messagix state, so the new cache expiry rule
does not change its requests. It does not enable the native mailbox or call receiver fetch. The helper pins
`whatsmeow` at 6986d87 for the updated protocol definitions and binary decoder. The device store schema is unchanged.

2026-12-11, from 4866499 to 3cf90c9: the local changes applied without conflict. `98a15d2` (#764) is the reason for
the move. On a login in Meta's open write experiment, new messages in some ordinary chats reach the web socket only as
a bare database 1 sequence bump; messagix now reads the mailbox again over GraphQL (at most every 30 s) and passes on
the rows of the conversations whose activity moved, and the Messenger helper reads those conversations' newest page
(`activitycatchup.go`). `fbdd78f` (#775) adds a native mailbox stream that runs only when `Config.NativeMailbox` is
set and the login is Messenger Lite; neither helper sets it, but its flatbuffers decoder makes the Messenger helper
link `apache/thrift` and `google/flatbuffers`, which the Instagram helper already did. For Instagram, `38bc585` and
`c9bc48b` only name two errors (rate limited, shared post not found), which the helper does not act on, and
`6d4fa10`, `a484c1a` and `b0f3eeb` are sign-in flows neither helper runs. `cb214ed` and `3cf90c9` lower the page
parser's memory. `go.mod` is unchanged.

2026-12-10, from 21a442f to 4866499: the local changes applied without conflict, and `go.mod` is unchanged. Two of
the five commits touch `pkg/messagix`, none `pkg/instameow`, and neither reaches a path the helpers run. `8b45710`
gives two `loginerrors` a login error kind and makes Messenger Lite's `DoLoginSteps` name why a token exchange failed;
neither helper signs in through `DoLoginSteps` or reads `loginerrors`. `6c319e5` moves the browser sign-in's
credentials step into `CredentialsStep`, the same step; the Messenger helper uses `bloks` only to decode cards. The
rest is the bridge layer and CI. The Messenger helper also moves `whatsmeow` alone to c9d56b9, which unwraps
WhatsApp's bot-forwarded messages in `events.Message.UnwrapRaw`; the helper does not call it.

2026-12-08, from 8c7b1a0 to 21a442f: the local changes applied without conflict, and none of the four commits touches
`pkg/messagix` or `pkg/instameow`. `f442b69` (ffmpeg demuxers) and `51a07f4` change `pkg/msgconv`, `21a442f` the
bridge's disappearing timers and `e4b226c` its Instagram sign-in, none of which either helper links. What reaches the
helpers is upstream's `go.mod`, which both now follow with `go get`: `go.mau.fi/util` acd4f4c, `x/net` v0.63.0,
`x/exp` 32bfc67 and `goid` 637b57f, and in the Messenger helper `whatsmeow` 2e604102, from the 3fe87b23 it had moved
to alone.
- whatsmeow's `SendFBMessage` now takes a nil message (metadata only); the helper always passes one. Its plain
  downloads read media whose encrypted and plain hashes match as unencrypted; the helper downloads through
  `DownloadFB`, which did not change. Group creation adds `member_share_group_history_mode`; no helper creates WhatsApp
  groups. There is no device-store upgrade, so `deviceSchema()` is unchanged.
- go-util's changes are in `ffmpeg`, `lottie`, `exos` and `shlex`, which neither helper links, new `exmaps` and
  `exsync` helpers, and formatting. `exmime.ExtensionFromMimetype` now lowercases a type and trims its spaces before
  its override table. `RingBuffer.PushOrReplace`, new, takes its lock twice, but nothing either helper links calls it.

2026-12-08, from 3517074 to 8c7b1a0: the local changes applied to upstream's tree without conflict, and `go.mod` is
unchanged. Nineteen commits touch `pkg/messagix` or `pkg/instameow`, all taken; `e099b3d` and its revert `f010988`
cancel out. What reaches the helpers:
- Every change to what Instagram sees runs only with a native (Android app) session or in a sign-in neither helper
  runs. The Instagram helper signs in with web cookies and never sets a native session (`readonly.go`), so its web
  sockets send the same frames as before. That covers the Pando, push and native REST headers (`75c0ed8`, `4221af6`),
  the DGW stream headers and parameters (`05dd182`), the vetted device nonces (`6ec8f12`), the web device cookies kept
  across password sign-ins (`5dcfba2`), the native session saved after a fresh sign-in and its `rur` on uploads
  (`67444f9`), the Bloks approval timers (`0c54a42`, `984476c`) and the Messenger Lite checkpoint (`917365e`).
  `0722433` checks for a region hint at every connect, and `ensureRegionHint` asks only with an authorized native
  session that has no saved hint. `75c0ed8` also rebuilds the Pando request of the group picture calls, which no helper
  makes.
- `8c7b1a0` tells a main stream Instagram closed with a parsing error apart from any other close
  (`ErrMainStreamRejected`, which still wraps `ErrMainStreamClosed`). The resnapshot and sign-in request it adds are in
  the bridge layer. The Instagram helper still reports the close as `connection_failed`.
- `4145b90`, `6666d69` and `75ffe93` move `StringOrInt`, the ids in upload answers (`httpclient/mercury.go`), to
  encoding/json v2's methods. Under Go 1.27, which builds the helpers, `encoding/json` calls them, and a quoted id and
  a number decode as before. A null now reads as zero, which is what an upload answer without that id already gave. Upstream's module says go 1.26, so `go vet` on `pkg/messagix/types` itself reports
  the `jsontext` names as newer than the file; the helpers' own vet passes.
- `678c00f` stops `getClientPayload` from panicking after the encrypted device was logged out, which the Messenger
  helper's encrypted connection could meet.
- `a6e41c4` drops TLS settings that only `ignore_tls` builds applied, and `0941f0b` adds Facebook sticker queries no
  helper calls.

2026-12-06, from 39c2b27 to 3517074: upstream's diff applied without conflict, since it touches no local change, and
`go.mod` is unchanged. Its one commit, `3517074`, keeps Messenger community chats selectively synced in the bridge
layer (`pkg/connector`), which neither helper runs. What reaches `pkg/messagix` is decoding only: five Lightspeed
stored procedures about community chats' sync state (`updateSelectiveSyncState`, its `V2`,
`updateCommunityThreadStaleState`, `verifyAndUpsertThreadQueueSequenceID`, `markJoinedCommunityThreadsStale`) now
decode into table rows instead of being skipped with a warning, and a `ReportThreadViewOpen` task type exists. Neither
helper reads those rows or sends that task, and the Instagram helper doesn't use this decoder. The one effect is on the
Messenger helper's history watchdog (`history_recovery.go`), which counts any decoded row as an answer: a history reply
holding only these rows would no longer count as empty. Its recovery covers only one-to-one, group and Marketplace
chats, not community chats, so no such reply is expected.

2026-12-05, from 920eb0e to 39c2b27: upstream's whole diff applied without conflict, since none of it touches a local
change. `go.mod` is unchanged, so no dependency moved. Four commits touch `pkg/messagix` and none `pkg/instameow`. The
other three, `024dc6c`, its revert `e699da8` and `985dcf1`, are in the bridge layer. What reaches the helpers:
- `3906a16` adds `bk.action.bloks.GetValue` to the Bloks interpreter, which only the in-app password sign-in runs. It
  also makes the decoder read a layout's `values` list. The Messenger helper reads Facebook's laid-out cards through
  that decoder (`template.go`). A card whose `values` hold an expression the script parser can't read is now
  unreadable, as a card with such a script already was. An empty or readable list reads as before.
- `ce428a3`, `8c8f179` and `39c2b27` change only `securehistory`, Meta's encrypted message archive: queued uploads of
  sent messages, gaps in archive backfill, archive refusals, and the recovery PIN typed as text. The Messenger helper
  links the package through `Client.GetSecureHistoryClient` but never calls it, and the Instagram helper doesn't link
  it. Neither of Messenger's known problems goes through it. "Couldn't read this message" stands in for a live message
  whatsmeow could not decrypt (`e2eeunreadable.go`). `history check unreadable` is the server's history walk meeting
  the helper's `ui.chat refused` (`identity.go`).

2026-12-04, from 13c9976 to 920eb0e: 21 upstream commits touch `pkg/messagix`, `pkg/instameow` or `go.mod`, all
taken but part of `5efdbf5`. The same three-way merge; the one conflict was in `SyncTransactions`, where upstream now logs the previous
cursor and this copy keeps its owned copy of the new one. `maunium.net/go/mautrix` moved to upstream's pin in both
helpers. Most of the commits are sign-in paths neither helper runs (instameow's web, mobile and AuthPlatform login,
Bloks password forms, login error kinds), encrypted history backups (`securehistory`, which neither helper calls) and
log lines. What reaches the helpers:
- `5efdbf5` is taken except in `loadIndex` and `ReloadIndex` (Local changes above); what remains is a log fix.
- `890541b` types `CannotReplyReason` as text (`broadcast_chat_read_only` for a channel only its admins post in). The
  Messenger helper reads a conversation as read-only when it is not empty. A non-text value is now dropped by the
  decoder with a warning instead of counting as a reason.
- `0896a57`: `RegisterE2EE` no longer fetches or signs the ICDC device list before registering. Only the Messenger
  helper's first registration of this computer runs it.
- `2a7abfa` hands each dgw socket to its own `OnConnect`, which refuses to start a stream on a socket that was
  replaced meanwhile; the sync manager checks the same before its first stream.
- `e6947bc`, `c001082`, `920eb0e` change only log levels and fields.

2026-12-01, from 16724d6 to 13c9976: upstream's whole diff applied without conflict (none of it touches a local
change), `go.mod` unchanged. Four commits touch `pkg/messagix`, none `pkg/instameow`. Three are in `bloks`: two in
the in-app password sign-in, which neither helper runs, and `45bf9c7`, after which a Bloks text that opens with "(" but
is no script stays text. The Messenger helper reads Facebook's laid-out cards through that decoder (`template.go`), and
one such line used to make the whole card unreadable; `template_test.go` reads one. The fourth is `13c9976`, after which a dgw drain frame closes
the socket at once instead of waiting for Meta to close it. The close takes the path Meta's own close after the drain
would: messagix reconnects with its usual backoff (at once after a connection of over two minutes); Instagram's main
socket reports `connection_failed` and leaves the reconnect to the app; and instameow's typing socket, which reconnects
by itself, redials at once and subscribes to typing again. Where Meta closes the socket after its drain, that is the
same one reconnect, only sooner. Where it sent drains without closing, each now costs a typing reconnect, which the
Instagram helper's flap guard (`flap.go`, 30 reopenings an hour) still bounds.

2026-11-26, from 7211485 to 16724d6: 25 upstream commits touch `pkg/messagix` or `pkg/instameow`, all taken. The same
three-way merge; the one conflict was `httpclient/http.go`, where upstream's `changeProxyAfter` now takes the context
and the send-once check stays beside it. `go.mau.fi/util` and `maunium.net/go/mautrix` moved to upstream's pins in
both helpers with `go get`; whatsmeow did not move. `8f2831e` corrects `LSUpdateOrInsertThread` from column 24 on and
types `CannotReplyReason` as `any`, so the Messenger helper reads it as present or absent, as on the other thread row.
`f29eb73` makes `GenerateEpochID` random below the millisecond, as Messenger web does; nothing here depended on its
counter.

2026-11-22, from 4b3889e (2026-10-12) to 7211485: about 95 upstream commits touch `pkg/messagix` or `pkg/instameow`.
Every one was taken except the two reloads above. The earlier hand-picked fixes (#409, #411, #418, #420, #421, #433,
#437, #476 in part, and parts of `eb0b769`, `da314fc`, `f37e982`, `cea2e38`) are upstream's own code now. The sync was
a three-way merge: upstream 4b3889e as the base, this copy as one side and upstream 7211485 as the other; the conflicts
(`httpclient/http.go`, `httpclient/graphql.go`, `syncManager.go`, `useragent/useragent.go`) took upstream's side except
where a local change above applies.

`whatsmeow` moved with it to upstream's pin, 19d61352 (2026-11-16, also `tulir/whatsmeow` main that day). That adds
device-store upgrade 16 (`whatsmeow_chat_settings.wasa_root_secret_id`, which whatsmeow marks compatible with v8+), so
the Messenger helper's `deviceSchema()` rises by one. On 2026-11-28 the Messenger helper alone moved it on to
`tulir/whatsmeow` main 3fe87b23 (2026-11-27; no store upgrade), ahead of this copy's `go.mod`, which stays upstream's.

To move the pin again: export upstream at the new commit, merge this copy's local changes onto it the same way, keep
upstream's `go.mod`, then `go get` the new pseudo-version (and the packages it newly imports) in both helpers. Never
run `go mod tidy` on the Messenger helper. The helper build scripts run these package tests through the helpers'
dependency graphs. Remove the replacement only after verifying upstream supplies equivalent safety.

Source: https://github.com/mautrix/meta/tree/fcd011b4fe660b27dc3b0745b7f8d01a2eed8d68
