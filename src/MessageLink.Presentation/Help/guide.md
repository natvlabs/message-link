# The Message Link guide

Search all chapters above the contents, or choose a topic on the left. Press <kbd>F1</kbd> to return to this guide.

> **Tip:** New to Message Link? The two-minute tour points out what's easy to miss. Choose **Take a tour** under the contents, or **More options → Quick tour** in the main window.

## 1. Getting started {#basics}

Use **Message Link** on Windows 11 to read and send messages from one inbox. Your Message Link Server runs on this PC or another computer you own. It connects to these services.

- **Google Messages**: your Android phone's texts, MMS and RCS chats.
- **Messenger**: your Facebook Messenger chats, including end-to-end encrypted ones.
- **Google Voice**: texts, call history and voicemail, for as many Voice numbers as you add.
- **Instagram**: your direct messages.
- **Hermes**: a conversation with each of your Hermes assistants.

Sign-in and the server page use web pages. Message Link follows Windows' *Animation effects* and high contrast settings. Buttons have names for screen readers.

### The window at a glance {#window}

- **The conversation list** on the left shows the person or group, the latest message and its time. With several accounts connected, a badge on each photo identifies the service.
- **The filters** above the list let you choose a view, services and labels. See [Narrowing the list](#filters-and-views).
- **The conversation** is on the right, with the message box at the bottom.
- **The search box** (<kbd>Ctrl+E</kbd>) sits beside **Back** and **Forward** in the title bar. In a narrow window, select the magnifier to search.
- **More options** (⋯) above the list has Search messages, Commands, the Help guide, the tour, the keyboard shortcuts and Settings. **New chat** is next to it.

Below 800 pixels wide, use **Back to conversations** to switch from a chat to the list. To show just the photos, use the [Compact list](#compact-list).

### Connecting your services {#connecting}

Open **Settings** (<kbd>Ctrl+,</kbd>) → **Connections**. Select a service, then **Connect** on the server page. It opens in Message Link for this PC's server or in your browser for another server. Check each account's [status](#settings-accounts) under **Connections**.

- **Google Messages** requires an Android phone. In Google Messages, tap your account picture → **Device pairing** and follow the server page instructions. An iPhone can't pair.
- **Messenger**: sign in to Facebook, then choose **Done**. Encrypted conversations turn on after each new sign-in.
- **Google Voice**: sign in at voice.google.com. Add more numbers with **Add a number** in a number's **⋯** menu on the server page; each signs in separately.
- **Instagram**: sign in with your Instagram username and password. *Log in with Facebook* isn't supported.
- **Hermes** requires no sign-in. Select **Add an assistant**, run the command where Hermes runs and choose the profiles to add. See [Hermes](#service-hermes).

See [Signing in on the server](#server-sign-in) for sign-in steps and [What each service can do](#services) for limits and fixes.

### Your first run {#first-run}

On the welcome screen, choose how to start.

- **Sign in on this PC** opens Settings → Connections to [connect your services](#connecting).
- **Connect to a Message Link Server** joins a [server you already run](#messages-server) for your PC and phone.
- **Try sample conversations** opens a [demo](#sample-conversations) without connecting an account.

Choose **Learn more** for details about using Message Link on Android with a server.

Search and navigation appear in the title bar after setup. Until then, search, **New chat** (<kbd>Ctrl+N</kbd>) and taskbar actions offer **Sign in on this PC**. From the tray, **Open Message Link** returns to the welcome screen and **Settings** opens Settings.

Once you connect an account or join a server, you won't see the welcome screen again. If you sign out of every account, choose **Add an account** in the conversation list.

#### Set up Message Link

After you connect your first account, **Set up Message Link** walks you through these choices once. You can change them later in Settings.

1. **Choose how it looks** previews the **Theme** (**Light**, **Dark** or **Same as Windows**) and **Service icons** on conversation photos.
2. **Set up notifications** turns alerts on or off. Preview **Show contact name**, **Show message content** and **Show contact photo**. Content and photos require the name. Choose and play a sound for all services.
3. **Reach your server from anywhere** appears for a server on another computer. Choose **Sign in to Tailscale**. To stay signed in beyond a few months, select **Open this PC in Tailscale** → **Machine settings** → **Disable key expiry**. Setup detects the change. This step disappears if key expiry is already off for your signed-in PC or the Tailscale app already reaches the server.
4. **Start with Windows** starts Message Link in the tray at sign-in so you get notifications immediately. Setup preselects it. Choose **Done** to save it. If you've disabled it in Windows' Startup apps, setup skips this step.
5. **Support Message Link** offers an optional donation through **Support on Ko-fi**. All features are free. Choose **Done** either way.

Use **Back** and **Next** to move between steps. Choices apply immediately except **Start with Windows**, which **Done** saves. **Skip setup** keeps your choices and exits. It's available before **Start with Windows** or, if that step is missing, before the last step. <kbd>Esc</kbd> skips setup too. After **Start with Windows**, it works like **Done**.

If you change the theme, the last step tells you Message Link will restart to apply it. Google Voice accounts added later use the default sound. Change it in Settings → Notifications → Sounds and privacy.

#### After setup

- **The tour** appears once when setup finishes and your conversations appear, or in the sample. Choose **Not now** to skip it. Replay it from **More options → Quick tour**, the command palette, Settings → About or this guide.
- **Closing the window** leaves Message Link in the tray by default. The first time, you'll see “Message Link is still running.” To exit, choose **Close Message Link** in the tray, or **Quit Message Link** if your server runs elsewhere.
- **After an unexpected exit**, choose **Save logs** in the notice if you need help troubleshooting.

### Sample conversations {#sample-conversations}

Choose **Try sample conversations** on the welcome screen. Message Link reopens with examples from four services, including groups, merged chats, labels, archived chats and spam.

- **Nothing is sent.** Try sending, reacting or starting a chat or group to see a reminder. You can't join a server or open its page here.
- **Your own data stays closed.** The demo uses a temporary folder and removes it when you leave. It has no notifications, tray icon, taskbar menu or Windows startup.
- Choose **Leave sample** in the banner to return to the welcome screen. Closing the window also ends the demo.

### Getting help {#getting-help}

- <kbd>F1</kbd> opens this guide from the main window or the chat console. Search it with the box above the contents (<kbd>Ctrl+F</kbd> or <kbd>Ctrl+E</kbd> there), and go back to the previous chapter with <kbd>Alt+Left</kbd>.
- <kbd>Ctrl+/</kbd> lists the keyboard shortcuts, with a few mouse tricks.
- **More options → Quick tour** replays the tour.
- [What each service can do](#services) lists what each service can and can't do.
- In the chat console, `/help` lists commands and `/help command` shows a command's manual page.
- **Settings → Troubleshooting** has the diagnostic logs and Connection health; see [Troubleshooting](#troubleshooting).

## 2. Keyboard shortcuts {#keyboard-shortcuts}

Press <kbd>Ctrl+/</kbd> to see the shortcuts in Message Link. Main window shortcuts pause while a dialog or the photo viewer is open.

### Anywhere in the main window {#keys-main}

| Keys | What it does |
|---|---|
| <kbd>F1</kbd> | Open this guide |
| <kbd>Ctrl+N</kbd> | New chat |
| <kbd>Ctrl+K</kbd> | Find a command by name |
| <kbd>Ctrl+E</kbd> | Search (the box in the title bar) |
| <kbd>Ctrl+F</kbd> | Search in the open conversation |
| <kbd>Ctrl+U</kbd> | Show only unread conversations, or all again |
| <kbd>Ctrl+Tab</kbd> / <kbd>Ctrl+Shift+Tab</kbd> | Switch between recent conversations |
| <kbd>Alt+Up</kbd> / <kbd>Alt+Down</kbd> | Previous or next chat in the list |
| <kbd>Alt+Shift+Up</kbd> / <kbd>Alt+Shift+Down</kbd> | Previous or next unread conversation |
| <kbd>Alt+Left</kbd> / <kbd>Alt+Right</kbd> | Back or forward through conversations you opened |
| <kbd>Ctrl+1</kbd> … <kbd>Ctrl+9</kbd> | Your pinned chats, in list order |
| <kbd>Ctrl+Shift+M</kbd> | Mute or unmute this conversation |
| <kbd>Ctrl+Shift+P</kbd> | Pin or unpin this conversation |
| <kbd>Ctrl+Shift+N</kbd> | Open this conversation in its own window |
| <kbd>Ctrl+W</kbd> | Close a conversation window |
| <kbd>Ctrl+Shift+I</kbd> | Show or hide service badges |
| <kbd>Ctrl+`</kbd> | Chat console (the key left of 1, on any keyboard layout) |
| <kbd>Ctrl+,</kbd> | Settings |
| <kbd>Ctrl+/</kbd> | Keyboard shortcuts |

### Writing a message {#keys-composer}

| Keys | What it does |
|---|---|
| <kbd>Enter</kbd> / <kbd>Shift+Enter</kbd> | Send / new line |
| <kbd>Ctrl+Shift+Enter</kbd> | Send later: choose a time |
| <kbd>Up</kbd> | Edit your last message, when the message box is empty |
| <kbd>Esc</kbd> | Cancel a reply, an edit or a recording |
| <kbd>Alt+Down</kbd> | Change service, while writing in a merged conversation |
| <kbd>Ctrl+V</kbd> | Paste a photo |
| <kbd>Ctrl+Shift+R</kbd> | Record a voice message, or stop recording |
| <kbd>Win+.</kbd> | Windows emoji panel |

### Elsewhere {#keys-elsewhere}

| Where | Keys |
|---|---|
| Photo viewer | <kbd>Left</kbd> / <kbd>Right</kbd> previous or next photo, <kbd>F11</kbd> full screen, <kbd>Esc</kbd> close the photo |
| Photos waiting to send | <kbd>Left</kbd>/<kbd>Right</kbd> move between them, <kbd>Alt+Left</kbd>/<kbd>Alt+Right</kbd> move the selected one, <kbd>Home</kbd>/<kbd>End</kbd> first or last, <kbd>Delete</kbd> remove |
| Command palette | <kbd>Up</kbd>/<kbd>Down</kbd> choose, <kbd>Enter</kbd> run |
| The divider beside the list | <kbd>Left</kbd>/<kbd>Right</kbd> resize the list in small steps |
| Pop-out windows | <kbd>Ctrl+W</kbd> closes the window. <kbd>Ctrl+F</kbd>, <kbd>Ctrl+Shift+M</kbd>, <kbd>Ctrl+Shift+P</kbd> and <kbd>Ctrl+`</kbd> also work here |
| Chat console | See [Console keys](#console-keys) |
| This guide | <kbd>Ctrl+F</kbd> search, <kbd>Alt+Left</kbd> back, <kbd>Esc</kbd> clear the search or close |
| Anywhere in Windows | <kbd>Ctrl+Alt+Shift+M</kbd> shows Message Link (see [Global shortcut](#global-shortcut)) |

> **Tip:** Ctrl+Shift+M and Ctrl+Shift+P briefly show “Muted”, “Unmuted”, “Pinned” or “Unpinned”. Muting with the shortcut or command palette lasts until you unmute.

## 3. Getting around {#getting-around}

### Commands (Ctrl+K) {#command-palette}

Press <kbd>Ctrl+K</kbd>, type part of a command name and press <kbd>Enter</kbd>. **Commands** shows up to 40 matches with their shortcuts. Each match includes every word you typed.

- **Search messages**, **Chat console**, **Saved messages**, **New chat**, **Open unread**, and **Quick replies…**
- **Settings**, and each Settings page by name: *Settings → Connections*, *Notifications*, *Messaging*, *Appearance*, *Startup and tray*, *Storage and backup*, *Troubleshooting*, *About*.
- **Connection health**, **Refresh conversations** (reload the list from every service), **Show service badges** or **Hide service badges**, **Keyboard shortcuts**, **Help guide** and **Quick tour**.
- **Pause notifications for 1 hour**, **Pause notifications until tomorrow morning**, or **Resume notifications** while paused.
- **Open Google Messages in browser**, and the same for Messenger, Google Voice and Instagram.
- **New label…** and **Show label: *name*** for each of your labels.
- With a conversation open: **Conversation details**, **Shared media, links, files and audio**, **Attach a photo or file**, **Add label** or **Remove label** for each label, and **Insert quick reply: *name***, which puts the text in the message box without sending it.
- For every conversation: **Message *name* · *service*** and **Mute** (or **Unmute**) ***name***. Type a few letters of a name to find them.

### Recent conversations (Ctrl+Tab) {#recent-switcher}

Tap <kbd>Ctrl+Tab</kbd> to return to your previous conversation.

- Hold <kbd>Ctrl</kbd> to see up to seven cards. Press <kbd>Tab</kbd> to move forward or <kbd>Shift+Tab</kbd> to go back. Release Ctrl or click a card to open it.
- Press <kbd>Esc</kbd>, press another key or switch windows to cancel. Highlighting a chat doesn't open it or mark it read.

Message Link remembers the last ten chats for this session and offers only those visible in the current list.

### Back and forward {#back-and-forward}

<kbd>Alt+Left</kbd> and <kbd>Alt+Right</kbd>, or the arrows beside the search box, retrace the conversations you opened, like a browser. Message Link remembers up to 100 steps and skips conversations that no longer exist.

### Jumping {#jumping}

- <kbd>Alt+Up</kbd> / <kbd>Alt+Down</kbd> walk the list one chat at a time and stop at the ends.
- <kbd>Alt+Shift+Up</kbd> / <kbd>Alt+Shift+Down</kbd> jump to the previous or next unread conversation, including ones you marked unread. At the end, "No more unread conversations in this view."
- <kbd>Ctrl+1</kbd> … <kbd>Ctrl+9</kbd> open your pinned chats in the order you arranged them.

## 4. Your conversation list {#conversation-list}

### Rows {#rows}

- **Unread** conversations have a bold name and brighter time and preview. The time changes from “Just now” to minutes, hours, “Yesterday” and then a date.
- **Previews** start with “You:” for your messages. Groups show the sender's first name, or full name if two people share it. Look for **typing…** while someone types (except on Google Voice) and **Draft: …** for unsent text.
- **Pinned** appears before your labels. If more than two tags apply, hover over the count to see the rest.
- **Small icons**: a red phone for a missed call, a gray phone for other calls, a voicemail icon, a muted bell (its tooltip says until when), and a bell for **Remind me later** ("Snoozed until …").
- A small spinner replaces the time while a row updates; a thin bar shows while the list loads.
- A merged conversation says **Merged** under its name instead of a service badge.

### Narrowing the list {#filters-and-views}

Use **View** and **Services** above the list. Active filters use your accent color and show a count.

- **View** offers **Messages**, **Unread** (<kbd>Ctrl+U</kbd>), **Archive**, **Spam** and **Drafts**. **Saved** opens [saved messages](#saved-messages).
- Under **View**, select one or more labels to see chats with any of them. Choose **All labels** to reset or **Manage labels…** to edit them. More than eight appear under **Labels**. The menu shows the selected label and color or a label count.
- Choose **All services** or select services or accounts individually. Google Voice numbers appear separately. Unread counts include muted and archived conversations but exclude spam.
- With Google Voice, use **Type** to choose All types, Messages, Calls or Voicemails. Only **Calls** shows answered and outgoing calls.
- **Services** also has **Show service badges** (<kbd>Ctrl+Shift+I</kbd>) and **Clear filters** when a filter is active.

Filters search only loaded conversations. Choose **Load more conversations** at the bottom for older chats. If nothing matches, try that or **Clear filters**.

### The conversation menu {#conversation-menu}

Right-click a conversation, or use the **⋯** button in its header. You'll see, depending on the conversation:

1. **Open in new window**, or **Move to main window** in a pop-out. In a pop-out, **Keep on top**.
2. **Details** (while the conversation is open), **Shared content**, **Open in Messenger** (a Messenger conversation, in your browser: for a Marketplace chat that's where you mark an item sold or rate the buyer) and, for Hermes, **New conversation**.
3. **Pin** or **Unpin**.
4. **Mark as unread** (on a chat with nothing unread) or **Mark as read** (on one you marked unread).
5. **Send read receipt**, after [private reading](#private-reading) kept a chat read in Message Link only.
6. **Mute** for **1 hour**, **8 hours**, **1 week** or **Until I unmute**. On PC and phone, **Unmute (muted until …)** shows when a timed mute ends. Otherwise choose **Unmute**.
7. **Remind me later**: In 30 minutes, In 1 hour, In 3 hours, or At 6:00 PM (At 8:00 AM tomorrow when 6 PM is near). With a reminder set it reads **Cancel reminder**.
8. **Labels**: tick your labels, **New label…** or **Manage labels…**
9. **Archive** or **Unarchive**. Instagram's reads **Archive in Message Link**.
10. **Name and photo**: **Set custom name…** (**Change custom name…** once it has one), **Choose contact photo…** (or **Choose conversation photo…** for a group), and **Remove custom name** and **Remove custom photo** once you've set them. See [Your own names and photos](#custom-names).
11. **Add to contacts…**, for a number that isn't in your contacts yet.
12. **Merge with another conversation…**, or on a merged one **Merged conversations**, which holds **Add a conversation…**, **Remove a conversation…** and **Unmerge conversations…** See [Merged conversations](#linked-conversations).
13. **Export conversation…**
14. **Block and report spam…**, for one person's Google Messages chat, or **Not spam** for a Google Messages or Google Voice chat in Spam.
15. **Delete…** removes the chat from your phone for Google Messages, from Messenger and its Message Link history for Messenger, or from your Google Voice account. Other Google Voice participants keep their copies. **You can't undo a deletion.**

### Compact list {#compact-list}

Select the button at the left of the title bar to show just photos, service badges and unread dots. Hover for a name. **Conversation list options** includes New chat, View, Services and the ⋯ menu. A colored dot means a label filter is active.

Drag the divider to set the list width (240 to 640 pixels). Message Link remembers the width, window size and whether you maximized the window.

### When Message Link opens {#on-launch}

Message Link normally opens the first conversation. If it starts in the tray with Windows, it waits until you open the window. Selecting a notification opens that conversation instead.

## 5. Organizing conversations {#organizing}

Your server shares pins, mutes, labels, reminders, unread marks and custom names and photos across your Message Link devices. These choices don't change the original service.

### Pins {#pins}

- Pin a chat to keep it at the top of every view except Archive and Spam.
- **Drag a pinned chat** to reorder it. Drag near the edge to scroll.
- <kbd>Ctrl+1</kbd> … <kbd>Ctrl+9</kbd> open pins in your order. The [taskbar jump list](#taskbar) shows up to nine pins alphabetically.
- **Freeze pinned conversations** (Settings, Appearance) keeps your pins at the top of the inbox while the rest of the list scrolls. With many pins, they take up to half the list and scroll on their own. Filtered views and Unread scroll as usual.

### Labels {#labels}

- Choose **New label…** in Commands or a conversation's menu. Enter up to 32 characters and pick one of eight colors. Starting from a conversation applies the label to it immediately.
- **Manage labels…** renames (type and press Enter), recolors and deletes labels. Deleting says how many conversations will lose it.
- Filter by label in **View** (initially **Messages**) or use **Show label: *name*** in Commands.
- New Facebook Marketplace chats get the **Marketplace** label automatically. Look for **View buyer profile** on the buyer's first message. You can rename, recolor or remove the label across devices. Delete it to stop automatic labeling. To resume, create or rename a label **Marketplace**. Chats you removed it from stay unlabeled.

### Muting {#muting}

Mute for 1 hour, 8 hours, 1 week or until you unmute. Hover over the bell to check when notifications resume. The mute expires even if the PC was asleep. Muted chats still count as unread.

### Remind me later {#remind-me-later}

Choose when notifications should resume. The conversation stays quiet until then. Windows sends one reminder if anything is still unread, even if Message Link is closed. From a notification, choose **Remind me in 1 hour**.

### Archive and spam {#archive-and-spam}

- **Archive** hides a chat from your inbox. Google Messages, Messenger and Google Voice also archive it on the service. Instagram and merged chats stay archived in Message Link only.
- An archived conversation, merged ones too, returns to your inbox when a new message arrives, even while Message Link is closed.
- On Android, typing a name in **New chat** or **Send to** also finds archived conversations. They're listed after the others and marked **Archived**.
- If you delete a chat in the service's app, it disappears here immediately for Google Messages and Messenger. Recent Google Voice and Instagram chats can take about an hour. Saved messages stay on your server.
- When your list shows both an ordinary and an encrypted Messenger conversation with a person, deleting one keeps the other.
- If Messenger doesn't confirm a deletion you make in Message Link, the conversation stays and a notice says so. An encrypted conversation with no messages in Message Link is removed anyway, and comes back when a new message arrives.
- **Spam** holds Google Messages' Spam & blocked folder, Google Voice's spam and Instagram's filtered chats. Spam never notifies and never counts as unread.
- **Block and report spam…** blocks a Google Messages number on your phone, reports it to Google and moves the chat to Spam. You can't report without blocking, block groups or mark spam on other services here.
- **Not spam** moves a Google Messages or Google Voice chat back, and unblocks a Google Messages number.

### Saved messages {#saved-messages}

- **Save** in a message's menu keeps a copy in **Saved Messages**. Open the list from the View dropdown (**Saved**), Commands, or a conversation's details, where it shows only that conversation.
- Search them, **Copy**, **Unsave**, **Cancel reminder** or **Open conversation**, which opens the original message in its place.
- Text and attachment details are kept in Message Link. Saving a message keeps full-size copies of its photos, so they still open if the service no longer has them. Unsaving removes them.

### Message reminders {#message-reminders}

- **Remind me** in a message's menu: In 1 hour, This evening at 8:00 PM, Tomorrow morning at 8:00 AM, or **Choose a time…**
- Setting a reminder also saves the message. At the time, a notification opens the conversation with **that exact message highlighted**, even if Message Link had been closed.

### Your own names and photos {#custom-names}

- Below the title, look for the person's number (RCS first, plus a count of others), username or group size. Hover over a number to see the service. For merged chats, the link symbol counts conversations. Hover for services and numbers or click for **Details**.
- Right-click the title for **Set custom name…** (up to 128 characters), Copy name, Copy number or Copy account name. In the list, choose **Name and photo**.
- A custom name follows the person across one-to-one chats. Groups keep their own names. A custom name overrides your Google Messages contact name only in Message Link.
- **Change custom name…** renames the chat, including a merged chat, across devices. **Remove custom name** restores the service name. On Android, long-press the chat or tap ⋮ inside it.

**Save a number to your phone**

1. On a phone joined to your server, turn on **Settings → Contacts → Save contacts from your PC**.
2. On the PC, right-click the title or chat and choose **Add to contacts…** for a number outside your contacts, even one you named here. Check the phone and Google account shown.
3. Choose **New contact** for first and last name, number, type and optional company. Or choose **Existing contact** and search by name to add a second number. The phone must respond promptly for the search.

An offline phone saves the contact when it reconnects and Message Link tells you. It won't add the same number twice. Once saved, the name appears on all devices in one-to-one Google Messages and Google Voice chats. If Google still shows only the number after an hour, you'll see the number until Google catches up.

On Android, choose **Add to contacts** from the chat menu. Contacts opens with your custom name filled in. You can add a photo or choose **Add to existing**.

**Change a photo**

- Under **Name and photo**, choose **Choose contact photo…** (PNG, JPG or WEBP) or **Remove custom photo**. If your phone saves contacts and the person is already in Contacts, the PC asks whether to change the photo there too.
- In a merged chat, select **Choose conversation photo…**, pick a service's photo and **Save**, or use **Choose a file…**. Your copy stays the same if the person changes theirs. Without a custom photo, you see the first chat's photo.

## 6. Writing and sending {#writing-and-sending}

### The message box {#composer}

- Press <kbd>Enter</kbd> to send or <kbd>Shift+Enter</kbd> for a new line. The box scrolls after about eight lines.
- An empty box shows a **microphone** if you can send voice messages. Start typing to see **Send** in your message color.
- **Emoticons become emoji** as you type: `:)` `:(` `;)` `:D` `:P` `<3`, with or without a nose (`:-)`). `:D` and `:P` change after the next space. Nothing changes inside a word, a link or a time, or while you hold Ctrl.
- Check the box for RCS, SMS or MMS and, in a merged chat, the service. While you type, look beside the box. Your phone may switch methods or turn long texts into MMS.
- Your bubble's color follows the route too: RCS and SMS have different shades. You can change the colors in [Appearance](#settings-appearance).
- Each service's length limit applies. A message that's too long grays the Send button.
- Pressing <kbd>Enter</kbd> while connecting sends as soon as possible. Editing the text, switching chats or changing or canceling the reply cancels the send. Press <kbd>Enter</kbd> again to send.
- Messages wait while Messenger, Google Voice or Instagram reconnects. If you need to sign in again, Message Link directs you to Settings and doesn't send.
- Google Messages conversations show a small amber status under the title while something is wrong with the phone link: "Reconnecting to phone…", "Phone unavailable", "Renewing Google sign-in…", "Google sign-in needs renewing" or "Not paired".

### Drafts {#drafts}

- Message Link automatically encrypts and saves unsent text and the reply you selected. Drafts survive restarts and sync across devices on your server.
- The list shows **Draft: …** in that conversation's preview, and the **Drafts** view lists them all.
- **Settings → Storage and backup → Saved drafts** clears every draft at once.

### Emoji, GIFs and quick replies {#emoji-gifs-replies}

The emoji button beside Send opens a picker with three tabs.

- **Emoji**: search (<kbd>Enter</kbd> inserts the first match), browse by category, choose a skin tone, and find your 32 most recent under **Recent**. Pick several in a row.
- **GIF**: needs a free GIPHY key. Until one is saved, the tab's **Set up** button opens [Settings → Messaging](#settings-messaging) to add it. Trending GIFs come first; search, then **More GIFs**. A chosen GIF waits like a photo. GIFs over 20 MB are refused.
- **Replies**: your quick replies. Choosing one puts its text in the box at the cursor and **never sends it**. **Manage quick replies…** (or **Quick replies…** in Commands) keeps up to 50, each with a name of up to 40 characters and up to 2,000 characters of text.

### Send later {#send-later}

- Right-click **Send**, or press <kbd>Ctrl+Shift+Enter</kbd>, and choose: **Send in 1 hour**, **Send this evening, 8:00 PM** (before 7 PM), **Send tomorrow morning, 8:00 AM**, or **Choose a time…** for a date and time in five-minute steps.
- Schedule up to 200 messages. Each can be text, a reply, up to 10 photos or one video or file. You can include text with [attachments](#attaching). You can't attach files to a reply or schedule while editing.
- Look for **Scheduled for 8:00 PM** at the end of the chat. Choose **Send now**, **Edit** to return the message and files to the box unsent, or **Cancel**. Right-click for these options and Copy. A notice explains unavailable actions.
- Your server keeps scheduled attachments until sending. If only some files go through, **Send now** on a **Not sent** message sends only the rest. If the outcome is uncertain, **Edit** gives you a copy. **Check the conversation before scheduling it again.**
- On Android, if the server rejects a scheduled attachment, it stays marked **Not sent**. You can **Remove** it. There's no **Retry** because that would send it immediately.

**Keep the server running.** It sends from the original account even with all apps closed. This PC's server stops if you quit it or sign out of Windows. If it restarts within about ten minutes of the scheduled time, it sends late. Otherwise the message stays **Not sent. Your Message Link Server wasn't running at …** until you send or cancel it.

### Undo send {#undo-send}

- Turn on **Undo send** in [Settings → Messaging](#settings-messaging): **5 seconds** or **10 seconds**.
- A message you send then waits with an **Undo** link; with *Delivery status as text* on it reads "Not sent yet · Undo takes it back". **Undo** puts the text, and its reply, back in the box.
- Only text sent from the message box waits. Attachments, recordings, scheduled sends and console messages bypass Undo. If you quit, pending text returns to drafts. After a crash or power loss, it returns when you reopen Message Link.

### Edit your last message {#edit-message}

- On Messenger and Instagram, press <kbd>Up</kbd> in an empty message box to edit your newest message. It must be text only and already confirmed by the service.
- Under **Editing message**, press <kbd>Enter</kbd> or click the check mark to save, <kbd>Esc</kbd> to cancel or <kbd>Shift+Enter</kbd> for a new line. Your draft returns afterward.
- For older texts, choose **Edit message** in your message's menu. Changes appear immediately with **Edited**. If the service refuses, the original returns. If you can no longer edit or delete, a notice explains why.
- An edit can't leave a message empty. If Message Link couldn't confirm an earlier change to a message, it won't change it again until you've checked.

### Safety nets {#safety-nets}

If delivery is uncertain, Message Link won't resend on its own. Up to 100 sends can await confirmation.

- **Not sent** in red means the service refused the message or attachment. Hover to see why. **Retry** tries once, **Edit** returns text to the box and **Remove** clears the failed message.
- **Not confirmed yet** means the service accepted the message but hasn't confirmed it after two minutes. Choose **Check again** in the message menu to check without resending.
- **May not have sent** means the outcome is unknown. **Check the conversation on another device before sending again.** If the text appears, the warning clears on all devices.
- After a restart, check any warning about an unconfirmed message or scheduled send. Use the time shown to find it before trying again.

## 7. Photos, files and voice messages {#media}

### Attaching {#attaching}

- Click the **paperclip**, drag files onto the conversation, paste a picture or files copied in File Explorer with <kbd>Ctrl+V</kbd>, or choose a GIF.
- In File Explorer, Edge, Snipping Tool, Photos or another sharing app, choose **Share → Message Link**. File Explorer also offers **Send to → Message Link**. Pick a chat. Files attach and links or text appear in the box without sending. Pictures without a file get the name *Screenshot* with the date and time.
- Up to **10 photos** at once, or one video or file. Each item up to 50 MB (100 MB to Hermes), a photo set up to 100 MB. Photos can wait unsent in up to four conversations at a time.
- An attachment can't go with a reply: cancel the reply first.

### Photos waiting to send {#staged-photos}

- Photos wait as thumbnails above the box until you press <kbd>Enter</kbd>. The order you see is the order they're sent.
- Click one to view it. Drag to reorder (mouse or pen), or select one and press <kbd>Alt+Left</kbd>/<kbd>Alt+Right</kbd>. **×**, <kbd>Delete</kbd> or <kbd>Backspace</kbd> removes it. Right-click a thumbnail for View, Move left, Move right and Remove.
- Text you add goes as a caption where the service supports it, otherwise as its own message after the photos. On Google Messages each photo is its own message.
- While an attachment is sending, <kbd>Enter</kbd> queues what you've written to go after it. If the attachment doesn't send, your words come back to the box unsent.

### How photos show {#photo-display}

- Click a photo, strip (two or three) or stack (**N photos** for four or more) to open the viewer.
- Right-click a photo for **Copy image**. Copied images, like copied codes, are kept out of Windows clipboard history.
- Google Messages gets photos from your phone. If a full-size photo doesn't appear, check whether your phone is still downloading it or has auto-download off. Choose **Retry** after a failure.

### The photo viewer {#media-viewer}

- Click a photo to open it in a separate window. Viewing a photo doesn't mark the chat read.
- **Zoom** up to 8× with the slider or mouse wheel. Drag to pan.
- Press <kbd>Left</kbd>/<kbd>Right</kbd> to browse, loading older photos as you go. Double-click or press <kbd>F11</kbd> for full screen. Press <kbd>Esc</kbd> to close.
- **Download** saves the original. Move the mouse to bring back hidden controls.
- Videos show download progress before playback. If there's no thumbnail, use the play button. Older Messenger attachments may take a moment to reopen.

Some media downloads before you open a chat, even over mobile data. See [Storage](#storage) for automatic downloads, limits and how long copies last.

### Saving {#saving-attachments}

On Android, saved photos and videos go into the **Message Link** album in Pictures or Movies.

Choose **Save attachment** in the message menu for a photo or file. On the hover toolbar, **Save photo** or **Save N photos** lets you pick a folder and reports how many photos it saved.

Saved files are marked as coming from the internet, as a browser marks a download, so Windows checks them before they open. A photo in a set always saves as a picture, whatever its name says.

### Cards {#cards}

- **Contact cards** show the name, number and email, with **Message** and **Copy number**.
- On Android, **+** → **Contact** sends one of your phone's contacts as a card: its name, numbers, email, company, address, website and photo, never its notes. Android 17 shares only the contact you pick; earlier versions ask once for access to your contacts. Google Voice sends photos only.
- **Files** show a type and **Download**. Programs and shortcuts appear as such even if mislabeled. Unnamed files show the type, such as **ZIP file**, and save as **Attachment** with the matching extension.
- **Links** show a preview unless you turn off *Link previews*. Recent previews include links sent from your phone. Update your server for place names in new Google Maps previews on Google Messages and Messenger.
- **Preview privacy.** Fetching a preview can reveal your network address to the site before you open the chat. Message Link skips Spam and unknown senders. A sender is known if they're a phone contact (Google Messages) or you've written in the chat.
- [Private reading](#private-reading) limits previews to your own links on that service. Facebook and Instagram posts shared in Messenger can still include previews supplied by Meta with the message.
- A link whose words read as one web address but would open another shows as plain text, so what you click is what you read.
- **Shared reels and posts** offer **Open in Instagram** or **Open in Facebook**. Click anywhere on a Facebook card to follow its action, such as **View listing**. To reply to Marketplace Assistant, select **Answer in Messenger**.
- A message of one to three emoji shows them large, without a bubble.

### Voice messages {#voice-messages}

- On Google Messages and Messenger, click the microphone (empty box) or press <kbd>Ctrl+Shift+R</kbd>. A bar shows a level meter and a timer, up to **5 minutes**. <kbd>Esc</kbd> cancels; **Stop** ends it.
- The recording then waits in the box so you can play it back, or delete it, before sending.
- If Windows blocks the microphone, Message Link tells you and offers **Open microphone settings**.
- Received voice messages play in place with a waveform, a slider, a **speed button (1×, 1.5×, 2×)** and Save. One plays at a time.
- Instagram and Google Voice can't send voice messages; Instagram's received ones play.

## 8. Working with a message {#message-actions}

Hover for **Reply**, **React**, **Save photo** and **More actions** (⋯). Point at the time for the full date and service. Very narrow windows hide the time. Right-click or choose ⋯ for available actions.

| Item | What it does |
|---|---|
| **Copy link** | Copies the link you right-clicked |
| **Copy selection** | Copies the words you selected |
| **Copy code 482913** | Copies a one-time code from an incoming message in one click. It only appears when the message clearly holds a code, never a phone number, an amount or a date |
| **Copy** | Copies the message's text |
| **Forward…** | Choose a conversation; the text and any photos land in its message box for you to send |
| **Save** / **Unsave** | Keeps it in [Saved Messages](#saved-messages) |
| **Remind me** | A notification about it later; see [Message reminders](#message-reminders) |
| **Save attachment** | One for each photo or file |
| **Edit message** | Your own text, on Messenger and Instagram |
| **Delete for me** | Removes your copy; others keep theirs |
| **Delete for everyone** | Asks the service to remove it for everyone |
| **Reply** | Replies to this exact message |
| **Go to original message** | Jumps to what a reply quoted |
| **React** / **Remove my reaction** | Emoji reactions |
| **Check again** | Asks the service whether an unconfirmed send went through |
| **Message details** | Sent time, status, route, encryption and who read it, with a Technical details section |

### Replies {#replies}

- Choose **Reply** to write a text reply. Check the name or “You” above the box. “Reply” means the original hasn't loaded. “Earlier message” means the text wasn't kept. Select **×** or press <kbd>Esc</kbd> to cancel.
- **Click the quote** to highlight the original. Message Link searches up to three earlier pages. On Instagram, scroll up to load it first.
- Google Messages offers replies only in RCS chats; Google Voice has none.

### Reactions {#reactions}

- **React** shows the service's emoji: Google Messages 👍 ❤️ 😂 😮 😢 👎, Messenger 👍 ❤️ 😆 😮 😢 😡 (one each, so a new one replaces yours), Instagram ❤️ 😂 😮 😢 😡 👍.
- Choose **More reactions** (the smiley with a plus) to search all emoji. On Android, touch and hold an emoji in the picker to choose a skin tone.
- Click a reaction badge to add or remove yours. The number counts matching reactions. Hover to see who reacted.

Windows and Android notify you when someone adds or changes a reaction to your message. Your own reactions and removals stay quiet. Reactions don't mark chats unread. After a restart, Google Messages and Instagram may skip alerts if the change is unclear.

### Deleting {#deleting}

Check the message before confirming. **Delete for me** removes your copy. **Delete for everyone** requests removal for all participants. If the service refuses, the message returns with an explanation.

- **Google Messages** offers **Delete for me** only. It removes the message across your account, including your phone.
- **Messenger** offers **Delete for everyone** for your own messages and **Delete for me** outside encrypted chats.
- **Google Voice** offers neither.
- **Instagram** offers only **Delete for everyone**, for your own messages.

## 9. Reading a conversation {#reading}

### Layout {#layout}

- Messages appear by day and sender, with names in groups and a time after a ten-minute gap. Hover for a message's time, then point at the time for the full date.
- While you scroll, a **date pill** shows at the top and fades when you stop.
- On Messenger and Instagram, **New messages** marks where you left off until you send. Google Messages and Google Voice don't provide that position.
- Links and email addresses are clickable; hover a link for its full address. Message text can be selected and copied.
- **Encryption**: hovering the newest message shows a lock when it was end-to-end encrypted, and Google's "RCS chat with …" note reads "Private chat with …". SMS and MMS never show a lock.

### Delivery and read status {#receipts}

- Your latest outgoing message shows “Sending…”, “Sent”, “Delivered” or “Read”. A reply hides “Delivered” but leaves “Sent” visible.
- Click any message you sent to show its status, and click again to put it away.
- Turn off **Delivery status as text** in [Appearance](#settings-appearance) for icons. A gray clock means sending, one gray check sent, two delivered. Two white checks (black in light mode) mean read. Red signals failure and an amber question mark means uncertain. “Not confirmed yet”, “May not have sent” and “Edited” stay visible as text.
- In groups, small **read faces** sit under the newest message each person has read, and slide down as they read on. Hover for "Read by …".
- Receipts appear only where the service reports them. Google Voice shows "Sent"; SMS never reports Read.

### Typing {#typing}

- Moving dots above the message box show who's typing, with up to three photos in groups. Hover for names.
- Your own typing is sent on Google Messages, Messenger and Instagram, unless [private reading](#private-reading) is on for that service.

### Scrolling {#scrolling}

- The conversation follows new messages while you're at the bottom; scroll up and it stays put. A **Latest** pill appears, becoming **N new** as messages arrive. Click it to jump down.
- Scrolling near the top loads earlier messages without losing your place. Message Link keeps up to 1,000 recent messages per conversation; older ones are still found by [search](#search).
- Search results, saved messages, reminders and the gallery **open the conversation at that exact message**, highlighted. That never marks it read.

### When a conversation is marked read {#read-state}

- A chat is marked read after half a second at the bottom with the window in front. Settings, New chat, the viewer and dialogs delay this until you close them if you're still at the bottom.
- Never while you're away: the PC is locked, the screen saver is on, or there's been no mouse or keyboard input for 3 minutes. It's marked read once you're back.
- Never while you're looking at an older stretch opened from search.
- After a notification or a share brings Message Link forward, it waits until you click, type or scroll.
- With [private reading](#private-reading) on for that service, it's marked read in Message Link only.
- **Mark as unread** in the conversation menu marks it unread in Message Link.

### Calls and voicemail {#calls-and-voicemail}

Google Voice shows call cards. You can't place or answer calls in Message Link.

- **Missed calls** and **voicemail** appear in the list. Answered and outgoing calls, including unanswered outgoing calls, don't count as unread. Find them under **Services → Type → Calls** or by searching on PC or phone.
- Check the badge (red for missed, blue for voicemail, green for connected), call type and date.
- **Voicemail** displays Google's transcript and downloads audio when the card comes into view. Play it there or choose **Save** for a file named after the caller and date.
- **Send a message to *name*** opens the text conversation. If both Google Voice and your phone's Google Messages can reach them, Message Link asks which to use.

### Details {#details-panel}

Click the conversation's title, or **Details** in its menu, for a panel beside the conversation (over it in a narrow window):

- the photo and **Accounts** (**People** in a group), with copy buttons for names, usernames and numbers;
- counts of **Media**, **Links**, **Files** and **Audio** in what's loaded, each opening the gallery;
- **Search conversation**, **Saved messages** and **Mute notifications**. A Messenger conversation muted on your phone shows as muted; **Unmute notifications in Message Link (muted in Messenger)** leaves it muted in Messenger;
- for a merged conversation, a suggestion when the same person is also on another service;
- for an ordinary Messenger group: **Rename group…**, **Add people…** and the **People** list, with **Remove** if you're one of its admins. Each asks first, because everyone in the group sees the change. End-to-end encrypted groups can't be changed here.

### Shared content {#shared-content}

- **Shared content** in the conversation menu has tabs for **Media**, **Links**, **Files** and **Audio**.
- Media is a grid grouped by Today, Yesterday, This week, This month and then by month. Sort **Newest first** or **Oldest first**, and show All, Photos or Videos. It loads earlier items as you scroll, or with **Load earlier**.
- Links open with a click; right-click for **Open link**, **Copy link** or **Go to message**.

### Conversations in their own window {#pop-out-windows}

- **Open in new window** (<kbd>Ctrl+Shift+N</kbd>) moves writing and your draft to a separate window.
- In the main window, select **This conversation is open in another window**, **Reply** or **Edit message** to switch to it.
- The pop-out's title bar shows the conversation's name and number. Its **Show one service** and **⋯** buttons sit beside minimize.
- **Keep on top** lasts until the window closes. Choose **Move to main window** in either window to return.
- Windows open when you quit come back next time, behind the main window and without marking anything read, on a monitor that still exists.

## 10. Merged conversations {#linked-conversations}

Merge up to eight one-to-one chats with the same person. You'll see one history with service labels. Nothing changes on the services. Close any separate windows for those chats first. Message Link saves drafts automatically and stops the merge if it can't save them.

1. Choose **Merge with another conversation…** in the chat menu. In **Merge conversations**, enter an optional name.
2. Pick from **Suggested** or **All conversations**, or use **Find a conversation**. Check that different numbers belong to the same person. Matching Google Voice calls and voicemail come along.
3. To join an existing merge, pick it under **Merged conversations**. It keeps its name and settings. Search by any member chat's name.

Use **Show one service** to filter on this PC only. Android may show recent messages while connecting. If saved history could have gaps, it waits for the server.

**Choose how to send**

- Message Link checks where the person last wrote and uses that service. If it can't tell, choose **Send using**. Replies always use the original message's service without asking.
- Open **Send using** (<kbd>Alt+Down</kbd>) to switch. Look for **Last message**, the number or, for a shared number, RCS, SMS or Encrypted. Select **Always use for *name*** to remember a choice.
- **Send with *service*?** warns when you're switching from your last send. Check both services. **Send** or <kbd>Enter</kbd> confirms the new service. **Cancel** or <kbd>Esc</kbd> keeps the text unsent. With **Always use** on, you get one prompt if the person wrote back elsewhere.

Pins, mutes, labels and reminders apply to the whole chat. You can archive it only in Message Link and can't delete it. Under **Merged conversations**, choose **Add a conversation…**, **Remove a conversation…** (returns it with messages and drafts) or **Unmerge conversations…**.

**Combine Google Voice calls with Google Messages**

Open **Settings → Connections → Message Link Server** → **Open server page** or the server link. Turn on **Combine calls and voicemail with Google Messages** for each Voice number you want. It's off by default and also available during setup.

- Existing and new missed calls and voicemail join your texts only when exactly one individual Google Messages chat matches the full number. Texts still use Google Messages. Voice texts and answered calls stay separate.
- Turning this on doesn't mark anything read. **Opening the chat can mark all linked missed calls and voicemail read**, including older ones you can't see. Your usual read and private reading settings apply.
- Turning off one number separates only its automatic matches. Your Google Messages name, draft, labels, pin, mute, snooze and archive settings stay put. Manual merges keep their settings. **Unmerge conversations…** keeps a caller separate even if you turn the setting back on.

## 11. Search {#search}

### The search box {#search-box}

Press <kbd>Ctrl+E</kbd> for **Search** in the title bar and start typing. Choose a chat or message to open it, or a contact marked **New chat** to [start a conversation](#new-chats-and-groups).

Suggestions include up to 4 conversations, 12 messages with senders and 4 contacts. Conversations may appear first. Check the bottom for coverage or “Some accounts could not be searched”. If “More messages match”, add a word.

### The full search window {#search-window}

Open it with **Search messages…** (More options or Commands), <kbd>Ctrl+F</kbd> in a conversation, or **Search conversation** in its details.

- **Search in**: Conversations (name or network), Conversation participants, Messages in all conversations, or Messages in the current conversation.
- Use **Filters** to narrow messages by **Person**, **Service**, **Content** (photos, videos, links, files, audio, calls or voicemail) or **From** / **Through** dates. With a filter, leave the text blank to browse.
- Match the **start** of each word in any order. “rest caf” finds “Café restaurant”. Search ignores case and accents and accepts any alphabet, styled letters like 𝐀𝐥𝐞𝐱 and numerals like Ⅻ.
- Results show the service, sender, date and the matching words, with the selected message beside the list. **Open result** opens it at that message. 30 results at a time, up to 500.

### What search covers {#search-coverage}

- **Google Messages**: your Message Link Server downloads your older texts in the background into an encrypted archive, so they're searchable even while your phone is offline.
- **Messenger**: all the history Message Link keeps for it.
- **Instagram** and **Google Voice**: what's been loaded, recent conversations Message Link keeps, and Voice's call records. A result older than the newest 1,000 messages in a conversation can't be jumped to.
- Opening a result never marks a conversation read.

## 12. New chats and groups {#new-chats-and-groups}

Press <kbd>Ctrl+N</kbd> or select **New chat** above the list, in the tray or on the jump list. You can also pick a contact in search. Look for “Choose a recipient”.

- **Choose a service**, or **All services** to look everywhere at once, then type a **name, phone number or handle**. Before you type, Message Link shows **Frequent**, **Suggested** and **Recent** people.
- Each pick becomes a pill on the To line; click a pill or press <kbd>Backspace</kbd> to remove it. Add several to make a group; everyone must be on the same service.
- **Start chat** (at the end of the To line, beside **Cancel**) opens it. A conversation that already exists just opens, and nothing is sent.
- **Texting service.** If you use both Google Messages and Google Voice, **All services** lists each number once. Check the button, such as **Text with Google Messages**. Its arrow changes this text and the default for future texts. Google Messages is the initial default. You can also change it in [Settings → Messaging](#settings-messaging).
- Google Messages and Google Voice share contacts: each one also finds the people the other knows, so Google Messages finds your whole Google Contacts list when Voice is connected.
- **Groups**: Google Messages up to 20 other people, Messenger up to 50, Instagram up to 32, each with an optional **Group name**. Messenger groups made here are ordinary, not end-to-end encrypted. Google Voice can't start groups.
- **Instagram requires a first message** for a new conversation. **Send and open** sends it immediately.
- A phone number typed for Google Messages or Google Voice works even if it isn't in your contacts.

> **Careful:** Creating a group puts it in every member's list. Message Link can't delete it. If the outcome is unclear, check before trying again to avoid creating a duplicate.

> **Tip:** To search Messenger or Instagram, type at least three letters and pause.

## 13. Notifications {#notifications}

Message Link shows Windows notifications while it's running, including from the tray. Turn them on or off with **Message notifications** in [Settings → Notifications](#settings-notifications).

### What a notification offers {#notification-actions}

- The conversation's name (or "Sender · Group"), the message and the service.
- **Reply** with a text box, and **Mark read**, where the service allows them.
- **Remind me in 1 hour** and **Mute** (until you unmute).
- Click it to open the conversation, in its own window if it's popped out.
- Buttons work for a week even after you close Message Link. Check for “Reply accepted”, “Reply not sent” or “Reply outcome unknown”. If unknown, **check the conversation before replying again**. Message Link won't resend automatically.

### When notifications appear {#when-notifications-appear}

- **Not while you're in Message Link.** While the main window is in front, nothing is posted.
- **Notification Center only**, without sound or banners, when paused, locked, using a screen saver or inactive for 15 minutes. This also applies to missed messages after sleep or time offline.
- **Never** for muted, archived or spam conversations, services you switched off, your own messages, edits, or messages that arrived more than 10 minutes before the PC reconnected.
- A conversation you asked to **Remind me later** stays quiet, then gives one reminder at that time.
- **Remind me about unread messages** (off by default) repeats every 15 minutes for up to a day until you read, mute or snooze the chat. It stays quiet while you're using Message Link or away. In combined Google Messages chats, unread Voice calls and voicemail don't prolong text reminders.

### Pausing {#pausing-notifications}

- Choose **Pause notifications** in the tray or Commands, or **Pause** in Settings → Notifications → Sounds and privacy. Choose 1 hour or until 8:00 AM tomorrow. Pauses survive restarts.
- **Resume** wherever you paused. The tray tooltip says "notifications paused".

### Sounds and privacy {#notification-options}

Open **Settings → Notifications → Sounds and privacy**.

- Under **Services**, turn alerts on or off and pick a sound per service or Google Voice number. This doesn't mute the service itself.
- Choose a built-in sound like Pulse (default) or Dock, a Windows sound like Chimes or Ding, **No sound** or **Choose a file** for a WAV under 2 MB. Selecting a sound plays it. Use the play button to hear it again.
- Text message, Mail, Reminder and Windows default follow your Windows sound scheme. During Do Not Disturb, or for a scheduled reminder, any other sound is replaced by Text message.
- **Show in notifications**: **Sender and message**, **Sender only** ("New message") or **No details**. **Show the sender's photo** is on by default.

**Send test** on the same page shows a test notification whose buttons answer without contacting anyone. Windows' own settings (Do not disturb, Focus) can still hold banners back; Message Link can't change those.

### When your server goes quiet {#server-quiet}

If Android hears nothing from your server for three hours and can't reach it, tap **Message Link can't reach your server**. Turn on notifications in the installed service apps until the connection returns. Tap the recovery notification to turn them off again.

Open **Settings → Other messaging apps** for the same list. Turn off **Server connection alerts** to stop these notices.

## 14. Privacy {#privacy}

### Private reading {#private-reading}

Turn on **Settings → Messaging → Private reading** for each service you want. Message Link sends **no read receipt** and hides your typing there. Chats appear read across your Message Link devices, including the console. The service and the other person still see them as unread. Message Link skips fetching previews of other people's links.

To send a receipt anyway, choose **Send read receipt** in the chat menu, **Mark read** on a notification or `/read name` in the console. With no name, `/read` uses the current target or whoever wrote last.

### What stays in Message Link {#what-stays-local}

- Your server shares pins, mutes, labels, reminders, unread marks, saved messages, quick replies, drafts and custom names and photos across Message Link devices. They stay off the messaging services.
- On this PC, drafts, saved history, sign-ins, the Google search archive and your GIPHY key are stored protected for your Windows user.
- Diagnostic logs hold steps, counts and states: no message text, contact details or sign-in information.
- Search results, saved messages and the gallery never mark anything read.

### What leaves this PC {#what-leaves}

- Your [Message Link Server](#messages-server) connects to the services. Those connections come from the computer running the server.
- **Link previews** can reveal your network address to the linked site before you open the chat. Message Link fetches previews for your own links and, outside [private reading](#private-reading), known senders' links. It skips Spam. Meta can supply previews with posts shared in Messenger. Turn previews off in [Appearance](#settings-appearance).
- **GIF search** goes to GIPHY, only when you use it.
- **Backups** are your Message Link Server's, written to the folder or network share you choose on its page.
- **Tailscale** sign-in under Connections → Server registers this PC on your network. Tailscale's coordination servers learn it's connected. Relays may carry traffic, which stays encrypted between your PC and server.

## 15. Living on your desktop {#living-on-your-desktop}

### The system tray {#tray}

- **Closing the window keeps Message Link running** and notifying by default. Change **Keep running when the window closes** in [Startup and tray](#settings-startup).
- **Minimize to the system tray** (off by default) hides the taskbar button when you minimize.
- Click the tray icon to open Message Link. Its tooltip says "Message Link · 3 unread conversations".
- Windows first puts the icon with the hidden icons. Drag it onto the taskbar to keep it in view; it stays there when Message Link updates.
- Right-click for **Open Message Link**, up to five unread chats (then “N more unread…”), **New chat**, **Open console**, **Pause notifications** or **Resume**, **Settings** and **Close Message Link** (**Quit Message Link** with a remote server).
- Quitting with unsaved text asks "Keep your unsaved messages?", and quitting while an edit, delete or reaction is still on its way asks first too. Message Link won't quit in the middle of a send.
- If [this PC runs your server](#own-server), **Manage server** opens its page. **Close Message Link** leaves accounts and phones connected. **Quit Message Link and server** waits for sends to finish and stops both.
- With only the server running, hover over its icon for the connected account count. Choose **Open Message Link**, **Manage server** or **Quit Message Link Server**.

### The taskbar {#taskbar}

- A badge shows how many conversations are unread (1 to 9, then 9+). Unread counts include muted and archived conversations and leave out spam.
- Right-click the taskbar button for the jump list:
  - **Pinned**: up to nine pinned conversations, alphabetically (seven when the suggestions need the room).
  - **Suggested** shows three chats based on recent activity, how often and when you write, and which chats you open. At first you'll see recent chats. Activity stays encrypted on this PC without message text.
  - **New chat**, **Search** and **Close Message Link** (**Quit Message Link** on a PC that uses a server elsewhere), as in the tray.
  - **Photos in the taskbar menu** shows contact photos or colored initials. Windows needs ordinary files, so the app keeps photo copies in its data folder until the chat leaves the menu, you sign out or uninstall. Turn this off in [Startup and tray](#settings-startup) to remove all copies and show the app icon.
- A small progress bar on the button, and a dot above the list, show a launch that's still loading.

### Start with Windows {#start-with-windows}

**Start with Windows** starts Message Link in the tray when you sign in, connecting and notifying in the background. Nothing is marked read until you open it. If it was turned off on Windows' Startup apps page, Settings tells you and links to that page.

### Global shortcut {#global-shortcut}

<kbd>Ctrl+Alt+Shift+M</kbd> shows Message Link from any app, and pressing it again hides it. Choose <kbd>Ctrl+Alt+M</kbd>, <kbd>Win+Alt+M</kbd> or Off in [Startup and tray](#settings-startup). If another app holds the keys, Settings says "Another app is using …".

### Windows and restarts {#windows-and-restarts}

- Message Link remembers its window size, whether it was maximized, the list's width and the compact list. A first run opens centered.
- [Conversations in their own window](#pop-out-windows) come back where you left them.
- When you sign out of Windows or restart, Message Link saves your drafts and closes within a few seconds, without asking. A send still in flight is reported as unknown afterwards, never resent.
- After a [Microsoft Store update](#settings-about), Message Link opens again as you left it: in the tray, or with its window showing. Nothing is marked read until you go back to the window.
- Message Link reconnects after sleep or a dropped network, and a service whose connection stops after it had connected resumes from its saved sign-in.

## 16. The chat console {#the-chat-console}

Use `mlink` to read and send messages through your Message Link Server in a terminal. Messages from all services appear in one live feed.

- **From Message Link**: <kbd>Ctrl+`</kbd>, **Chat console** in Commands, or **Open console** in the tray menu opens it in Windows Terminal.
- **From any terminal**: type `mlink`. On a PC that runs its own server, nothing else is needed.
- **For a server elsewhere**: on the server's page choose **Add a device**, then **PC**, and run `mlink join` with the link it shows. Or run `mlink join` with the server's address and approve the new device on the server's page. `mlink leave` forgets the server.
- **On Unraid**: open the container's console and type `mlink`.

Opening a conversation, the tour and pausing notifications are in the Message Link app.

> **Careful:** Plain text, `/r`, `/reply` and `/w` send messages. The console never shows you typing. Check the outcome printed after a send, especially if the original line has scrolled away. Unknown outcomes aren't retried. A `/repeat` you set up sends to Hermes on schedule until canceled.

> **Real people see these:** Reactions, replies and edits are visible in the chat. Read receipts can show you've read it. Deleting changes your account permanently. Blocking reports the number to Google. Sends, `/react`, `/like`, `/unreact`, `/reply`, `/edit`, `/unsend`, `/delete`, `/block` and `/read all` run only once on their own line, never through chains, pipes, aliases or `!!`.

### The screen {#console-screen}

- **The scroll** starts with your last login and `/neofetch`, then shows incoming messages with times and color-coded services. They stay in your terminal's scrollback.
- **The prompt** changes from `mlink>` to `mlink:Robin>` when you choose someone. Look above it for typing and hints, below for completions and command syntax.
- **Themes**: `/theme campbell`, `phosphor` (green screen), `amber`, `ice` or `mono`. Service colors stay their own in every theme.

### Talking {#console-talking}

| Command | What it does |
|---|---|
| plain text | Sends to the person the prompt shows |
| `/r text` | Replies to whoever wrote last. The recipient is fixed the moment you type "/r ", so a new arrival can't steal your reply. `/r` alone makes them the target |
| `/w name text` | Messages someone (also `/msg`, `/query`). `/w name` alone makes them the target. Add `@google`, `@messenger`, `@voice`, `@voice:label`, `@instagram` or `@hermes` to choose a service; quote names with spaces |
| `/to name` | Chooses who plain text goes to, without sending; `/to off` clears it |
| `/read name` | Marks a conversation read on the service |
| `/read all` | Marks read every conversation `/ls unread` lists (also `/read *`). Add `@google`, `@messenger` or `@voice` for one service. It says how many first; type `/read all yes` within 60 seconds to do it. Spam and Instagram are left out; `/read name` marks an Instagram conversation read |
| `/mute name`, `/unmute name` | Mutes in Message Link |
| `/reply m3 text` | Replies quoting a message, in that message's conversation; `/reply text` alone is `/r` |
| `/react m3 👍`, `/like m3`, `/unreact m3` | Reacts to a message with any emoji (or by name: `/react m3 heart`), likes it with the service's own like (👍, or ❤️ on Instagram), or takes your reaction back |
| `/edit m3 text`, `/unsend m3` | Changes the words of a message you sent, or removes it for everyone, where the service can |
| `/new` | In a Hermes conversation: starts a new conversation. Hermes doesn't see what was said before; the earlier messages stay |
| `/repeat weekdays 7:00 Morning brief` | In a Hermes conversation, on a server: asks Hermes the same thing on those days at that time, in the server's time zone. Days are `daily`, `weekdays`, `weekends` or days such as `mon,wed,fri`; the time is `7:00`, `19:30` or `7:30pm`. `/repeat` alone lists the conversation's repeats, numbered; `/repeat cancel 2` stops one |
| `/approve` | In a Hermes conversation: lets Hermes run the command it's waiting on, this one time. With several waiting, `/approve` alone lists them, numbered, and `/approve 2` answers one |
| `/deny` | In a Hermes conversation: Hermes doesn't run the command it's waiting on. `/deny 2` answers one of several |

For Hermes, **Scheduled:** marks a repeat. Watch the status line for progress. When Hermes **wants to run** a command, review the command and reason before `/approve` or `/deny`. You can't quote, react, edit or remove messages there.

To send a line that starts with a slash, start it with `//`; one that starts with `!`, start it with `\!`.

**Commands without the slash.** At `mlink>`, try `ls unread`, `msgs 3` or `man ls`. Sends (`/r`, `/reply`, `/w`) still require a slash. Once you choose someone, plain text goes to them.

**Text that looks like a command.** With a recipient selected, the prompt holds short lines like `ls unread` or `delete 3`. Press <kbd>Enter</kbd> again within 15 seconds to send the text, or add the slash to run the command. Ordinary sentences go immediately.

### Managing conversations {#console-managing}

| Command | What it does |
|---|---|
| `/archive name`, `/unarchive name` | Archives on the service for Google Messages, Messenger and Google Voice; Instagram and linked conversations are archived in Message Link, and the console says which |
| `/pin name`, `/unpin name` | Pins in Message Link |
| `/unread name` | Marks it unread in Message Link, as **Mark as unread** does; the service isn't told |
| `/delete name` | Deletes a conversation where its menu offers **Delete…** (in two steps, below) |
| `/block name` | **Block and report spam**, for one person's Google Messages conversation (in two steps, below) |
| `/notspam name` | **Not spam**: moves a Google Messages or Google Voice conversation out of Spam, and unblocks a Google Messages number. `/ls spam` numbers what's there |
| `/label name Family`, `/unlabel name Family` | Puts one of your labels on it, or takes it off |
| `/snooze name 1h` | **Remind me later**: `30m`, `1h`, `tonight`, `tomorrow`, a time like `17:30`, or `off` |
| `/copy m3`, `/save m3`, `/remind m3 tonight` | Copies a message's words, keeps it in Saved Messages, or reminds you about it later |

Mutes, pins, labels, snoozes and saved messages are kept by the server, so every device that uses it shows them.

### Acting on a conversation or message {#console-acting}

A conversation is named as everywhere else: a name, a number from the last `/ls` or `/search`, or `.`. A message is named by:

- `m3`: message 3 of the last `/msgs`. `/msgs` lists a conversation's recent messages, numbered with the newest last, from the server's copy; nothing is marked read.
- a `/search` result number, or `#4`.
- `^`: the newest message from the person the prompt shows; `^2` the one before it.

For `/delete`, `/unsend` and `/block`, review the first command's warning. For example, `/delete 3` shows what will happen. To confirm the same target, type `/delete 3 yes` within 60 seconds.

Deleting a message uses **Delete for me** or, if that's the only option, **Delete for everyone**. The console explains unsupported actions without sending anything. It reports uncertain outcomes without retrying.

Add `--help` (or `-h`) to any command, such as `/delete 3 --help`, to see its manual page without running it.

### Looking {#console-looking}

| Command | What it does |
|---|---|
| `/ls [view]` | Numbered list of conversations: all (or `*`), unread, pinned, muted, archived, spam, a service or a name |
| `/msgs [name] [count]` | A conversation's recent messages, numbered `m1`, `m2` …, from the server's copy. `/msgs *` lists every conversation's, one line each: `/msgs * \| grep "dinner"` finds a word in any of them |
| `/search words` | Numbered search results with the words highlighted; add `@messenger` and so on to narrow it. It looks deeper than `/msgs` |
| `/grep words` | Finds lines already in the scroll, with the same rules as `\| grep` |
| `/thread [view] [name]` | Inspects a conversation from what this terminal holds: `info` (flags, what it can do, merged members), `members`, `media`, `stats` (who writes, at what hours, how quickly each side answers), `raw` (ids and fields) and `route` |
| `/route name` | Traces, hop by hop, how a message would be sent and why that service, without sending |
| `/history [hours]` | Shows earlier messages the server has sent this terminal: the last day, or up to 168 hours |
| `/filter what`, `/watch name` | Shows only some services, or one person; `/filter all` or `/watch off` resets |
| `/events quiet\|normal\|all` | How much shows: messages only, plus edits, reactions and connections, plus read receipts and typing |

**Names everywhere** can be typed in part, quoted, given `@service`, a number from the last `/ls` or `/search`, or `.` for the conversation the prompt shows: `/to 3`, `/thread stats .`.

### Console apps {#console-apps}

These take over the terminal's screen until you press <kbd>q</kbd> or <kbd>Esc</kbd>; the scroll is as you left it. Pasted text goes only into an app's filter line; anywhere else it does nothing.

- `/top`: a live monitor with three pages (<kbd>Tab</kbd> or <kbd>1</kbd> to <kbd>3</kbd>): **overview** (services, the memory and processor time each service uses on the server, messages per minute, sends in flight, recent activity), **workers** and **queues** (sends in flight and scheduled). `/workers` and `/queues` open it on that page; <kbd>p</kbd> pauses it.
- `/chats`: a full-screen conversation browser. <kbd>Up</kbd>/<kbd>Down</kbd> move, <kbd>Enter</kbd> or <kbd>t</kbd> makes it your target, <kbd>i</kbd> and <kbd>s</kbd> inspect it, <kbd>m</kbd> mutes, <kbd>/</kbd> filters as you type, <kbd>Tab</kbd> changes view, <kbd>1</kbd> to <kbd>4</kbd> choose a service. <kbd>r</kbd> marks read only after you answer <kbd>y</kbd>.
- `/logs [source]`: the server's diagnostic logs, live. <kbd>Tab</kbd> changes log, <kbd>f</kbd> follows, <kbd>/</kbd> greps, <kbd>g</kbd>/<kbd>G</kbd> jump to the top or end, <kbd>c</kbd> copies what's shown.
- `/matrix` shows falling characters, or a still image with Windows animation effects off. Press any key to return.

### The shell {#console-shell}

- `a ; b` runs both commands; `a && b` runs b only if a worked.
- `|` sends a command's output through filters: `grep` (capitals make it exact), `head`, `tail`, `sort`, `uniq`, `wc`, `nl`, `cowsay`, `copy` (to the clipboard) and `less` (a full-screen pager). For example `/ls unread | head 5` or `/thread stats . | copy`.
- `!!` runs your last command again, `!3` the third in `/commands`, `!word` the last one starting with that word. A message is never re-sent this way: it comes back to the prompt for you to send or not.
- `/alias u=/ls unread` makes `/u` a command; `/alias` lists them and `/unalias u` removes one. Aliases run commands, never sends or changes to a conversation or message, and are saved protected for this terminal.
- `/commands [words]` lists what you've typed: the last 500 lines, saved sealed on this computer for this terminal.

### Everything else {#console-other}

- `/status`: service health, unread and sends. The console's unread counts take in every conversation, muted, archived and spam included. `/diag`: a checklist of the server and its services. `/whoami`, `/uptime`.
- `/mirror` shows the last comparison of server copies with each service. `/mirror now` starts a check. Checks don't send messages or mark chats read.
- `/clear` (or <kbd>Ctrl+L</kbd>) clears the scroll; nothing is deleted.
- `/help` lists commands, `/help talk` (or manage, look, apps, system, fun) lists one group with what each does, `/help command` (or `command --help`) shows its manual page, and `/help word` searches them. `/guide [topic]` shows this guide.
- `/exit` (or `/quit`) leaves the console.
- `/theme`, `/banner`, `/neofetch`, `/fortune`, `/cowsay text`, `/date`, `/echo text`, and `/matrix`, for fun.

### Console keys {#console-keys}

| Keys | What it does |
|---|---|
| <kbd>Tab</kbd> / <kbd>Shift+Tab</kbd> | Complete commands, options, filters and names; the choices list under the prompt |
| <kbd>Right</kbd> or <kbd>End</kbd> | Take the gray suggestion of an earlier command |
| <kbd>Up</kbd> / <kbd>Down</kbd> | Earlier and later lines you typed |
| <kbd>Ctrl+R</kbd> | Search what you typed (reverse-i-search); <kbd>Enter</kbd> takes the match without running it |
| <kbd>Ctrl+A</kbd> / <kbd>Ctrl+E</kbd> | Start or end of the line |
| <kbd>Ctrl+K</kbd> / <kbd>Ctrl+U</kbd> | Clear the line after or before the cursor |
| <kbd>Ctrl+W</kbd> | Delete the word before the cursor |
| <kbd>Esc</kbd> | Clear the line, then the target |
| <kbd>Ctrl+L</kbd> | Clear the scroll |
| <kbd>Ctrl+C</kbd> | Drop the line you're typing |
| <kbd>Ctrl+D</kbd> | On an empty line, quit, as `/exit` does |
| <kbd>F1</kbd> | This chapter |

Your terminal's own selection, copy and find work on the scroll; `/copy` and `| copy` put text on the clipboard.

## 17. Settings {#settings}

Press <kbd>Ctrl+,</kbd> or open Settings from the tray. You'll see **Connections**, or the page list in a narrow window. Commands opens any page directly. Choose **Back to conversations** to return.

### Accounts {#settings-accounts}

Select a service in **Connections** to connect, sign in again or remove accounts on the server page. **Removing an account affects every device on the server** and deletes its scheduled messages. See [Using a Message Link Server](#messages-server) before removing one.

Check the status beside each name or number.

- **Connected** means ready. **Reconnecting…** means the server is still trying. **Not connected** means it stopped.
- For **Signed out**, **Sign in again**, **Account check needed** (confirm your identity) or **Suspended**, follow the service's instructions.
- **No account** means none is set up. **Not available on this server yet** means the server doesn't support that service.

The server page and console use the same status words. Some services show more detail.

- **Google Messages** shows **Phone unavailable**, **Renewing Google sign-in…**, **Google sign-in needs renewing** or **Not paired**. A red warning means you need to make Google Messages the default SMS app on your phone.
- **Messenger** enables encrypted chats at sign-in. If they're off, sign in again. For **Connecting**, **Not connected**, **Removed** (Facebook no longer lists the device) or **Keys missing**, follow the instructions on the card. Message Link never adds a Messenger device automatically.
- **Google Voice** lists each number separately.
- **Hermes** shows **Ready**, **Checking**, **Can't reach Hermes**, **Wrong API key** or **Not found in Hermes** per assistant. Use **Add an assistant** or **Change assistants** on the server page.

The first card, **Message Link Server**, shows the address and status. Select it to open **Connections → Server**. With a remote server, **Contacts** identifies the phone and Google account for **Add to contacts**. If none appears, enable **Save contacts from your PC** on your phone.

### Using a Message Link Server {#messages-server}

Open **Settings → Connections → Message Link Server** to check which computer keeps your accounts connected.

- For [this PC's server](#own-server), choose **Open server page** under **This PC's server**.
- Choose **Use a server elsewhere** for the address form and Tailscale. **Connect to a Message Link Server** on the welcome screen opens this form directly. After setup you'll see the address and server page link.

#### Connecting this PC to a server elsewhere

1. Enter the server's **Address**, its name or IP address and its port, like `server.lan:8787`, and choose **Connect**. The server's page opens in your browser.
2. This PC shows a short code. Approve this PC on the server's page only if the page shows the same code.
3. Enter the **finish code** from the page within 5 minutes. Paste it or type it and choose **Finish**. This PC saves nothing until the code matches.

Join from the server's home network or through Tailscale. With Tailscale, approve from another device that can open the page. Requests expire after 10 minutes. **Cancel** withdraws yours.

You can also connect with a code or link.

- Choose **Use a pairing code instead**, enter the server's **Fingerprint** and a **Pairing code** from its page, and choose **Connect**.
- Under **Add a PC**, choose **Use a join line instead**, enter the server password and select **Show the line**. Paste it or a phone's join link into **Address** to fill in the address, fingerprint and pairing code. Choose **Connect**.

Message Link saves the server after it responds. Until you set a server page password, use the pairing code from installation. Requests to join require a password on the page.

Use **Manage server…** to open the page. You can change the address here or choose **Forget this server** to remove saved details. If someone removed this PC from the server, get a new pairing code and join again.

#### Reaching the server away from home

Use the built-in Tailscale connection. Under **Reach your server from anywhere**, select **Set up**. **Hide** permanently dismisses this shortcut. Tailscale remains available under **Connections → Server**.

- Choose **Sign in to Tailscale** and use your server's Tailscale account in the browser. Follow the card's instructions for device approval or Tailnet Lock.
- Message Link finds your server and uses the first connection that responds. Select **Find the server again** to retry.
- Check the account, PC name, connection (**At home**, **Direct** or **Through Tailscale's relay**) and sign-out date. To stay signed in, choose **Open this PC in Tailscale** → **Machine settings** → **Disable key expiry**.
- **Use another account** and **Sign out** remove this PC from the network. Until you reconnect, you can reach the server only at home.

**Connections** shows **Local network**, **Tailscale** or **Tailscale relay** (slower). If disconnected, check the card or window notice.

- **Sign in again** means you need to pair the PC again. For **Server was set up again**, forget it and rejoin.
- **Server needs an update** or **Message Link needs an update** tells you which to update.
- For **Can't reach the server**, check the connection and any instructions from Tailscale.

#### Joining a phone

1. On your phone, choose **I have a server** → **Scan your server's code**.
2. On your own server page, choose **Add a device** → **Phone…**. Scan only that code. If prompted to update, update Message Link and scan a new code.
3. Check the server name before selecting **Join**. Opening a link alone doesn't join.

To open text links from Phone and Contacts, tap **Choose app** → **Message Link** → **Always** if offered. If another app opens them, use **Open settings** to clear its defaults first. Your default SMS app stays the same. Choose **Skip** to do this later in **Settings → Messaging defaults → Open text message links**.

#### The server's page

Choose **Manage server…** in Connections → Server. This PC's page opens in Message Link. A remote page opens in your browser. From your home network, use `https://` followed by the server address and port 8787. Your browser may warn on first use because the server creates its own certificate.

On first visit, enter the setup code shown at server startup and set the page password. Follow the steps for accounts, Tailscale, notifications, devices and backups. The checklist keeps any skipped steps.

**Every joined device can read and send**, regardless of which joined first. Managing the server requires the page password. Select an account in **Settings → Connections** for [sign-in options](#server-sign-in). **Add a PC** gives you the address or a join line.

The page asks for its password every time you add or approve a device, restore or reset the server, or set up notifications or a Tailscale OAuth client. Removing an account or a device asks for it unless you typed it in the last 10 minutes.

Use the side menu to find these details.

- Requests to join show the device code. Match it against the device and Message Link notice before approving. Enter the finish code on that device.
- Check the server version, address and fingerprint. Under a device's **Details**, check the version, model and last address. You can rename or remove devices, remove accounts or **Add a device**.
- **Storage** shows disk usage. **Log** updates live. Scroll up to pause or select **Jump to newest** to resume.
- **About → Theme** overrides your browser's light or dark setting for this browser only.

Use **Tailscale** to sign in and check settings. **Fix it for me** can change them. With HTTPS Certificates enabled in Tailscale DNS, **Remote access** offers a **Secure address** without a certificate warning. **The server's Tailscale name appears in public certificate logs.**

Turn off **Requests to join** to cancel pending requests and prevent new ones, even after restarting. Paired devices and pairing codes still work. After a denied or abandoned request, wait five minutes to try again.

**Removing an account** signs it out and deletes its server data, including scheduled messages, across devices. Saved messages stay. This doesn't delete the service account or messages on your phone.

- For Google Messages, the server asks your phone to unpair if reachable. If still listed, remove the server under Google Messages → Device pairing.
- After you remove Messenger, signing back in on the same Windows server can reuse its Messenger device. On Linux, expect a new device and a fresh start for encrypted chats.

#### If the server is gone for good

Set up a new server, restore your latest backup from the new server's page, and connect your accounts there. Signing in to Messenger again adds a new device, and the old one may stay in your Facebook device list for you to remove.

### Signing in on the server {#server-sign-in}

Under **Accounts** on the server page, select **Connect** for Google Messages, Messenger, Google Voice or Instagram. The server signs in on the service's page for all your devices.

- **Windows** opens one sign-in window at a time. Open the page in Message Link on the server PC.
- **Linux** needs Google Chrome and a separate network for the server. The page tells you if either is missing.
- **Google Messages and Google Voice** finish automatically. Allow up to 30 seconds for the window to close.
- **Messenger and Instagram** may ask for a code or browser approval. Finish those steps before selecting **Done**. If you select it too early, restart sign-in from the server page. Messenger also enables encrypted chats.
- **Cancel** or close the window to stop without saving. Messenger and Instagram use a fresh browser that the server deletes afterward. Sign-in blocks Instagram's inbox to avoid marking chats read.

**Update every PC and phone before adding another account.** Older apps can connect until you add one. Afterward they require an update even if you remove that account.

- Open **⋯** for **Sign in again** (same account), **Add account** (different account) or **Remove**. Each Google Messages account needs a different phone. Google's paired-device limit applies.
- Google Voice offers **Add a number** and **Remove**. A failed startup connection shows **Not connected**, with the number if available.
- Check account names in New chat and service filters before sending.

### This PC's own Message Link Server {#own-server}

Unless you use a remote server, Message Link starts a server under your Windows account. On first launch it uses accounts already on this PC. **Start with Windows** starts both at sign-in.

- **Close Message Link** leaves the server running until you quit it or sign out of Windows. To stop both, choose **Quit Message Link and server**. If only the server is running, choose **Quit Message Link Server** in the tray.
- **Manage server** in the tray or **Settings → Connections → Message Link Server** opens this PC's page (`127.0.0.1`) already signed in. If the window can't open, the browser may warn about the server's own certificate.
- Manage accounts, devices, notifications and backups on that page. Enable Tailscale under **Remote access** for other PCs and phones.
- Choose a daily backup folder under **Backups**. Local and OneDrive folders, mapped drives and network shares such as `\\nas\backups` work. Previous PC backup settings keep their folder and password.

### Notifications {#settings-notifications}

| Setting | What it does | Default |
|---|---|---|
| **Message notifications** | Windows notifications with quick reply. Shows snoozes and a pause with **Resume** | On |
| **Remind me about unread messages** | Repeats every 15 minutes until read, muted or snoozed | Off |
| **Sounds and privacy** | Set alerts, sounds and visible details or [pause notifications](#pausing-notifications). See [Sounds and privacy](#notification-options) | |
| **Test notification** | **Send test**: a notification whose buttons contact no one | |

### Messaging {#settings-messaging}

| Setting | What it does | Default |
|---|---|---|
| **Undo send** | Off, 5 seconds or 10 seconds to take a message back. See [Undo send](#undo-send) | Off |
| **New texts** | Default for phone numbers under All services when both texting services are connected. See [New chats](#new-chats-and-groups) | Google Messages |
| **Private reading** | Per service: read without sending read receipts or typing. See [Private reading](#private-reading) | Off |
| **GIF search** | Saves your free GIPHY key, which turns on GIF search, and removes it again | Off |

### Appearance {#settings-appearance}

| Setting | What it does | Default |
|---|---|---|
| **Theme** | **Same as Windows**, **Light** or **Dark**. A change applies when Message Link restarts; **Restart now** appears beside it | Same as Windows |
| **Background** | In dark mode, change the list, conversation and incoming messages together. Choose **Dark**, **Charcoal** (lighter conversation), **Gray**, **Near black**, **Slate**, **Navy**, **Midnight** (darkest blue), **Graphite** or **Moss** | Dark |
| **Message colors** | Set outgoing colors per service and for RCS, SMS, MMS or unknown routes. Choose from 12 colors or **Custom color**. Colors adjust for readability. Options include **Use service colors in linked conversations** and **Reset to defaults** | Service colors |
| **Service icons** | The service badge on conversation photos (<kbd>Ctrl+Shift+I</kbd>) | On |
| **Freeze pinned conversations** | Keeps [pins](#pins) at the top of the inbox while the rest of the list scrolls | Off |
| **Link previews** | A picture and description for web links | On |
| **Delivery status as text** | Sent, Delivered and Read in words instead of icons | On |

### Startup and tray {#settings-startup}

| Setting | What it does | Default |
|---|---|---|
| **Keep running when the window closes** | Stay in the tray, receiving messages and notifications | On |
| **Minimize to the system tray** | Hide the taskbar button when minimized | Off |
| **Photos in the taskbar menu** | Contact photos beside conversations in the [jump list](#taskbar) | On |
| **Start with Windows** | Start in the tray at sign-in | Off until saved. [Setup](#first-run) preselects On |
| **Global keyboard shortcut** | Show Message Link from any app: Off, Ctrl+Alt+M, Win+Alt+M or Ctrl+Alt+Shift+M | Ctrl+Alt+Shift+M |

### Storage and backup {#settings-storage}

| Setting | What it does | Default |
|---|---|---|
| **Backup and restore** | Opens [Backup](#backup-and-restore) for missing settings, failed or overdue backups, a recent restore or lost pairing | |
| **Storage** | Shows disk use and clears cached pictures. See [Storage](#storage) | |
| **Server storage** | On a PC that uses a server elsewhere, opens the server's page to what the server keeps | |
| **Saved drafts** | How many conversations have unsent text, and **Clear drafts…** | |

### Troubleshooting {#settings-troubleshooting}

| Setting | What it does | Default |
|---|---|---|
| **Diagnostic logs** | **View logs**, **Export logs…**. See [Troubleshooting](#troubleshooting) | |
| **Connection health** | Each account's state, and a way to restart its connection. See [Troubleshooting](#troubleshooting) | |
| **Record diagnostics** | Save troubleshooting information while Message Link runs | On |
| **Reset Google Messages local data** | **Reset…**, shown only when Message Link has stopped Google sends because Google Messages conversations could show the wrong person. See [Reset Google Messages local data](#google-reset) | |

### About {#settings-about}

- The version, **Help** (**Take a tour** and **Open guide**), and **Licenses and source code**.
- **Support Message Link** offers optional donations through **Support on Ko-fi**. All features are free.
- **Updates** from the Microsoft Store download automatically. Message Link installs them in the tray when idle, then returns to the tray. When you see **Update ready**, choose **Restart to update** to install now and reopen the window.

## 18. Backup, export and your data {#backup}

### Backup {#backup-and-restore}

Manage backups on your server's page. The PC app doesn't make separate backups.

**Settings → Storage and backup → Backup and restore** appears only when the backup needs attention. It shows the last backup and its size, or why it failed, and choosing it opens the server's page.

### Your Message Link Server's backup {#server-backup}

#### Where backups go

The server writes one encrypted file daily. Select **Backups → Location** to open **Backup location**.

- **Folder on this server** lists drives and free space, or mapped folders on Linux. Browse folders, use the path above to go back or choose **New folder**. Check the path below before selecting **Use this folder**.
- **Network share** asks for the file server, username, password and optional domain. To browse an existing share without reentering its password, select it under **Connect to a file server**.

Either list shows how many backups the folder on screen already holds. **Enter a path instead** takes a typed folder path.

In Docker, use a mapped folder such as `/backups` outside the server's data and keys. Replacing the container loses unmapped local folders. Network shares need no mapping.

Before saving, the server writes, reads, renames and deletes a test file. After a refused sign-in, wait 30 seconds to retry. **Test** repeats the check with the saved sign-in, reports errors and resumes paused backups on success.

#### What a backup holds

- A backup holds your conversations, the server's own settings, its certificate and its devices, saved photos, scheduled messages, and Messenger's history.
- It never holds a service sign-in or the share's credentials, so after a restore you sign in to each account again. The share's sign-in is kept protected on the server, separately from the password that encrypts your backups.
- The server keeps its five newest backups, and never removes the newest one that holds Messenger's history. It reads the newest backup back a day after writing it, then weekly.

#### Password and checks

- Choose **Set a password** and enter at least 12 characters twice. Older short passwords still work. **If you lose this password, nobody can read the backups.** Choose **Back up now** for an immediate backup.
- **Check now** reads the latest backup without restoring it.
- If no backup has worked for two days, the server notifies your phone.
- If a backup couldn't be written, the server tries again within an hour whenever a backup is due.
- If a share refuses your sign-in, backups pause until you enter its credentials again. A share that is unavailable doesn't mean the backup is damaged.
- A partial backup that is missing Messenger's history is kept and daily backups continue, but it doesn't count as a new good backup.

#### Restoring

**Turn off the original server before restoring elsewhere.** Two servers with the same identity would split your devices between them.

Restore from the server page with no accounts signed in. New servers offer **Restore from a backup…**. On a server already in use, **Reset server…** (type `RESET`) signs out every account and **deletes everything on the server**. On a PC running its own server, Message Link restarts with default settings and the server leaves Tailscale. Reenable Tailscale on the server page for phone access.

1. Choose the folder or network share that holds the backup.
2. Choose the backup and enter its password. Nothing is written if the password is wrong or the file is damaged. If the format is too old, choose a newer backup.
3. Check each device and its last connection. Uncheck lost or removed devices, or forget all if every device is new. Look for a warning about missing Messenger history.
4. The server restarts and restores the backup before opening your data.

The page's password goes back to the one in the backup, so use that password after the restart. A password set in the server's installation settings stays as it is.

**After restoring**

- Retained devices reconnect, reload conversations and keep drafts. Devices that joined after the backup see **This server was restored from an earlier backup. Ask to join again.**
- **Review every scheduled message** and send or discard it yourself. The backup may include messages you later canceled or sent early. Nothing in progress is resent.
- Sign in to each account again on the server. The server then fills in what arrived meanwhile, and adds Messenger's history once Messenger is signed in.
- A backup a PC made before it used a server restores onto a server too. Its Messenger history and choices are added once those accounts are signed in on the server.
- If the server moved to new hardware at a new address, change the address in **Settings → Connections → Message Link Server**. This PC keeps its pairing, because the server's certificate proves it's the same server.

### Export a conversation {#export}

Choose **Export conversation…** and check the message count and dates. Save as a **web page** (.html) or **text** (.txt). **The file isn't encrypted.** Exports skip scheduled messages and don't mark chats read.

**All available history** fetches older messages first, except on Instagram. This can take several minutes. **Stop and export** saves what's ready.

### Storage {#storage}

Open **Settings → Storage and backup → Storage** for space used by settings, drafts, history, media, the Google Messages search archive, sign-ins and logs. This screen leaves Messenger history alone. It may be your only copy.

- **Free up space** makes Message Link's saved data take less room on disk.
- **Clear pictures…** removes cached pictures and videos; they download again when next shown, though some older ones may no longer be available from the service.
- **Saved photos** are the copies kept for saved messages. **Clear pictures…** leaves them alone. **Clear saved photos…** removes the copies but keeps the messages saved. Photos the service no longer has won't reopen.

On a PC that uses a server elsewhere, this list shows only what is on the PC. **Settings → Storage and backup → Server storage** opens the server's page, which shows the rest.

**Automatic downloads and mobile data**

- **Android** can cache recent photos and small video thumbnails over Wi-Fi or mobile data, even during background sync after a notification. This skips Instagram and doesn't fetch whole videos. Loading a picture doesn't mark a chat read.
- **Missing video thumbnails on Android.** When a video appears on screen, Android may download it to make a thumbnail, but only on an unmetered connection if the known size is 8 MB or less.
- Android can also cache pictures attached to Google Messages and Messenger link previews while the app is closed. Update your server to load pictures ahead for Messenger previews created by Message Link. With older servers they load as you scroll.
- **Windows** can load incoming photos even on metered connections. At startup, it can also ask your server to cache recent photos. This startup check skips Instagram and shares a 40 MB budget with video thumbnails.
- **Missing video thumbnails on Windows.** If a remote server can't make a Google Messages or Google Voice thumbnail, Windows may download the whole video. Before you open the chat, this applies only to available videos of known size up to 25 MB when Windows doesn't report a metered connection. **Once the video appears on screen, those two limits don't apply**, even before you press Play.
- **Your server** can send just the thumbnail to your PC or phone, even over mobile data. It can also download new Google Messages videos up to 25 MB before playback. Photos go first. It skips incomplete or unverified videos and stops when space runs low. These automatic video downloads share 500 MB per day across accounts, resetting at midnight UTC.

**Temporary server copies**

Your server can keep eligible videos after you play or save them, so another device may be able to replay them without contacting the service. It can also keep Google Messages videos used for thumbnails and completed Messenger file downloads. It skips disappearing, view-once and unverified videos.

For Messenger, Google Voice and Instagram videos, update both the server and the device opening the video. These cached videos and files share 2 GB. The server removes the least recently used first and drops copies after 30 days without use. Backups exclude these temporary copies.

### Reset Google Messages local data {#google-reset}

If Google Messages changes how it identifies chats, for example after you leave the beta and pair again, a conversation could show the wrong person. Message Link stops Google sends and offers **Reset Google Messages local data** in **Settings → Troubleshooting**.

The reset clears what Message Link keeps for Google Messages (pins, labels, drafts, reminders, saved pictures and the search copy) on every device that uses your Message Link Server, and takes Google conversations out of merges. Nothing in Google Messages on your phone is deleted, and names and photos you set for people are kept.

### Where your data lives {#data-folder}

Uninstalling removes Message Link's folder on this PC, including local sign-ins and conversations. Backups stay in the folder you chose. If this PC ran a server on Tailscale, remove it from Tailscale's admin console too.

To remove the leftover **Send to → Message Link** shortcut, type `shell:sendto` in File Explorer's address bar and delete *Message Link*.

## 19. Troubleshooting {#troubleshooting}

### Tools {#troubleshooting-tools}

- **Connection health** in Settings → Troubleshooting or Commands lists Google Messages, Messenger, Google Voice and Instagram accounts. Check state, last activity, last send and connection duration. **Restart** reconnects with the saved sign-in without pairing again. It waits for pending sends and asks before leaving an outcome unknown.
- **View logs** opens **Diagnostic logs**. Choose **Log source** (app, server or service), then **This run** or **Previous run**. Only available logs appear. **Following** shows live updates. The console offers `/logs`.
- **Copy** copies the displayed log. **Export logs…** here or in Settings saves all logs in one file. Logs exclude message text, contact details and sign-in information.
- **Send test** (Settings → Notifications) checks notifications without contacting anyone.
- The console's `/diag` and `/status` summarize everything at once.

### Common problems {#common-problems}

- **“Google stopped accepting this computer's sign-in”**. Open Settings → Connections → Google Messages. Choose **Sign in again** on the server page with the same Google account to keep your phone paired.
- **"Google Messages is no longer paired"**: your phone dropped the pairing. Connect Google Messages again on the server's page.
- **Google sends fail with "couldn't reach your phone"**: get your phone online, with Google Messages able to run.
- **"Not the default SMS app"**: make Google Messages the default SMS app on your phone.
- **A message says "May not have sent"**: check the conversation on another device before sending again. Message Link never resends it.
- **Facebook wants to confirm it's you**: finish its steps at facebook.com, then choose **Sign in again** for Messenger on the server's page.
- **"Facebook has signed Message Link out"** or **"Instagram has signed Message Link out"**: choose **Sign in again** for that account on the server's page.
- **"Instagram requires an account check"**: complete it in the Instagram app, then choose **Sign in again** for Instagram on the server's page. Until you sign in again, the server doesn't reconnect a session Instagram has flagged, even after a restart.
- **Instagram messages arrive late**. Allow about 20 seconds, a minute with the app hidden or PC locked, or up to ten minutes for older chats.
- **An Instagram conversation stays unread**: it's a spam or request conversation, which Message Link never marks read so the sender isn't told.
- **An Instagram message request is missing**: requests aren't shown; open Instagram to see and accept them.
- **A Messenger encrypted chat can't send**: wait for Messenger to reconnect. If Settings → Connections says encrypted conversations aren't on, sign in to Messenger again on the server's page.
- **Older Messenger encrypted messages are missing**: encrypted messages from before your Message Link Server was registered as a Messenger device stay in Messenger's own backup and can't come here.
- **A Messenger message says "Couldn't read this message"**: the message couldn't be decrypted here, and Messenger won't deliver it again. Open Messenger on your phone to read it.
- **No notifications**. Keep Message Link running in the tray. Check Settings → Notifications, the service switch in Sounds and privacy, mutes and pauses. Try **Send test**.
- **An option is missing from a menu**: that service doesn't offer it; see [What each service can do](#services).
- **Pins or mutes didn't show in a service's own app**: they stay in Message Link by design. Every device that uses your Message Link Server shows them.
- **Tailscale asks to sign in again**. Choose **Sign in to Tailscale** under Connections → Server. If the PC's key expired, use **Machine settings** → **Disable key expiry** in Tailscale's admin console.
- **Tailscale asks to approve this PC**: approve it in Tailscale's admin console, under **Machines**.
- **Tailscale says your network uses Tailnet Lock**: run the command the card shows on a device that can sign, then wait for the card to change.
- **"Message Link closed unexpectedly last time"**: choose **Save logs** and send the file to whoever helps you.

## 20. What each service can do {#services}

### At a glance {#capability-table}

| | Google Messages | Messenger | Google Voice | Instagram | Hermes |
|---|---|---|---|---|---|
| Text | Yes | Yes | Yes | Yes | Yes |
| Photos, GIFs, files | Yes; each photo is its own message | Yes, with albums | Photos only, up to 2 MB (larger ones are shrunk) | Photos; files and video up to 25 MB | Any file up to 100 MB, both ways; no voice messages |
| Voice messages | Send and play | Send and play | No | Play only | No |
| Replies | RCS chats | Yes | No | Yes | No |
| Reactions | Yes, any emoji | Yes, any emoji (one each) | No | Yes, any emoji | No |
| Edit | No | Yes | No | Your own text | No |
| Unsend | No (delete for me only) | Yes | No | Yes (for everyone only) | No |
| Read receipts | RCS only | Yes | No ("Sent") | Yes | No |
| "New messages" line | No | Yes | No | Yes | No |
| Typing | Yes | Yes | No | Yes | While Hermes works |
| New groups | Up to 20 others | Up to 50, not encrypted | No | Up to 32 | No |
| Archive | On the service | On the service | On the service | In Message Link only | No |
| Delete a conversation | Yes | Yes | Yes | No | No (New conversation starts over) |
| Calls and voicemail | No | No | View, play, save | No | No |
| Accounts | Separate phone per account | Multiple | Multiple numbers | Multiple | One conversation per profile |
| New messages arrive | At once (phone online) | At once | At once | Within about 20 seconds | As Hermes writes them |

- You can't place or answer calls. Only ordinary Messenger groups support name and membership changes here.
- Search can find results beyond the newest 1,000 messages but can't jump to them on Google Voice, Instagram or Google Messages while indexing.
- Pins, mutes, labels, unread marks, reminders and custom names sync across Message Link devices only. A mute in Messenger also shows here. Unmuting here leaves Messenger muted.

### Google Messages {#service-google-messages}

- **Needs** an Android phone with Google Messages, kept online, and Google Messages as its default SMS app.
- **Pairing**: **Connect** on the server's page, then Device pairing on the phone and the matching emoji. The phone lists your server as **Message Link**; Messages for web keeps working beside it.
- **Sign-in**: your Message Link Server renews the Google sign-in. If that ever fails, **Sign in again** on the server's page keeps the pairing.
- **Texting** supports SMS, MMS and RCS. Your phone chooses the method and SIM. On dual-SIM phones, the message box shows which SIM will send. Look for the lock on encrypted chats.
- You can see contact photos and link previews and search archived texts. **Delete for me** removes the message from your phone too. Manage groups in Google Messages.

### Messenger {#service-messenger}

- Sign in with Facebook on the server page. The server registers as a Messenger device for encrypted chats if needed. The server reconnects at startup. Encrypted messages from before registration stay in Messenger's backup.
- Your server keeps searchable history and includes it in backups. Deleting a conversation removes its Message Link history too.
- You can send photos, albums, videos, files and GIFs. Encrypted chats send captions separately. Shared reels show a preview and link.
- Groups created here lack end-to-end encryption. You can rename ordinary groups and add people. Only admins can remove members. You can't change encrypted groups.
- Use Messenger for @mentions, Meta AI, online status and last-active times.

### Google Voice {#service-google-voice}

- Add each number separately and sign in at voice.google.com. Each has its own filter, notification switch, sign-out and automatic reconnection.
- Text a contact or any number. Contact photos appear here. GIFs over 2 MB aren't supported. Read status syncs both ways with your account, without read receipts for the sender.
- Play or save voicemail and read transcripts. Deleting a chat removes it from your Voice account.
- Spam stays out of the inbox and notifications. **Not spam** restores a chat. You can't mark spam here.

### Instagram {#service-instagram}

- Sign in with your Instagram username and password. Facebook sign-in isn't supported. Message Link reconnects at startup.
- Search for people and start chats. **Send and open** sends a real first message. Inbox chats can show your typing. Received GIFs, stickers and voice messages work here. Shared reels open via a preview link. There's no encryption lock.
- Open Instagram for message requests. Replying accepts a request. Message Link hides requests, never marks requests or spam read and can't move a chat out of spam.
- Scroll up to load an older quoted message before jumping to it.
- Allow about a minute for messages when Message Link is hidden or the PC is locked, and up to ten minutes for older chats. Messages received while Message Link was closed don't trigger notifications.

### Hermes {#service-hermes}

Your Message Link Server must reach the Hermes Agent API server. Each profile is a separate assistant. You don't need to sign in.

#### Connecting Hermes

On the server's Hermes page, **Connect Hermes step by step** covers installation, where to run Hermes and adding assistants. **Set up manually** offers the Message Link plugin and `ml-report`.

**Prepare Hermes**

- Make the profiles in Hermes (`hermes profile create <name>`).
- **Docker** requires `API_SERVER_HOST=0.0.0.0` in the container settings. Publish port 8642 if Message Link Server runs on another computer. For direct installations, the command updates `API_SERVER_HOST` in `.env` when needed and tells you.
- **WSL** requires mirrored networking, including for a PC's own server. In WSL Settings, choose Networking → Mirrored.

**Add an assistant**

1. On the server's Hermes page, select **Add an assistant**.
2. Choose **Windows** (PowerShell) or **Linux, macOS or WSL**. On a PC running its own server, choose **This PC** or **Another computer** as well. Enter the server password.
3. Run the one-use command on the Hermes computer within 10 minutes. For Docker, use the host terminal. For Docker Desktop, use a WSL terminal.
4. Enter profile numbers separated by spaces or **all**. Only profiles you haven't added appear. **default** is Hermes's own profile. If only one profile remains, the command adds it automatically. If none remain, nothing changes.

The command keeps existing API keys, creates missing ones and checks each key. It connects the assistants, enables **Can message you first** and restarts Hermes. Check the page for confirmation. If the command reports a problem, follow its instructions and retry.

To type Hermes's address and an API key yourself, select **Set up manually instead**. **Change assistants** renames or removes an assistant, or changes its key.

#### Chatting with an assistant

- Look for “Connected to Hermes.” at the top of the list. The chat uses the profile name or **Hermes** for the default. Change **Name** under **Change assistants** or choose **Set custom name…**.
- Send text, pictures or files. Dots show Hermes is working. Replies appear as it writes. A progress message may disappear when a tool starts.
- **New conversation** clears the context Hermes uses. Earlier messages stay visible.
- **Repeats** send a prompt on schedule in the server's time zone. The answer arrives as a notification.
- Replies support bold, italics, headings, lists, quotes, tables and code. Tags like `<b>` and your own messages appear as typed. Links open web pages only when clicked. **Copy** includes formatting marks.

#### Can message you first

**Can message you first** lets an assistant send updates or questions without a prompt. You'll get a notification. When you reply, Hermes receives those updates for context.

Each assistant can send up to 6 such messages a minute, 30 an hour and 200 a day. A notice tells you if some were omitted.

**Allow messages from an assistant**

1. On the server's Hermes page, select **Allow…** on the assistant's **Can message you first** line, and enter the server's password.
2. Choose the platform and, for this PC's server, where Hermes runs.
3. Run the one-use command on the Hermes computer within 10 minutes, as when adding an assistant. It installs the Message Link plugin and creates a code kept only by Hermes. Check the page for confirmation.

To put a code in Hermes yourself instead, select **Set up manually instead** under the command.

If both run in Docker on one computer, put both containers on the same Docker network. On Unraid, create one with `docker network create messagelink` (use a name starting with a letter). To keep it, stop Docker in Settings → Docker, set **Preserve user defined networks** to **Yes** and restart Docker.

The line's **⋯** menu has **Set up again**, which shows a new command, and **Turn off**. The old code stops working once the new command runs.

#### Files

- Send files up to 100 MB each way. Pictures go directly in your message. Other files stay on the server. Hermes receives their names, downloads them when reading your message and opens them with its own tools.
- Enable **Can message you first** to send files other than pictures or receive files. For older assistants, choose **Set up again** once from that setting's **⋯** menu.
- Each incoming attachment counts as a message and can include text. You'll get a notification. When you reply, Hermes receives file names and sizes.
- Files share 2 GB by default. When full, the chat names any file the server couldn't keep. Delete files or increase the limit to make room.

Open **Hermes → Files** on the server page. Files appear newest first with assistant, sender, time and size.

- Select a column to sort. Select it again to reverse the order. On a phone, choose the order from the list.
- Filter by **Pictures**, **Documents**, **Audio**, **Other**, assistant, sender or file name. The list starts with 50 files. **Show more** adds the next 50.
- Under **⋯**, choose **Download**, **Select**, **Details** (full name, type, time and size) or **Delete…**. Files never open on this page.
- Select several to download separately or delete together. **The top checkbox selects all matches, including files you can't see yet.**
- Confirming **Delete** removes files from the server. Messages stay marked **File deleted** on every device.
- Check **Space for files** and select **Change…** to adjust the limit.

#### Hermes on another computer

A PC's own server reaches Hermes on another computer through Tailscale.

1. Turn on Tailscale for the PC on the server's **Remote access** page.
2. Install Tailscale on the computer that runs Hermes and sign in with the same account. That computer can then reach your other devices on Tailscale.
3. Choose **Another computer** when you add the assistant or turn on **Can message you first**.

Keep the PC on and Message Link running to receive messages. Setup over Tailscale ties the assistant's code to the computer named under **Can message you first**. Other devices can't use it. To move Hermes, choose **Set up again** and run the new command there.

#### Approving commands

When you get a notification, review **Hermes wants to run a command** for the command, reason and deadline. **Approve** lets it run once. **Deny** prevents it.

- The first answer from any device counts. Without an answer, the command won't run. The default wait is 5 minutes.
- If the command is too long or contains invisible characters, you can only deny it here. Review it in Hermes to approve.
- If delivery of your answer is uncertain, you can answer again while Hermes waits.

#### When something goes wrong

- Check the chat for connection or API key errors. Change the key on the server page.
- A reply can continue through a server restart or disconnection. To interrupt it, select **Working on a reply → Stop** on the server's Hermes page. Look for **You stopped this reply.**
- The chat tells you if Hermes itself restarted mid-reply. After a day without an answer, **Message Link couldn't get Hermes's answer** means your prompt may still have reached Hermes.
- **Conversation restarted** means the model provider repeatedly refused the conversation. Hermes receives recent messages and replies for context. Message Link resends your prompt once unless a tool already started. In that case it asks you to send again.

#### What Hermes doesn't do

Hermes only receives what you share in its conversation. It can't read or send in your other chats. You can't forward to it, merge its chat, quote a message, react, edit or remove messages. Use **New conversation** to start over.
