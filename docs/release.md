# Store package and release

How a Windows release is built, checked and packaged, how the source of a build is published, how the Linux
server image and package reach their channels, and how the Android app reaches Google Play's testing tracks. The
Windows release needs the Windows SDK (makeappx, makepri, signtool).

## The Store package

The Store package is the only Windows form. A Store uninstall runs none of the app's code, so the app keeps nothing
outside its data folder and an uninstall leaves nothing behind.

`installer\Publish-App.ps1` publishes Release x64 to `artifacts\publish`. Bump `<Version>` in
`src\MessageLink.App\MessageLink.App.csproj` for an application release. The publish refuses to run unless these are
present:

- All four helper binaries, each built from its current source. Every `Build.ps1` writes `bin\<exe>.source-sha256`
  (`tools\HelperStamp.ps1`), and the publish names each helper whose stamp is missing or stale.
- All 13 `.xbf` files and `MessageLink.pri`.
- The license and notice files. The publish regenerates the third-party listing in `THIRD_PARTY_NOTICES.md` from the
  helpers' embedded module lists and the lock files (`tools\New-ThirdPartyNotices.ps1`, deterministic, about 1.5 s).
  Commit the file whenever it changes.
- `SMBLibrary.dll`, with its license texts, replacement notice and exact source archive in `licenses\SMBLibrary`.

It publishes .NET and the Windows App Runtime self-contained (about 116 MB), and it refuses a publish folder that still
holds a `MessageLink.App*` file. `installer\New-AppIcon.ps1` regenerates `Assets\AppIcon.ico` from
`assets\app-icon.png`.

`installer\Build-StorePackage.ps1` makes `artifacts\store\MessageLink-Store-<version>.msix` from that folder. This is
the upload file, and it is unsigned because the Store signs what it publishes. With `-StoreIdentityTest` the script
also makes `MessageLink-StoreSigned-<version>.msix` and its `.cer`, the same package signed for sideloading.
`tools\Test-StorePackage.ps1` installs the StoreSigned copy into Windows Sandbox and runs the certification kit. It puts
a window on screen for several minutes. Run `powershell -NoProfile -File tests/store-package.ps1` to check its crash
report offline.

mlink, Message Link in a terminal (`src\MessageLink.Terminal`), ships in two places:

- On Windows, the publish puts its build (ahead-of-time compiled, on the app's Windows framework) beside the app and
  the server, and refuses any shared file that differs. The Store package declares the `mlink.exe` alias and a Windows
  Terminal extension. `Build-StorePackage.ps1` prints the extension's fragment with `mlink terminal-profile`.
- On Linux, the server image and `tools\Build-ServerTarball.ps1` carry its linux-x64 build beside `messages-server`,
  linked as `/usr/local/bin/mlink` (`docker exec -it messages-server mlink`).

The Store package installs its own Store updates through the Store's API. It starts with Windows and lives in the tray,
and the Store cannot replace a package in use, so it asks the Store about once a day, downloads silently, installs once
it is in the tray with nothing pending, and comes back in the tray (`docs/research/store-updates.md`). The sideloaded
StoreSigned package never asks.

## The test certificate

Every StoreSigned build is signed with one test certificate kept on the build PC, so a PC trusts it once rather than
once per release. `Build-StorePackage.ps1 -StoreIdentityTest` finds it in `Cert:\CurrentUser\My` by its friendly name,
"Message Link test signing", and its subject (the Store publisher's), and makes it the first time: five years, code
signing only, its private key not exportable. The private key never leaves the build PC; only the public `.cer` goes
beside each package. When the certificate kept has under 60 days left, the build makes a new one and warns, and every
PC then trusts the new `.cer` once more.

A PC trusts it from an elevated prompt:
`Import-Certificate -FilePath <cer> -CertStoreLocation Cert:\LocalMachine\TrustedPeople`. The user store is refused
(0x800B0109). `installer\Install Message Link.txt` gives the install steps for a person receiving the package, and the
command that removes earlier per-release certificates: everything with the Store publisher's subject except the current
thumbprint, which is filled in when the package is copied out.

## Installing the test package

Build it with `installer\Build-StorePackage.ps1 -StoreIdentityTest` (or `-SkipPublish` over a publish already made).
Stop Message Link first (`tools\Stop-MessageLink.ps1 -Installed`, or quit from the tray), then, once its certificate is trusted,
`Add-AppxPackage -Path artifacts\store\MessageLink-StoreSigned-<version>.0.msix`, which needs no elevation. It upgrades
an earlier test package in place. Its data is in the package's LocalState, and nothing updates it. Remove the test
package before a real Store install (`installer\Build-StorePackage.ps1`, header).

## Release.ps1

`tools\Release.ps1 -Bump` prepares Windows packages from locally verified code. It checks the protocol
fixture, stops development copies, bumps the version, rebuilds stale helpers, builds the solution and
runs `installer\Build-StorePackage.ps1 -StoreIdentityTest`. Helper rebuilds include their own Go checks.
Packaging keeps its validation and signing steps. It runs neither the contract harness nor desktop probes.

Use `-Version <version>` to rebuild a chosen version. Use `-NoPackage` to build without packaging.
Only an explicit `-Suites <words> -NoPackage` runs selected contract checks.

## Source offer

The helpers link AGPL code (the mautrix bridges), and the code written here is AGPL-3.0-or-later (`LICENSE`), so every
build that ships points at its own source in this repository (`Core\Services\SourceCode.cs`):

- A server image's page links to the commit it was built from (the image's `MESSAGES_REVISION`), which is on `main`.
- Settings > About's "View source" opens the release's `v<version>` tag. The release commit comes after `Release.ps1`,
  so the tag is made by hand once its pull request is merged (step 7 below); until then the link finds no tag.
- Builds made before the move to this repository link to `wrenchware/message-link-source`, which is archived with its
  tags and releases.

## Server image channels

The image has one moving tag, `latest`, and it moves only at a release the maintainer asks for, usually with a
Windows release. Only the release build publishes an image. Promotion moves the tag and publishes the Linux package.
Until 0.1.513 every build became `latest` and published a release, which made about fifteen releases a day of one
version while work went on.

Image builds and promotions run on GitHub's hosted runners (`ubuntu-24.04`) in `natvlabs/message-link`.
Only dispatches on `main` can publish. A BuildKit container builds the image, and the Actions cache (`type=gha`)
keeps layers between release builds. Packaging reads the image's files through a separate BuildKit container
(`package-linux.sh`).

### Testing the image

`.github/workflows/messages-server.yml` tests pull requests to `main` that touch the image, its inputs or the
release workflow and scripts. The read-only job builds for Linux x64 without logging in, signing, pushing or
saving the image. Keep this check optional because unrelated pull requests skip it. Pushes and schedules run
no image build. Run `powershell -NoProfile -File tests/server-release.ps1` to check the release script offline.

### Releasing the server

After the release commit is merged, `tools\Publish-ServerRelease.ps1` fetches `origin/main` and dispatches the
image workflow on `main` for that SHA. The workflow checks the SHA before building, fetches current Chrome and
publishes a signed image under its exact tag, `:sha-<commit>-run-<run>-<attempt>`. The script waits for the run
ID returned by GitHub, checks the result and commit, then dispatches `messages-server-promote.yml` with that
tag and waits for its run. If the build fails or `main` advances before the build dispatch, promotion stops.

Use `-Commit <sha>` to pin the intended revision. If it is already behind `main`, the script can only use an
existing successful build of that same commit. A fresh build on `main` would sign a different revision.
`-DryRun` also requires an existing build of the requested commit, even at the tip. Both stop if none exists.
Promotion checks that the registry still holds the signed image. Never substitute a nearby commit.

### Stable

`latest` is the stable tag. The Community Applications template and `install-unraid.sh` follow it. Only
`.github/workflows/messages-server-promote.yml` moves it, and only when run by hand: by `Publish-ServerRelease.ps1`
for a release, or to roll back from Actions, "Message Link Server promote", Run workflow on `main`, with a build's
exact tag or digest.

The promote workflow points `latest` at the image's digest with `docker buildx imagetools create`, without rebuilding,
and then checks that `latest` names that digest. It refuses:

- an image that no run of the image workflow on `main` published;
- a commit that is no longer on `main`;
- anything other than an image index, the form that is copied unchanged;
- an image that this repository's image workflow did not sign (keyless cosign) on `main` at its tag's commit. Builds
  signed under the earlier repository therefore can't be rolled back to.

It moves `latest` and publishes the Linux release with the run's own token, and it reads the signing key from the
`release` environment. It runs in the image workflow's concurrency group, so it never runs at the same time as a
publishing build or its cleanup. GitHub cancels a waiting run when another joins the group, so a
rollback cancelled that way has to be run again.

Current apps refuse a server older than protocol 38, the first public release's (0.1.514), so don't roll back past that
release. A server older than protocol 35 also hands devices none of the refused-send warnings in its saved data, which
protocol 35 renamed from `outbox:` to `refused:`. They come back once the server is updated again, which also renames
the warnings the older server made.

### Linux package

Each move of `latest` also publishes that image's Linux package as a release of this repository. The release is tagged
`server-<12 hex>` at the image's commit, titled "Message Link Server <version>" and marked latest. It holds
`messages-server-<version>-linux-x64.tar.gz` and its `.sha256`, the same package again as
`messages-server-linux-x64.tar.gz` with its `.sha256`, and that commit's `install-proxmox.sh`. The package holds the
image's own `/app` rather than a rebuild, with the install files of the same commit, in the layout
`tools/Build-ServerTarball.ps1` uses. `docker/messages-server/release/package-linux.sh` builds it and `publish-linux.sh`
makes the release. `install-proxmox.sh` and the Linux nightly update download from the stable addresses:

- `https://github.com/natvlabs/message-link/releases/latest/download/messages-server-linux-x64.tar.gz` (and
  `.sha256`)
- `https://github.com/natvlabs/message-link/releases/latest/download/install-proxmox.sh`

Hosts installed before the move to this repository follow `wrenchware/message-link-source` and keep its last release.
Running `install-proxmox.sh` again, or the new package's `install.sh`, moves them to this repository's address. No other
release made here is ever marked latest, since these addresses follow latest.

The workflow checks the job's token and the package before it moves any tag, and publishes the release only after it
has verified the stable tags. The repository's releases are immutable: once a release is published, nothing can be
added to it, replaced in it or removed from it, and its tag can't move. So the workflow makes the release as a draft,
adds every file, and only then publishes it as latest. A release that already exists is only marked latest again, with
its files untouched, so servers comparing the `.sha256` don't reinstall.

If publishing fails after `latest` moved, the run is red. Re-run the failed job: it points `latest` at the same digest
again, adds the files its draft lacks and publishes the draft. If the draft holds a file with different bytes, delete
the draft on GitHub before the re-run.

### Dry run

Run workflow with "Dry run" ticked builds and checks the package from the given build and keeps it for seven days as
the run's artifact `messages-server-linux-x64`. A dry run moves no tag and publishes nothing. It stays out of the image
workflow's concurrency group, so it never cancels a waiting build.

### Package signing key

Every Linux package carries an SSH signature (`.sig`, namespace `message-link-package`). The key is the secret
`MESSAGES_PACKAGE_SIGNING_KEY` in the `release` environment, which only `main` can deploy to, and it is never
committed. `update.sh` and `install-proxmox.sh` carry the public key (`signer=`) and install nothing it didn't sign.
The `.sha256` comes from the same release as the package, so it proves only that the download is complete. A new key
means changing `signer=` in both scripts. Servers pick up the new key from the first package that carries it, which
the old key still signs.

### Rebuilds, failures and rollbacks

- Releasing a commit whose Linux release already exists only marks that release latest again.
- If promotion fails, check whether `latest` moved before retrying. Re-running the failed promotion uses the
  same digest. Starting the script again at the tip builds a new image.
- To roll back, run the promote workflow by hand with an older build that the package registry still holds. The
  cleanup keeps the newest three images, every image from the last ten days, and whatever `latest` names. The older
  build's Linux release becomes the latest again, and is made if it is missing. A Linux host's nightly update refuses a
  version older than the one it runs, so a host takes a rolled-back package only with `MESSAGES_ALLOW_OLDER=1` in
  `/etc/messages-server/update`.

## Google Play

`tools\Publish-AndroidRelease.ps1` uploads the Android bundle to internal testing and promotes it from there to closed
testing (Alpha), from a shell and without Play Console. It needs only Windows PowerShell and Git. It has no way to reach
open testing or production.

### Releasing the app

Each `-Submit` publishes to testers and needs its own approval, naming the version code and the checksum.

1. Build from a clean checkout of a commit on `main` with `powershell -NoProfile -File android\Build.ps1 -Play`. It
   prints the version code and SHA-256, and writes the build record `app-release.aab.json` beside the bundle in
   `android\app\build\outputs\bundle\release`. Keep the two files together. The next build replaces them.
   The build and the upload both refuse a bundle whose native libraries hold a path from the PC that built it.
2. See what each track holds. This only reads:
   `powershell -NoProfile -File tools\Publish-AndroidRelease.ps1`
3. Write the release notes as a UTF-8 text file of at most 500 characters, then rehearse the upload:
   `powershell -NoProfile -File tools\Publish-AndroidRelease.ps1 -Bundle <aab> -Sha256 <hash> -Notes <file>`
4. Once approved, run the same command with `-Submit`.
5. Try the build from internal testing. Then rehearse the promotion, which keeps the notes and uploads nothing:
   `powershell -NoProfile -File tools\Publish-AndroidRelease.ps1 -Promote <version code> -Sha256 <hash>`
6. Look at Publishing overview in Play Console for changes that were never sent for review, such as listing edits. The
   API cannot list those, and a commit can send them along.
7. Once approved, run the promotion with `-Submit`. Google reviews it, and then it goes to the Alpha testers unless
   managed publishing is on. Step 2's command shows where the review stands.

A rehearsal does everything except commit: Google checks the release inside an edit, a private draft that the script
then deletes. The exit code is 0 for read, rehearsed, published or in review, 1 for stopped with nothing published, 2
for sent but not confirmed and 3 when a person has to decide. After a 2, run step 2's command and never send again
before it answers. An edit made in Play Console during a run discards the script's edit, so the run stops.

The script stops with a 3 when a release was rejected, waits unsent or waits for managed publishing, and it promotes
nothing while another release is in review. Settle those in Play Console. An internal upload during an Alpha review is
left to Google to allow or refuse. Which of the two it does is not verified yet.

### Setup

Done once by the account's owner. Each step creates an account, a credential or access, so each needs approval first.

1. In Google Cloud, create a project for this alone and enable the Google Play Android Developer API in it. It needs no
   billing and no link to Play Console.
2. In that project, create a service account with no roles. Keep its address within 64 characters, the limit for a
   certificate's name.
3. Make its key on the PC that releases, valid for a year:

   ```powershell
   $key = New-SelfSignedCertificate -Subject 'CN=<service account address>' -FriendlyName 'Message Link Play publishing' `
       -CertStoreLocation Cert:\CurrentUser\My -KeyAlgorithm RSA -KeyLength 2048 -KeyExportPolicy NonExportable `
       -KeyUsage DigitalSignature -NotAfter (Get-Date).AddYears(1)
   $public = [Convert]::ToBase64String($key.RawData, 'InsertLineBreaks')
   Set-Content play-publishing.pem "-----BEGIN CERTIFICATE-----`n$public`n-----END CERTIFICATE-----" -Encoding ascii
   ```

4. In the service account's Keys tab, choose Add key, Upload existing key, and give it `play-publishing.pem`. That file
   is public and can be deleted afterward. Google Cloud organizations made since May 2024 block uploaded keys by default
   (`iam.disableServiceAccountKeyUpload`). A project with no organization accepted one in December 2026.
5. In Play Console, Users and permissions, invite the service account's address. Give it no account permissions. For
   Message Link alone, give it "View app information (read-only)" and "Release apps to testing tracks", and nothing for
   production. Play Console adds "View app quality information (read-only)" itself and does not let you clear it.
6. Run the script without arguments. It should list the tracks as Play Console shows them.

The private key stays in the Windows certificate store and cannot be exported, so there is no key file to leak. Any
program running as that Windows user can still sign with it, which is why its Play permissions stop at testing. To
renew it, remove the old certificate, repeat steps 3 and 4, and delete the old key in Google Cloud. To revoke it, delete
the key there or remove the user in Play Console.

### Why the API and not fastlane

Checked in December 2026. By default a commit through the API cancels a review already under way and starts over. The
API's `changesInReviewBehavior=ERROR_IF_IN_REVIEW` prevents that, and fastlane's `upload_to_play_store` has no option
for it. fastlane also needs Ruby and supports Windows only partially. The API's own guide calls the internal track
`qa` where fastlane uses `internal`, so the script uses whichever name the app has.

Run `powershell -NoProfile -File tests/android-release.ps1` to check the script offline, against a fake Play on this PC.

## Community Applications listing

`docker/messages-server/unraid/ca/` is the whole content of a separate public template repository,
`natvlabs/unraid-templates` (Unraid's own starter, https://github.com/unraid/unraid-community-apps-starter, has the same
layout: `LICENSE`, `ca_profile.xml` and `templates/` at the root). It is not this repository: this one carries the
local-build template too, and Community Applications refuses two templates of one name in a repository. Requirements,
as of November 2026, at https://ca.unraid.net/submit/new and its help pages: a public, active GitHub repository with an
OSI-approved license, `ca_profile.xml` with a non-empty `<Profile>`, valid templates, and 2FA on the GitHub account
(https://forums.unraid.net/topic/87144-ca-application-policies-notes/, item 4). No rule there covers seccomp, named
volumes or `--user`; a support forum thread is recommended, not required.

The listing installs like any other app, with no step on Unraid's console:

- `/data` and `/keys` are Docker volumes. A volume takes the owner of the image's folder (2787); a host folder does
  not, because Unraid's Docker manager makes a missing one owned by 99:100 (`xmlToCommand` in unraid/webgui's
  `Helpers.php`) and the server could not write to it.
- Chrome keeps its sandbox through `--security-opt=seccomp=unconfined`. `chrome-seccomp.json` would be narrower, but a
  template cannot put a file on the host. Chrome opens Facebook's and Instagram's pages as well as Google's, so running
  it without its sandbox is not the default. The container keeps `--user`, `--cap-drop=ALL` and `no-new-privileges`.
  Chrome's sandbox needs unprivileged user namespaces, which Unraid's kernel allows (verified in October 2026 with the
  narrower profile). The cost: code already running as the server's account reaches more of the kernel (mount inside a
  user namespace, io_uring, keyctl), and with no userns-remap a kernel exploit is root on the host. Without the sandbox
  a renderer exploit has every sign-in at once. The listing keeps the sandbox because it needs no step on the host.
- The volumes count against `docker.img` (20 GB by default), so history and Chrome's profile do too, and Unraid's
  appdata backups never see them; the server's own backups are the backup.
- Unraid stops a container after Settings > Docker > Docker Stop Timeout (10 s unless changed), not its own
  `--stop-timeout` (`DockerClient.php` `stopContainer`), so the Overview's first step sets it to 60.
- `/backups` is optional and blank: Unraid skips a Path whose value and default are both empty, and the page offers a
  network share, which needs no mapping.

Unraid saves the template's values when a person installs and never refreshes them from the listing (`updateUserTemplate`
in `DockerClient.php` returns at once), so a changed default reaches new installs only.

Never install the listing on an Unraid that already runs `install-unraid.sh`'s container: it would reuse that
server's `messages-server-keys` volume. Try it on another machine.

The listing was submitted and approved at 0.1.532 (`wrenchware/unraid-templates`, since moved to `natvlabs/unraid-templates`). The portal installs its GitHub App
on the template repository, with read access to its contents and write access to its issues, to check the templates
and report the repository's health. The app is installed on that one repository only.

When the template or the profile changes here, copy `docker/messages-server/unraid/ca/` into the template repository
again and push it. Before that copy goes out:

1. The image the listing pulls (`latest`) is the last release (above), from a `main` that has passed the full harness.
2. The `messages-server` package is public, and the image workflow's "Refuse an existing package that is not public"
   step stops a build if it ever turns private again.
3. A changed default reaches new installs only (above).

## community-scripts listing

Message Link Server does not yet meet the application requirements of the Proxmox VE community scripts
(https://community-scripts.org/scripts), listed in the "Application Requirements" of the pull request template at
https://github.com/community-scripts/DevScripts. Until it does, `install-proxmox.sh` is the way to install on Proxmox
VE, and the website guide offers it first.

## After application changes

1. Confirm that [local checks](testing.md#policy) cover the code on current `main`. Use the results
   from the reviewed changes. A version bump alone needs no additional harness run or desktop probes.
2. Start the release branch from that revision. Coordinate before stopping any development copies.
3. Run [Release.ps1](#releaseps1) with `-Bump` or a chosen version.
4. Verify the version, signatures, notices and hashes for the packages you intend to distribute.
5. Review the provider notes, research and in-app guide. Update any that the changes made inaccurate.
6. Open a focused pull request to `main` with the local results. Confirm the proposed merge still matches
   the checked code and packaged inputs before approval. If inputs change, follow the test policy for
   the changed code and rebuild affected packages with the chosen version. Squash-merge the approved
   pull request directly. Confirm the merged tree matches before tagging. Never push directly to `main`.
7. After separate release approval, tag the merged commit on `main` with `git tag v<version> <merged-commit>`
   and push the tag with `git push origin v<version>`. Settings > About's "View source" opens this tag.
8. Fetch `main` and release the Linux server with `tools\Publish-ServerRelease.ps1 -Commit <merged-commit>`
   ("Releasing the server", above). Start the build before another merge advances `main`.
