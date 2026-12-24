package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.protocol.ChatSummary
import com.natvlabs.messagelink.protocol.PushMessage
import com.natvlabs.messagelink.push.Merges
import java.time.Instant

/**
 * The inbox cache's head (InboxCache), read once, answering with the live list's own rules (NameRows, AvatarRows, ListState, the merges): what the
 * surfaces outside the app (notifications, the car, the share sheet, a notification's actions, a background catch-up) ask of the list without the list
 * running. Each asks this rather than reading the head's rows, so none can name, merge or count a conversation differently from the list. A value: read
 * it again for a newer head.
 */
class OfflineInbox(private val head: Remembered) {
    private val view = SharedView(head.shared, head.profile, head.messengerScope)
    private val rows: Map<String, ChatSummary> by lazy { head.chats.associateBy { it.id } }

    /** The kept conversations, in the order the list kept them, with the names given on any device as the list draws them: titles and people's names. */
    val chats: List<ChatSummary> by lazy { head.chats.map(::named) }
    val byId: Map<String, ChatSummary> by lazy { chats.associateBy { it.id } }
    val profile: String? get() = head.profile
    val messengerScope: String? get() = head.messengerScope

    fun chat(id: String): ChatSummary? = byId[id]

    /** [id]'s row with its service's own names: only for finding who a push or a message names, as both carry those. */
    fun served(id: String): ChatSummary? = rows[id]

    private fun named(chat: ChatSummary): ChatSummary = NameRows.named(chat, view)

    /** The name given to [chat] on any device; null when none was, and the service's title stands. */
    fun givenName(chat: ChatSummary): String? = view.name(AvatarRows.idOf(chat))

    /** The name given on any device to [chat]'s member [personId]; null when none was. */
    fun givenName(chat: ChatSummary, personId: String): String? = view.name(AvatarRows.personId(chat.network, personId))

    /** The picture of the photo chosen for [id] (AvatarRows) on any device; null when none was, or it would not read. */
    fun photo(id: String): ByteArray? = (view.avatar(id) as? AvatarRows.Choice.Photo)?.let { view.avatarBytes(it.key) }

    /** Which conversations each merge holds (ConversationNotifications), as the list holds its members. */
    val merges: Merges by lazy { runCatching { Merges.of(merged) }.getOrDefault(Merges.none) }

    /** The merges over the rows the head keeps (MergedConversation): a member it does not keep may still be on the list the phone draws. */
    val merged: List<MergedConversation> by lazy { MergedConversation.all(view, rows, MergedConversation.Rows.Newest) }

    /** The merge naming [chatId] among its members; null when it is in none. */
    fun mergeOf(chatId: String): MergedConversation? = merged.firstOrNull { merge -> merge.merge.members.any { it.id == chatId } }

    /** Unread as the list shows a conversation (ListState.unread), with [readHere]'s marks the caller holds in memory. */
    fun unread(chat: ChatSummary, readHere: Map<String, Instant> = emptyMap()): Int = ListState.unread(chat, view, readHere)

    /** The unread count alone, without a mark as unread (ListState.unreadCount). */
    fun unreadCount(chat: ChatSummary, readHere: Map<String, Instant> = emptyMap()): Int = ListState.unreadCount(chat, view, readHere)

    /** Marked unread on a device (ConversationPreferences). */
    fun markedUnread(chat: ChatSummary): Boolean = ConversationPreferences.markedUnread(chat, view)

    /** Whether [merge] shows as marked unread (MergedConversation.preferences). */
    fun markedUnread(merge: MergedConversation): Boolean = merge.preferences(view, Instant.now()).markedUnread

    /** [merge]'s row (MergedConversation.row), each member read with [readHere]'s marks. */
    fun mergedRow(merge: MergedConversation, readHere: Map<String, Instant> = emptyMap()): MergedRow =
        merge.row(view, Instant.now()) { ListState.shown(it, view, readHere) }

    /**
     * What Remind me later is set for at [now], as the list shows it: a merge's own under its name, never a member's. The head keeps only the newest
     * conversations: one it doesn't keep is known by the reminder [held] for it, and gets the time its row has now.
     */
    fun reminders(now: Instant, held: List<KeptReminder> = emptyList()): List<KeptReminder> {
        val folded = merged.flatMapTo(HashSet()) { it.ids }
        val merges = merged.mapNotNull { merge ->
            merge.preferences(view, now).snoozedUntil?.let { KeptReminder(merge.id, if (merge.merge.voiceCalls != null) named(merge.members.first()).title else merge.merge.title, it) }
        }
        val alone = chats.filter { it.id !in folded }.mapNotNull { chat -> ConversationPreferences.of(chat, view, now).snoozedUntil?.let { KeptReminder(chat.id, chat.title, it) } }
        val older = held.filter { it.chatId !in rows && it.chatId !in folded && merged.none { merge -> merge.id == it.chatId } }
            .mapNotNull { kept -> view.snooze(kept.chatId)?.takeIf { it.isAfter(now) }?.let { kept.copy(at = it) } }
        return merges + alone + older
    }

    /** Archived as the list shows a conversation (ConversationPreferences). */
    fun archived(chat: ChatSummary): Boolean = ConversationPreferences.archived(chat, view)

    /** Whether reading [word]'s conversations is kept from the service; with no profile known, kept, the safe answer (SharedView.readsPrivately). */
    fun readsPrivately(word: String): Boolean = !view.known || view.readsPrivately(word)

    companion object {
        /** The head [cache] keeps; null when there is none or it would not open. */
        fun of(cache: InboxMemory): OfflineInbox? = cache.readHead()?.let(::OfflineInbox)

        /** The head the phone keeps for the server it is joined to; null when it is joined to none, or the head would not open. */
        fun read(context: android.content.Context): OfflineInbox? = runCatching {
            ServerStore(context).read()?.let { of(InboxCache(context, it)) }
        }.getOrNull()
    }
}

/** What a push's notification calls its conversation and the person who wrote or reacted. */
internal class Called(val title: String, val sender: String)

/**
 * [push]'s names as the list shows them: one given on any device in place of the service's, which the push carries. As pushed for a conversation the phone
 * keeps no row of, and for a group's writer when two members go by that name, as the push doesn't say which wrote.
 */
internal fun OfflineInbox?.called(push: PushMessage): Called {
    val title = push.title ?: push.sender ?: "Message Link"
    val sender = push.sender ?: title
    val chat = this?.served(push.chatId) ?: return Called(title, sender)
    val given = givenName(chat)
    val writer = if (!push.group) given else chat.participants.filter { it.isSelf != true && it.displayName == sender }.singleOrNull()?.let { givenName(chat, it.id) }
    return Called(given ?: title, writer ?: sender)
}
