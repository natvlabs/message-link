# How each service's changes reach the server's copy

These tables trace events and polls into the server's copy (`ConversationHistory`, `history.db`). They cover four
services at protocol 25, with later updates for list removal and Instagram messages sent elsewhere. A gap means
the server needs a later read to discover a change. The mirror check (`history mirror` lines) does that for
recently active conversations.

## What the server does with each event

- **A message changed, with ids:** reads those messages (at most 64) into the copy. A message it could not read makes
  the conversation suspect, and its newest page is read again. With no ids, or in a conversation it does not hold yet,
  the conversation is read.
- **A message deleted:** its row is marked removed.
- **A conversation changed:** its list row is read, and the conversation is read again if the row moved past the newest
  held message, once per move. Instagram's are left alone: its arrivals come as their own events. This check never
  replaces a read that is already due, and a read it starts is tried again if it fails.
- **A conversation deleted:** forgotten, and its list row leaves the feed.
- **A disconnect:** everything in its scope becomes suspect. **A connect or resync:** the 100 most recently active
  conversations are read again, the rest when opened.
- **The walk** (20 s after start, then every 30 minutes): fills conversations not held, reads again those whose row
  moved, writes every list row and runs the mirror check.
- **Sends through the server:** a text or reply to Instagram is read back after 1.5 s. Reactions and edits are read
  back at 1.5 s and 6 s, and a delete for this account removes at once. Files, first messages and scheduled sends are
  read back too.

Which feeds run: the Windows server runs all four. The Linux server runs Messenger and Instagram, plus Google Messages
with `MESSAGES_GOOGLE` and Google Voice when its Chrome runs it.

## Google Messages

Each message update reaches the server from the phone as an event with its id. Edits and deleting for everyone do not
exist on the service.

| Change | What reaches the server | Gap |
|---|---|---|
| Arrives, sent here (text, reply, file, scheduled), sent elsewhere | The phone's echo: a message event with its id | no |
| First message | Conversation event at the start, then the echo | no |
| Reaction, delivered, read by them | Message event (the status changes) | no |
| Deleted for this account | Status `*_DELETED`: message event, shown as deleted | no |
| Deleted on the phone (`MESSAGE_DELETED`) | Message event that the app does not read as a deletion | unconfirmed: upstream removes it, but ignores it during a resync |
| Read by me, created, renamed, archived | Conversation event | no |
| Deleted | Conversation deleted | no |
| Spam, blocked | Conversation event moves the row to spam. Only `DELETED` removes it (source review). | no |
| Reconnect | Connect, disconnect and resync events | no |
| Unpaired | Copies kept (only Google's local reset forgets them) | yes, held only |

## Messenger

The helper's store announces messages, receipts and deletions with ids, and conversation changes with their ids. For a
receipt the copy reads back only the messages it names and queues no page read (`WholeHistoryChecks.ReceiptsOnlyAsync`).

| Change | What reaches the server | Gap |
|---|---|---|
| Arrives, sent here (text, reply, file, scheduled), sent elsewhere, edited, reacted to | Message event with ids | no |
| Unsent or deleted anywhere | Message deleted | no; an encrypted unsend leaves the list's old snippet |
| Encrypted reaction | Message event; the list's line and time do not move | no: the list row is built from the copy |
| Receipts | Message event, receipt only | no |
| Read elsewhere, created, renamed, archived | Conversation event | no |
| Deleted here or elsewhere | Conversation deleted | no |
| Encrypted, deleted elsewhere | Conversation deleted, from a notice on the encrypted connection; when newer messages are already held, Message deleted for the older ones | unconfirmed: built from upstream's reading, not seen live |
| Encrypted and empty, deleted here without Messenger's confirmation | Conversation deleted | no |
| Spam | Only a folder field | unverified |
| Reconnect | Connect, plus a conversation event naming every conversation (64 read at once; 100 caught up, whether or not their rows moved) | partial: the rest wait for an open, the walk or the mirror check |
| A row the router cannot read (`GetChatAsync` throws) | The walk's check failed (`history work failed work=Check error=BackendException`) | no: the walk reads the conversation from the row it already holds |

## Google Voice

There is no push. Voice's realtime channel only prompts a relist of the main list, at most every 10 s and anyway every
15 minutes. The relist compares each thread's newest time and read flag, and names every message newer than the last
seen.

| Change | What reaches the server | Gap |
|---|---|---|
| Arrives (text, call, voicemail), sent here or elsewhere | Message event with the new ids after the relist, 10 s or more | no |
| A message deleted elsewhere | Nothing: only the newest time falls | yes: the mirror check. The newest message needs two reads (below). |
| A voicemail transcript added later | Nothing (same id, same time) | yes: the mirror check |
| Read here or elsewhere | Conversation event | no |
| Archived or marked spam, here or elsewhere | Nothing from the relist (main list only); the list read takes the archive and spam folders' first pages | within those first pages no; past them, the row leaves the list (below) |
| Deleted here | Conversation deleted | no |
| Deleted elsewhere | Nothing | the row leaves the list when it is among the walk's newest ~200 threads (below) |
| Edits, reactions, receipts | The service has none | n/a |

## Instagram

The helper counts realtime deltas but uses polling to update the inbox. It checks the newest page every 20 s
and sweeps every 10 minutes, less often while idle. Background reads count against `InstagramReadBudget`.
Only a shown thread's newest message can trigger a notification, and only if incoming and unread.

Since 0.1.531, [the poll](../../src/MessageLink.Backends/Services/Instagram/InstagramBackend.cs) also reports
a new outgoing message missing from the local copy. It arrives as history, without a notification.
[Offline checks](../../tests/MessageLink.ContractTests/InstagramPollChecks.cs) cover the distinction.
See [the protocol evidence](INSTAGRAM_PROTOCOL_BOUNDARY.md) for the limits of the live observations.

| Change | What reaches the server | Gap |
|---|---|---|
| One message arrives | Message event with its id | no |
| Several arrive between two polls | Only the newest is named | no: an event never calls an Instagram copy whole, and the conversation is read again within the budget |
| Text or reply sent here | Read back after 1.5 s | no |
| File, first message or scheduled send from here | Read back like a text | no |
| Sent elsewhere | Message event for a new, unknown outgoing message at the top of a shown thread | no, only the newest is named and the server reads the conversation again within the budget |
| Edited or reacted to here | Read back at 1.5 s and 6 s from what the session remembers, which takes each change Instagram accepts. Instagram is not asked. | no |
| Edited or reacted to elsewhere | Nothing | yes: the mirror check, within budget |
| Unsent here | Message deleted | no |
| Unsent elsewhere | Nothing; a page read that spans it shows it went | yes: the mirror check. The newest message needs two reads (below). |
| Read by them | Message event, receipt only | no |
| Read by me, renamed, archived | Conversation event, left alone | list only |
| Created elsewhere | The walk fills it | delayed up to 30 minutes |
| Deleted elsewhere | Nothing; the helper's 10-minute sweep drops it from its own list | the row leaves the list (below) |
| Reconnect | Connect and disconnect; the catch-up waits on the budget | partial |

## Rows that leave the list without an event

A rule that removed a row only when one read reached the end of every service's list at once never fired on a real
server. With thousands of Google Voice conversations, the list did not end within the routine read (10 pages) or the
daily deep read (200 pages). Where it could have fired, Messenger's list stops at its newest 200 and Google
Messages' spam at its newest 100, so rows past them that still existed would have left.

Voice's main list (per number) and Instagram's inbox and spam (per account), each read newest first, are complete down
to the oldest row a read returned of them: a held row newer than that which the read did not return, missed again by a
read 20 minutes or more later, leaves the list. Its messages stay in `history.db`; a later read that lists it writes
the row again. Messenger and Google Messages send their own deletion events, and absence from their capped lists
proves nothing, so no absence rule applies to them. Still open: a Voice conversation deleted elsewhere that is older
than the walk's newest ~200 threads; one whose newest message was deleted elsewhere can leave and come back with the
next daily deep read.

## Other edge cases

- No page can span a conversation's newest message, and one read without it may be a moment old. For Voice and
  Instagram, which do not announce a removal, the message goes once a second read at least 5 minutes later also lacks
  it. No read is made for this. The other services announce removals, so a message they have not announced stays. If
  the removed message was the only one, the page is empty and the copy keeps it.
- A server backup holds Hermes messages but not its assistants or threads. An assistant added again after a restore
  starts an empty thread, so the copy keeps messages that thread lacks. For Hermes, only an announced removal takes a
  message out. A stale line can therefore stay in two cases: the server stops between dropping a message and announcing
  it, or Hermes's event buffer overflows (256 slots, the oldest dropped) and the removal is among what was lost. The
  server reads the thread again after either, but that read doesn't remove the line.
- A copy emptied by removals (every held message removed while older ones exist) would answer an empty newest page
  that says there is more. The server reads such a conversation again from its newest.
- Google's `MESSAGE_DELETED`: one deletion on the phone, read in Messages for Web, would settle whether it should hide
  the message.
