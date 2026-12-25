package com.natvlabs.messagelink.ui.conversation

import com.natvlabs.messagelink.model.Body
import com.natvlabs.messagelink.model.Chat
import com.natvlabs.messagelink.model.Message
import com.natvlabs.messagelink.model.Service
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import java.time.Instant

/** Words shortened to fit an answer are shown and copied, never edited or forwarded: only the beginning of the message is in them. */
class ShortenedWordsTest {
    private val cut = "The beginning\n\n[The rest of this message is too long to show.]"

    private fun message(id: String, words: String) = Message(id, true, null, Service.Messenger, null, Body.Text(words), Instant.EPOCH)

    @Test fun knowsShortenedWordsByTheirEnd() {
        assertTrue(isShortened(cut))
        assertFalse(isShortened("The beginning"))
        assertFalse(isShortened("[The rest of this message is too long to show.] was at the end"))
    }

    @Test fun forwardsPickedMessagesOnlyWhole() {
        val chat = Chat("messenger:1", "Sample", emptyList(), emptyList(), messages = listOf(message("a", "Whole"), message("b", cut), message("c", "Whole too")))
        assertTrue(pickedAllow(chat, setOf("a", "c"), emptyMap()).forward)
        // Its line is in the middle of what several messages are joined to.
        val both = pickedAllow(chat, setOf("a", "b", "c"), emptyMap())
        assertFalse(both.forward)
        assertEquals("Whole\n$cut\nWhole too", both.words)
    }

    // A photo's own words are picked with its message, whichever part of it they are on.
    @Test fun copiesTheWordsOfEveryPart() {
        val part = message("a-1", "The boats").copy(partOf = "a", body = Body.Photo(0, "The boats"))
        val chat = Chat("messenger:1", "Sample", emptyList(), emptyList(), messages = listOf(message("a", "The pier"), part))
        assertEquals("The pier\nThe boats", pickedAllow(chat, setOf("a"), emptyMap()).words)
    }

    // What is sent again is the message's own words, so those are judged, direction characters and all.
    @Test fun judgesTheWordsThatAreSentAgain() {
        val own = message("a", "ab\n\n[The rest of this message is too long to show.]").copy(ownText = "a\u2067b\u2069\n\n[The rest of this message is too long to show.]")
        assertTrue(isShortened(ownWordsOf(own)!!))
        assertFalse(pickedAllow(Chat("messenger:1", "Sample", emptyList(), emptyList(), messages = listOf(own)), setOf("a"), emptyMap()).forward)
    }
}
