package com.natvlabs.messagelink

import com.natvlabs.messagelink.live.albumOf
import com.natvlabs.messagelink.live.messageOf
import com.natvlabs.messagelink.protocol.ChatMessage
import com.natvlabs.messagelink.protocol.MessageAttachment
import com.natvlabs.messagelink.ui.conversation.deleteQuestion
import com.natvlabs.messagelink.ui.conversation.pickedAfter
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Test
import java.time.Instant

/** A batch of deletes (InboxStore.deleteMessages): asked one after another, and none asked once the inbox it was for has gone. */
class DeleteInTurnTest {
    @Test fun eachIsAskedAndTheRefusedAreCounted() = runBlocking {
        val asked = mutableListOf<String>()
        val tally = deleteInTurn(listOf("a", "b", "c"), still = { true }) { id -> asked += id; id != "b" }
        assertEquals(listOf("a", "b", "c"), asked)
        assertEquals(DeleteTally(failed = 1, notTried = 0), tally)
    }

    private fun rows(id: String, vararg types: String): List<com.natvlabs.messagelink.model.Message> {
        val message = ChatMessage(id = id, chatId = "messenger:sam", timestamp = Instant.parse("2026-11-26T12:00:00Z"), text = null, isOutgoing = true,
            attachments = types.mapIndexed { i, type -> MessageAttachment(name = "$i", type = type, id = "$id-$i", mimeType = if (type == "video") "video/mp4" else "image/jpeg") })
        return albumOf(message, messageOf(message, null)!!)
    }

    // One message of five photos is drawn as five tiles: whichever is tapped, that one message is picked, asked for once, and the question says the rest go too.
    @Test fun photosPickedFromOneMessageAreThatMessageOnce() = runBlocking {
        val album = rows("album", "img", "img", "img", "img", "img")
        val alone = rows("alone", "img")
        assertEquals(5, album.map { it.id }.distinct().size)
        assertEquals("the first tile", setOf("album"), pickedAfter(emptySet(), album[0]))
        assertEquals("the third tile, the same one message", setOf("album"), pickedAfter(emptySet(), album[2]))
        assertEquals("every tile is checked by then, so a tap on another takes the message off again", null, pickedAfter(setOf("album"), album[2]))
        assertEquals("and leaves the other messages picked", setOf("alone"), pickedAfter(setOf("album", "alone"), album[4]))
        val picked = pickedAfter(pickedAfter(emptySet(), album[2])!!, alone[0])!!.toList()
        val asked = mutableListOf<String>()
        assertEquals(DeleteTally(failed = 0, notTried = 0), deleteInTurn(picked, still = { true }) { id -> asked.add(id) })
        assertEquals(listOf("album", "alone"), asked)
        val thread = album + alone
        assertEquals("Delete 2 messages?" to "They go from this conversation on your devices, with every photo in them. The others still have them.", deleteQuestion(thread, picked, false))
        assertEquals("Delete this message?" to "The whole message goes from this conversation on your devices, with its 5 photos. The others still have it.",
            deleteQuestion(thread, listOf("album"), false))
        assertEquals("Delete for everyone?" to "The whole message is taken back for everyone in the conversation, with its 5 photos.", deleteQuestion(thread, listOf("album"), true))
        assertEquals("Delete this message?" to "It goes from this conversation on your devices. The others still have it.", deleteQuestion(thread, listOf("alone"), false))
        assertEquals("The whole message is taken back for everyone in the conversation, with its 2 photos and videos.", deleteQuestion(rows("mixed", "img", "video"), listOf("mixed"), true).second)
    }

    // The server forgotten after the first: the rest are not asked (the sample's path would have said each was deleted), and are counted apart.
    @Test fun theRestStopWhenTheInboxGoes() = runBlocking {
        var joined = true
        val asked = mutableListOf<String>()
        val tally = deleteInTurn(listOf("a", "b", "c"), still = { joined }) { id -> asked += id; joined = false; true }
        assertEquals(listOf("a"), asked)
        assertEquals(DeleteTally(failed = 0, notTried = 2), tally)
    }
}
