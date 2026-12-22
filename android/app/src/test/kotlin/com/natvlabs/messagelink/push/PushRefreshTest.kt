package com.natvlabs.messagelink.push

import com.natvlabs.messagelink.live.ReadHereEdits
import com.natvlabs.messagelink.live.Remembered
import com.natvlabs.messagelink.live.SharedView
import com.natvlabs.messagelink.protocol.*
import kotlinx.coroutines.runBlocking
import kotlinx.serialization.SerializationStrategy
import kotlinx.serialization.json.*
import org.junit.Assert.*
import org.junit.Test
import java.time.Instant
import java.util.Collections

/** A push's catch-up over a server that answers by script, for what the sample server never does: refuse its shared rows. */
class PushRefreshTest {
    private val mark = Instant.parse("2026-12-22T10:00:00Z")
    private val at = SharedPosition("space", 4)
    private val row = ChatSummary(id = "messenger:1", network = "Messenger", title = "Invented", lastActivity = mark, unreadCount = 1)
    private val kept = Remembered(chats = listOf(row), position = at, profile = "me", feed = FeedPosition("run", 7), listRevision = "r1")

    // The server's shared rows, given in two pages; the second is refused while [refusing].
    private inner class Server(private val resumes: Boolean, @Volatile var refusing: Boolean) {
        val asked: MutableList<String> = Collections.synchronizedList(mutableListOf())
        private lateinit var deliver: (String) -> Unit

        suspend fun connect() = Connection.inProcess("check") { deliver, _ ->
            this.deliver = deliver
            object : InProcessPeer {
                override fun receive(text: String) = take(WireJson.parseToJsonElement(text).jsonObject)
                override fun close() {}
            }
        }

        fun event(seq: Long, kind: String) = deliver(buildJsonObject { put("t", "event"); put("seq", seq); put("epoch", "run"); put("kind", kind) }.toString())

        private fun take(frame: JsonObject) {
            fun word(name: String) = (frame[name] as? JsonPrimitive)?.contentOrNull.orEmpty()
            fun answer(body: JsonObjectBuilder.() -> Unit) = deliver(buildJsonObject { put("t", "res"); put("id", word("id")); body() }.toString())
            fun <T> result(serializer: SerializationStrategy<T>, value: T) = answer { put("result", WireJson.encodeToJsonElement(serializer, value)) }
            if (word("t") == "hello") return deliver(buildJsonObject { put("t", "hello"); put("protocol", PROTOCOL); put("app", "check"); put("server", "Check") }.toString())
            if (word("t") != "req") return
            asked += word("method")
            when (word("method")) {
                Methods.EventsSubscribe -> result(EventsSubscribed.serializer(), EventsSubscribed("run", 7, resync = !resumes))
                Methods.HistoryFeed -> result(HistoryFeedResult.serializer(), HistoryFeedResult(revision = "r2", rows = listOf(row)))
                Methods.StateSync -> {
                    val second = asked.count { it == Methods.StateSync } % 2 == 0
                    if (second && refusing) answer { put("error", WireJson.encodeToJsonElement(ProtocolError.serializer(), ProtocolError("unavailable"))) }
                    else result(StateSyncResult.serializer(), StateSyncResult("space", if (second) 6 else 5, more = !second,
                        rows = if (second) emptyList() else listOf(SharedRow(ReadHereEdits.key("me"), 5, ReadHereEdits.mark(null, row.id, mark)))))
                }
                else -> error("asked " + word("method"))
            }
        }
    }

    private class Read(val count: Int, val rows: Int, val advanced: Int, val marks: List<Map<String, Instant>>)

    private suspend fun read(server: Server, kept: Remembered, lingerMs: Long = 0, fed: (Int) -> Unit = {}): Read {
        var rows = 0
        var advanced = 0
        val marks = mutableListOf<Map<String, Instant>>()
        val connection = server.connect()
        val count = try {
            PushRefresh.read(connection, kept, kept.listRevision, take = { result, _, _ -> rows += result.rows.size; fed(rows) }, lingerMs = lingerMs,
                advance = { _, _ -> advanced++ }, shared = { marks += SharedView(it, kept.profile).readHere })
        } finally { connection.close() }
        return Read(count, rows, advanced, marks)
    }

    @Test
    fun `a refused read of the shared rows leaves the messages' own read as it was, and says no marks from the part that came`() = runBlocking {
        val read = read(Server(resumes = false, refusing = true), kept)
        assertEquals(1, read.count)
        assertEquals(1, read.rows)
        assertEquals(emptyList<Any>(), read.marks)
        assertEquals("nothing advanced past a replay not taken", 0, read.advanced)
    }

    @Test
    fun `a read of the shared rows refused while lingering leaves it listening`() = runBlocking {
        val server = Server(resumes = true, refusing = true)
        val read = read(server, kept, lingerMs = 2500) { rows -> if (rows == 1) { server.event(8, EventKinds.Shared); server.event(9, EventKinds.Row) } }
        assertEquals("the row changed with it is read", 2, read.rows)
        assertEquals("asked once for the change, not again and again", 2, server.asked.count { it == Methods.StateSync })
        assertEquals("only what the phone had at first", listOf(emptyMap<String, Instant>()), read.marks)
        assertEquals(1, read.advanced)
    }

    /** RowList.toKeep keeps no feed position while a whole read is owed. */
    @Test
    fun `a phone closed with a whole read owed still learns the marks, and moves no position`() = runBlocking {
        val read = read(Server(resumes = false, refusing = false), kept.copy(feed = null))
        assertEquals(listOf(mapOf(row.id to mark)), read.marks)
        assertEquals(1, read.rows)
        assertEquals(0, read.advanced)
    }
}
