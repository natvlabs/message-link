package com.natvlabs.messagelink.ui.conversation

import androidx.compose.ui.graphics.Color
import androidx.compose.ui.text.AnnotatedString
import androidx.compose.ui.text.LinkAnnotation
import com.natvlabs.messagelink.live.messageOf
import com.natvlabs.messagelink.live.only
import com.natvlabs.messagelink.model.Body
import com.natvlabs.messagelink.protocol.ChatMessage
import java.io.File
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.boolean
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

/** The phone's side of tests/MessageLink.ContractTests/Fixtures/link-words-cases.json, which the harness's LinkWordsChecks holds the PC to. */
class LinkWordsTest {
    private val fixture = Json.parseToJsonElement(File("../../tests/MessageLink.ContractTests/Fixtures/link-words-cases.json").readText()).jsonObject
        .only("about links lines junk endings drawn")
    private fun rows(name: String, keys: String) = fixture.getValue(name).jsonArray.map { it.jsonObject.only(keys) }
    private fun JsonObject.text(key: String) = getValue(key).jsonPrimitive.content

    private fun drawn(words: String, target: String) = (HermesMarkdown.blocksOf("[$words]($target)", Color.Black).single() as MarkdownBlock.Words).text
    private fun AnnotatedString.links() = getLinkAnnotations(0, length).map { substring(it.start, it.end) to (it.item as LinkAnnotation.Url).url }

    @Test fun aLinksWordsNeverNameAnotherSite() {
        val links = rows("links", "case words target opens")
        assertTrue(links.size > 40)
        for (item in links) {
            val case = item.text("case")
            val words = item.text("words").replace("**", "")
            val text = drawn(item.text("words"), item.text("target"))
            assertEquals(case, words, text.text)
            // An address in words that are no link to the target may still be a link to itself.
            val whole = words to item.text("target")
            if (item.getValue("opens").jsonPrimitive.boolean) assertEquals(case, listOf(whole), text.links())
            else assertTrue(case, text.links().none { it.second == item.text("target") })
        }
        for (ending in fixture.getValue("endings").jsonArray.map { it.jsonPrimitive.content })
            assertEquals(ending, 1, drawn("see notes.$ending", "https://shop.example/").links().size)
    }

    // The words of touching links read as one name, so they are judged as one: the line, not each link, is what the reader sees.
    @Test fun touchingWordsAreJudgedTogether() {
        for (item in rows("lines", "case text links")) {
            val expected = item.getValue("links").jsonArray.map { link -> link.jsonArray.map { it.jsonPrimitive.content }.let { it[0] to it[1] } }
            val text = (HermesMarkdown.blocksOf(item.text("text"), Color.Black).single() as MarkdownBlock.Words).text
            assertEquals(item.text("case"), expected, text.links())
        }
    }

    // Nothing around a case breaks reading it: a message that throws as it is drawn takes its whole conversation with it.
    @Test fun nothingAroundTheWordsBreaksReadingThem() {
        val junk = fixture.getValue("junk").jsonArray.map { it.jsonPrimitive.content } + listOf("\uD800", "\uDC00")
        val cases = rows("links", "case words target opens").map { Triple(it.text("case"), it.text("words"), it.text("target")) } +
            rows("lines", "case text links").map { Triple(it.text("case"), it.text("text"), "https://shop.example/") } +
            rows("drawn", "case text shown").map { Triple(it.text("case"), it.text("text"), "https://shop.example/") }
        for ((case, words, target) in cases) for (around in junk)
            for (text in listOf("$around$words$around", "[$around$words$around]($target)", "$around[$words]($target)$around", "[$words]($target$around)"))
                try { HermesMarkdown.blocksOf(text, Color.Black); com.natvlabs.messagelink.model.SharedLinks.inText(text) }
                catch (e: Exception) { throw AssertionError("$case around $around", e) }
    }

    // However many brackets are left out after an address, or pieces go on from it, a line is drawn without a wait.
    @Test fun aLongLineIsJudgedWithoutAWait() {
        for ((text, count) in listOf("https://one.example/" + ")".repeat(60_000) + "[docs](https://two.example/)" to 2,
            "https://one.example/" + "(".repeat(20_000) + "**)**x".repeat(6000) + "[docs](https://two.example/)" to 1,
            // Far past what a reply holds, so that counting the address again at each piece can't pass.
            "https://one.example/" + "(".repeat(200_000) + "`)`x".repeat(60_000) + "[docs](https://two.example/)" to 1)) {
            val from = System.nanoTime()
            assertEquals(count, (HermesMarkdown.blocksOf(text, Color.Black).single() as MarkdownBlock.Words).text.links().size)
            val took = (System.nanoTime() - from) / 1_000_000
            assertTrue("$took ms", took < 2000)
        }
    }

    // The JVM gives up on a long host by itself and a phone may not, so this holds only that it is no link.
    @Test fun aHostAsLongAsAMessageIsNoLink() {
        val letters = (0x4E00 until 0x4E00 + 20_000).joinToString("") { it.toChar().toString() }
        assertEquals(emptyList<Any>(), com.natvlabs.messagelink.model.SharedLinks.inText("https://$letters"))
        assertEquals(emptyList<Any>(), drawn("docs", "https://$letters/").links())
    }

    // Each one that is no character, and each half of one standing alone, which a message can still carry.
    @Test fun whatIsNoCharacterBreaksNothing() {
        val nothings = ((0xFDD0..0xFDEF) + (0..16).flatMap { listOf(it shl 16 or 0xFFFE, it shl 16 or 0xFFFF) }).map { String(Character.toChars(it)) } + (0xD800..0xDFFF).map { it.toChar().toString() }
        for (nothing in nothings) for (text in listOf("$nothing[bank](https://one.example/)$nothing[.example](https://one.example/)",
            "[a$nothing.example$nothing](https://one.example/$nothing)", "https://one.example/$nothing,$nothing"))
            try { HermesMarkdown.blocksOf(text, Color.Black); com.natvlabs.messagelink.model.SharedLinks.inText(text) }
            catch (e: Exception) { throw AssertionError(nothing.map { it.code.toString(16) }.toString(), e) }
    }

    // Edit and Forward send a message's words again, so they take its own, direction characters and all; the bubble and a copy go without them.
    @Test fun whatIsSentAgainIsTheMessagesOwnWords() {
        val own = "a\u2067b\u2069 \u202Bc\u202C\n"
        fun drawn(message: ChatMessage) = messageOf(message, null)!!
        val plain = ChatMessage(id = "m", chatId = "messenger:1", senderId = "a", timestamp = java.time.Instant.EPOCH, text = own, type = "text", isOutgoing = true)
        assertEquals("ab c\n", wordsOf(drawn(plain)))
        assertEquals(own, ownWordsOf(drawn(plain)))
        val photo = com.natvlabs.messagelink.protocol.MessageAttachment(type = "img", id = "p", caption = "x\u2067y\u2069")
        assertEquals("its caption, where that is what it shows", "x\u2067y\u2069", ownWordsOf(drawn(plain.copy(attachments = listOf(photo)))))
        assertEquals("none of its own", null, ownWordsOf(drawn(plain.copy(text = null, attachments = listOf(photo.copy(caption = null))))))
        assertEquals("a deleted message's are gone", wordsOf(drawn(plain.copy(isDeleted = true))), ownWordsOf(drawn(plain.copy(isDeleted = true))))
        val chat = com.natvlabs.messagelink.model.Chat(id = "messenger:1", title = "Sam", people = emptyList(), members = emptyList(), messages = listOf(drawn(plain)))
        assertEquals("ab c\n", pickedAllow(chat, setOf("m"), emptyMap()).words)
        assertEquals(own, pickedAllow(chat, setOf("m"), emptyMap()).ownWords)
    }

    @Test fun aBodyDrawsNoOverrides() {
        val rows = rows("drawn", "case text shown")
        assertTrue(rows.size > 6)
        for (item in rows) for (chat in listOf("google-direct:1", "messenger:1", "gvoice:1", "instagram:1")) {
            val message = ChatMessage(id = "m", chatId = chat, senderId = "a", timestamp = java.time.Instant.EPOCH, text = item.text("text"), type = "text", isOutgoing = false)
            assertEquals(item.text("case") + " " + chat, item.text("shown"), (messageOf(message, null)!!.body as Body.Text).text)
        }
    }

    // The parser decodes entities, which the PC's Hermes reader shows as typed.
    @Test fun anEntityMakesNoOverride() =
        assertEquals("Invoicefdp.exe", (HermesMarkdown.blocksOf("Invoice&#x202E;fdp.exe", Color.Black).single() as MarkdownBlock.Words).text.text)

    @Test fun aLinkWithNoWordsShowsItsAddress() =
        assertEquals(listOf("https://shop.example/" to "https://shop.example/"), drawn("", "https://shop.example/").links())
}
