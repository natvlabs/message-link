# How Message Link is tested

Every layer that checks Message Link, what each one catches and leaves out, and the rules for running them.

- **Contract harness** (`tests/MessageLink.ContractTests`): about two minutes in parallel shards and ten with
  `--serial`. It holds the server engine both servers run, the protocol over three transports, the Windows app's logic
  and `mlink`.
- **`--only` runs**: the suites and checks whose names hold a word, for working on one area. They never count as a
  full run.
- **Windows checks** (`tools/MessageLink.WindowsChecks`): checks of app code that needs Windows' own APIs. A full
  harness run includes them, except the waveform checks.
- **Native probes** (`src/MessageLink.App/Probes`, Debug builds only): history, merged, message and navigation on
  synthetic services, plus the shell, tray and session-end scripts. They open windows.
- **Android** (`android\Build.ps1`, `android\Test-Protocol.ps1`): JVM tests, run against the sample server and the
  harness's shared fixtures.
- **Sample server** (`tools/MessageLink.SampleServer`): the real network door over made-up people on four made-up
  accounts. A fixture for the Android tests, `mlink` and the server page, not a suite of its own.
- **Go helper tests**: Messenger, Google Messages, Instagram, Google Voice, the tailnet door and the PC node, each run
  by its `Build.ps1`.
- **Video decoder** (`docker/messages-server/video-still/tests`): attacks the Linux server's decoder isolation from
  inside, then decodes real, damaged and hostile samples. Run by the server image's build, which fails with it.
- **Hooks** (`.githooks`): pre-commit and commit-msg refuse dashes, private words, phone numbers and malformed
  messages; pre-push refuses a push to `main` of anything but documents.
- **GitHub Actions** (`.github/workflows`): the Checks workflow runs on manual dispatch only.
  It checks locked restore, read-only Go module builds and the SDK pin. The Windows job builds all five
  helpers and runs the full contract suite with Python.
  The server image workflow runs the install and Hermes self-tests.

## Contract harness

**What it catches.** Both servers run `MessageLink.Server`, so the harness checks one engine for both. The suites that
can fail on one kind of connection alone run three times: in process, over a real named pipe and over TCP+TLS, each its
own catalogue entry, so a transport difference fails a named suite. A suite about rules above the connection runs once.
A suite that needs a server builds it with `HarnessServer`, which assembles it through `ProtocolServer.Compose` as both
servers do; a suite that checks the dispatcher alone keeps a bare one and says why beside it. `LinuxServerChecks` links the Linux server's composition, keys and refusals
and runs them on Windows. The `protocol-wire-<n>.json` fixtures hold the wire as a peer outside .NET sees it. The current
wire is compared with the oldest supported protocol's and the installed release's, so a change to a method, event or row
shape that breaks either fails. Shared fixtures in
`Fixtures/` (account health, the phone's shared rows, a sealed push) are read by the phone's tests too, so the PC and
the phone are held to the same cases.

**How to run it.** The commands are in AGENTS.md, "Build and test".

- A run splits `SuiteCatalogue.cs` into shard processes, about a third of the cores (`--shards <n>` sets it), each
  with its own `%TEMP%` and data root, by the times in the catalogue. A new suite goes in that catalogue, never inside another
  suite: a run fails on a `*Checks` type that is neither listed nor marked `NotASuite`.
- `--serial` runs everything in one process, for an ordering or load problem. Both modes count the same checks and
  print a `SUITE` line per suite. Refresh the catalogue's times from a `--serial --times` run when the shares drift
  apart.
- A full run ends `ALL <n> checks passed` and records a pass for its tree, which a pull request can name.
- A run holds the PC's harness lock and locks the harness's bin. `dotnet build` then fails MSB3027 and `--no-build`
  runs the old binaries. Leave the run going, build to a scratch `-p:OutDir=` and run `--only` there. Suites that
  look for the repository root fail there.
- Trust a log as a gate only when the test dll is newer than the last commit. The run's first line says when the
  harness was built.
- `Select-String` ignores case, and PASS lines contain "failed", so gate with `-CaseSensitive`.
- Run it alone. Timed waits fail beside a publish or another harness run.

**What it leaves out.** No check reaches a real service or account. Real people are on the other end, and a test send
can't be taken back. Helpers and Chrome are fakes (`FakeHelper.cs`, `ChromeFakes.cs`). The Linux server program itself
isn't started, because the harness runs on Windows; it is smoke-tested under WSL. Windows-only APIs are left to the
Windows checks and the windows themselves to the probes. Two modes run by hand only, never in a run: `--smb-fixture`,
and `--hermes-live` against a throwaway Hermes test profile named in `MESSAGES_HERMES_LIVE_*`.

## `--only` runs

**What it catches.** The suites and top-level checks whose name holds one of the words, case ignored
(`--only Instagram,Receipt`). `StandaloneChecks` always runs, and its checks match by their own names.

**How to run it.** If the selected checks need only the contract project and its dependencies, let
`dotnet run` build them. For example, check the shipped F1 guide in a fresh checkout with the
[pinned .NET SDK](../global.json) on Windows. No Go helper or app build is needed for this suite.

```powershell
dotnet run --project tests/MessageLink.ContractTests -- --only HelpGuideChecks
```

Check the exit code and the matched names in the `ONLY` result. The run fails if nothing matches.
Use `--no-build` only after building the current inputs successfully.

Build the [Windows solution](../README.md#build) first for checks that inspect other build outputs.
For example, `CompositionFixtureChecks` needs the Debug app and `LinuxServerChecks` reads the Linux
server assembly. A contract project build alone can leave those files missing or stale.
`tools\Release.ps1 -Suites <words> -NoPackage` also builds the solution first.

**What it leaves out.** Everything else. It records no pass.

## Windows checks

**What it catches.** App code the harness can't compile because it needs Windows' own APIs: user-bound state
protection, the pasted-photo encoder, the white background a re-encoded photo's transparency gets, the protected
notification records, the tags and groups notifications are shown or scheduled with, the count of helpers left running from the
install folder, and the size a recording is decoded to for its waveform.

**How to run it.** A full harness run starts the built program and fails if it is missing or older than its source. It
leaves out the waveform checks, which time decodes: after changing the waveform, run
`dotnet run --project tools\MessageLink.WindowsChecks -- recordings`. Without `-- recordings` the program runs all of them
and leaves scratch records under `.local\notification-store-check` in the folder it is run from. Don't add a check that
uses `MediaTranscoder` in a loop: Windows makes a graphics device for each of its jobs, and enough of them at once can
take the display driver down.

**What it leaves out.** Real data. It uses synthetic data and never reads the clipboard or the app's data folder.

## Native probes

**What it catches.** What only a running window shows: layout, scrolling, frame timing, focus, the tray and the
session's end. `docs/probes.md` lists each probe's area and how to run it.

**How to run it.** `tools\Run-Probes.ps1` for history, merged, message and navigation; `tools\Probe-Shell.ps1`, `Probe-Tray.ps1`
and `Probe-SessionEnd.ps1` for the rest.

- Probes on a stale build pass quietly and skip newer sections, so check `MessageLink.dll`'s time, not the exe's.
  `Run-Probes.ps1` refuses an old build. Rebuild with `--no-incremental`.
- Failures that move between runs usually mean someone is using the PC (`app.log` shows activity).
- The merged probe registers its own synthetic avatar and attachment services. Light-theme oddities where code reads
  `Application.Current.Resources` are probe artifacts.

**What it leaves out.** Servers and accounts. The layout probes run on synthetic services, and the shell, tray and
session-end probes on a scratch server. Release builds compile no probe (`tools\Test-NoProbes.ps1`).

## Android

**What it catches.** The phone's protocol client against a real sample server on the PC's JVM, and the phone's own
reading of the harness's fixtures (account health, shared rows, saved messages, a sealed push).

**How to run it.** `android\Build.ps1`, then `android\Test-Protocol.ps1`, which also compiles the tests that need a
device. `-WriteFixture` rewrites the shared-rows fixture after a deliberate change. `docs/android.md` covers the tools,
the emulator and the device tests. After changing `tools\Test-AndroidPaths.ps1`, which keeps local paths out of the
native libraries, run `powershell -NoProfile -File tests/android-paths.ps1`.

**What it leaves out.** The Tailscale node's native half, which a JVM can't load, and loopback. Loopback is `::1` on
Android and 127.0.0.1 on the JVM, so a JVM pass proves nothing about it. Screens are reviewed on the emulator by hand.

## Sample server

**What it catches.** Nothing by itself. It gives the Android tests, `mlink`, the server page and a development copy a
real server to talk to with nothing real behind it. `docs/development.md`, "Sample server", covers running it.

**What it leaves out.** Every service. Its accounts and people are made up, and its pushes go to a folder instead of
Firebase.

## Go helper tests

**What it catches.** Each helper's own logic and the patches on the upstream libraries. Messenger's and Google
Messages' builds also test the upstream package they patch.

**How to run it.** `helpers\<Name>\Build.ps1` runs `go test` before it builds and stops when a test fails.
`Build-Linux.ps1` compiles the Linux tests without running them. Run `go test ./...` under WSL for those.

**What it leaves out.** The services themselves. Instagram diagnostics use the helper's `--read-only` mode.

## Hooks and continuous integration

**What it catches.** `commit-msg` refuses a subject over 72 characters, a body of 1000 characters or more, an em or en
dash, and a word from the maintainer's private list. `pre-commit` refuses those words in staged files, real-shaped
phone numbers in added lines and dashes in added Markdown lines. `pre-push` refuses a push to `main` that changes
anything but Markdown outside `src/` and `tests/`. Everything else goes through a pull request.
Turn the hooks on once per clone with `git config core.hooksPath .githooks`.

**What it leaves out.** Merges on GitHub run no local hook, and `--no-verify` skips them.

### Optional GitHub checks

Use **Actions > Checks > Run workflow** for an optional independent run on a selected ref. The Windows
job prints the commit, tree and harness result. Image builds and security scans have separate triggers.
Review the full diff of an outside contribution before building it. Use a disposable machine without
accounts or secrets for that build.

### Dependency updates

Check affected dependencies locally before merging. For NuGet, run
`dotnet restore MessageLink.slnx --locked-mode -p:Platform=x64`. For Go, follow the `go-modules` job in
[Checks](../.github/workflows/checks.yml) to verify modules and build read-only for each target,
including dependents. For SDK changes, compare every SDK image version in the server Dockerfile
with `global.json`. Record the results on the PR.

## Policy

- **While changing behavior**, run the affected suites with `--only`. Rebuild each changed helper with its
  `Build.ps1`. For Android changes run `android\Build.ps1` and `android\Test-Protocol.ps1`.
  For changes to window behavior or uncertain layout effects, run affected native probes once per approved batch on invented data.
- **Before merging**, check by risk. Record the tested revision, results and any gaps in the pull request.
  GitHub does not enforce a local pass.
  - An isolated cosmetic edit, such as one control's font weight, needs no tests or probes. XAML bindings, shared
    styles and any change whose impact is uncertain are not cosmetic.
  - A behavior change needs focused checks that show the new behavior.
  - Shared, high-risk or uncertain changes need the full local contract harness with Python and the other
    applicable checks above, once on the final code combined with current `main`.
  - Ordinary prose and a version bump alone need no app run. Check links and examples in guides.
    Android-only changes use the Android checks above.
  - `RepositoryHygiene` looks for real phone numbers in every Markdown file. Some files have a suite of their own too,
    named here by its `--only` word: the in-app guide is `HelpGuide`, `docs/protocol.md` is `ProtocolDoc`, `SECURITY.md`
    is `SecurityPage`, `THIRD_PARTY_NOTICES.md` is `HermesClient`, the server README is `ServerLimits,SpaceReset` and
    `integrations/hermes-messagelink` is `HermesReportScript`.
- **Reuse a pass** when the inputs are unchanged. If either branch moves, check the diff and rerun the
  checks the changed inputs need.
- **After merging**, do not repeat the suite or probes for landing or packaging.
- **A bug fix starts with a failing test.** Write the check that goes red on the bug, then fix it.
- **Checks drive a module through its interface.** A check asserts what a caller or a person sees, never the text of
  the source. Repository-wide rules such as phone number checks are the exception. A change that
  keeps behavior and still fails a check shows the check is wrong: rewrite it through the interface in the same change.
  The harness's fakes (`FakeHelper`, `IHelperLauncher`, the sample providers) are the seams to drive. A window's
  behavior is checked by its view model or a native probe.
- **One fake per port.** A port's plain fakes (a token store, the protectors, in-memory state, an idle or queued feed,
  the dispatchers, a listed reader, a refusing sender) are defined once, in the harness's `Fakes/`, and every suite
  uses those. A fake that records or scripts behavior for one suite stays in that suite. The repository's root is
  `RepositoryRoot()`.
- **SLOW at 5 s.** A check that takes over 5 s fails the run with `SLOW`. Set the timer the check waits on short
  (`Quick.cs`, or the timer's property in the check) instead of raising the budget. When a full run's only trouble is a
  slow check, the run repeats that check's suite once by itself and fails only if a check there is over 5 s again. This is
  for the time budget alone. A check that fails is never repeated.
- **Flaky checks.** Timed harness checks can fail under heavy load, which is why a run stays alone. Probes fail with
  the displays asleep, the mouse moving, over Remote Desktop, or behind other windows. Keep the output and
  report failures instead of repeating a batch.
- **No live-account tests.** AGENTS.md, "Live-account safety", is the rule. A case only a real account shows is
  reported as untested.
