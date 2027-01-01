# The Message Link guide

Press <kbd>F1</kbd> to open this guide. Search above the contents or choose a topic.

> **Tip:** Choose **Take a tour** below the contents or **More options → Quick tour** in the main window.

## 1. Getting started {#basics}

Message Link brings Google Messages, Messenger, Google Voice, Instagram and Hermes into one inbox on Windows 11. Your Message Link Server connects to these services from this PC or another computer you own.

Message Link respects Windows animation and high contrast settings. Buttons have screen reader names.

### The window at a glance {#window}

Use the [filters](#filters-and-views) above the conversation list or search from the title bar (<kbd>Ctrl+E</kbd>). Look for the magnifier in a narrow window. **More options** (⋯) beside **New chat** has Settings and Help.

Below 800 pixels wide, choose **Back to conversations** to return to the list. For a narrower list, try the [Compact list](#compact-list).

### Connecting your services {#connecting}

Open **Settings → Connections** (<kbd>Ctrl+,</kbd>), select a service and choose **Connect**. The server page opens in Message Link for this PC's server or in your browser for another server. Follow the [sign-in steps](#server-sign-in) or [add a Hermes assistant](#service-hermes). Check [account status](#settings-accounts) in Connections.

### Your first run {#first-run}

On the welcome screen, choose **Sign in on this PC** to [connect your accounts](#connecting). If you already run a server, choose [Connect to a Message Link Server](#messages-server). To explore without signing in, choose [Try sample conversations](#sample-conversations). **Learn more** covers Android.

Search and navigation appear in the title bar after setup. Until then, search, **New chat** (<kbd>Ctrl+N</kbd>) and taskbar actions offer sign-in. The tray still opens Settings or the welcome screen.

Once you connect an account or join a server, the welcome screen returns only if you [forget that server](#messages-server). If you sign out of all accounts, choose **Add an account** in the list.

#### Set up Message Link

After your first account connects, setup runs once. Preview the theme, service icons, notifications and sound. Showing message content or photos requires showing the contact name. Google Voice numbers added later use the default sound.

For a remote server, setup offers [Tailscale](#messages-server) for access away from home unless the Tailscale app already reaches it or key expiry is off for this signed-in PC.

Setup preselects **Start with Windows** unless you disabled it in Windows Startup apps. In that case, setup skips this step. Choose **Done** to save the startup setting. If enabled, Message Link starts in the tray at sign-in so you can get notifications right away. Other choices apply immediately. A theme change restarts Message Link at the end. The Ko-fi donation is optional.

Choose **Skip setup** or press <kbd>Esc</kbd> to keep your choices and leave setup. You can skip until **Start with Windows** (or the last step if startup is missing). After the startup step, Esc works like **Done**. Change your choices later in Settings.

#### After setup

The tour appears once when conversations load after setup or in the sample. Replay it from **More options → Quick tour**.

Closing the window leaves Message Link in the [tray](#tray) by default. To exit, choose **Close Message Link** there, or **Quit Message Link** for a remote server. After an unexpected exit, the notice offers **Save logs**.

### Sample conversations {#sample-conversations}

**Try sample conversations** reopens Message Link with examples from four services. Nothing is sent. Your own data stays closed. You can't join a server or open its page. The demo has no notifications, tray icon, taskbar menu or Windows startup.

**Leave sample** returns to the welcome screen. Leaving or closing the window removes the temporary data.

### Getting help {#getting-help}

Press <kbd>F1</kbd> from the main window or chat console. In this guide, <kbd>Ctrl+F</kbd> or <kbd>Ctrl+E</kbd> searches and <kbd>Alt+Left</kbd> goes back. Try <kbd>Ctrl+/</kbd> for shortcuts or `/help` for console commands.

Check [what each service supports](#services). For Connection health and diagnostic logs, see [Troubleshooting](#troubleshooting).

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
| <kbd>Ctrl+V</kbd> | Paste a photo or files |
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

> **Tip:** Muting with Ctrl+Shift+M or the command palette lasts until you unmute.

## 3. Getting around {#getting-around}

### Commands (Ctrl+K) {#command-palette}

Press <kbd>Ctrl+K</kbd> and type a few letters. Try a person's name to message or mute them, **Connection health** to check accounts or **Insert quick reply** to fill the message box without sending.

Each result matches every word you type. To reload the list, select **Refresh conversations** and press <kbd>Enter</kbd>.

### Recent conversations (Ctrl+Tab) {#recent-switcher}

Tap <kbd>Ctrl+Tab</kbd> to return to the previous chat. Hold <kbd>Ctrl</kbd> and use <kbd>Tab</kbd> or <kbd>Shift+Tab</kbd> to browse. Release Ctrl or click a card to open it. Press <kbd>Esc</kbd>, press another key or switch windows to cancel. Highlighting won't mark a chat read.

You'll see up to seven cards from this session's last ten chats, limited to the current list.

### Back and forward {#back-and-forward}

<kbd>Alt+Left</kbd> and <kbd>Alt+Right</kbd> retrace up to 100 steps, skipping conversations that no longer exist.

### Jumping {#jumping}

Use <kbd>Alt+Up</kbd> or <kbd>Alt+Down</kbd> to move through the list. Add <kbd>Shift</kbd> to visit only unread chats, including those you marked unread. Both stop at the ends. <kbd>Ctrl+1</kbd> through <kbd>Ctrl+9</kbd> open pins in order.

## 4. Your conversation list {#conversation-list}

### Rows {#rows}

Bold names mean unread. Previews show **You:** for your messages, the sender's name in groups and **Draft:** for unsent text. Look for **typing…** except on Google Voice. A red phone means a missed call. Hover over a tag count to see hidden labels.

With multiple accounts, badges identify services. Merged chats show **Merged** instead.

### Narrowing the list {#filters-and-views}

- Under **View**, choose **Archive**, **Spam** or **Drafts**, filter by one or more labels (any match counts) or open [Saved](#saved-messages). **All labels** clears the label filter. With more than eight labels, look under **Labels**. <kbd>Ctrl+U</kbd> toggles **Unread**.
- **Services** filters by account, including individual Google Voice numbers. Counts include muted and archived chats but exclude spam. Toggle service badges with <kbd>Ctrl+Shift+I</kbd>.
- For Google Voice, only **Type → Calls** includes answered and outgoing calls.

Active filters apply only to loaded chats. Try **Load more conversations** at the bottom or **Services → Clear filters**.

### The conversation menu {#conversation-menu}

Right-click a chat or select **⋯** in its header to [organize it](#organizing), [merge conversations](#linked-conversations), [export a copy](#export) or [send a read receipt](#private-reading). Options depend on the service. For Marketplace, choose **Open in Messenger** to mark an item sold or rate the buyer in your browser.

> **Careful:** You can't undo a deletion. **Delete…** removes a Google Messages chat from your phone or a Google Voice chat from your account. Other Google Voice participants keep their copies. Deleting a Messenger chat removes it from Messenger and clears its Message Link history. See [Archive and spam](#archive-and-spam) for exceptions.

### Compact list {#compact-list}

The top left button switches to photos, badges and unread dots. Hover for names. A colored dot on **Conversation list options** means a label filter is active.

Drag the divider to set the list width (240 to 640 pixels). Message Link remembers the width, window size and whether you maximized the window.

### When Message Link opens {#on-launch}

Message Link normally opens the first conversation. If it starts in the tray with Windows, it waits until you open the window. Selecting a notification opens that conversation instead.

## 5. Organizing conversations {#organizing}

Your server shares pins, mutes, labels, reminders, unread marks and custom names and photos across your Message Link devices. These choices don't change the original service.

### Pins {#pins}

Pins appear first except in Archive and Spam. Drag them to set the order for <kbd>Ctrl+1</kbd> through <kbd>Ctrl+9</kbd>. The [taskbar jump list](#taskbar) shows up to nine alphabetically.

**Settings → Appearance → Freeze pinned conversations** keeps pins visible as the inbox scrolls. If they fill half the list, they scroll separately. Filtered views and Unread scroll normally.

### Labels {#labels}

Choose **New label…** in Commands or a chat's menu (up to 32 characters). Starting from a chat applies it there. Use **Manage labels…** to rename, recolor or delete labels and **View** to filter by label.

New Facebook Marketplace chats get the **Marketplace** label automatically. Look for **View buyer profile** on the buyer's first message. Delete the label to stop automatic labeling. Create or rename a label **Marketplace** to resume. Chats you removed it from stay unlabeled.

### Muting {#muting}

Muted conversations still count as unread. Hover over the bell to see when notifications resume. Timed mutes expire even while the PC sleeps.

### Remind me later {#remind-me-later}

**Remind me later** silences notifications until the time you choose, then reminds you if anything is still unread. With Message Link closed, Windows reminds you either way. If the PC was off or asleep, the reminder goes to Notification Center once Message Link is running again. Choose **Cancel reminder** to stop it.

### Archive and spam {#archive-and-spam}

- **Archive** hides a chat on Google Messages, Messenger or Google Voice. Instagram and merged chats stay archived in Message Link only. New messages bring chats back even while Message Link is closed.
- On Android, **New chat** and **Send to** show archived matches last when you type a name.
- If you delete a chat in the service's app, it disappears here immediately for Google Messages and Messenger. Recent Google Voice and Instagram chats can take about an hour. Saved messages stay on your server.
- When your list shows both an ordinary and an encrypted Messenger conversation with a person, deleting one keeps the other.
- If Messenger doesn't confirm a deletion you make in Message Link, the conversation stays and a notice says so. An encrypted conversation with no messages in Message Link is removed anyway, and comes back when a new message arrives.
- **Spam** holds Google Messages' Spam & blocked folder, Google Voice's spam and Instagram's filtered chats. Spam never notifies and never counts as unread.
- **Block and report spam…** blocks a Google Messages number on your phone, reports it to Google and moves the chat to Spam. You can't report without blocking, block groups or mark spam on other services here.
- **Not spam** moves a Google Messages or Google Voice chat back, and unblocks a Google Messages number.

### Saved messages {#saved-messages}

**Save** keeps text, attachment details and full-size photos in Message Link even if the service removes them. Messenger photos that expire aren't copied. **Unsave** removes the copies.

Search **View → Saved** or open Saved Messages in a chat's details for just that conversation. **Open conversation** takes you to the original message.

### Message reminders {#message-reminders}

**Remind me** saves the message and reminds you at the time you choose, even with Message Link closed. If the PC was off or asleep, the reminder goes to Notification Center once Message Link is running again. Open the notification to highlight the message. Cancel the reminder in Saved Messages.

### Your own names and photos {#custom-names}

Right-click the title to copy a name, number or account name, or choose **Set custom name…** (up to 128 characters). In the list, use **Name and photo**. On Android, long-press the chat or tap ⋮ inside it.

Custom names follow people across one-to-one chats and override Google Messages contact names only in Message Link. Groups keep separate names. **Remove custom name** restores the service name.

**Save a number to your phone**

1. On a joined phone, enable **Settings → Contacts → Save contacts from your PC**.
2. On the PC, right-click a chat with an unsaved number and choose **Add to contacts…**. Check the phone and Google account.
3. Choose **New contact** or search for an **Existing contact** to add another number. Search needs a prompt response from the phone.

If the phone is offline, it saves the contact when it reconnects without duplicating numbers. Message Link confirms the save. One-to-one Google Messages and Google Voice chats show the name across devices. If Google still hasn't updated after an hour, you'll see the number until it catches up.

On Android, **Add to contacts** opens Contacts with your custom name filled in.

**Change a photo**

- Under **Name and photo**, choose **Choose contact photo…** (PNG, JPG or WEBP) or **Remove custom photo**. If your phone saves contacts and the person is already in Contacts, the PC asks whether to change the photo there too.
- In a merged chat, select **Choose conversation photo…**, pick a service's photo and **Save**, or use **Choose a file…**. Your copy stays the same if the person changes theirs. Without a custom photo, you see the first chat's photo.

## 6. Writing and sending {#writing-and-sending}

### The message box {#composer}

Press <kbd>Enter</kbd> to send or <kbd>Shift+Enter</kbd> for a new line. If your message is too long, **Send** dims and a warning above the box names the service. Shorten the message until the warning clears. Hold <kbd>Ctrl</kbd> to keep emoticons like `:)` from becoming emoji.

Check the service and delivery method beside the box. Your phone may switch between RCS, SMS and MMS or convert long texts to MMS. An amber status below the title signals a Google Messages phone link problem.

**If you press Enter while connecting, Message Link sends as soon as it can.** Editing the text, switching chats or changing or canceling the reply cancels that send. Press Enter again to send. Messages wait while Messenger, Google Voice or Instagram reconnects. If sign-in is required, Message Link directs you to Settings without sending.

On Android, reactions, edits and deletions need your server. So does **Mark all read**, except for services with [private reading](#private-reading) on. If the phone can't reach it within 10 seconds, Message Link says so and doesn't make the change later.

### Drafts {#drafts}

If Message Link warns that it couldn't save your drafts, keep the app open so you don't lose your text.

Message Link encrypts and saves unsent text and the selected reply across restarts and devices on your server. Find them in **View → Drafts**. To remove saved drafts, choose **Settings → Storage and backup → Clear drafts…**. Check which devices the confirmation covers. Clearing can't be undone. Text you're writing stays in the message box.

### Emoji, GIFs and quick replies {#emoji-gifs-replies}

Select the emoji button beside Send. <kbd>Enter</kbd> inserts the first emoji search result. **Recent** holds 32 emoji.

- **GIF** needs a free GIPHY key. **Set up** opens [Messaging](#settings-messaging). GIFs wait like photos and can't exceed 20 MB.
- **Replies** inserts text at the cursor without sending. **Manage quick replies…** stores up to 50 replies, each with up to 40 characters in the name and 2,000 characters in the text.

### Send later {#send-later}

Right-click **Send** or press <kbd>Ctrl+Shift+Enter</kbd>. Use **Choose a time…** for five-minute steps. The 8 PM option appears only before 7 PM.

- Schedule up to 200 messages. Each can include text and [attachments](#attaching) (up to 10 photos or one video or file). Replies can't include attachments. You can't schedule while editing.
- Find scheduled messages at the end of the chat. **Edit** returns text and files to the box unsent. You can also **Send now** or **Cancel**.
- Your server keeps scheduled attachments until sending. If only some files go through, **Send now** on a **Not sent** message sends only the rest. If the outcome is uncertain, **Edit** gives you a copy. **Check the conversation before scheduling it again.**
- On Android, if the server rejects a scheduled attachment, it stays marked **Not sent**. You can **Remove** it. There's no **Retry** because that would send it immediately.

**Keep the server running.** It sends from the original account even with all apps closed. This PC's server stops if you quit it or sign out of Windows. If it restarts within about ten minutes of the scheduled time, it sends late. Otherwise the message stays **Not sent. Your Message Link Server wasn't running at …** until you send or cancel it.

### Undo send {#undo-send}

In [Settings → Messaging](#settings-messaging), delay text sends by 5 or 10 seconds. **Undo** restores the text and reply to the box. Pending text returns to drafts on quit or when you reopen after a crash or power loss.

Only text from the message box waits. Attachments, recordings, scheduled sends and console messages bypass Undo.

### Edit your last message {#edit-message}

On Messenger and Instagram, press <kbd>Up</kbd> in an empty box to edit your latest message if it's confirmed and text only. For older texts use **Edit message** in the menu. <kbd>Enter</kbd> saves, <kbd>Shift+Enter</kbd> starts a line and <kbd>Esc</kbd> cancels. Your draft returns afterward.

Edits can't be empty. **Edited** appears immediately. A refusal restores the original. If Message Link can't confirm a change, it blocks further edits until you check.

Very long messages can end with “The rest of this message is too long to show.” You can't edit those or forward their text.

### Safety nets {#safety-nets}

If delivery is uncertain, Message Link won't resend on its own. Up to 100 sends can await confirmation.

- **Not sent** in red means the service refused the message or attachment. Hover to see why. **Retry** tries once, **Edit** returns text to the box and **Remove** clears the failed message.
- **Not confirmed yet** means the service accepted the message but hasn't confirmed it after two minutes. Choose **Check again** in the message menu to check without resending.
- **May not have sent** means the outcome is unknown. **Check the conversation on another device before sending again.** If the text appears, the warning clears on all devices.
- After a restart, check any warning about an unconfirmed message or scheduled send. Use the time shown to find it before trying again.

## 7. Photos, files and voice messages {#media}

### Attaching {#attaching}

Use the paperclip, drag files in or paste with <kbd>Ctrl+V</kbd>. From other apps choose **Share → Message Link** or File Explorer's **Send to → Message Link**. Pick a chat to insert files, links or text without sending. On Android, **Send to** also offers [**New group**](#new-chats-and-groups). If Android closes Message Link before you pick a chat, the share is there when you return. If you forget the server first, Message Link asks again where to send it. If nothing in it can be sent, Message Link says why. Pictures without filenames get the name *Screenshot* with the date and time.

Cancel any reply first. Attach up to **10 photos** or one video or file. The limit is 50 MB per item (100 MB for Hermes) and 100 MB per photo set. Check [service limits](#capability-table) for Google Voice and Instagram. Photos can wait in up to four chats.

### Photos waiting to send {#staged-photos}

Drag thumbnails or use <kbd>Alt+Left</kbd>/<kbd>Alt+Right</kbd> to reorder photos. <kbd>Delete</kbd> or <kbd>Backspace</kbd> removes the selection. <kbd>Enter</kbd> sends in the order shown.

- Text you add goes as a caption where the service supports it, otherwise as its own message after the photos. On Google Messages each photo is its own message.
- If a photo isn't sent, the photos after it aren't sent either, nor is text going as its own message. On Windows they return to the box. On Android the text returns to the box and each photo shows **Not sent** with **Retry**. A caption stays with its photo's **Not sent** row and goes with it on **Retry**.
- While an attachment is sending, <kbd>Enter</kbd> queues what you've written to go after it. If the attachment doesn't send, your words come back to the box unsent.

### How photos show {#photo-display}

Right-click a photo for **Copy image**. Message Link keeps copied images and codes out of Windows clipboard history.

If a full-size Google Messages photo is missing, check your phone's download progress and auto-download setting. Choose **Retry** after a failure.

### The photo viewer {#media-viewer}

Click a photo or stack to open the viewer without marking the chat read. Use the wheel to zoom up to 8× and drag to pan. <kbd>Left</kbd>/<kbd>Right</kbd> browse and load older photos. <kbd>F11</kbd> toggles full screen and <kbd>Esc</kbd> closes. Move the mouse to reveal **Download** for the original.

Videos download before playback. Use Play if there's no thumbnail. Older Messenger attachments can take longer to reopen.

Some media downloads before you open a chat, even over mobile data. See [Storage](#storage) for automatic downloads, limits and how long copies last.

### Saving {#saving-attachments}

On Android, saved photos and videos go into the **Message Link** album in Pictures or Movies.

On Windows, use **Save attachment** in the menu or **Save N photos** on hover. Windows checks saved files before opening because they're marked as internet downloads. Photos in sets save as pictures regardless of filename.

### Cards {#cards}

- On Android, **+ → Contact** sends a contact card with name, numbers, email, company, address, website and photo. Notes stay private. Android 17 shares only the chosen contact. Earlier versions request contacts access once. Google Voice sends photos only.
- **Files** show a type and **Download**. The type is the ending of the file's name, so programs and shortcuts appear as such even if mislabeled. Unnamed files show the type, such as **ZIP file**, and save as **Attachment** with the matching extension.
- **Links** show a preview unless you turn off *Link previews*. Recent previews include links sent from your phone. Update your server for place names in new Google Maps previews on Google Messages and Messenger.
- **Preview privacy.** Fetching a preview can reveal your network address to the site before you open the chat. Message Link skips Spam and unknown senders. A sender is known if they're a phone contact (Google Messages) or you've written in the chat. In Messenger, a Facebook reel or video or an Instagram link that is the only link in a message is fetched from Meta as it arrives, whoever sent it.
- [Private reading](#private-reading) limits previews to your own links on that service. Facebook and Instagram posts shared in Messenger can still include previews supplied by Meta with the message.
- HTML tags in a message appear as typed.
- Open shared posts and reels in Instagram or Facebook. For Marketplace Assistant, select **Answer in Messenger**.

### Voice messages {#voice-messages}

On Google Messages and Messenger, press <kbd>Ctrl+Shift+R</kbd> or click the microphone in an empty box. Record up to **5 minutes**. <kbd>Esc</kbd> cancels. **Stop** lets you listen or delete before sending. If access is blocked, choose **Open microphone settings**.

Play one recording at a time and adjust playback speed. Instagram plays received recordings. Neither Instagram nor Google Voice sends them.

## 8. Working with a message {#message-actions}

Right-click a message or hover and choose **More actions** (⋯). Point at the time for the date and service.

- **Copy code** appears for an incoming message with a clear one-time code. On Android it's under the message's words. It skips phone numbers, amounts and dates. Copied codes stay out of Windows clipboard history and Android's clipboard preview.
- **Forward…** puts text and photos in another chat's message box for you to send.
- [Save a copy](#saved-messages) or [set a reminder](#message-reminders) to return to a message.
- **Message details** shows time, status, route, encryption and who read it. For an uncertain send, see [Safety nets](#safety-nets).

### Replies {#replies}

Check the name above the box before replying. “Reply” means the original hasn't loaded. “Earlier message” means the text wasn't kept. <kbd>Esc</kbd> cancels.

Click the quote to find the original up to three pages back. On Instagram, scroll up to load it first. Google Messages requires RCS for replies. Google Voice has none.

### Reactions {#reactions}

Choose **More reactions** to search all emoji. On Android, hold an emoji to choose a skin tone. Hover over a badge to see who reacted or click to add or remove yours. On Messenger a new reaction replaces yours.

Windows and Android notify you when someone adds or changes a reaction to your message. Your own reactions and removals stay quiet. Reactions don't mark chats unread. After a restart, Google Messages and Instagram may skip alerts if the change is unclear.

### Deleting {#deleting}

Check the message before confirming. **Delete for me** removes your copy. **Delete for everyone** requests removal for all participants. If the service refuses, the message returns with an explanation.

- **Google Messages** offers **Delete for me** only. It removes the message across your account, including your phone.
- **Messenger** offers **Delete for everyone** for your own messages and **Delete for me** outside encrypted chats.
- **Google Voice** offers neither.
- **Instagram** offers only **Delete for everyone**, for your own messages.
- Photos sent as one message are deleted together. On Android, selecting one selects them all.

## 9. Reading a conversation {#reading}

### Layout {#layout}

Hover over a message for its time or a link for its full address. Messenger and Instagram mark **New messages** where you left off until you send. Google Messages and Google Voice don't provide that position.

Hover over the newest message for a lock indicating end-to-end encryption. Google's RCS notice then says “Private chat with …”. SMS and MMS never show a lock.

### Delivery and read status {#receipts}

- Click a sent message to check its status. The latest shows it automatically. A reply hides “Delivered” but leaves “Sent” visible.
- Turn off **Delivery status as text** in [Appearance](#settings-appearance) for icons. A gray clock means sending, one gray check sent, two delivered. Two white checks (black in light mode) mean read. Red signals failure and an amber question mark means uncertain. “Not confirmed yet”, “May not have sent” and “Edited” stay visible as text.
- Hover over a face under a group message to see who read that far. Receipts depend on service reports. Google Voice shows “Sent”. SMS never reports “Read”.

### Typing {#typing}

- Moving dots above the message box show who's typing, with up to three photos in groups. Hover for names.
- Your own typing is sent on Google Messages, Messenger and Instagram only if you turn off [private reading](#private-reading) for that service.

### Scrolling {#scrolling}

Scroll up to stop following new messages and load older ones. **Latest** or **N new** takes you back down. Message Link keeps up to 1,000 recent messages per chat. [Search](#search) can find older ones.

Search, saved messages, reminders and the gallery highlight the exact message without marking the conversation read.

### When a conversation is marked read {#read-state}

Message Link marks a chat read after half a second at the bottom with the window in front. Settings, New chat, the viewer and dialogs delay this until closed. Reading older search results doesn't count.

It waits while the PC is locked, the screen saver is on or you've been idle for three minutes. After a notification or share brings the window forward, click, type or scroll first.

On Android, a chat opened by a share or a text link from another app stays unread until you touch it or type. **Mark all read** skips Instagram unless [private reading](#private-reading) is on for it. Open an Instagram chat to mark it read.

[Private reading](#private-reading), on by default, keeps read marks in Message Link. **Mark as unread** also applies only here.

### Calls and voicemail {#calls-and-voicemail}

Google Voice shows missed calls and voicemail in the list. Answered and outgoing calls never count as unread. Find them in **Services → Type → Calls** or search on PC or phone. You can't place or answer calls here.

Voicemail shows Google's transcript and downloads audio when the card comes into view. **Save** names the file after the caller and date. When texting a caller, choose between Google Messages and Google Voice if both can reach them.

### Details {#details-panel}

Click the title for **Details**. Gallery counts cover loaded messages only. Merged chats may suggest another service for the same person.

On Android, Details loads some earlier photos by itself, except in chats that include Instagram. Choose **Load earlier photos** to look further back.

- **Unmute notifications in Message Link** leaves a Messenger mute in place on your phone.
- In ordinary Messenger groups, rename the group or add people. Admins can also remove people. Everyone sees these changes, so Message Link asks first. You can't change encrypted groups here.

### Shared content {#shared-content}

Open **Shared content** from the conversation menu to find media, links, files and audio. Scroll for earlier media or choose **Load earlier**. Right-click a link for **Go to message**.

### Conversations in their own window {#pop-out-windows}

**Open in new window** (<kbd>Ctrl+Shift+N</kbd>) opens the chat in a separate window. You can write in that window or the main one: your draft, reply and attachments appear in both. **Keep on top** lasts until you close it. **Move to main window** closes the separate window and opens the chat in the main one.

If you quit with separate windows open, they reopen behind the main window on available monitors without marking chats read.

## 10. Merged conversations {#linked-conversations}

Merge up to eight one-to-one chats with the same person into one history labeled by service. Nothing changes on the services. Close separate chat windows first. If drafts can't be saved, the merge stops.

Choose **Merge with another conversation…** in the chat menu. Check that the numbers belong to the same person. Matching Google Voice calls and voicemail follow. Search by any member's name to join an existing merge and keep its name and settings.

Use **Show one service** to filter on this PC only. Android may show recent messages while connecting. If saved history could have gaps, it waits for the server.

**Choose how to send**

Message Link uses the service where the person last wrote or asks if unclear. **Replies always use the original service without asking.** Switch with **Send using** (<kbd>Alt+Down</kbd>). Check the number and route before choosing **Always use**.

If a draft is saved under another linked service, it appears in the message box and goes through the service shown in **Send using**. A drafted reply keeps its original service. On this PC, each service you pick shows its own draft.

If you're switching services since your last send, Message Link asks for confirmation. Check both services. <kbd>Enter</kbd> confirms and <kbd>Esc</kbd> leaves the text unsent. With **Always use**, expect one prompt if the person replies elsewhere. Removing an account ends **Always use** for its chats.

Pins, mutes, labels and reminders cover the whole chat. You can archive it only here and can't delete it. **Merged conversations** lets you add or remove chats or unmerge. Removed chats keep messages and drafts.

**Combine Google Voice calls with Google Messages**

On the [server page](#messages-server), enable **Combine calls and voicemail with Google Messages** per Voice number. It's off by default and available during setup.

- Existing and new missed calls and voicemail join your texts only when exactly one individual Google Messages chat matches the full number. Texts still use Google Messages. Voice texts and answered calls stay separate.
- Turning this on doesn't mark anything read. **Opening the chat can mark all linked missed calls and voicemail read**, including older ones you can't see. Your usual read and private reading settings apply.
- Turning off one number separates only its automatic matches. Your Google Messages name, draft, labels, pin, mute, snooze and archive settings stay put. Manual merges keep their settings. **Unmerge conversations…** keeps a caller separate even if you turn the setting back on.

## 11. Search {#search}

### The search box {#search-box}

Press <kbd>Ctrl+E</kbd> and type to find up to 4 conversations, 12 messages and 4 contacts. Contacts come from Google Messages, Messenger and Google Voice. For someone new on Instagram, use **New chat**. Choose a contact marked **New chat** to [message a contact](#new-chats-and-groups). Check below for accounts that couldn't be searched. Add a word for fewer matches.

### The full search window {#search-window}

Choose **Search messages…** or press <kbd>Ctrl+F</kbd> in a chat. Search conversations, participants or messages across chats or within one. Filter messages by person, service, content or dates. With a filter, leave the text blank to browse.

Match word beginnings in any order, ignoring case and accents. “rest caf” finds “Café restaurant”. Search accepts any alphabet and styled letters. Results appear 30 at a time, up to 500.

### What search covers {#search-coverage}

- For **Google Messages**, your server downloads older texts into an encrypted search archive in the background. Search works even with the phone offline.
- For **Messenger**, search covers all history Message Link keeps. If a search matches more than fits, it shows the newest matches and says so. Narrow it to find older ones.
- For **Google Voice and Instagram**, search covers loaded messages, recent conversations Message Link keeps and Voice call records. You can't jump beyond a chat's newest 1,000 messages.
- For **Hermes**, search covers only messages loaded since Message Link started.

Opening results never marks conversations read.

## 12. New chats and groups {#new-chats-and-groups}

Press <kbd>Ctrl+N</kbd> for **New chat**. Type a name, number or handle. <kbd>Backspace</kbd> removes a recipient. **Start chat** opens existing conversations without sending.

With **All services**, your search, recipients, group name and first message stay in place when another account connects or disconnects. If your chosen account or your recipients' account is missing when the list refreshes, **New chat** clears the unfinished form.

- Google Messages and Google Voice share contacts and accept unsaved numbers. **All services** lists each number once. Check the texting service before starting. The arrow changes the service for this text and future texts. Google Messages is the initial default. See [Messaging](#settings-messaging).
- Groups require one service. Add up to 20 other people on Google Messages, 50 on Messenger or 32 on Instagram. Messenger groups created here lack end-to-end encryption. Google Voice can't start groups.
- On Android, choose **New group** in **New chat** or in **Send to**, which opens when you share or forward something. People you already message are listed before you type. If a file is too large for the service, the form says so before you create the group. Update your server for this warning. After you create the group, what you shared waits in its message box until you press Send.
- New Instagram conversations require a first message. **Send and open** sends immediately.

> **Careful:** Creating a group puts it in every member's list. Message Link can't delete it. If the outcome is unclear, check before trying again to avoid creating a duplicate.

> **Tip:** To search Messenger or Instagram, type at least three letters and pause.

## 13. Notifications {#notifications}

Windows notifications work while Message Link runs, including in the tray. Change [notification settings](#settings-notifications) per service.

In Android's notification settings for Message Link, you can turn off **Messages** and leave **Missed calls** and **Voicemail** on.

### What a notification offers {#notification-actions}

Click to open the chat in its current window. **Mute** lasts until you unmute. **Remind me in 1 hour** pauses alerts for that chat.

Notification buttons work for a week even after you close Message Link. Where available, use **Reply** or **Mark read**. Check for “Reply accepted”, “Reply not sent” or “Reply outcome unknown”. If unknown, **check the conversation before replying again**. Message Link won't retry.

On Android, message notifications have **Reply**. Missed calls and voicemail don't. If a reply doesn't go, its notification says so. If you dismissed that one, a new notification tells you.

### When notifications appear {#when-notifications-appear}

- No alerts while the main window is in front. You also won't get alerts for muted, archived or spam chats, disabled services, your own messages, edits or messages over 10 minutes old at reconnect.
- Alerts go straight to Notification Center without sound or banners while paused, locked, using a screen saver or idle for 15 minutes. This also applies to messages and reminders missed during sleep or time offline.
- **Remind me later** silences a chat until its reminder is due.
- **Remind me about unread messages** (off by default) repeats every 15 minutes for up to a day until you read, mute or snooze. It stays quiet while you're using Message Link or away. Linked Voice calls and voicemail don't prolong text reminders.

### When notifications go away {#when-notifications-go-away}

On Windows, a message, missed call or voicemail notification goes away once Message Link hears that its chat was read, on any device. Reminders, reactions and reply problems stay. If you read a text in Google's own app, its notification may stay until you open Message Link.

### Pausing {#pausing-notifications}

Pause or resume from the tray, Commands or **Sounds and privacy**. Pauses last one hour or until 8:00 AM tomorrow and survive restarts.

### Sounds and privacy {#notification-options}

In **Settings → Notifications → Sounds and privacy**, set alerts and sounds per service or Voice number without muting the service itself. Choose how much sender and message detail to show. Sender photos appear by default. If Message Link can't read these settings, notifications show no details until you change a setting.

**No details** also hides conversation names in reminders already scheduled with Windows, even while an account reconnects.

Custom WAV files must be under 2 MB. Text message, Mail, Reminder and Windows default follow your sound scheme. During Do Not Disturb or for scheduled reminders, Text message replaces other sounds.

**Settings → Notifications → Send test** contacts nobody, even when you use the buttons. Windows Focus or Do Not Disturb can suppress banners.

### When your server goes quiet {#server-quiet}

If Android hears nothing from your server for three hours and can't reach it, tap **Message Link can't reach your server**. Turn on notifications in the installed service apps until the connection returns. Tap the recovery notification to turn them off again.

Open **Settings → Other messaging apps** for the same list. Turn off **Server connection alerts** to stop these notices.

## 14. Privacy {#privacy}

### Private reading {#private-reading}

Private reading is on by default for Google Messages, Messenger, Google Voice and Instagram. It hides your typing and withholds read receipts. Chats appear read across Message Link devices and the console but unread to the service and other person. Message Link sends no read receipt when you reply and skips previews of others' links.

To send typing and read receipts on a service, turn it off in **Settings → Messaging → Private reading**. Google Voice has neither, so turning it off there only marks chats read in your Google Voice account. With it off for Messenger, sending a message also marks the chat read. Scheduled messages never do.

To send a receipt while it's on, choose **Send read receipt** in the chat menu, **Mark read** on a notification or `/read name` in the console. The menu item appears once you've read the newest message. With no name, `/read` uses the current target or whoever wrote last.

### What stays in Message Link {#what-stays-local}

- Your server shares pins, mutes, labels, reminders, unread marks, saved messages, quick replies, drafts and custom names and photos across Message Link devices. They stay off the messaging services.
- On this PC, drafts, saved history, sign-ins, the Google search archive and your GIPHY key are stored protected for your Windows user.
- Diagnostic logs hold steps, counts and states: no message text, contact details or sign-in information.
- Search results, saved messages and the gallery never mark anything read.

### What leaves this PC {#what-leaves}

- Connections to messaging services come from your [server](#messages-server). It writes backups to your chosen folder or network share.
- [Link previews](#cards) can reveal your network address before you open a chat. Disable them in [Appearance](#settings-appearance).
- GIF searches go to GIPHY only when you use them.
- **Tailscale** sign-in under Connections → Server registers this PC on your network. Tailscale's coordination servers learn it's connected. Relays may carry traffic, which stays encrypted between your PC and server.

## 15. Living on your desktop {#living-on-your-desktop}

### The system tray {#tray}

Closing the window keeps Message Link running and notifying by default. **Minimize to the system tray** (off by default) also hides the taskbar button when minimized. Drag the icon out of Windows' hidden icons to keep it visible. Right-click for up to five unread chats.

When you quit, Message Link asks about unsaved text and pending edits, deletions or reactions. Message Link won't quit during a send.

If [this PC runs the server](#own-server), **Close Message Link** leaves accounts and phones connected. **Quit Message Link and server** waits for sends and stops both. With just the server running, use its tray icon to check connected account counts, manage it or quit.

### The taskbar {#taskbar}

The badge counts unread chats up to 9+, including muted and archived chats but excluding spam.

Right-click for up to nine alphabetical pins (seven with suggestions). **Suggested** shows three recent or frequent chats based on when you write and what you open. Activity stays encrypted on this PC without message text.

Windows needs ordinary files for **Photos in the taskbar menu**. Photo copies stay in the app data folder until the chat leaves the menu, you remove the account or uninstall. Disable this in [Startup and tray](#settings-startup) to remove all copies and show the app icon.

### Start with Windows {#start-with-windows}

**Start with Windows** starts Message Link in the tray when you sign in, connecting and notifying in the background. Nothing is marked read until you open it. If it was turned off on Windows' Startup apps page, Settings tells you and links to that page.

### Global shortcut {#global-shortcut}

<kbd>Ctrl+Alt+Shift+M</kbd> shows Message Link from any app, and pressing it again hides it. Choose <kbd>Ctrl+Alt+M</kbd>, <kbd>Win+Alt+M</kbd> or Off in [Startup and tray](#settings-startup). If another app holds the keys, Settings says "Another app is using …".

### Windows and restarts {#windows-and-restarts}

Message Link remembers window size, list width, compact mode and [separate windows](#pop-out-windows). After a [Store update](#settings-about), it reopens in the tray or on screen as before. Nothing is marked read until you return.

Windows sign-out or restart saves drafts and closes Message Link without asking. Message Link reports unfinished sends as unknown afterward and never resends them automatically. After sleep or a network interruption, Message Link reconnects using saved sign-ins.

## 16. The chat console {#the-chat-console}

`mlink` combines all services in one terminal feed. Press <kbd>Ctrl+`</kbd> in Message Link or type `mlink` in a terminal, including the Unraid container console.

For a remote server, choose **Add a device → PC** on its page. For your first device, choose **Use a join line instead** there and put the line in quotes after `mlink join`. You can also give `mlink join` the server address, then approve the device on the server's page. `mlink` shows the page's address when this computer's browser can use it. `mlink leave` forgets the server.

Start with `/help`. Try `/help talk` for messaging commands, `/help route` for one command or `/help word` to search. Add `--help` or `-h` to inspect a command safely, as in `/delete 3 --help`. Use the app to open chats, take the tour or pause notifications.

> **Careful:** Plain text, `/r`, `/reply` and `/w` send messages. The console never shows you typing. Check the outcome printed after a send, especially if the original line has scrolled away. Unknown outcomes aren't retried. A `/repeat` you set up sends to Hermes on schedule until canceled.

> **Careful:** Others can see reactions, replies, edits and read receipts. Deleting changes your account permanently. Blocking reports the number to Google. Sends, `/react`, `/like`, `/unreact`, `/reply`, `/edit`, `/unsend`, `/delete`, `/block` and `/read all` run only once on their own line, never through chains, pipes, aliases or `!!`.

### The screen {#console-screen}

**Last login** shows when you last opened the console. Messages stay in terminal scrollback. Look above the prompt for typing and below for completions. `mlink:Robin>` means plain text goes to Robin. `/theme` changes the display but keeps service colors.

If `mlink` loses its connection to Message Link Server, it says so and says when it is connected again. Messages that arrived meanwhile are shown as one line for each chat.

### Talking {#console-talking}

- Choose a recipient with `/to name` and clear with `/to off`. `/w name` selects, but `/w name text` sends (also `/msg`, `/query`). Quote names with spaces. Specify `@google`, `@messenger`, `@voice`, `@instagram` or `@hermes` after the name. With more than one account on a service, add the account, as in `@messenger:Account2`.
- `/r` selects whoever wrote last. `/r text` replies to that person. The recipient is set when you type the space, even if someone else writes next. `/reply text` works like `/r`. `/reply m3 text` quotes message 3 in its own chat.
- `/react m3 heart`, `/like m3` and `/unreact m3` add or remove reactions. `/edit m3 text` changes your message. `/unsend m3` removes it for everyone where supported.
- `/read name` marks a chat read on the service, including Instagram. If you only marked a merged chat unread, that is cleared in Message Link and no service is told. `/read all` (or `/read *`) first shows how many chats from `/ls unread` it will mark read. It skips spam and Instagram. Add `@google`, `@messenger` or `@voice` to limit the service. Confirm within 60 seconds with `/read all yes` or include the same filter, as in `/read all @voice yes`.

At `mlink>`, commands like `ls unread` work without a slash. Use the slash for `/r`, `/reply` and `/w`. **With a recipient selected, ordinary sentences send immediately.** For command-like text such as `delete 3`, press <kbd>Enter</kbd> again within 15 seconds to send or add the slash to run it. To send a line beginning with `/` or `!`, start with `//` or `\!`.

**Hermes** keeps earlier messages but starts fresh with `/new`. You can't quote, react, edit or remove messages. `/repeat weekdays 7:00 Morning brief` sends that prompt every weekday at 7 AM in the server's time zone. `/repeat` lists schedules and `/repeat cancel 2` stops one. Check **Scheduled:** and the status line for progress.

When Hermes **wants to run** a command, review it and the reason in that conversation. `/approve` lets it run once. `/deny` prevents it. If several requests are pending, or one arrived after you started typing, `/approve` lists them instead. Answer one with `/approve 2` or `/deny 2`.

### Managing conversations {#console-managing}

`/archive` and `/unarchive` change the chat on Google Messages, Messenger and Google Voice. Instagram and merged chats archive only here. `/delete name` follows the [conversation menu](#conversation-menu).

`/block name` blocks and reports an individual Google Messages number. `/ls spam` lists spam. `/notspam` restores Google Messages or Google Voice chats and unblocks Google Messages numbers.

Changes made with `/mute`, `/unmute`, `/pin`, `/unpin`, `/unread`, `/label name Family`, `/unlabel` and `/snooze name 1h` sync only across Message Link devices. Use `/copy m3` for text, `/save m3` to keep a copy across devices or `/remind m3 tonight` for a reminder.

### Acting on a conversation or message {#console-acting}

Use a partial name, a number from the last `/ls` or `/search`, or `.` for the current chat. To refer to a message, try `m3` (message 3 from the last `/msgs`), `#4` (search result 4) or `^` (the latest message from the selected person). `^2` means the previous one.

For `/delete`, `/unsend` and `/block`, review the first command's warning. For example, `/delete 3` shows what will happen. To confirm the same target, type `/delete 3 yes` within 60 seconds.

Deleting a message uses **Delete for me** or, if that's the only option, **Delete for everyone**. The console explains unsupported actions without sending anything. It reports uncertain outcomes without retrying.

### Looking {#console-looking}

- `/ls unread` lists unread chats by number. Use `/msgs 3` to see recent messages in the third chat without marking it read. The server's copy appears newest last. `/msgs * | grep "dinner"` checks across chats. `/search words` looks deeper. `/grep words` searches scrollback.
- `/thread stats .` inspects local activity. `/route name` explains routing without sending. `/history` shows what the server sent this terminal in the last day, with what you sent from it. Specify up to 168 hours.
- Narrow the feed with `/filter` or `/watch`. Reset with `/filter all` or `/watch off`. `/events` controls detail.

### Console apps {#console-apps}

Press <kbd>q</kbd> or <kbd>Esc</kbd> to return to the scroll. Pasting works only in a filter line.

- `/top` monitors the server. <kbd>Tab</kbd> or <kbd>1</kbd> to <kbd>3</kbd> switches between overview, workers (`/workers`) and queues (`/queues`). <kbd>p</kbd> pauses.
- `/chats`: a full-screen conversation browser. <kbd>Up</kbd>/<kbd>Down</kbd> move, <kbd>Enter</kbd> or <kbd>t</kbd> makes it your target, <kbd>i</kbd> and <kbd>s</kbd> inspect it, <kbd>m</kbd> mutes, <kbd>/</kbd> filters as you type, <kbd>Tab</kbd> changes view, <kbd>1</kbd> to <kbd>4</kbd> choose a service. <kbd>r</kbd> marks read only after you answer <kbd>y</kbd>.
- `/logs [source]`: the server's diagnostic logs, live. <kbd>Tab</kbd> changes log, <kbd>f</kbd> follows, <kbd>/</kbd> greps, <kbd>g</kbd>/<kbd>G</kbd> jump to the top or end, <kbd>c</kbd> copies what's shown.
- `/matrix` shows falling characters, or a still image with Windows animation effects off. Press any key to return.

### The shell {#console-shell}

`a ; b` runs both commands. `a && b` runs the second only if the first succeeds. Pipe output into filters like `/ls unread | head 5` or `/thread stats . | copy`. In a message, the new text of an `/edit` or the prompt of a `/repeat`, `;`, `&&` and `|` are part of the text.

`/commands` lists the last 500 lines stored encrypted on this computer for this terminal. `!!`, `!3` and `!word` rerun the last command, third entry or last matching prefix. Messages return to the prompt without resending.

`/alias u=/ls unread` creates `/u`. `/alias` lists aliases and `/unalias u` removes one. Aliases stay protected for this terminal and can't send or change conversations or messages.

### Everything else {#console-other}

`/status` has a row for each account: its state, when it last sent this terminal anything, when a message sent from here was last confirmed, and its unread chats, including muted, archived and spam. Check the server with `/diag`, `/whoami` and `/uptime`. `/mirror` shows the last service comparison. `/mirror now` checks without sending or marking read.

Try `/help fun` for extras including `/banner`, `/neofetch`, `/fortune`, `/cowsay`, `/date` and `/echo`. `/guide [topic]` opens this guide. `/clear` clears the scroll without deleting messages. `/exit` or `/quit` leaves the console.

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

Press <kbd>Ctrl+,</kbd> or find any Settings page by name in Commands.

### Accounts {#settings-accounts}

Select an account in **Connections** to [sign in](#server-sign-in) or remove it. **Removal affects every device and deletes that account's scheduled messages.** Check [what the server removes](#messages-server) first.

**Reconnecting…** means the server is still trying. **Not connected** means it stopped. **Not available on this server yet** means the server doesn't support that service. For **Signed out**, **Account check needed** or **Suspended**, follow the service's instructions.

- For **Phone unavailable**, **Not paired** or **Google sign-in needs renewing**, see [Common problems](#common-problems). A red warning means you need to make Google Messages your phone's default SMS app.
- For Messenger **Removed** (Facebook no longer lists the device) or **Keys missing**, follow the card. Message Link never adds a Messenger device automatically. Sign in again if encrypted chats are off.
- Check each Google Voice number or [Hermes assistant](#service-hermes) separately. For **Can't reach Hermes**, **Wrong API key** or **Not found in Hermes**, check the assistant's connection and settings on the server page under **Change assistants**. If you fixed it in Hermes, select **Save** there to check again.

With a remote server, **Contacts** shows the phone and Google account for [saving contacts](#custom-names). If missing, enable **Save contacts from your PC** on the phone.

### Using a Message Link Server {#messages-server}

Open **Settings → Connections → Message Link Server** to check the address and status. For [this PC's server](#own-server), choose **Open server page**. Choose **Use a server elsewhere** for a remote server. **Connect to a Message Link Server** on the welcome screen opens only the form for a remote server.

#### Connecting this PC to a server elsewhere

For your first device, use a join line. On the server page, choose **Add a device → PC… → Use a join line instead**, enter the server password and select **Show the line**. Paste it into **Address** and choose **Connect**. The line carries the server's fingerprint, so this PC can't join another computer by mistake.

To join with the address alone:

1. Enter the name or IP address and port, like `server.lan:8787`, then choose **Connect**.
2. Choose **Open the server's page**. With a Tailscale address there's no link, so open the page on a device on your home network or one connected through the Tailscale app. Your browser may warn about the certificate the first time because your server creates its own. [Check its fingerprint](#server-page) if you're not sure which computer is answering.
3. On that page, choose **Review** and enter the code this PC shows. **Copy** copies it.
4. Enter the page's **finish code** within 5 minutes. Nothing is saved until it matches.

Requests expire after 10 minutes. **Cancel** withdraws yours.

If you're away from home, choose **Away from home? Sign in to Tailscale first** and sign in with the Tailscale account your server uses. Message Link looks for your server there by its usual name, `messagelink-server`. If you renamed it, enter its new name. If it finds a different server, choose **Look for another server**. There is no link to the server's page this way, so approve this PC on a device on your home network or one connected through the Tailscale app.

After you join, Message Link opens again and offers to set up Tailscale. It then checks that this PC reaches your server that way. Choose **This PC stays at home** to pass. You can [set it up later](#server-away).

Alternatively, **Use a pairing code instead** takes the fingerprint and pairing code from the server page. **Address** also takes a phone join link.

Join requests require a page password. Until you set one, use the installation pairing code. Message Link saves the server after it responds. You can change its address here. If someone removed this PC, use **Pair this PC again** with a new pairing code.

To join a different server or sign in on this PC instead, choose **Forget this server**. Message Link asks first, then opens again on the welcome screen. **Before you sign in on this PC, remove your accounts on the old server or take it offline, so that two servers don't use the same accounts.**

- The server keeps your accounts and messages, still sends anything you scheduled and lists this PC until you remove it on the server page.
- Copies this PC saved stay on it but no longer show. Changes it hasn't sent to the server may be lost. Tailscale stays signed in.
- If this PC has a sign-in of its own, or an earlier version of Message Link moved it to the server, the choice isn't there. To start over, uninstall Message Link and install it again. That removes this PC's saved copies.

#### Reaching the server away from home {#server-away}

Under **Reach your server from anywhere**, choose **Set up**. **Hide** permanently dismisses this shortcut. Tailscale remains under **Connections → Server**.

- **Sign in to Tailscale** with the server's Tailscale account. Follow prompts for device approval or Tailnet Lock. To stay signed in, choose **Open this PC in Tailscale → Machine settings → Disable key expiry**.
- You can keep the server's home address. Message Link finds your server on Tailscale by its certificate.
- The server's Tailscale must be on and signed in to the same account. Check it under **Remote access** on the server's page before you leave home. If it's off, the page opens only at home.
- Message Link uses the first connection that responds. Tailscale relay can be slower. For **Can't reach the server**, check the connection and Tailscale instructions, then **Find the server again**.
- **Use another account** and **Sign out** remove this PC from the network. Until you reconnect, access works only at home.
- **Sign in again** requires pairing again. For **Server certificate changed**, the server may have been set up again, or another computer may be answering in its place. Message Link doesn't open its page. [Check the new fingerprint](#server-page). If it matches, choose **Forget this server** and join again. If it doesn't, stop. **Server needs an update** and **Message Link needs an update** tell you which to update.

#### Joining a phone

1. On your phone, choose **I have a server** → **Scan your server's code**.
2. On your own server page, choose **Add a device** → **Phone…**. Scan only that code. If prompted to update, update Message Link and scan a new code.
3. Check the server name before selecting **Join**. Opening a link alone doesn't join.

To open text links from Phone and Contacts, tap **Choose app** → **Message Link** → **Always** if offered. If another app opens them, use **Open settings** to clear its defaults first. Your default SMS app stays the same. Choose **Skip** to do this later in **Settings → Messaging defaults → Open text message links**.

#### The server's page {#server-page}

Choose **Manage server…** in Connections → Server. From home, use `https://` followed by the server address and port 8787. Your browser warns on its first visit because the server creates its own certificate. Before you enter the setup code or password, open the certificate from the warning and compare its SHA-256 fingerprint with the `server page certificate` line in the server's log. For a server on a Windows PC, compare it with **Fingerprint** on the page that **Open server page** opens on that PC. If a browser you've used before warns again, stop and check.

On first visit, enter the setup code shown at server startup and set the page password. The checklist keeps skipped steps for accounts, Tailscale, notifications, devices and backups. **Every joined device can read and send.** Managing the server requires the page password.

The page asks for its password every time you:

- add or approve a device
- change the backup location or password
- restore or reset the server
- turn on Tailscale, sign in to it or change its account
- open the server's browser to sign in to an account
- set up notifications or a Tailscale OAuth client

It asks once for each choice, even when the choice takes several pages. Removing an account or a device, setting up Hermes, deleting Hermes files, connecting to a file server, making a backup folder, and turning off backups or Tailscale ask for it unless you typed it in the last 10 minutes.

During first setup, the password you choose also covers Tailscale, accounts and backups until you finish or leave setup, for up to 30 minutes. On the Windows PC that runs the server, a browser already signed in to the page isn't asked again.

To approve a device, choose **Review** and enter the code that device shows. Three wrong codes end the request. Then enter the page's finish code on the device. Device **Details** shows the model, version and last address.

Use **Tailscale** to sign in and check settings. **Fix it for me** can change them. With HTTPS Certificates enabled in Tailscale DNS, **Remote access** offers a **Secure address** without a certificate warning. **The server's Tailscale name appears in public certificate logs.**

Turn off **Requests to join** to cancel pending requests and prevent new ones, even after restarting. Paired devices and pairing codes still work. After a request is canceled, denied or not finished, wait five minutes to try again.

**Removing an account** signs it out and deletes its server data, including scheduled messages, across devices. Saved messages stay. This doesn't delete the service account or messages on your phone.

- For Google Messages, the server asks your phone to unpair if reachable. If still listed, remove the server under Google Messages → Device pairing.
- After you remove Messenger, signing back in on the same Windows server can reuse its Messenger device. On Linux, expect a new device and a fresh start for encrypted chats.

#### If the server is gone for good

Set up a new server, restore your latest backup from the new server's page, and connect your accounts there. Signing in to Messenger again adds a new device, and the old one may stay in your Facebook device list for you to remove.

### Signing in on the server {#server-sign-in}

Under **Accounts** on the server page, select **Connect**. The server signs in for all your devices. Check the service instructions for [Google Messages pairing](#service-google-messages), [Facebook sign-in](#service-messenger), [Google Voice numbers](#service-google-voice) or [Instagram sign-in](#service-instagram).

- **Windows** opens one sign-in window at a time. Open the page in Message Link on the server PC.
- **Linux** needs Google Chrome and a separate network for the server. The page tells you if either is missing.
- **Google Messages and Google Voice** finish automatically. Allow up to 30 seconds for the window to close.
- **Messenger and Instagram** may ask for a code or browser approval. Finish those steps before selecting **Done**. If you select it too early, restart sign-in from the server page. Messenger also enables encrypted chats.
- **Cancel** or close the window to stop without saving. Messenger and Instagram use a fresh browser that the server deletes afterward. Sign-in blocks Instagram's inbox to avoid marking chats read.
- Open **⋯** for **Sign in again** (same account), **Add account** (different account) or **Remove**. Each Google Messages account needs a different phone. Google's paired-device limit applies.
- Google Voice offers **Add a number** and **Remove**. A number that can't connect when the server starts shows **Reconnecting…** while the server keeps trying.
- Check account names in New chat and service filters before sending.

### This PC's own Message Link Server {#own-server}

Unless you use a remote server, Message Link starts a server under your Windows account with accounts already on this PC. **Start with Windows** starts both at sign-in. [Closing the app](#tray) leaves the server running until you quit it or sign out of Windows.

**Manage server** in the tray opens the local page (`127.0.0.1`) already signed in. If it opens in a browser, the server's own certificate may trigger a warning. Enable Tailscale under **Remote access** for other PCs and phones.

[Backups](#server-backup) support local and OneDrive folders, mapped drives and network shares. Previous PC backup settings keep their folder and password.

### Notifications {#settings-notifications}

**Message notifications** are on by default. Check snoozes and [pauses](#pausing-notifications) or choose **Send test** here. Limit visible details in [Sounds and privacy](#notification-options).

### Messaging {#settings-messaging}

Choose the [default for new texts](#new-chats-and-groups) or enable [Undo send](#undo-send), off by default. [Private reading](#private-reading) is on by default for all four services. Add or remove your GIPHY key under **GIF search**.

### Appearance {#settings-appearance}

The theme follows Windows until you choose another and restart. In dark mode, **Background** changes the list, conversation, incoming messages and dialogs together. Set outgoing **Message colors** by service or route. Colors adjust for readability.

[Freeze pins](#pins) or turn off service icons (<kbd>Ctrl+Shift+I</kbd>), [link previews](#cards) or [delivery status as text](#receipts).

### Startup and tray {#settings-startup}

**Keep running when the window closes** and [taskbar photos](#taskbar) default to on. Adjust [tray behavior](#tray) and the [global keyboard shortcut](#global-shortcut) here. [Setup](#first-run) preselects **Start with Windows**, which stays off until saved.

### Storage and backup {#settings-storage}

Check [backup alerts](#backup-and-restore), inspect [storage](#storage) or clear all [saved drafts](#drafts).

### Troubleshooting {#settings-troubleshooting}

**Record diagnostics** defaults to on. It covers this app and a server running on this PC, and a change takes effect right away. See [Troubleshooting](#troubleshooting) for logs and Connection health. [Reset Google Messages local data](#google-reset) appears only when Message Link stops you from sending, archiving, blocking or deleting in Google Messages because a chat could show the wrong person.

### About {#settings-about}

Find the version, tour, guide, licenses and source code here. All features are free.

Microsoft Store updates download automatically and install when idle in the tray. Message Link returns to the tray. At **Update ready**, choose **Restart to update** to install now and reopen the window.

## 18. Backup, export and your data {#backup}

### Backup {#backup-and-restore}

Manage backups on the server page. The PC app makes no separate backups. **Settings → Storage and backup → Backup and restore** appears only when a backup needs attention. Check the last backup or failure there.

### Your Message Link Server's backup {#server-backup}

#### Where backups go

The server writes one encrypted file daily. Under **Backups → Location**, browse or enter a folder path. Check the path and existing backup count before saving.

**Network share** needs the file server and the username, password and optional domain of an account on it. A share without a password isn't supported. Guest access doesn't work, even on a public share, because the server can't confirm which machine answered. Reopen a saved share under **Connect to a file server** without reentering its password.

In Docker, use a mapped folder such as `/backups` outside the server's data and keys. Replacing the container loses unmapped local folders. Network shares need no mapping.

Before saving, the server writes, reads, renames and deletes a test file. After a refused sign-in, wait 30 seconds to retry. **Test** repeats the check with the saved sign-in, reports errors and resumes paused backups on success.

#### What a backup holds

Backups include conversations, server settings, certificate, devices, saved photos, scheduled messages and Messenger history. They exclude service sign-ins and share credentials. The server protects share credentials separately from the backup password.

Hermes messages are included. **Hermes assistants, their API keys and Hermes files aren't.** Download any files you want to keep.

The server keeps the five newest backups and always retains the latest with Messenger history. It checks the newest backup after a day and then weekly.

#### Password and checks

- Choose **Set a password** and enter at least 12 characters twice. Older short passwords still work. **Forgot your backup password? Nobody can read those backups without it.** Choose **Back up now** for an immediate backup.
- **Check now** reads the latest backup without restoring it. Checking or restoring from a network share first copies the backup to the server's own disk, which needs room for it and 256 MB to spare.
- If no backup has worked for two days, the server notifies your phone. A new location gets two days for its first backup.
- If a backup couldn't be written, the server tries again within an hour whenever a backup is due.
- If a share refuses your sign-in, backups pause until you enter an account that works. A share that is unavailable doesn't mean the backup is damaged.
- If your backups went to a share as a guest, the first one after the update fails and backups pause. The server page says the file server didn't confirm the username and password. Backups already on the share stay there. On the file server, add an account with a password that can write to the share. Then choose **Backups → Location → Network share**, connect with that account and choose the same folder. If the new account has the username and password you entered before, choose **Test** instead.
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

- Retained devices reconnect, reload chats and keep drafts. Devices added since the backup must ask to join again.
- **Review every scheduled message** and send or discard it yourself. The backup may include messages you later canceled or sent early. Nothing in progress is resent.
- Sign in to each account to catch up on missed messages. Signing in to Messenger restores its history. Older PC backups also restore to a server, including history and choices after sign-in.
- [Add each Hermes assistant](#service-hermes) again with the same profile. Its earlier messages stay in the chat. Files from before the restore are no longer on the server.
- If the server moved, update its address in **Settings → Connections → Message Link Server**. Its certificate preserves this PC's pairing.

### Export a conversation {#export}

Choose **Export conversation…** and check the message count and dates. Save as a **web page** (.html) or **text** (.txt). **The file isn't encrypted.** Exports skip scheduled messages and don't mark chats read.

**All available history** fetches older messages first, except on Instagram. This can take several minutes. **Stop and export** saves what's ready.

### Storage {#storage}

**Settings → Storage and backup → Storage** shows PC disk usage. For a remote server, open **Server storage** separately. This screen leaves Messenger history alone. It may be your only copy.

- **Free up space** reduces the size of stored data.
- **Clear pictures…** removes cached pictures and videos. They download again when shown if still available.
- **Clear saved photos…** removes full-size copies for saved messages. The messages stay saved, but photos the service no longer has won't reopen. Clearing cached pictures leaves saved photos intact.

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

If Google Messages changes how it identifies chats, for example after you leave the beta and pair again, a conversation could show the wrong person. Message Link stops sending, archiving, blocking and deleting in Google Messages and offers **Reset Google Messages local data** in **Settings → Troubleshooting**.

The reset clears what Message Link keeps for Google Messages (pins, labels, drafts, reminders, saved pictures and the search copy) on every device that uses your Message Link Server, and takes Google conversations out of merges. Nothing in Google Messages on your phone is deleted, and names and photos you set for people are kept.

The reset covers your first Google Messages account. For one you added, **Remove** it on the [server page](#server-sign-in) and add it again. Removing it also deletes its scheduled messages.

### Where your data lives {#data-folder}

Uninstalling removes Message Link's folder on this PC, including local sign-ins and conversations. Backups stay in the folder you chose. If this PC ran a server on Tailscale, remove it from Tailscale's admin console too.

To remove the leftover **Send to → Message Link** shortcut, type `shell:sendto` in File Explorer's address bar and delete *Message Link*.

## 19. Troubleshooting {#troubleshooting}

### Tools {#troubleshooting-tools}

- In **Settings → Troubleshooting → Connection health**, check account status, activity and last send. **Restart** uses the saved sign-in without pairing again. It waits for pending sends and asks before leaving an outcome unknown.
- **View logs** shows this or the previous run by source. **Following** updates live. **Copy** takes the displayed log. **Export logs…** saves all logs together without message text, contact details or sign-in information.
- In the console, try `/logs`, `/diag` or `/status`.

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
- **A Messenger encrypted chat can't send**: wait for Messenger to reconnect, which can take a few hours after Facebook refuses the connection. If it stays down, choose **Restart** for Messenger in **Settings → Troubleshooting → Connection health**. If Settings → Connections says encrypted conversations aren't on, sign in to Messenger again on the server's page.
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

Search may find messages beyond the newest 1,000 but can't jump to them on Google Voice or Instagram. The same limit applies to Google Messages while indexing. See [organizing conversations](#organizing) for settings shared only in Message Link.

### Google Messages {#service-google-messages}

Keep your Android phone online with Google Messages as the default SMS app. An iPhone can't pair. Choose **Connect** on the server page, then your account picture → **Device pairing** on the phone. Match the emoji. The phone lists your server as **Message Link**. You can still use Messages for web.

The server renews sign-in. If renewal fails, **Sign in again** with the same account to keep pairing. Your phone chooses SMS, MMS or RCS and the SIM. Dual-SIM users can check the SIM in the message box. **Delete for me** removes the message from your phone too. Manage groups in Google Messages.

### Messenger {#service-messenger}

Sign in with Facebook. For encrypted chats, Message Link registers the server as a Messenger device if needed. Earlier encrypted messages stay in Messenger's backup. The server reconnects at startup and backs up searchable history. Deleting a conversation also deletes that history.

Encrypted chats send captions separately. See [Details](#details-panel) for group permissions. Use Messenger for @mentions, Meta AI, online status and last-active times.

The server operator can turn on a seven-day check of Messenger delivery times. It's off by default and separate from phone notifications. Google relays encrypted notifications and can see when they arrive but can't read them. The server compares them with ordinary incoming messages without opening chats or sending read receipts.

### Google Voice {#service-google-voice}

Sign in separately at voice.google.com for each number. Each has its own filter, alerts, sign-out and automatic reconnection. GIFs over 2 MB aren't supported.

Read status syncs both ways without receipts for the sender. Deletion affects your Voice account. Use **Not spam** to restore a chat. You can't mark chats as spam here. See [Calls and voicemail](#calls-and-voicemail).

### Instagram {#service-instagram}

Use your Instagram username and password. Facebook sign-in isn't supported. Message Link reconnects at startup. Messages received while Message Link was closed don't trigger notifications. See [Troubleshooting](#common-problems) for delays.

**Send and open** sends a real first message. Inbox chats can show your typing. Received GIFs, stickers and voice messages work here. There's no encryption lock.

Open Instagram for message requests. Replying accepts a request. Message Link hides requests, never marks requests or spam read and can't move chats out of spam.

### Hermes {#service-hermes}

Your Message Link Server must reach the Hermes Agent API server. Each profile is a separate assistant. You don't need to sign in.

#### Connecting Hermes

On the server's Hermes page, **Connect Hermes step by step** covers installation, where to run Hermes and adding assistants. **Set up manually** offers the Message Link plugin and `ml-report`.

**Prepare Hermes**

- Make the profiles in Hermes (`hermes profile create <name>`).
- **Docker** requires `API_SERVER_HOST=0.0.0.0` in the container settings. Publish port 8642 if Message Link Server runs on another computer. For direct installations, the command updates `API_SERVER_HOST` in `.env` when needed and tells you which addresses can reach Hermes.
- **WSL** requires mirrored networking, including for a PC's own server. In WSL Settings, choose Networking → Mirrored.

**Add an assistant**

1. On the server's Hermes page, select **Add an assistant**.
2. Choose **Windows** (PowerShell) or **Linux, macOS or WSL**. On a PC running its own server, choose **This PC** or **Another computer** as well. Enter the server password.
3. Run the one-use command on the Hermes computer within 10 minutes. For Docker, use the host terminal. For Docker Desktop, use a WSL terminal.
4. Enter profile numbers separated by spaces or **all**. Only profiles you haven't added appear. **default** is Hermes's own profile. If only one profile remains, the command adds it automatically. If none remain, nothing changes.

The command keeps existing API keys, creates missing ones and checks each key. It connects the assistants, enables **Can message you first** and restarts Hermes. Check the page for confirmation. If the command reports a problem, follow its instructions and retry.

To type Hermes's address and an API key yourself, select **Set up manually instead**. **Change assistants** renames or removes an assistant, or changes its key.

#### Chatting with an assistant

Chats use profile names or **Hermes** for the default. Dots mean Hermes is working. What it says along the way, such as "Let me check the logs," appears beside them. A short reply appears when it's done. A longer one appears as Hermes writes it. **New conversation** clears the assistant's context but leaves earlier messages visible. **Repeats** send scheduled prompts in the server's time zone and notify you of answers. Each shows its next time in yours. If a Docker or Unraid server runs on UTC, set `TZ` in its settings.

Replies support formatting. Tags and your own text appear as typed. Links open only when clicked. A link that names a different site from the one it opens appears as plain text. **Copy** includes formatting marks.

#### Can message you first

**Can message you first** lets an assistant send updates or questions without a prompt. You'll get a notification. When you reply, Hermes receives those updates for context.

Each assistant can send up to 6 such messages a minute, 30 an hour and 200 a day. A notice tells you if some were omitted.

**Allow messages from an assistant**

1. On the server's Hermes page, select **Allow…** on the assistant's **Can message you first** line, and enter the server's password.
2. Choose the platform and, for this PC's server, where Hermes runs.
3. Run the one-use command on the Hermes computer within 10 minutes, as when adding an assistant. It installs the Message Link plugin and creates a code kept only by Hermes. Check the page for confirmation.

To put a code in Hermes yourself instead, select **Set up manually instead** under the command. For Hermes on Tailscale, use the command.

If both run in Docker on one computer, put both containers on the same Docker network. On Unraid, create one with `docker network create messagelink` (use a name starting with a letter). To keep it, stop Docker in Settings → Docker, set **Preserve user defined networks** to **Yes** and restart Docker.

The line's **⋯** menu has **Set up again**, which shows a new command, and **Turn off**. The old code stops working once the new command runs.

#### Files

- Send files up to 100 MB each way. Pictures go directly in your message. Other files stay on the server. Hermes receives their names, downloads them when reading your message and opens them with its own tools.
- Enable **Can message you first** to send files other than pictures or receive files. For older assistants, choose **Set up again** once from that setting's **⋯** menu.
- Each incoming attachment counts as a message, even if it fails to arrive, and can include text. You'll get a notification. When you reply, Hermes receives file names and sizes.
- Files share 2 GB by default. When full, the chat names any file the server couldn't keep. Delete files or increase the limit to make room.

Use **Hermes → Files** on the server page to filter, download or delete files and adjust **Space for files**. Files never open there. The list starts with 50 files. **Show more** loads another 50.

**The top checkbox selects all matches, including files you can't see yet.** Selected files download separately. Confirming **Delete** removes them from the server and marks messages **File deleted** on every device.

#### Hermes on another computer

A PC's own server reaches Hermes on another computer through Tailscale.

1. Turn on Tailscale for the PC on the server's **Remote access** page.
2. Install Tailscale on the computer that runs Hermes and sign in with the same account. That computer can then reach your other devices on Tailscale.
3. Choose **Another computer** when you add the assistant or turn on **Can message you first**.

**Encrypt the connection.** Over a plain `http` address, someone on the network could read your chats, change the command in an approval request or take the API key, which controls the assistant. The server's Hermes page tells you when this applies. If the server runs in Docker, first turn on Tailscale on its **Remote access** page. Then, in **Change assistants**, enter Hermes's Tailscale address instead. If Hermes doesn't answer there, set `API_SERVER_HOST` in Hermes's `.env` to that address or to `0.0.0.0`, and restart Hermes. If a reverse proxy serves Hermes over `https`, enter its `https` address and leave `API_SERVER_HOST` as it is. Hermes on the same computer or the same private Docker network needs no change.

Keep the PC on and Message Link running to receive messages. Setup over Tailscale ties the assistant's code to the computer named under **Can message you first**. Other devices can't use it. To move Hermes, choose **Set up again** and run the new command there.

#### Approving commands

When you get a notification, review **Hermes wants to run a command** for the command, reason and deadline. **Approve** lets it run once. **Deny** prevents it.

- The first answer from any device counts. Without an answer, the command won't run. The default wait is 5 minutes.
- **Approve** becomes available once you have had the whole command in view, from its start to its end. A long command shows how many lines it has. Scroll through it or select **Show more**. Long gaps appear as words, such as **⋯ 12 blank lines ⋯**.
- If the command is missing, too long or contains invisible characters, you can only deny it here. Review it in Hermes to approve.
- If delivery of your answer is uncertain, you can answer again while Hermes waits.

#### When something goes wrong

- Check the chat for connection or API key errors. Change the key on the server page.
- If the connection times out before your prompt goes out, you'll see **Hermes isn't reachable.** If Hermes stops answering after you send, it may already be working on your prompt. Check the chat before sending it again.
- A reply can continue through a server restart or disconnection. To interrupt it, select **Working on a reply → Stop** on the server's Hermes page. Look for **You stopped this reply.**
- The chat tells you if Hermes itself restarted mid-reply. After a day without an answer, **Message Link couldn't get Hermes's answer** means your prompt may still have reached Hermes.
- **Conversation restarted** means the model provider repeatedly refused the conversation. Hermes receives recent messages and replies for context. Message Link resends your prompt once unless a tool already started. In that case it asks you to send again.

#### What Hermes doesn't do

Hermes only receives what you share in its conversation. It can't read or send in your other chats. You can't forward to it, merge its chat, quote a message, react, edit or remove messages. Use **New conversation** to start over.
