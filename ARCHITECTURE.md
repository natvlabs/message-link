# Architecture

This is a map of Message Link's code for someone about to change it. It names files and types without linking them,
so search for a name to find it. `AGENTS.md` holds the working rules, and `docs/GLOSSARY.md` defines the words used
here.

Each project below ends with an **Invariant:** line, mostly about what the project deliberately doesn't do, followed by
how the rule is enforced. "Not enforced" means no type, check or hook stops a change that breaks it, so take care.
A new invariant comes with what enforces it: a type, a project reference or a check. One that can't be enforced yet
is written as not enforced and gets an open `architecture` issue.

## Bird's-eye view

Message Link puts five messaging services in one native Windows app. The services are Google Messages, Messenger,
Google Voice, Instagram and Hermes Agent. The app never talks to a service. A server does, and every device is a client
of that server.

```
 Windows app    mlink    Android app
      |           |           |
 client replica   |      inbox cache
      \___________|___________/
                  |   protocol: JSON frames over a named pipe or a WebSocket
          network door (Server.Network)
                  |
          server engine (Server): dispatcher, event log, journal, shared state
                  |
          backends (Backends)
           |            |             |             |           |
    Google Messages  Messenger   Google Voice   Instagram    Hermes
     helper (Go)     helper (Go)  helper (Go)   helper (Go)   plain HTTP
```

- The **server** is `MessageLinkServer.exe` on a Windows PC or the `messages-server` image on Linux. Both run the same
  library, the server engine in `src/MessageLink.Server`, and differ only in platform pieces.
- Each **backend** in `MessageLink.Backends` turns one service into the ports that `MessageLink.Core` defines. Four of
  them drive a Go helper process each. Hermes is an HTTP API, so its backend calls it directly.
- The **protocol** in `MessageLink.Protocol` is the only way into a server. It is JSON frames with string enums, carried
  over a named pipe on the same PC or a WebSocket through the network door.
- The **Windows app** is a WinUI 3 window over a client composition. **mlink** is a terminal client over the same
  composition. The **Android app** is a Kotlin client of the same protocol.

State has two homes. The server owns shared state: merges, labels, read state, drafts, snoozes, saved messages, the
outbox's unsettled sends and scheduled sends. It keeps them in `shared.db` and sends each change to every client. Each
client keeps a replica of those rows. Per-device state stays on the device: windows, layout, notifications, tray,
hotkeys and the local cache. Servers never replicate to each other.

## Entry points

- **A client request** enters through one of two transports. Over the network it is `NetworkServer`, whose only
  protocol route is `GET /v1/socket`, admitted by `DoorAdmission` and carried by `WebSocketFrameChannel`. On the same
  Windows PC it is `ServerPipe` over `PipeServer`. Both hand each connection to its own `ProtocolDispatcher`, which
  answers `hello` with a negotiated version and runs each `req` against the `ProtocolServices` that `ProtocolServer`
  builds. Method names and their minimum versions are in `ProtocolMethods`.
- **Helper transport** starts in `HelperSlot`, which owns one service's current helper and starts it through
  `IHelperLauncher`. The real launcher in `HelperProcesses` calls `HelperConnection.StartAsync`. From there each frame
  is one JSON line on the helper's standard input or output, and standard error keeps only the closing lines.
- **The WebSocket event stream** is produced by `EventLog`. It runs the providers' composite feed once, numbers every
  event and keeps the last 4096 in a ring. `StatePublisher` appends each changed `ServerState` into the same sequence.
  A client asks for the stream with `events.subscribe` and receives `event` frames on its connection. A client that
  falls behind or reconnects into another epoch is handed a resync first.

## Code map

### MessageLink.Core

Models and ports: `IChatBackend`, the account interfaces, `ChatModels`, the send answer types. Every other project
builds on it. Its `Protocol` folder holds `ProtocolVersion` and the shared categories (`SharedCategories`), so the
stores the Protocol project can't reach (the window's in Presentation, the backup in Backends) file a shared row's key
by the same entry the server does. `DurableFile`, which replaces a file that must survive a power cut, is here because
Storage and Protocol both need it and neither references the other.

**Invariant:** Core references no other project and no package. Enforced by its project file, which builds for plain
`net10.0` with no references.

### MessageLink.Presentation

View models and mlink's console logic, plus the in-app guide `Help/guide.md`. It has no WinUI types, so mlink and the
contract harness use the same view models as the window. The conversation list's rows and rules live in `InboxState`,
which services and mlink change; the window's `ChatListViewModel` only filters and draws the snapshots it publishes. What a
shown row stands for (a merged row's members, its filters and its draft line) is `InboxState`'s too, so the list holds no
merge rule. Merging, adding, removing and unmerging go through `MergeMembership`, which makes every effect of the change
(labels, the held copy, the inbox, the open conversation); the window keeps only its dialogs and words. How labels
follow membership is `LabelStore.Follow`, for those and for a Google reset, a restore and another device's change.

**Invariant:** every shortcut and mlink command appears in the in-app guide. Enforced by `HelpGuideChecks`.

### MessageLink.Storage

SQLite state, the media cache and the server's `history.db`.

**Invariant:** Storage knows no service and no protocol. Enforced by its project file, which references Core alone.

### MessageLink.Protocol

The wire contract: frames, method names, `ProtocolJson`, the dispatcher, the event log and the
operation journal. This is an API boundary. Any language can speak it, and every change to it is versioned.

**Invariant:** Protocol references Core alone, so it can't reach a backend, a store or a server. Enforced by its
project file.

**Invariant:** an exception's message never reaches the wire. An error or a refusal carries a `Sentence` (Core), which
only an interpolated string of numbers, services, contacts and other sentences, or a constant, can make, so the build
refuses one made from a string held in a variable (CA1857). CA1857 checks calls as written, so code must not call
`AppendLiteral` itself or pass `Sentence.Of` as a method group. An `account_failed` error carries a `CodeWord` instead,
whose shape leaves no room for a path or a phone number. `ProtocolPrivateTextChecks` holds the rule over every
transport.

**Invariant:** enums travel as strings. Enforced by `ProtocolJson`, whose enum converter refuses integer values.

**Invariant:** a mutation runs at most once per client operation id, across reconnects and server restarts. Enforced
by `OperationJournal` and `ProtocolJournalChecks`.

### MessageLink.Client

The client composition: the replica of the server's shared rows (`ReplicatedStateStore`), the port set
(`ClientPorts`), the server view and the outbox followers, up to the inbox, the private-reading gate, search and the
realtime feed (`ComposedClient`). The Windows app and mlink are both built from it.

**Invariant:** a client never composes the providers' feed. Only servers do, and a client reads a proxy over the
server's event log. Enforced by `ProtocolEventChecks`.

**Invariant:** the replica keeps nothing that leads to a send. A replica write that is sent again after a reconnect is
a `state.put`, never a provider mutation. Enforced by its constructor, which takes only the connection's view
(`ProtocolClient.View`, an object of its own that asks the server nothing and can't be cast back to the client) and
`ISharedState`, and by `ProtocolSharedStateChecks`, which finds no field of the replica holding the protocol client or
anything made over it.

**Invariant:** a client gives the page of a server it has pinned only once that certificate has just answered at the
page's address. Otherwise another computer could answer with a page that collects the server password, and the browser
doesn't know the pin. While joining there is no pin yet: the page at the address the person typed is linked for them to
open, and opens by itself only for a server on the same machine. A server a client found and offers is linked only on
the same machine. Enforced by
`ServerPageAccess`, the only place that makes the page's address, and by `ServerStandingChecks` and
`ServerSetupChecks`.

### MessageLink.Backends

One backend per service, behind Core's ports, and the helper transport (`HelperSlot`, `HelperConnection`,
`HelperRequests`). The helper transport is an API boundary: one JSON line per frame over the helper's inherited
standard input and output, with no listener, no shell and no secrets in arguments. `ProviderAccounts` holds every
account of each account kind (`AccountKind`, one beside each service's backend), and the server reaches an account's
restore, sign-in, restart, feed and stop only through its kind.

**Invariant:** Instagram's and Messenger's conversation lists live in a `ChatListHolder`, which alone decides when the
list saved last time stands in: never once a helper has read one or the account signed out. Enforced by
`ChatListHolderChecks` and each service's saved-list check in `InstagramRestoreChecks` and `MessengerFixChecks`.

**Invariant:** Backends builds for plain `net10.0` and runs on Linux. Its few `kernel32` calls, the helper job and the
package paths, sit behind `OperatingSystem.IsWindows()`. The target framework and the Linux image build enforce the
first part. The guard is not enforced: take care.

**Invariant:** on Windows a helper never outlives its host. Each helper joins a kill-on-close job. Enforced by
`HelperLifecycleChecks`.

**Invariant:** helpers start only through `HelperConnection`, with the transport rules above. Not enforced: take care.

**Invariant:** the transport alone decides what a failed helper call did (`HelperOutcome`): never begun, refused, or
unknown. `HelperRequests` knows whether the frame was written, and `HelperErrorCodes` lists which codes are definite
refusals, read from each helper's Go source. `HelperFailure` turns that outcome into a not-sent, refused or unknown
`SendException` and gives every service the one log-safe word for a failure (`Reason`); a backend supplies only its
sentences. Enforced by `HelperOutcomeChecks`.

**Invariant:** what happens when a helper stops by itself belongs to its `HelperSlot` (`HelperRecovery`): taking only
the current helper's stop, the budget and its return, the pause before each attempt, standing aside for a helper put
in place since, and when a recovery ends. Each service supplies its resume, the facts of its account, and its log
words; its budget and pacing are a `HelperRecoveryPolicy` value, all four side by side. Those values protect the
accounts and are never tuned. Enforced by `HelperRecoveryChecks`.

**Invariant:** a helper account's availability (`HelperAvailability`) is decided only by its `HelperSlot`, from the
facts its backend gives: whether a session is saved, whether a sign-in is under way, and the service's refusal code.
Health, a send's answer, a read's failure, a Restart's refusal and the Disconnected and Restarted announcements all
come from it; a backend supplies only its facts and its own sentences. Google Messages' health shows the phone link
instead. Enforced by `HelperSlotChecks` and `RestartCaseChecks`.

**Invariant:** each service reads its helper's refusal codes in one place, the `HelperRefusals` its slot holds: whether
another attempt can help, the health reason when only the person can, and the sentence the account shows. Recovery's
final attempt, health and a restart's wording (`HelperRestarts.Describe`) all read it, and nothing outside the service
branches on its codes. Enforced by `HelperRestartChecks`, `InstagramRestoreChecks` and `MessengerFixChecks`.

**Invariant:** chunked media crosses to and from a helper only through `HelperMediaTransfer`: the chunk checks (a
download whose size changes partway is refused), one upload at a time per service through the send, and a failure
before the send, a cancellation included, reported as never begun. Each service supplies its chunk size, limits and
meaning of an empty file (`HelperMediaRules`). Enforced by `HelperMediaTransferChecks`; that no backend stages around
it is not enforced: take care.

**Invariant:** a helper service's download in progress belongs to `MediaDownloads`, not to whoever asked for it: one
download for everyone who wants the item, answered before it is saved, kept apart by account profile, and finished after
its last reader leaves only within a set time and size. Instagram's stop with their last reader, so they
are saved before they are answered: a reader who leaves on the answer would otherwise end the save. Enforced by
`MediaDownloadChecks`.

**Invariant:** how a service's media is kept and shared (its disk key, queue, whether it is kept, prepared ahead or
finished without a reader) is decided once, in its backend's `PlanOf`, from the attachment alone. No account is asked,
so what is on disk still opens for an account that was removed or is not connected. Enforced by
`ConversationOwnersChecks`.

**Invariant:** directory searches are paced in the backend for every caller, not only the window. Enforced by
`PacedDirectorySearch` and its checks in `NewChatDirectoryChecks` and `InstagramGuardChecks`.

### MessageLink.Server

The server engine: `ProtocolServer` composes the stores, backends, journal, event log and uploads.
`ProtocolServer.Compose` is the one assembly step, shared by both servers and the sample server. `SharedStateStore` is
the one authoritative copy of the shared state. `ServerScheduledSends`, `ServerUnsettledSends`, history, backups and
multiple accounts live here. `SavedContactNames`, applied as the history builds its list rows, shows a name the
phone just saved on that number's one-to-one Google Messages and Google Voice rows until the service shows its own or
an hour passes. Its names are kept in memory; a row built with one sits in the list copy until built again.
`ComposedServer` (`Composition`) runs a server: the start's restore paced by the `RestoreLedger`, the daily backup,
Google's sign-in keepers, an account's sign-in under its lifecycle lock, and the stop's order once the doors have
closed.

**Invariant:** one host per data root, so two processes never run the same accounts. Enforced at run time by
`ServerLease`, an operating-system lock on `host.lock`. `ProtocolLocalChecks` checks that the window takes no lease.

**Invariant:** an interrupted send is never resent. Its outcome is unknown, so the server records it in
`ServerUnsettledSends` and only the service's own copy or the journal settles it. Enforced by `OutboxLifecycleChecks`
and `ProtocolJournalChecks`.

**Invariant:** a history answer or event fits a client's 4 MiB frame, whatever its messages hold. Every client closes the
connection over a longer one, comes back and asks for the same, so it would stay offline. `HistoryBudget` owns what fits
(`WholeHistoryLimits.MaxAnswerBytes`): a page is cut to the newest messages and says there is more, a sync or event with
more than that starts the copy over or says to read it, and what can't be asked for in smaller pieces has its long texts
shortened. A window is one of those: clients join it with a merged conversation's other members and take it as complete.
Only what goes out is cut. The store, and what the server reads for itself, stay whole: cut there, an uncertain send
would miss its copy, and the person might send it again. So `ProtocolDispatcher` cuts the answers of the ports the server
reads too (`history.held`, windows, the list, a message by its id). `IWholeHistory` and `messages.page` cut their own, as
a revision or cursor goes with what they carry, and are for clients alone. The dispatcher is also the last guard for every
method: a longer answer fails its own request, and a longer event becomes a resync and the state. Enforced by
`HistoryBudgetChecks` and `ServerScheduledChecks`; a new way for a client to read history must go through
`HistoryBudget`. Take care.

**Invariant:** a shortened text is never sent as the message it came from. An edit replaces a whole message for everyone,
so one made from the beginning of it would delete the rest. `ShortenedText` owns the line such a text ends with, which the
Go helpers and Android write out themselves. `ConversationHistory` refuses the edit before a service is asked, whatever
the client, and the apps don't offer Edit or Forward. Enforced by `HistoryBudgetChecks`, `MessageActionChecks`,
`ComposerSendingChecks` and Android's `ShortenedWordsTest`.

**Invariant:** servers never replicate to each other. Changing servers is a backup restore and then signing in. Not
enforced: take care.

**Invariant:** a file server gets no request for a file until it has confirmed the account and proved that it knows the
password, and each operation there has a deadline and a size. `SmbSession` is the only way to a location chosen as a
network share, over `SmbLine`, which checks the answers after sign-in before SMBLibrary reads them. Enforced by
`SmbDestinationChecks`. Windows itself opens a network path chosen as a folder, by its own rules.

### MessageLink.Server.Network

The network door (`NetworkServer`), the server page (`ServerPage`), pairing, joins, device tokens and push.

**Invariant:** nothing behind the door is reachable without a device token or the open pairing code, and Kestrel gets
no log provider, so nothing a peer sends reaches a log. Enforced by `DoorAdmissionChecks`.

**Invariant:** the page's sign-in cookie alone never hands over the server. A `Route` takes a form only with a
`PasswordRule` for each step the form can do. The dispatch finds the one step a form names, and `PasswordAgain.Decide`
makes its one decision. The `Route` constructors enforce the declaration. `ServerPageChecks` lists every step's rule and
sends every step that asks with the cookie alone, which must be refused and change nothing.

**Invariant:** a request to join is approved only with the code typed from the asking device's screen. The server never
shows or sends that code, and makes no finish code or proof before it. Enforced by `JoinRequests.Approve`,
`ServerPageChecks` and `ProtocolNetworkChecks`.

**Invariant:** a connection through the tailnet door counts as the owner's only when the door said so on the
connection's own first line (`RelayedDevice.Owners`), and the door ends the connections it let in when its node
changes. Enforced by `TailnetDoorChecks` and the door's `admission_test.go`. The door's page report can be older than a
connection, so it never decides whose one is.

### MessageLink.Server.Windows and MessageLink.Server.Linux

The two hosts. Windows adds the named pipe, the tray, sign-in windows and package watching. Linux adds Chrome for
Google sign-in, the tailnet door, SkiaSharp photo work and the still for a video that came without one. Both compose
`MessageLink.Server` and `MessageLink.Server.Network`. Each run supplies only its doors, its log, the thread its
Google keepers run on (`IServerKeepers`) and how long its stop waits for a backup.

**Invariant:** a profile of the Linux server's browser is kept only without the text typed into its pages, and with
its cookies (`GoogleSignInProfile.ReadyToKeep`). Enforced by `ChromeServerChecks`, `VoiceServerChecks` and
`LinuxGoogleChecks`.

**Invariant:** behavior that both servers serve lives in `MessageLink.Server`, and a host adds only platform pieces.
Not enforced: take care. `WindowsServerChecks` and `LinuxServerChecks` cover each host's own part.

On Linux a video is decoded by `messages-video-still` (`docker/messages-server/video-still`), a small C program with
FFmpeg linked in, one process a video. It holds no file, no environment and no network: a seccomp filter it sets on
itself ends it at any system call but the few that read its input, write its output and manage its memory, and limits
bound its memory and time. That works in a container with Docker's defaults, where the server has no capability and no
second user to run the decoder as. Newer kernels let two calls past every filter and refuse them themselves
(`confine.c`).

**Invariant:** no video reaches a decoder that hasn't confined itself. The program reads nothing before it has, and the
server (`ConfinedVideoFrameExtractor`) sends nothing before it says so; where it can't, the server makes no stills.
Enforced by the image's build, which attacks the isolation from inside (`video-still/tests`), and by
`ConfinedVideoChecks`.

### MessageLink.Windows

Windows-only platform code: WebView2 Google sign-in, protected state, photo and video helpers, the Windows helper
starts.

**Invariant:** Core, Client and Backends never reference it. Enforced by their project files.

### MessageLink.App

The WinUI 3 window. It is always a client: `HostingMode` has only `Sample` (invented data for the welcome, previews and
probes) and `Local` (a client of a server).

**Invariant:** the window starts no helper and takes no host lease. Enforced by `HostingMode` and
`ProtocolLocalChecks`.

**Invariant:** WebView2 is used only for sign-in and the PC's server page. Not enforced: take care.

### MessageLink.Terminal

`mlink`, a terminal client built from the client composition. It joins a server like a phone does.

**Invariant:** mlink reaches services only through a server's protocol, and its sends are real. Not enforced: take
care, and test against the sample server.

### Go helpers

`helpers/GoogleMessages`, `helpers/Messenger`, `helpers/GoogleVoice` and `helpers/Instagram` each hold a pinned Go
helper built on the mautrix bridges (mautrix-gmessages, mautrix-meta, mautrix-gvoice). `helpers/Tailnet` is the
tailnet door and the PC's own Tailscale node. Its `localdoor` is the door on 127.0.0.1 that the server, the PC and the
phone each connect to their own node through. `helpers/hostpipe` is what the four messaging helpers may write to the
app: one JSON reply per line, a page of messages or conversations that fits one, and an error code in place of a reply
that doesn't. `helpers/webfetch` is what the Google Messages, Messenger and Instagram helpers share for addresses that
come from a message: which are public, the guarded connection, and the page behind a link preview. `third_party` holds
vendored library copies. `docs/development.md` covers building them.

**Invariant:** a helper's reply fits the line `HelperConnection` reads (`OutputLine`), whatever a message says. The app
stops a helper that writes a longer one and reads the same page again, so it would stay offline. A page the app can go on
from by its own cursor (Messenger, Google Messages) is cut and says so, never between messages its cursor can't tell
apart. Those, a page only the service's cursor continues (Google Voice, Instagram) and a window around a moment keep
every message and have their long texts shortened, with a line saying so. A reply to a send that is too long leaves its
outcome unknown. Enforced by `hostpipe`'s tests, each helper's `longpage_test.go` and `HelperConcurrencyChecks`; a new
method that lists messages must use it. Take care.

**Invariant:** only a connection that opens with the run's secret gets anything from a `localdoor`, and once the secret
has been read, connections without it can't take that one's place. Enforced by its tests.

**Invariant:** an address from a message that isn't on the service's own hosts is asked for only if it is public, and the
request carries nothing of the account's. Enforced by `webfetch`'s tests; a helper that asks without it isn't caught.
Take care.

**Invariant:** when a Messenger message arrives, before anyone opens it, only a Facebook reel or video or
an Instagram page is fetched, and only from Meta's own hosts. `metaShare` in the helper's `linkpreview.go` decides, not
the client that asks. Enforced by `linkpreview_test.go` and `MessengerFixChecks`.

**Invariant:** only its author can edit, take back or replace an encrypted Messenger message, and only in its own
conversation. The author an id belongs to is checked before anything is shown. If the kept store can't answer, the
message is shown and its write is tried again. A take-back that comes before its message waits with who sent it and
where. A backup import adds nothing to a message somebody else sent. `authorship.go` owns the rule for the conversations
in memory and the kept store. Enforced by `authorship_test.go`, `ownership_test.go` and `importauthor_test.go`.

**Invariant:** the Instagram helper's `--read-only` mode can't change anything on the account. Enforced by
`readonly_test.go`.

### Hermes

`MessageLink.Backends/Services/Hermes`: `HermesClient` over `HttpClient`, with no helper. `HermesThreadCommit` is the
only way a Hermes thread changes.

**Invariant:** a server reaches a tailnet Hermes only through its own tailnet door or out of the interface of Tailscale's
own app, decided for each request, so its key never goes to whoever has that address on the ordinary network. Enforced by
`TailnetDoorChecks`; `TailnetOutbound` owns it.

**Invariant:** the contract harness never calls a real Hermes server unless asked. Enforced by its `Program.cs`, which
runs `HermesLiveChecks` only under `--hermes-live`.

**Invariant:** a person decides about Hermes only on what they can see, and Hermes is told only what they could see.
`UnseenText` alone says which characters nobody can see, for approvals, reports and the words of a link (`LinkWords`; the
phone's copy is held to it by their shared cases). `AgentApprovals` (`Approvals` on Android) decides when a command
has been read, `VisibleRead` whether the Windows conversation holding it is displayed, and `ReportWords` what a turn says
of a report. Enforced by `HermesApprovalChecks`, `VisibleReadChecks` and `HermesTurnReportChecks`.

### android

The Android client in Kotlin and Compose, package `com.natvlabs.messagelink`. It speaks the same protocol through the
network door or the tailnet door, and keeps an inbox cache between runs. `docs/android.md` is its guide.

**Invariant:** its protocol checks run against the sample server only. Enforced by `android/Test-Protocol.ps1`.

### tests and tools

- `tests/MessageLink.ContractTests` is the contract harness. One suite proves both servers answer the same.
- `tools/MessageLink.SampleServer` is a server over made-up people, for development only. It assembles through
  `ProtocolServer.Compose`, as the real servers do.
- `tools/MessageLink.WindowsChecks` holds checks that need Windows' own APIs.

**Invariant:** a check that takes over 5 s, and does so again when a full run repeats its suite alone, fails with `SLOW`.
Enforced by `PassCounter.Budget` and `HarnessRun`.

## Cross-cutting concerns

### Protocol version negotiation

Each side's first frame is `hello`. The client names its highest and lowest versions, and
`ProtocolVersion.Negotiate` picks the highest both speak or refuses with `protocol_unsupported`. A server answers no
client below `ProtocolVersion.Minimum` (38, the first public release's), and a client accepts no server below
`ProtocolVersion.OldestServer` (38), so code for an older peer never runs. Only `SharedCategories` still reads a lower
number, which `ProtocolChecks` holds: a replica compares a category's version with that of the last server it heard,
which an earlier run saved. A feature newer than 38 checks its own version, such as `ProtocolVersion.MediaPrefetch`, so
an older peer isn't given it. `ProtocolSupportWindowChecks` serves every client from `ProtocolVersion.Minimum` to
`ProtocolVersion.Current` as it was. The app's version number is separate.

### Adding a protocol method

1. A constant and an `Entry` with its `Since` version in `ProtocolMethods`.
2. A route in the matching `Add...Routes` of `ProtocolDispatcher`. `ProtocolDispatcher.Mismatches` checks routes
   against the catalogue.
3. The port in `ProtocolServices`, filled by `ProtocolServer.Compose` from a positional field of `ServerCoreOptions`,
   so a server that leaves it out fails the build, or by `ServerComposition.Compose` for the real servers alone. What
   differs between the PC and the image is a positional part of `ServerPlatform`. An optional init property is only
   for a capability one host lacks. `ServerCompositionChecks` holds every host to the same parts.
4. The client's proxy in `Proxies.cs` and its member in `ClientPorts`. A proxy or sample left out fails the build.
5. The Android client, if the phone uses it.
6. `docs/protocol.md`, which `ProtocolDocChecks` holds to the catalogue, and the wire fixture when the version
   changes (`ProtocolWire`).

### Adding a shared category

1. An entry in `SharedCategories` (Core) with its name, its fixed row if it has one, its policy and the new
   `ProtocolVersion` that brings it. The entry also says whether only the server writes the rows, whether a store
   follows them in memory, whether a server's backup carries them, and which row an older version kept under the same
   prefix. Add it to `SharedCategories.All`.
2. A `SharedRowCodec` beside the row's type when the server reads or writes the rows (`store.View(codec)`) or a
   client reads them from its replica (`ReplicaCategory.Shared(codec)`). A store over `PrivateState` names the rows
   through the entry.
3. A row sample in `ProtocolSharedCatalogChecks`, then `MESSAGES_CATEGORY_FIXTURE_WRITE=1` to write
   `shared-categories.json`.
4. The same entry in the phone's `SharedKeys`, where `SharedCategoriesTest` holds the list and reads the sample with
   the phone's reader. A row the phone writes goes into `android-shared-rows.json` too (`AndroidSharedRowsChecks`).
5. `docs/protocol.md`: the category table and the row's shape under "Row shapes", which `ProtocolDocChecks` holds to
   the catalogue.

### Rules more than one client shows

Windows, mlink and Android draw the same server state. A rule that decides what more than one of them shows has one
owner, chosen in this order:

1. The server, when the rule decides shared state or must hold while every client is closed. The clients draw its
   result.
2. A JSON case table in the contract harness's `Fixtures`, read by a Windows check and an Android test, when each
   client must work the rule out itself: `account-health.json`, `thread-copy-cases.json`, `send-answers.json`,
   `shown-unread-cases.json`, `inbox-order-cases.json`, `inbox-view-cases.json`, `row-summary-cases.json`,
   `contact-card-cases.json`, `hermes-table-cases.json`, `link-end-cases.json`,
   `merge-suggestion-cases.json`, `settlement-cases.json`, `conversation-preferences-cases.json`,
   `merged-row-cases.json`, `merge-read-cases.json`, `merge-remove-cases.json`, `merged-route-cases.json`,
   `voice-link-cases.json`, `receipt-cases.json`, `conversation-offers-cases.json`, `photo-preview-cases.json`,
   `link-words-cases.json`, `approval-command-cases.json`, `report-table-cases.json`.
3. One client, when only that client shows it.

A comment saying a rule works "as the PC does" is not an owner.

### Message words

**Invariant:** a message's text is plain words on every service and is shown as typed. `MessageText` (Windows and
`mlink`) and `messageOf` (Android) never read it as markup, so a sender can't put a link under words of their
choosing. The one exception is Google's own notes, which arrive as HTML: `MessageText.PlainText` keeps their words
and drops their links, while Android still shows them with their tags. Hermes replies are Markdown, and `LinkWords` on
each side reads the whole drawn line and refuses a link where the line names another site, so touching links are judged
as the one name they read as. An address ends where the link finder ends it (`WrittenAddress` in
`MessageText` and `SharedLinks`), so a name after its comma or closing bracket is judged by itself. With nothing left out
there, it reads on into the next link. `LinkWordsChecks` and the phone's `LinkWordsTest` read the same cases.

Characters that reverse the text around them are left out only where words are drawn or copied. Edit and Forward take
the message's own text (`MessageText.OwnText`, `Message.ownText`), or saving a small fix would remove them from it.
`MessageText.Spoken` and the phone's `LinkWords.spoken` list only those: right-to-left words need the other unseen ones.

### Chats another app opens

**Invariant:** on Android, a chat opened by a share or an `sms:` link stays unread until the person touches it or types.
Any app or web page can send either one. Both open through `OpenRequest`, which says who asked as the chat opens, and
`ReadGate` holds the read for that visit, also when the chat becomes part of a merge meanwhile. The visit ends once no
screen shows the chat (`ComposerSession` counts them), so unfolding the phone doesn't end it. Asking for the chat by
name ends the hold: a tapped notification, its row or a search result. `OpenRequestLineTest`, `ReadGateTest`,
`ComposerSessionTest` and `LiveInboxTest` check it.

### Rate limits

Limits protect the accounts and aren't tuning knobs. Directory search is paced in `PacedDirectorySearch` and in
Presentation's `RemoteContactSearch`. Instagram's background reads draw from `InstagramReadBudget`. Each helper has its
own resume schedule. Evidence is in `docs/PROVIDERS.md`, Instagram's Decisions section.

### Diagnostics privacy

Logs and diagnostics carry counts, states, one-way tags and allowlisted names. `HelperConnection` logs fixed words,
file names, counts and exit codes, never a helper's output line. `ProtocolDiagnosticsChecks` checks that a helper's
diagnostics carry nothing the helper wrote. `docs/development.md`'s Diagnosis section shows how to read them.

### The outbox

A send gets a client operation id and goes through `OperationJournal`, so asking again is answered rather than done
twice. A send whose answer was lost stays in the outbox until the service's copy of the message or `ops.status`
settles it. One the journal can't settle becomes a `refused:` row in `ServerUnsettledSends`, which every device shows.
See "Outbox" in `docs/GLOSSARY.md`.

### Cancellation

A `cancel` frame signals the request's token and nothing more. A request that hadn't finished answers `cancelled`, and
one that had answers its result. A request that changes something at a service, such as a send, a reaction or a read
mark, outlives its connection for a grace period, so a dropped connection doesn't leave a half-done change.
