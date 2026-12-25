package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.model.Body
import com.natvlabs.messagelink.model.Chat
import com.natvlabs.messagelink.model.Message
import com.natvlabs.messagelink.model.NotSent
import com.natvlabs.messagelink.model.Person
import com.natvlabs.messagelink.model.Service
import com.natvlabs.messagelink.protocol.ChatMessage
import com.natvlabs.messagelink.protocol.ChatParticipant
import com.natvlabs.messagelink.protocol.ChatSummary
import com.natvlabs.messagelink.protocol.MessageAttachment
import com.natvlabs.messagelink.protocol.WireJson
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.boolean
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.File
import java.time.Instant
import java.time.LocalDateTime

/**
 * What a row's second line says and which time it shows, held to the PC's table of cases (tests/MessageLink.ContractTests/Fixtures/row-summary-cases.json,
 * which the harness's RowSummaryChecks holds the PC's RowSummary to).
 */
class RowSummaryTest {
    @Test
    fun theTableOfCasesGivesThePcsLine() {
        // Gradle runs unit tests from the app module's folder.
        val file = File("../../tests/MessageLink.ContractTests/Fixtures/row-summary-cases.json")
        val cases = Json.parseToJsonElement(file.readText()).jsonObject.getValue("cases").jsonArray.map { it.jsonObject }
        assertTrue("the table is there", cases.size >= 45)
        for (case in cases) {
            val name = case.getValue("name").jsonPrimitive.content
            val group = case.flag("group")
            val self = case["self"]?.jsonPrimitive?.content
            val members = case["members"]?.jsonArray?.map { it.jsonPrimitive.content }.orEmpty()
            // A row's people leave out this account's own, as peopleOf does; its member names keep it, as memberNamesOf does.
            val people = members.filter { it != self }.mapIndexed { i, it -> Person("p$i", it, 0) }
            val messages = case.getValue("messages").jsonArray.flatMap { messagesOf(it.jsonObject, group, members) }
            val typing = case["typing"]?.jsonArray?.mapIndexed { i, it -> Person("typing$i", it.jsonPrimitive.content, 0) }.orEmpty()
            val chat = Chat("google-direct:case", "Sample", people, emptyList(), group = group, messages = messages, memberNames = members,
                typing = typing, draft = case["draft"]?.jsonPrimitive?.content, lastActivity = case.time("lastActivity"))
            val line = RowSummary.of(chat)
            val expect = case.getValue("expect").jsonObject
            assertEquals(name, expect.getValue("kind").jsonPrimitive.content, line.kind.name.lowercase())
            assertEquals(name, expect.getValue("words").jsonPrimitive.content, line.words)
            assertEquals(name, expect.time("time"), line.time)
        }
    }

    @Test
    fun aWholeMessageIsReadForAReactionQuickly() {
        val file = File("../../tests/MessageLink.ContractTests/Fixtures/row-summary-cases.json")
        val wordings = Json.parseToJsonElement(file.readText()).jsonObject.getValue("wordings").jsonArray.map { it.jsonObject }
        assertTrue("the wordings are there", wordings.size >= 10)
        wordings.forEachIndexed { index, wording ->
            fun spaced(part: String) = wording.getValue(part).jsonPrimitive.content.replace("{spaces}", " ".repeat(4000))
            val message = Message("m", outgoing = false, sender = null, service = Service.GoogleMessages, route = null, body = Body.Text(spaced("text")), at = Instant.EPOCH)
            val started = System.nanoTime()
            assertEquals("wording $index", spaced("words"), RowSummary.words(message, group = false, members = emptyList()))
            assertTrue("wording $index took too long", System.nanoTime() - started < 1_000_000_000)
        }
    }

    @Test
    fun aRowsMemberNamesKeepThisAccountsOwn() {
        val group = ChatSummary(id = "google-direct:group", title = "Group", type = "group", participants = listOf(
            ChatParticipant("me", "Alex Moore", isSelf = true), ChatParticipant("c", "Alex Chen")))
        assertEquals(listOf("Alex Moore", "Alex Chen"), memberNamesOf(group))
        assertEquals(listOf("Alex Chen"), peopleOf(group).map { it.name })
    }

    @Test
    fun aHermesPromptKeptForLaterShowsWithoutItsMarkdownInScheduled() {
        val prompt = Message("p", outgoing = true, sender = null, service = Service.Hermes, route = null, body = Body.Text("**check** the build"),
            at = Instant.parse("2026-12-01T10:00:00Z"), scheduledFor = LocalDateTime.of(2026, 12, 2, 9, 0))
        val chat = Chat("hermes:default", "Hermes", emptyList(), emptyList(), messages = listOf(prompt))
        val words = RowSummary.of(chat, com.natvlabs.messagelink.model.InboxView.Scheduled).words
        assertTrue(words, words.endsWith(": check the build"))
    }

    private fun JsonObject.flag(name: String) = this[name]?.jsonPrimitive?.boolean ?: false

    private fun JsonObject.time(name: String) = this[name]?.takeUnless { it is JsonNull }?.jsonPrimitive?.content?.let(Instant::parse)

    // Each as the thread draws it from the server's record, one with several files as the messages it is drawn as.
    private fun messagesOf(row: JsonObject, group: Boolean, members: List<String>): List<Message> {
        val id = row.getValue("id").jsonPrimitive.content
        val sender = row["sender"]?.jsonPrimitive?.content
        val chatId = if (row.flag("hermes")) "hermes:case" else "google-direct:case"
        val chat = ChatSummary(id = chatId, title = "Sample", type = if (group) "group" else "single", participants = members.mapIndexed { i, it -> ChatParticipant("p$i", it) })
        val message = ChatMessage(id = id, chatId = chatId, senderId = if (sender.isNullOrBlank()) "" else "sender:$id", senderName = sender,
            timestamp = Instant.parse(row.getValue("at").jsonPrimitive.content), text = row["text"]?.jsonPrimitive?.content, type = "text", isOutgoing = row.flag("outgoing"),
            attachments = row["attachments"]?.jsonArray?.map { WireJson.decodeFromJsonElement(MessageAttachment.serializer(), it) }.orEmpty())
        return albumOf(message, messageOf(message, chat)!!).map {
            it.copy(notSent = if (row.flag("notSent")) NotSent(null, canRetry = true, canEdit = true, sendId = "send:$id") else null,
                scheduledFor = if (row.flag("scheduled")) LocalDateTime.of(2026, 12, 2, 9, 0) else null)
        }
    }
}
