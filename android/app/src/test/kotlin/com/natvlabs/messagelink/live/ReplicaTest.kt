package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.protocol.SharedChange
import com.natvlabs.messagelink.protocol.SharedPosition
import com.natvlabs.messagelink.protocol.SharedRow
import kotlinx.coroutines.runBlocking
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonPrimitive
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

/** The shared rows' replica taking the feed's commits, without a server. */
class ReplicaTest {
    @Test
    fun aSavedPositionBeforeVoiceLinksRequiresOneFreshSnapshot() = runBlocking {
        val requests = mutableListOf<Boolean>()
        val upgraded = Replica { _, params ->
            requests += (params?.get("since")?.let { it !is kotlinx.serialization.json.JsonNull } == true)
            kotlinx.serialization.json.Json.parseToJsonElement("""{"epoch":"e1","rev":5,"reset":true,"rows":[{"key":"links","rev":4,"value":1}]}""")
        }
        upgraded.seed(emptyMap(), SharedPosition("e1", 5), protocol = 40)
        assertTrue(upgraded.needsSnapshot(41))
        upgraded.sync(41)
        assertEquals(JsonPrimitive(1), upgraded["links"])
        assertFalse(upgraded.needsSnapshot(41))
        upgraded.sync(41)
        assertEquals(listOf(false, true), requests)
    }

    private var asked = 0
    private val replica = Replica { _, _ -> asked++; throw java.io.IOException("no server here") }

    // A commit the replica already holds (a replay overlapping what a sync read) is taken as done: false would make the caller read the whole space again.
    @Test
    fun aCommitAlreadyHeldIsDone() = runBlocking {
        replica.seed(mapOf("a" to JsonPrimitive(1)), SharedPosition("e1", 5))
        assertTrue(replica.apply(SharedChange("e1", 5, listOf(SharedRow("a", 5, JsonPrimitive(9))))))
        assertTrue(replica.apply(SharedChange("e1", 3)))
        assertEquals("a held commit changes nothing", JsonPrimitive(1), replica["a"])
        assertTrue(replica.apply(SharedChange("e1", 6, listOf(SharedRow("a", 6, JsonPrimitive(2))))))
        assertEquals(JsonPrimitive(2), replica["a"])
        assertFalse("a gap is read again", replica.apply(SharedChange("e1", 8)))
        assertFalse("another space is read again", replica.apply(SharedChange("e2", 7)))
        assertEquals("nothing here asks the server", 0, asked)
    }

    // Each change to the rows moves the version on, so a view kept of them (LiveInbox.shared) is made again.
    @Test
    fun theVersionMovesWithTheRows() = runBlocking {
        replica.seed(emptyMap(), SharedPosition("e1", 1))
        val seeded = replica.version
        replica.putLocal("b", JsonPrimitive(true))
        assertTrue(replica.version > seeded)
        val (version, rows) = replica.versioned()
        assertEquals(replica.version, version)
        assertEquals(JsonPrimitive(true), rows["b"])
        replica.apply(SharedChange("e1", 2, listOf(SharedRow("c", 2, JsonPrimitive(3)))))
        assertTrue(replica.version > version)
    }

    // An inbox cache from before protocol 35 holds the server's refused sends as outbox:; they come back as refused:, rev and all, beside the rest unchanged.
    @Test
    fun theInboxCacheTakesTheRefusedName() = runBlocking {
        val digest = "A".repeat(64)
        replica.seed(mapOf("outbox:$digest" to JsonPrimitive(1), "draft:$digest" to JsonPrimitive(2)), SharedPosition("e1", 4), mapOf("outbox:$digest" to 3L, "draft:$digest" to 4L))
        assertEquals(JsonPrimitive(1), replica["refused:$digest"])
        assertEquals(3L, replica.rev("refused:$digest"))
        assertEquals(null, replica["outbox:$digest"])
        assertEquals(JsonPrimitive(2), replica["draft:$digest"])
        assertEquals(4L, replica.rev("draft:$digest"))
    }

    // A key the server does not answer for has no row there now, and each key is asked for once.
    @Test
    fun aFetchedKeyWithNoAnswerHasNoRow() = runBlocking {
        val refused = "refused:${"D".repeat(64)}"
        val draft = "draft:${"D".repeat(64)}"
        val asked = ArrayList<String>()
        val fetching = Replica { _, params ->
            val keys = params!!["keys"]!!.jsonArray.map { it.jsonPrimitive.content }
            asked += keys
            val rows = keys.filter { it == refused }.map { SharedRow(it, 7, JsonPrimitive(1)) }
            com.natvlabs.messagelink.protocol.WireJson.encodeToJsonElement(com.natvlabs.messagelink.protocol.StateGetResult.serializer(), com.natvlabs.messagelink.protocol.StateGetResult(rows))
        }
        val got = fetching.fetch(listOf(refused, draft, refused))
        assertEquals(listOf(refused, draft), asked)
        assertEquals(SharedRow(refused, 7, JsonPrimitive(1)), got.single { it.key == refused })
        assertTrue("a key the server did not answer for has no row", got.single { it.key == draft }.deleted)
        assertEquals(2, got.size)
    }

    // A dismissal made on another device takes the row held here, and its rev is the one a later write names.
    @Test
    fun aDeletedRowGoesAndItsRevStays() = runBlocking {
        val refused = "refused:${"B".repeat(64)}"
        replica.seed(mapOf(refused to JsonPrimitive(1)), SharedPosition("e1", 4), mapOf(refused to 3L))
        assertTrue(replica.apply(SharedChange("e1", 5, listOf(SharedRow(refused, 5, deleted = true)))))
        assertEquals(null, replica[refused])
        assertEquals(5L, replica.rev(refused))
    }
}
