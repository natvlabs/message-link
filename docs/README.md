# Documentation

Start with the [Windows build and sample inbox](../README.md#build) or the [Android build](android.md).
For terminal tests, [connect `mlink` to the sample server](development.md#mlink).

## Using Message Link

- [The in-app guide](../src/MessageLink.Presentation/Help/guide.md): everything a person sees and does in the Windows
  app and `mlink`.
- [Privacy policy](privacy-policy.md): what the apps and the server store, and where they send it.
- [Message Link reports for Hermes](../integrations/hermes-messagelink/README.md): setting up `ml-report` so a Hermes
  profile can send reports and files into its conversation.

## Running a server

- [Message Link Server](../docker/messages-server/README.md): installing the server on Unraid, Proxmox VE, Docker or
  Linux with systemd, then running it and fixing common problems.
- [Linux with systemd](../docker/messages-server/systemd/README.md): the server as a systemd service on a host without
  Docker.
- [Unraid templates](../docker/messages-server/unraid/ca/README.md): the Community Applications templates.

## Developing

- [Architecture](../ARCHITECTURE.md): how the projects fit together and what each one owns.
- [Development](development.md): working on the Windows app, the server, the helpers and `mlink` on a Windows PC.
- [Testing](testing.md): the contract harness and the other checks.
- [Android](android.md): building and checking the Android app.
- [Native probes](probes.md): running the checks that drive the Windows app's windows.
- [Release](release.md): building the Store package and publishing the server image and Linux package.
- [Instagram helper](../helpers/Instagram/README.md): the Instagram helper's modes and how to build it.
- [Working guide](../AGENTS.md): the project's rules for building, testing, live-account safety and wording.
- [Contributing](../CONTRIBUTING.md): issues, and what to know before pointing a build at your own accounts.
- [Issues and labels](agents/issue-tracker.md): how issues are filed and labeled.
- [Domain docs](agents/domain.md): which docs to read before exploring the code.

## Reference

- [Protocol](protocol.md): the wire contract between the server and its devices.
- [Providers](PROVIDERS.md): what each service allows and how it has behaved.
- [Glossary](GLOSSARY.md): the words this repository uses, each with one meaning.
- [Security policy](../SECURITY.md): reporting a security problem and checking a Linux package's signature.
- [Third-party notices](../THIRD_PARTY_NOTICES.md): the licenses of the code Message Link includes.
- [Trademarks](../TRADEMARKS.md): the services' names and who owns them.

## Research

Start with [Providers](PROVIDERS.md) for current service behavior. The notes below preserve source revisions,
observations and failed approaches. Check the version in a note before applying a finding to a newer client.

### Google Messages and Voice

- [Google Messages media](research/GOOGLE_MESSAGES_MEDIA.md): what the library and Google do with photos.
- [Windows sign-in renewal and letter tiles](research/GOOGLE_MESSAGES_SESSION_AND_AVATARS.md) covers the two-hour
  WebView2 observations for both Google services and how Messages distinguishes initials from photos.
- [Linux sign-in renewal](research/google-linux-renewal.md) compares copied cookies with a server-side Chrome sign-in.
- [Google Messages archive wire shape](research/google-messages-archive-wire.md): the request that archives and
  unarchives a conversation.
- [Google Messages encryption mark](research/google-messages-encryption-mark.md): when a message shows the lock.

### Instagram and Messenger

- [Instagram protocol boundary](research/INSTAGRAM_PROTOCOL_BOUNDARY.md): which parts of the Messenger client work for
  Instagram Direct.
- [Messenger read receipts](research/MESSENGER_READ_RECEIPTS.md): how a read marker reaches an encrypted conversation.
- [Messenger shared links](research/MESSENGER_SHARED_LINKS.md): shared reels, posts and link previews.

### Accounts, history and backups

- [Merged conversations](research/merged-conversations.md): what a merge is and what it never changes.
- [Several accounts of one service](research/multiple-accounts.md): how the server keeps added accounts apart.
- [Server mirror paths](research/server-mirror-paths.md): how each service's changes reach the server's copy.
- [Server backup destinations](research/server-backup-smb.md): backups to a local folder or a network share.

### Performance and updates

- [Responsiveness evidence](research/responsiveness-evidence.md): measurements behind the Windows app's speed work.
- [Store updates](research/store-updates.md): what Windows does with a Store update while the app runs.
- [Android performance](../android/docs/performance.md): measurements behind the Android app's speed work.
