# Message Link privacy policy

_Updated 2026-12-13. Published at https://messagelink.natvlabs.com/privacy/, the page the Android app and the store
listings link to. This copy follows that page. Applies to Message Link for Windows, Message Link for Android and
Message Link Server._

**natv labs receives nothing from the app.** What Message Link keeps is on your devices, on your Message Link Server and in
that server's backups.

Message Link shows your Google Messages, Messenger, Google Voice and Instagram conversations, and your Hermes Agent
assistants, in one app. It is made by natv labs. It always works through your Message Link Server: the one built into
Message Link for Windows, or one you run on another computer. This policy covers what the app and the server store,
where they send information, and what natv labs receives.

## What natv labs receives

Nothing from the app. natv labs runs no servers that receive your messages, contacts, sign-ins or usage, and the app
has no ads, analytics or tracking. Your Message Link Server connects directly to each service you set up, as that service's
own apps and websites do, and your phone and PC connect to your server. Everyone else the app or the server contacts is
listed under Who the app sends information to. Two things reach natv labs outside the app: the statistics the stores
show it, and email you choose to send.

## What the app stores, and where

Message Link keeps the following on your Message Link Server and on each phone and PC that uses it:

- Your sign-ins to the services you connect, on your server only. A server on a Windows PC seals them to your Windows
  account. A server on another computer encrypts them with a key it keeps apart from its data. Each phone and PC keeps
  its own key to your server.
- Copies of your conversations, contacts and photos, so they load quickly and work offline.
- Settings and diagnostic logs. The logs hold counts, timings and outcomes, and leave out message text, names and phone
  numbers.
- Your server's backups, once you give it a folder and a password. It writes one encrypted file a day to the folder or
  network share you choose. A backup holds your conversations, saved photos, scheduled messages and the server's
  settings and devices, and never a sign-in to a service.

On Android, if you turn on Save contacts from your PC, a contact you add on your PC goes through your server to your
phone, which saves it in the Google account you choose. Android syncs it to Google like any other contact. Your phone
tells your server the name of that account, whether each contact was saved and under what name, and, when you search
for a contact from your PC, the names that match.

None of this is sent to natv labs. Uninstalling Message Link from a phone or PC removes what it keeps there. Backups
stay in the folder you chose.

## Who the app sends information to

- **The messaging services you connect** (Google Messages, Messenger, Google Voice, Instagram). Your server signs in to
  each one and exchanges your messages, photos and files with it, because that is how sending and receiving works. It
  also sends what the service's own app would: who you write to, the names you search for, and your reactions, typing
  and read receipts. Each service sees your server's internet address. Their own privacy policies apply to what they do
  with it.
- **Google's web push service**, only if the server operator enables Messenger delivery timing. Your server gives
  Facebook a Google delivery address and subscription keys for each connected Messenger account. Google sees the
  server's internet address and when encrypted notifications arrive. It can't read their contents. The server
  compares notifications with incoming messages in memory and logs only counts, delays and connection status.
  The subscription keys stay encrypted on the server and out of backups. This is separate from phone notifications.
  Turning the check off or signing out stops the listener. Facebook may keep the address and send encrypted
  notifications to Google until the seven-day subscription expires.
- **Hermes Agent**, if you add an assistant. Your server sends an assistant only what you write or attach in that
  assistant's own conversation, to the address set for it on your server's page.
- **Websites in links you receive**, only to show a preview of the link. Your server asks the site for the page's
  title, description and picture, with none of your sign-ins or cookies. The site sees the link's address and your
  server's internet address, so the site, and whoever sent the link, can tell that the message arrived or was opened,
  and from where. A link from someone who isn't a saved contact, in a conversation you haven't written in, gets no
  preview and nothing is fetched. The exception is a Facebook or Instagram post shared in Messenger, whose preview is
  fetched from Meta when the message arrives. You can turn link previews off in Message Link for Windows.
- **GIPHY**, only if you save your own GIPHY key in Message Link for Windows. When you open the GIF tab or search in
  it, your PC sends GIPHY your key and your search words, and downloads the GIFs it shows from GIPHY.
- **Your Message Link Server.** Your phone and PC send it what you write and get your conversations from it, on your
  home network or over your own Tailscale network. The server built into Message Link for Windows runs on that PC.
- **Google's Firebase service**, if you set up phone notifications. Your server sends each notification to Google's
  Firebase service, in a Firebase project you create, and Google delivers it to your phone. Each notification is
  encrypted so only your phone can read it. Google sees which phone it is for, when it was sent and how urgent it is.
  Firebase gives the app an installation ID and a token, and your server uses the token to reach your phone.
- **Tailscale**, if your devices reach your server through it. You sign each device in to your own Tailscale account,
  and it gives Tailscale's servers its name, operating system, network addresses and public keys, so your devices can
  find each other. Tailscale's relays may carry the connection. Your messages travel encrypted between your own
  devices, and Tailscale can't read them. Tailscale's own diagnostic logging is turned off, so no log is uploaded. If
  HTTPS Certificates are turned on in your Tailscale network, your server's Tailscale name is listed in public
  certificate logs. If you give your server a Tailscale OAuth client, it uses Tailscale's API to turn off key expiry,
  approve your devices and add an access rule.
- **Microsoft Store or Google Play**, for installing and updating the app, under their own policies. Message Link for
  Windows asks the Store for updates about once a day. They show natv labs totals such as installs and crashes, with a
  crash's technical details, never who you are.
- **GitHub and Google, for server updates**, only for a server on another computer. On Linux or Proxmox it checks
  GitHub each night for a new release, and Google for a new Chrome if it was installed with Chrome for Google sign-ins.
  On Docker or Unraid, the server's image comes from GitHub's container registry. Each request shows your server's
  internet address, as any download does.

## Deleting your data

What Message Link keeps is on your devices, on your Message Link Server and in that server's backups, so natv labs has
no copy to delete.

- Uninstalling Message Link from a phone or PC removes what it keeps there. On a PC that includes the PC's own server,
  with its sign-ins and saved conversations.
- A server on another computer keeps its data and its keys when you remove the program. Delete both to remove the rest.
- Backups stay in the folder you chose until you delete them. So do photos and files you saved from a conversation, and
  contacts saved to your Google account.
- To disconnect a phone or PC, remove it on your server's page. To sign your server out of a service, remove that
  account there before you uninstall.
- What the messaging services, Tailscale and Google hold is in your accounts with them, and is deleted there.

## This website

This website is a set of plain pages hosted by Cloudflare Pages. It sets no cookies and runs no analytics. Cloudflare,
which serves it, may keep its own server logs under [its privacy policy](https://www.cloudflare.com/privacypolicy/). The
page an Add a phone code opens reads the code in your browser only. The code is never sent to the website.

## Children

Message Link is not meant for children under 13 and does not knowingly collect anything from them.

## Changes

If this policy changes, the new version will be posted here with a new date.

## Contact

Questions: [info@natvlabs.com](mailto:info@natvlabs.com). If you email natv labs, it receives your address and what you
write, and uses them only to answer you or to invite you to the Android test.
