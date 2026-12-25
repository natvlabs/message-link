package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.model.Body
import com.natvlabs.messagelink.model.Message
import com.natvlabs.messagelink.protocol.ChatMessage
import com.natvlabs.messagelink.protocol.NoticeAction
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.File
import java.time.Instant

/** Copy code under a message, held to the PC's table of cases (Fixtures/one-time-code-cases.json, which OneTimeCodeChecks holds OneTimeCode to). */
class OneTimeCodeTest {
    private val table = Json.parseToJsonElement(File("../../tests/MessageLink.ContractTests/Fixtures/one-time-code-cases.json").readText()).jsonObject

    private fun said(text: String?, chatId: String = "google-direct:sample", outgoing: Boolean = false, type: String = "text", replyTo: String? = null, action: NoticeAction? = null) =
        messageOf(ChatMessage(id = "m", chatId = chatId, senderId = "a", timestamp = Instant.EPOCH, text = text, type = type, isOutgoing = outgoing, replyToId = replyTo, action = action), null)!!

    private fun codeOf(message: Message) = (message.body as? Body.Text)?.code

    @Test fun theTableOfCasesGivesThePcsCode() {
        val offered = table.getValue("offered").jsonArray.map { it.jsonObject }
        val passedOver = table.getValue("passedOver").jsonArray.map { if (it is JsonNull) null else it.jsonPrimitive.content }
        assertTrue("the table is there", offered.size >= 21 && passedOver.size >= 26)
        val wrong = offered.mapNotNull { case ->
            val (text, code) = case.getValue("text").jsonPrimitive.content to case.getValue("code").jsonPrimitive.content
            codeOf(said(text)).takeIf { it != code }?.let { "$text: $it" } ?: if (codeOf(said(text)) == null) "$text: none" else null
        } + passedOver.mapNotNull { text -> codeOf(said(text))?.let { "$text: $it" } }
        assertEquals(emptyList<String>(), wrong)
    }

    @Test fun onlyWhatAPersonOrAServiceSentHereHasOne() {
        assertEquals("482913", codeOf(said("Your code is 482913")))
        assertNull("one sent from here", codeOf(said("Your code is 482913", outgoing = true)))
        assertNull("a note about the conversation", codeOf(said("Your code is 482913", type = "system")))
        assertNull("a reply from Hermes, which talks about code", codeOf(said("Your code is 482913", chatId = "hermes:default")))
    }

    // A message with a code is a message like any other: its words, the message it answers and its answer link are drawn as they are without one.
    @Test fun aMessageWithACodeStaysOrdinaryWords() {
        val message = said("Your code is 482913. Details: https://example.com/help", replyTo = "asked", action = NoticeAction("Answer in Messenger", "https://example.com/answer"))
        assertEquals("Your code is 482913. Details: https://example.com/help", (message.body as Body.Text).text)
        assertEquals("asked", message.replyTo)
        assertEquals("Answer in Messenger" to "https://example.com/answer", message.answer)
    }
}
