# Working on Message Link

Message Link runs on Windows 11 (WinUI 3, .NET 10), Android and in a terminal (`mlink`).
Read `AGENTS.local.md` if present. In a worktree, use the main checkout's copy (first in `git worktree list`).
This optional, gitignored guide takes precedence where it is more specific.

## Read first

- Check [CONTRIBUTING.md](CONTRIBUTING.md) and search GitHub issues, including those closed as not planned,
  before proposing work. Report security problems privately through [SECURITY.md](SECURITY.md).
- Use the [glossary](docs/GLOSSARY.md). Read the relevant [provider notes](docs/PROVIDERS.md) and
  [research](docs/research/) for your area.
- Read the relevant guide for [development](docs/development.md), [Android](docs/android.md),
  [native probes](docs/probes.md) or [releases](docs/release.md). Read [testing](docs/testing.md) before any check.

## Live-account safety

- Use invented data. For Windows UI work, run `powershell -NoProfile -File tools\Run-DevBuild.ps1 -Preview`.
  Never launch a development copy without an isolated `MESSAGELINK_DATA_ROOT`. Restore backups only in a scratch
  root. The Debug window refuses an ordinary launch without a data root.
  Debug `mlink`, `MessageLinkServer.exe` and Release builds can reach real data.
- Test `mlink` only against the [sample server with isolated client folders](docs/development.md#mlink).
  A bare `mlink` can launch the installed client and send for real. Never pair with a real service or
  server, register a real device, sign in to Tailscale or replace a saved session as a test.
- Opening the app can reopen a conversation and mark it read. Scrolling to the bottom can do the same.
  Never send, reply, react, edit, unsend, delete, mark read or type in a real conversation as a test.
  Instagram can show typing. Its New chat sends a first message and a new group is visible to every member.
  Never test or retry either action on Instagram.
- Never automatically resend after an interruption. The first send may have succeeded.
- Preserve search, poll and resume limits (`RemoteContactSearch.cs`, `InstagramReadBudget` and helper schedules).
  Don't speed up retries or add Instagram reads. Instagram helper diagnostics require `--read-only`.

## Privacy

- This repository is public. Keep secrets, personal paths, hostnames, accounts and local data (including
  `%LOCALAPPDATA%\Message Link`) out of files, history, issues and pull requests.
- Never read, print or log credentials, cookies, session files, message bodies, contact details or phone numbers.
  Limit diagnostics to counts, states, one-way tags and allowlisted names.
- Messenger device databases and Tailnet state are identities. Never copy them or include them in backups.

## Server rules

- Only the selected server runs messaging providers. The Windows app uses a network server or a named pipe to
  `MessageLinkServer.exe`, which it starts as the signed-in user if needed. Cached data can appear offline.
  Never run a second server or an independent app session on the same accounts.
- Only the welcome sample, Debug previews (including Store screenshots) and in-app probes bypass the server
  for invented conversations. The shell, tray and session-end scripts use a scratch server.
- Keep messaging behavior in the shared `MessageLink.Server` engine. Windows and Linux (`messages-server`) both
  call `ServerComposition.Compose` and share the network listener and server page code. Paths, key protection,
  sign-in, available services and page wording can differ.
  The [contract harness](docs/testing.md#contract-harness) checks the engine, transports and selected host paths
  without starting either server program.
- The server owns merges, labels, read state, drafts, snoozes, saved messages, shared send outcomes and scheduled
  sends. Clients track pending sends in the outbox and keep local copies of shared state. Keep window layout,
  notifications, tray, hotkeys and caches on the device.
- Servers never replicate to each other. To move accounts, take the old server offline before restoring its backup
  on the new server, then sign in again. Joining an existing server is a client operation.
- Both hosts build with the Windows app's version. The Linux image carries it as metadata and has a separate
  build tag. Clients and servers negotiate an integer protocol version. Keep the wire language-neutral with JSON
  frames and string enums over WebSocket or local named pipe. Read and update the [wire contract](docs/protocol.md)
  with any protocol change.

## Layout

Read [ARCHITECTURE.md](ARCHITECTURE.md) before changing an unfamiliar project. Google Messages, Messenger,
Google Voice and Instagram use Go helpers. Hermes Agent uses HTTP or HTTPS.
Target a device in every `adb` command (`adb -s emulator-5554` or `adb -e`).

## Build and test

Start with the [test policy](docs/testing.md#policy). Some [focused checks](docs/testing.md#--only-runs)
can build just the contract project and its dependencies, even in a fresh checkout.

For a full Windows build, follow the [Windows build](README.md#build) for prerequisites and all five helpers.
Rebuild each changed helper (Instagram shown below). To stop development copies, use
`powershell -NoProfile -File tools\Stop-MessageLink.ps1` instead of `Stop-Process`. This can stop other worktrees'
copies. Reserve `-Installed` for immediately before an install.

```powershell
powershell -NoProfile -File helpers\Instagram\Build.ps1
dotnet build MessageLink.slnx -p:Platform=x64
```

After a successful build, [require Python](docs/development.md#building-and-checking) for full coverage.
Use focused checks while working. Follow the [test policy](docs/testing.md#policy) to check the final code
once locally and report the result in the pull request. Reuse it when the inputs are unchanged.

```powershell
dotnet run --project tests/MessageLink.ContractTests --no-build                # full, parallel
dotnet run --project tests/MessageLink.ContractTests --no-build -- --serial    # full, one process
dotnet run --project tests/MessageLink.ContractTests --no-build -- --only Instagram,Receipt
```

Keep libraries, vendored copies and pseudo-version pins at upstream's latest. Explain exceptions. Commit each
.NET project's `packages.lock.json`, publish with locked restore and fail builds on known NuGet vulnerabilities.

## Names

Use **Message Link** in the product, `MessageLink.*`, `messagelink.local/*` and `MESSAGELINK_*` in code.
The Windows app is `MessageLink.exe`. The Android release ID is `com.natvlabs.messagelink`.
Preserve compatibility names such as `messages-server`, `Messages server private state v1`, `messages-join-v1`
and `MESSAGES_*`.

## Product and wording

- Keep the Windows UI native and polished. Reserve WebView2 for sign-in and the PC's server page.
  Treat an unconfirmed capability as unavailable.
- Follow Windows setup wording. Name the action in the title, then give the facts in one or two sentences
  in the person's terms.
  Use American spelling and "Learn more" links. Omit slogans, reassurance and filler.
  List Google Messages, Messenger, Google Voice, Instagram and Hermes in that order.
- Update the [F1 guide](src/MessageLink.Presentation/Help/guide.md) for every visible change.
  `HelpGuideChecks` checks shortcuts against the guide and terminal commands against `mlink`'s `/help`.

## Code design

Prioritize live-account safety, then privacy, then performance and stability, then ease of maintenance.

- Hide behavior behind small interfaces and test through them. Introduce an interface only for a second implementation.
- Remove dead code, one-caller wrappers and stale guards first. Fix the cause. Guard only legitimate states.
- **One owner per rule.** Name the owning module. If three places repeat the steps, move the behavior there.
  A second fix to the same rule belongs in that module.
- Model states and transitions with types. Validate at boundaries. Move every caller and remove the old interface
  in the same change. Migrate saved data safely.

## Working in this repo

- Keep unrelated changes separate. Fold review fixes into their change before pushing. Each finished change
  reaches `main` by squash-merging a reviewed pull request. A merge does not authorize a release.
- Write a command of at most 72 characters as the subject, naming the user impact where possible.
  After a blank line, explain why and which checks passed in fewer than 1,000 characters. Omit test history
  and internal details. Avoid em and en dashes in commit messages and added Markdown.
- Preserve line endings. Write UTF-8 from PowerShell. Before deleting a worktree or folder, unlink directory
  reparse points with `[IO.Directory]::Delete($link, $false)` to protect their targets.

## Documentation

Document only what the code cannot show. Record service observations by version, measurements, failed approaches,
decisions and their reasons, and safety rules. Follow [the decision guide](docs/agents/domain.md) instead of
creating `docs/adr/`.

Follow the [issue guide](docs/agents/issue-tracker.md#what-an-issue-is-for) to decide when the pull request
is enough and which review findings need a separate issue. Keep security reports private.
