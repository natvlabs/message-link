package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.model.Chat
import java.time.Instant

/**
 * The conversations a person picks from by name, in the share sheet and New chat: those the inbox's own search finds by what is typed
 * (SearchText.Matcher.names), and any with it somewhere in the title. A name finds archived conversations too, after every active one; with nothing typed
 * they stay out. A conversation both archived and spam is never offered. Nor is a Hermes thread: nothing shared or forwarded reaches Hermes, so a share
 * never hands what came from elsewhere to an assistant.
 */
object ConversationTargets {
    /** Where a share or a forward can go, newest first: never a conversation that takes no message. */
    fun toShare(chats: List<Chat>, typed: String): List<Chat> =
        offered(chats.filter { chat -> chat.members.any { it.blocked == null } }, typed, compareByDescending { it.lastActivity ?: Instant.MAX })

    /** What New chat opens, by title; [besides] are the ids it already shows among Frequent. */
    fun toOpen(chats: List<Chat>, typed: String, besides: Set<String> = emptySet()): List<Chat> =
        offered(chats.filter { it.id !in besides }, typed, compareBy { it.title })

    /** The line under a conversation's name that tells it from another of the same name: "Messenger", "Google Messages · Instagram · Archived". */
    fun detail(chat: Chat): String = (chat.services.map { it.title } + listOfNotNull("Archived".takeIf { chat.archived })).joinToString(" · ")

    private fun offered(chats: List<Chat>, typed: String, order: Comparator<Chat>): List<Chat> {
        val words = typed.trim()
        val named = words.isNotEmpty()
        val matcher = SearchText.Matcher(words)
        return chats.filter { !it.hermes && (!it.archived || named && !it.spam) && (!named || it.title.contains(words, ignoreCase = true) || matcher.names(it)) }
            .sortedWith(compareBy<Chat> { it.archived }.then(order))
    }
}
