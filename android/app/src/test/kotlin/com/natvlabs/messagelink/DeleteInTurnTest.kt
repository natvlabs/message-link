package com.natvlabs.messagelink

import com.natvlabs.messagelink.live.LiveInbox.Deleted
import com.natvlabs.messagelink.live.albumOf
import com.natvlabs.messagelink.live.messageOf
import com.natvlabs.messagelink.protocol.ChatMessage
import com.natvlabs.messagelink.protocol.MessageAttachment
import com.natvlabs.messagelink.ui.conversation.deleteQuestion
import com.natvlabs.messagelink.ui.conversation.pickedAfter
import com.natvlabs.messagelink.ui.conversation.askedAs
import com.natvlabs.messagelink.ui.conversation.picksNow
import com.natvlabs.messagelink.ui.conversation.picksToAsk
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Test
import java.time.Instant

/** A batch of deletes (InboxStore.deleteMessages): asked one after another, and none asked once the inbox it was for has gone. */
class DeleteInTurnTest {
    @Test fun eachIsAskedAndTheRefusedAreCounted() = runBlocking {
        val asked = mutableListOf<String>()
        val tally = deleteInTurn(listOf("a", "b", "c"), still = { true }) { id -> asked += id; if (id == "b") Deleted.Refused else Deleted.Done }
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
        assertEquals(DeleteTally(failed = 0, notTried = 0), deleteInTurn(picked, still = { true }) { id -> asked += id; Deleted.Done })
        assertEquals(listOf("album", "alone"), asked)
        val thread = album + alone
        assertEquals("Delete 2 messages?" to "They go from this conversation on your devices, with every photo in them. The others still have them.", deleteQuestion(thread, picked, false))
        assertEquals("Delete this message?" to "The whole message goes from this conversation on your devices, with its 5 photos. The others still have it.",
            deleteQuestion(thread, listOf("album"), false))
        assertEquals("Delete for everyone?" to "The whole message is taken back for everyone in the conversation, with its 5 photos.", deleteQuestion(thread, listOf("album"), true))
        assertEquals("Delete this message?" to "It goes from this conversation on your devices. The others still have it.", deleteQuestion(thread, listOf("alone"), false))
        assertEquals("The whole message is taken back for everyone in the conversation, with its 2 photos and videos.", deleteQuestion(rows("mixed", "img", "video"), listOf("mixed"), true).second)
    }

    // A message that holds other things than photos goes whole too, and says how much goes with it.
    @Test fun aMessageOfSeveralKindsSaysHowManyGoWithIt() {
        val papers = rows("papers", "img", "file", "audio")
        assertEquals(setOf("papers"), pickedAfter(emptySet(), papers[1]))
        assertEquals("The whole message goes from this conversation on your devices, with its 3 attachments. The others still have it.", deleteQuestion(papers, listOf("papers"), false).second)
        assertEquals("They're taken back for everyone in the conversation, with every attachment in them.",
            deleteQuestion(papers + rows("album", "img", "img"), listOf("papers", "album"), true).second)
    }

    // While a set is being sent each photo stands alone, as the service may keep each as a message of its own. Once it is one message, a photo picked
    // meanwhile is that message, checked on every photo of it.
    @Test fun aPhotoPickedWhileItsSetIsSentIsTheMessageItBecomes() {
        val going = ChatMessage(id = "local:1", chatId = "messenger:sam", timestamp = Instant.parse("2026-11-26T12:00:00Z"), isOutgoing = true,
            attachments = listOf("a", "b", "c").map { MessageAttachment(type = "img", id = it) })
        val sending = albumOf(going, messageOf(going, null)!!, sending = true)
        val sent = albumOf(going.copy(id = "real"), messageOf(going.copy(id = "real"), null, displayId = "local:1")!!)
        assertEquals("the same tiles, so the set keeps its place", sending.map { it.id }, sent.map { it.id })
        val alone = rows("alone", "img")
        val picked = pickedAfter(pickedAfter(emptySet(), sending[1])!!, sending[2])!! + "alone"
        assertEquals("still being sent, each is itself", picked, picksNow(picked, sending + alone))
        assertEquals("one message now, picked once", setOf("local:1", "alone"), picksNow(picked, sent + alone))
        assertEquals("gone meanwhile", setOf("alone"), picksNow(picked, alone))
        assertEquals("none left ends picking", null, picksNow(picked, emptyList()))
        // What it offers is asked once while it is only the phone's, which the server cannot answer, and once more when it is the service's: then Delete shows.
        val asked = HashMap<String, String>()
        fun ask(ids: Set<String>, messages: List<com.natvlabs.messagelink.model.Message>) =
            picksToAsk(ids, messages, asked).onEach { asked[it.wholeId] = askedAs(it) }.map { it.id }
        assertEquals(listOf(sending[1].id, sending[2].id, "alone"), ask(picked, sending + alone))
        assertEquals("not again for each change to the thread", emptyList<String>(), ask(picked, sending + alone))
        assertEquals(listOf("local:1"), ask(picksNow(picked, sent + alone)!!, sent + alone))
        assertEquals(emptyList<String>(), ask(picksNow(picked, sent + alone)!!, sent + alone))
        // The first tile's id is the message's all along.
        asked.clear()
        assertEquals(listOf("local:1"), ask(setOf("local:1"), sending))
        assertEquals(listOf("local:1"), ask(picksNow(setOf("local:1"), sent)!!, sent))
    }

    // The server forgotten after the first: the rest are not asked (the sample's path would have said each was deleted), and are counted apart.
    @Test fun theRestStopWhenTheInboxGoes() = runBlocking {
        var joined = true
        val asked = mutableListOf<String>()
        val tally = deleteInTurn(listOf("a", "b", "c"), still = { joined }) { id -> asked += id; joined = false; Deleted.Done }
        assertEquals(listOf("a"), asked)
        assertEquals(DeleteTally(failed = 0, notTried = 2, gone = true), tally)
    }

    // One refused for want of a connection ends it, though one may be back by then (the app frozen meanwhile): the rest are not deleted late.
    @Test fun theRestStopAtOneThereWasNoConnectionFor() = runBlocking {
        val asked = mutableListOf<String>()
        val tally = deleteInTurn(listOf("a", "b", "c", "d"), still = { true }) { id -> asked += id; if (id == "b") Deleted.Offline else Deleted.Done }
        assertEquals(listOf("a", "b"), asked)
        assertEquals(DeleteTally(failed = 1, notTried = 2), tally)
        assertEquals(3, tally.notDeleted)
    }

    // One whose answer was lost may have gone, so it is not counted as one that did not.
    @Test fun oneThatMayHaveGoneIsNotCountedAsLeft() = runBlocking {
        val tally = deleteInTurn(listOf("a", "b", "c"), still = { true }) { id -> if (id == "b") Deleted.Unknown else Deleted.Refused }
        assertEquals(DeleteTally(failed = 2, notTried = 0), tally)
    }
}
