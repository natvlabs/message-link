# Instagram Direct: which parts of Messenger carry over

The source review used `go.mau.fi/mautrix-meta v0.2608.1`. Read-only scans covered one account.
Unverified capabilities stay unavailable. See [Instagram](../PROVIDERS.md#instagram) for current limits.

## Read-only protocol evidence

A headless read-only diagnostic, since removed, added only `GetMailbox`, `PaginateMailbox`, `GetThread` and
`PaginateMessages`, using the named queries in `instameow/graphql.go`. Read markers and accepting requests are separate
mutation methods and were not exposed. It used the saved session internally and never wrote the saved session or
history to disk.

Live mailbox pagination of one account exhausted all three queried folders (inbox, pending requests and spam). The
extended pass inspected every thread-detail response, and all matched their list identities. Every thread had
`ThreadFBID == ID` and a long `ThreadID`; every group had `ThreadKey == numeric ID`, and every direct thread had
`ThreadKey == the other participant's InteropMessagingUserFBID`. The viewer object and `ViewerID` matched the
authenticated Instagram user ID in every thread; `ViewerID` was not the viewer's messaging FBID. Across the retrieved
threads, every unique messaging FBID mapped consistently to an Instagram participant ID. None of the three folders held
a thread with only the viewer in it, of the kind the source models.

The identity projection tested offline is `instagram:<account hash>:chat:<base64url ThreadInfo.ID>`, with the verified
Instagram account partition as `AccountId` and `Instagram` as `Network`. Participant IDs use a separate `user`
namespace and messaging FBIDs, matching `SenderFBID`; their Instagram IDs remain available internally for profile
mapping. The long `ThreadID`, the `ID` of the mailbox and detail responses, and `ThreadKey` are distinct, and the code
must not collapse them into one guessed ID. No real identifier is written to diagnostics.

The initial 200-message-per-thread cap cut the sample short, so a second pass raised the cap to 1,000. The extended
history sample covered five threads and reached back years. Message IDs and thread IDs matched throughout, and all
senders matched inspected participant metadata. There were no duplicate rows, missing IDs, ordering violations, cursor
stalls or empty continuing pages. Four threads reached `HasNextPage=false`. One reached the probe's 1,000-message cap
with more history advertised; that cap is the probe's, not the provider's. The sampled history showed no
encrypted-history cutoff like Messenger's.

Both 45-second passive observations received no deltas and no sequence advance. Each authoritative rescan matched every
initial first-page thread snapshot. That covers a quiet rescan only. Applying realtime deltas, and a fresh snapshot the
server asks for, still need natural events to test. Offline tests cover duplicate replay, distinct deltas sharing a
sequence, out-of-order updates and event/snapshot comparison. The diagnostic retained only in-memory identifiers,
metadata and hashes for comparison, not message bodies or raw events.

PENDING and SPAM are readable mailbox folders in the sampled account. No request was accepted or modified. No separate
encrypted transport was used. Every detail response had input mode zero, which says nothing about encryption either
way.

## Pinned-source facts: saved state and typing

The pinned `instameow/client.go` dumps only `Configs` and `Timestamp`; sequence ID and timestamp are separate
(`SetSeqID`). Its maximum cached-state age is 24 hours. `igconnector/client.go` restores both pieces before connecting;
`handlemeta.go` persists `SeqIDUpdate` and `ReconnectionStateUpdate` separately.

`instameow/socket.go` retries disconnected sockets without the helper's help. With typing on, the stream-controller
socket opens at connect (`IGDTypingIndicatorClientSubscription`) and the mqttbypass socket on the first `SetTyping`. IDs
follow `igconnector`. An incoming `TypingNotification` names the conversation by the long `thread_id` in its path and
the sender by Instagram user ID, which the thread's own users map to the messaging FBID. `SetTyping` takes
`ThreadInfo.ID`, the short ID.

## Protocol boundary

The following findings come from the source review that preceded the live scans.

### Why Instagram needs its own client

Messenger's `messagix.Client` consumes Lightspeed tables (`table.LSTable`). The helper accepts a platform string,
but `configurePlatformClient` in `pkg/messagix/client.go` handles only `Facebook`, `FacebookTor`, `Messenger`,
`MessengerLiteIOS` and `MessengerLiteAndroid`. Passing Instagram would leave the endpoint map nil.
Only `pkg/instameow/client.go` reads `InstagramEndpoints` from `pkg/messagix/endpoints/instagram.go`.

`pkg/igconnector` drives `pkg/instameow` over Android protocol sockets (`dgw`), Thrift encoding (`thrift`),
a stream controller (`streamcontroller.go`) and MQTT bypass (`mqttbypass.go`). It emits `slidetypes.ClientEvent`.
Messenger's store, cursor and thread-range synchronization, history anchors and realtime updates all depend on
Lightspeed tables, so they cannot process these events.

### What does carry over

**Sign-in is the same family.** Instagram login is still cookie-based: `pkg/igconnector/login.go` offers one flow,
`FlowIDInstagramCookies`, "Login using cookies from instagram.com", building `&cookies.Cookies{Platform:
types.Instagram}`. The required set is modeled in `pkg/messagix/cookies/cookies.go` as `IGRequiredCookies`
(`sessionid`, `csrftoken`, `ds_user_id`, `mid`, `ig_did`), and `GetMissingCookieNames` and `IsLoggedIn` branch to it
for any non-Messenger platform.

**Shared library components remain shared.** `pkg/messagix/httpclient`, `pkg/messagix/cookies`,
`pkg/messagix/endpoints`, `pkg/msgconv/igconv` and the Instagram tables in `pkg/metadb` are all still in the pinned
tree and are what `instameow` and `igconnector` themselves use.

### Instagram has no second encrypted transport

Messenger's `pkg/connector` uses `whatsmeow` (see `handlewhatsapp.go`) for a second connection. Encrypted history
before device registration is unavailable, and Facebook stops serving earlier history once a conversation encrypts.
That explains the helper's device registration and local archive.

At the reviewed revision, `pkg/igconnector` had no `whatsmeow` imports. The single `instameow` connection required
no second device registration. That finding alone cannot establish whether Instagram encrypts messages.

`pkg/instameow/slidetypes/responses.go` also defines `DeleteThreadResponse`, `MuteThreadResponse`, `PinThreadResponse`
and `AcceptMessageRequestResponse`, none of which the helper uses.
