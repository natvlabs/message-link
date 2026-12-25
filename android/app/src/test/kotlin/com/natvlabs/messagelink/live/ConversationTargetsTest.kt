package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.model.Chat
import com.natvlabs.messagelink.model.Member
import com.natvlabs.messagelink.model.Person
import com.natvlabs.messagelink.model.Service
import org.junit.Assert.assertEquals
import org.junit.Test
import java.time.Instant

/** Which conversations the share sheet and New chat offer by name, in what order, and how two of one name are told apart. */
class ConversationTargetsTest {
    private val active = chat("active", "Sam Reed", at = 10)
    private val newer = chat("newer", "Samantha Reed", at = 20)
    private val archived = chat("archived", "Sam Reed", at = 30, archived = true)
    private val older = chat("older", "Sam Archer", at = 5, archived = true)
    private val other = chat("other", "Kim Reed", at = 40)
    private val all = listOf(archived, active, older, other, newer)

    @Test
    fun aNameFindsArchivedConversationsAfterEveryActiveOne() {
        // Archived ones are the share sheet's newest and New chat's first by title here, and still come last.
        assertEquals(listOf("newer", "active", "archived", "older"), ConversationTargets.toShare(all, " sam ").map { it.id })
        assertEquals(listOf("active", "newer", "older", "archived"), ConversationTargets.toOpen(all, " sam ").map { it.id })
    }

    /** As the inbox's own search finds them: accents and word order aside, by a number or a member's name, and still by any part of the title. */
    @Test
    fun whatTheInboxSearchFindsIsOfferedHereToo() {
        val jose = chat("jose", "José Reed", at = 50)
        val numbered = chat("numbered", "Alex Lane", at = 60).copy(searchPhones = listOf("+1 (202) 555-0147"))
        val group = chat("group", "Weekend", at = 70).copy(group = true, people = listOf(Person("p1", "Priya Sample", 0)), searchNames = listOf("Priya Sample"))
        val rows = all + listOf(jose, numbered, group)
        for ((typed, id) in listOf("jose" to "jose", "reed jose" to "jose", "555-0147" to "numbered", "2025550147" to "numbered", "priya" to "group", "eeken" to "group")) {
            assertEquals(typed, listOf(id), ConversationTargets.toShare(rows, typed).map { it.id })
            assertEquals(typed, listOf(id), ConversationTargets.toOpen(rows, typed).map { it.id })
        }
        assertEquals(listOf("active", "archived"), ConversationTargets.toOpen(rows, "reed sam").map { it.id }.filter { it != "newer" })
        assertEquals(emptyList<Chat>(), ConversationTargets.toOpen(rows, "reed jane"))
    }

    @Test
    fun withNothingTypedArchivedConversationsStayOut() {
        for (typed in listOf("", "  ")) {
            assertEquals(listOf("other", "newer", "active"), ConversationTargets.toShare(all, typed).map { it.id })
            assertEquals(listOf("other", "active", "newer"), ConversationTargets.toOpen(all, typed).map { it.id })
        }
    }

    @Test
    fun archivedSpamIsNeverOfferedAndOtherSpamIsAsBefore() {
        val rows = listOf(chat("spam", "Sam Spam", spam = true), chat("archived-spam", "Sam Spam", archived = true, spam = true))
        for (typed in listOf("", "sam")) {
            assertEquals(listOf("spam"), ConversationTargets.toShare(rows, typed).map { it.id })
            assertEquals(listOf("spam"), ConversationTargets.toOpen(rows, typed).map { it.id })
        }
    }

    @Test
    fun hermesIsNeverOfferedArchivedOrNot() {
        val rows = listOf(chat("hermes", "Sam", service = Service.Hermes), chat("hermes-archived", "Sam", service = Service.Hermes, archived = true))
        assertEquals(emptyList<Chat>(), ConversationTargets.toShare(rows, "sam"))
        assertEquals(emptyList<Chat>(), ConversationTargets.toOpen(rows, "sam"))
    }

    @Test
    fun aConversationThatTakesNoMessageIsOpenedButNeverSharedTo() {
        val rows = listOf(chat("blocked", "Sam", blocked = "Sample reason"), chat("blocked-archived", "Sam", archived = true, blocked = "Sample reason"))
        assertEquals(emptyList<Chat>(), ConversationTargets.toShare(rows, "sam"))
        assertEquals(listOf("blocked", "blocked-archived"), ConversationTargets.toOpen(rows, "sam").map { it.id })
    }

    @Test
    fun newChatLeavesOutWhatFrequentAlreadyShows() {
        assertEquals(listOf("other", "newer"), ConversationTargets.toOpen(all, "", besides = setOf("active")).map { it.id })
    }

    @Test
    fun theLineUnderANameTellsTwoOfOneNameApart() {
        assertEquals("Messenger", ConversationTargets.detail(active))
        assertEquals("Messenger · Archived", ConversationTargets.detail(archived))
        assertEquals("Instagram", ConversationTargets.detail(chat("instagram", "Sam Reed", service = Service.Instagram)))
        val merged = archived.copy(members = listOf(Member(Service.GoogleMessages), Member(Service.Instagram), Member(Service.GoogleMessages)))
        assertEquals("Google Messages · Instagram · Archived", ConversationTargets.detail(merged))
    }

    private fun chat(id: String, title: String, at: Long = 0, service: Service = Service.Messenger, archived: Boolean = false, spam: Boolean = false, blocked: String? = null) =
        Chat(id, title, emptyList(), listOf(Member(service, blocked = blocked)), messages = emptyList(), archived = archived, spam = spam,
            lastActivity = Instant.ofEpochSecond(at))
}
