# Message Link

Message Link brings Google Messages, Messenger, Google Voice, Instagram and Hermes Agent into one native Windows 11
app, with an Android app and a terminal client (`mlink`). A server you run on your PC or a Linux machine connects to
the services, so every device sees the same conversations, drafts and read state.

Website: https://messagelink.natvlabs.com/ · [Downloads](https://messagelink.natvlabs.com/downloads/)

[![OpenSSF Scorecard](https://api.scorecard.dev/projects/github.com/natvlabs/message-link/badge)](https://scorecard.dev/viewer/?uri=github.com/natvlabs/message-link)

<p>
  <a href="https://apps.microsoft.com/detail/9MZ2X0ZWHD9H"><img src="assets/badges/microsoft-store.svg" alt="Get it from Microsoft Store" height="44" align="middle"></a>
  &nbsp;
  <img src="assets/badges/google-play.png" alt="Google Play (invite-only testing)" height="64" align="middle">
</p>

*Microsoft Store: available now · Google Play: invite-only testing · Message Link Server: available now for Docker, Linux and Proxmox.*

<p>
  <img src="assets/windows.png" alt="Message Link on Windows: the conversation list beside a merged conversation from three services." width="620">
  <img src="assets/android.png" alt="Message Link on Android: conversations from Google Messages, Messenger, Google Voice, Instagram and Hermes in one list." width="195">
</p>

*Screenshots are from the built-in demo. More screenshots are on the [Windows](https://messagelink.natvlabs.com/windows/) and [Android](https://messagelink.natvlabs.com/android/) pages.*

## Get it

- **Server:** [install it](docker/messages-server/README.md) on Unraid, Proxmox, Docker or Linux. The image is
  `ghcr.io/natvlabs/messages-server`, and signed Linux packages are on
  [Releases](https://github.com/natvlabs/message-link/releases).
- **Windows app:** [Microsoft Store](https://apps.microsoft.com/detail/9MZ2X0ZWHD9H).
- **Android app:** [Downloads](https://messagelink.natvlabs.com/downloads/).
- **Help:** [the user guide](src/MessageLink.Presentation/Help/guide.md) covers every feature.
- **Bugs:** [open an issue](https://github.com/natvlabs/message-link/issues/new/choose). Report security problems
  privately, as [`SECURITY.md`](SECURITY.md) describes.

## Features

**Your own server**

- **Self-hosted.** Message Link Server runs on your Windows PC, or on Unraid, Proxmox, Docker or Linux. Your
  conversations are kept on hardware you own, with no cloud service in between.
- **Tailscale built in.** Your PC and phone reach the server away from home, with no Tailscale app to install.
- **Encrypted daily backups** to a folder or network share. The server reads each one back to check it.

**Messaging**

- **One inbox** for Google Messages, Messenger, Google Voice, Instagram and Hermes Agent.
- **Merged conversations.** Combine one person's chats from several services into one timeline. A reply goes out on the
  service they last wrote from.
- **Voicemail in the conversation.** Google Voice calls and voicemail sit among your texts, with Google's transcript
  and the recording to play. If Google Voice answers your phone's voicemail, merge a person's Voice and RCS chats to
  see their texts, calls and voicemail in one timeline.
- **Search across every service**, filtered by person, service, date or photos, links and files.
- **Send later, undo send and Remind me later.**
- **Private reading.** Read a conversation without sending a read receipt, service by service.
- **Labels, pins, saved messages and drafts** that every device shares.
- **Hermes assistants** in conversations of their own. They can message you first, send files, and ask before they run
  a command.

**Windows**

- **A native Windows 11 app** that follows Windows' animation, high contrast and screen reader settings.
- **Notifications** you reply to, mark read, mute or snooze from, even while Message Link is closed.
- **Jump lists** with your pinned and suggested conversations, an unread badge on the taskbar, and a tray icon.
- **Keyboard first.** <kbd>Ctrl+K</kbd> finds any command, <kbd>Ctrl+Tab</kbd> switches between recent conversations,
  and a global shortcut brings Message Link up from any app.
- **Conversations in their own window**, with Keep on top.
- **Send to Message Link** from File Explorer, and **Export conversation** as a web page or text.

**Android**

- **Material 3**, in your wallpaper's colors.
- **Android Auto**, replies from notifications, and conversation shortcuts.
- **Share to Message Link** from any app.

**Terminal**

- **`mlink`**, a chat console. Every service's messages arrive in one live scroll, with tab completion, pipes, `grep`,
  aliases, a `/top` monitor and a full-screen conversation browser. It has themes like phosphor green and amber, and
  `/matrix`, `/fortune` and `/cowsay` for fun.

## Build

For a Windows build, use Windows 11 x64, the [.NET SDK pinned here](global.json) and Go. Packaging for the Store
also needs the Windows SDK. Use a PowerShell session that allows local scripts. From the repository root,
build all five helpers and the solution, then open a sample inbox.

```powershell
foreach ($helper in 'GoogleMessages', 'Messenger', 'GoogleVoice', 'Instagram', 'Tailnet') {
    powershell -NoProfile -File "helpers\$helper\Build.ps1"
    if ($LASTEXITCODE -ne 0) { throw "Failed to build $helper" }
}
dotnet build MessageLink.slnx -p:Platform=x64
if ($LASTEXITCODE -ne 0) { throw "Solution build failed" }
powershell -NoProfile -File tools\Run-DevBuild.ps1 -Preview
```

> [!WARNING]
> Keep `-Preview` for sample data. Without it, the script can start a persistent server and connect to real
> accounts. Opening the app can reopen the last conversation and mark it read. Messages you send reach real people.

See [development copies](docs/development.md#development-copies) for launch options and
[building and checking](docs/development.md#building-and-checking) to run the contract harness.
See also the [Android build](docs/android.md) and [documentation index](docs/README.md).

This public repository starts from a single snapshot of the private development history.

## License

Message Link is licensed under the GNU Affero General Public License, version 3 or later ([`LICENSE`](LICENSE)). The
helpers derive from the AGPL-licensed mautrix bridges; third-party licenses are in
[`THIRD_PARTY_NOTICES.md`](THIRD_PARTY_NOTICES.md). [`CONTRIBUTING.md`](CONTRIBUTING.md) covers contributions, and
[`SECURITY.md`](SECURITY.md) covers security reports.

Message Link is an independent project. It is not affiliated with or endorsed by Google, Meta, Nous Research or any
other service it connects to; their names and logos belong to their owners ([`TRADEMARKS.md`](TRADEMARKS.md)).
