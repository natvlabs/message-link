package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.model.Body
import com.natvlabs.messagelink.model.LinkWords
import com.natvlabs.messagelink.protocol.ChatMessage
import com.natvlabs.messagelink.protocol.ChatSummary
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.File

class NoteLinesTest {
    private val chat = ChatSummary(id = "google-direct:sample", title = "Sample")
    private fun said(text: String?, type: String, callKind: String? = null, deleted: Boolean = false) = messageOf(
        ChatMessage(id = "m", chatId = chat.id, senderId = "a", timestamp = java.time.Instant.EPOCH, text = text, type = type, callKind = callKind, isOutgoing = false, isDeleted = deleted),
        chat,
    )!!

    // Google writes its notes with a little HTML. The server passes on their words; a row it saved before that, or a copy on this phone, is read here, and nothing
    // a person wrote is taken for markup. Held to the PC's table of cases (Fixtures/note-words-cases.json, MessageTextChecks).
    @Test fun aNoteOfGooglesIsReadAsItsWords() {
        val notes = Json.parseToJsonElement(File("../../tests/MessageLink.ContractTests/Fixtures/note-words-cases.json").readText()).jsonObject.getValue("notes").jsonArray.map { it.jsonObject }
        assertTrue("the table is there", notes.size >= 25)
        for (case in notes) {
            fun of(key: String) = case[key]?.jsonPrimitive?.content
            val (name, markup, words) = Triple(of("case"), of("markup")!!, of("words")!!)
            for (came in listOf(markup, of("kept") ?: words)) {
                val note = said(came, "system")
                assertEquals(name, words, (note.body as Body.Text).text)
                assertEquals(name, words, note.ownText)
            }
            val typed = said(markup, "text")
            assertEquals("$name, typed by a person", LinkWords.spoken(markup), (typed.body as Body.Text).text)
            assertEquals("$name, typed by a person", markup, typed.ownText)
            val other = messageOf(ChatMessage(id = "m", chatId = "messenger:sample", timestamp = java.time.Instant.EPOCH, text = markup, type = "system"), null)!!
            assertEquals("$name, a note of another service", LinkWords.spoken(markup), (other.body as Body.Text).text)
        }
    }

    // "RCS chat with …" is from no one: a line, not a bubble. A call keeps its card and a deleted message its bubble.
    @Test fun onlyAServicesWordsAreALine() {
        assertTrue(said("RCS chat with Sample", "system").line)
        assertFalse(said("Hello", "text").line)
        assertFalse(said("Missed call", "system", callKind = "missed").line)
        assertFalse(said("RCS chat with Sample", "system", deleted = true).line)
    }
}
