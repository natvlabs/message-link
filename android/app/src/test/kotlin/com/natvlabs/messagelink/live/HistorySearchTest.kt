package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.model.Service
import com.natvlabs.messagelink.protocol.*
import kotlinx.coroutines.*
import kotlinx.coroutines.test.runTest
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.boolean
import kotlinx.serialization.json.contentOrNull
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import org.junit.Assert.*
import org.junit.Test
import java.io.File
import java.time.Instant

class HistorySearchTest {
    private fun hit(id: String, second: Long = 0) = SearchHit(ChatSummary(id = "messenger:a"),
        ChatMessage(id = id, chatId = "messenger:a", text = "sample", timestamp = Instant.ofEpochSecond(second)))

    @Test fun readsExistingWireAndPagesArchiveWithoutRepeatingKeptSource() = runBlocking {
        val calls = java.util.Collections.synchronizedList(mutableListOf<SearchQueryParams>())
        val search = HistorySearch { p ->
            calls += p
            when {
                p.source == "kept" -> Page(listOf(hit("kept", 2), hit("duplicate", 1)))
                p.cursor == null -> Page(listOf(hit("duplicate", 1), hit("archive", 3)), hasMore = true, oldestCursor = "next")
                else -> Page(listOf(hit("older", 0)))
            }
        }
        val first = search.first("sample", null)
        assertEquals(listOf("archive", "kept", "duplicate"), first.hits.map { it.message!!.id })
        val second = search.more("sample", null, first)
        assertEquals(4, second.hits.size)
        assertNull(second.cursor)
        assertEquals(1, calls.count { it.source == "kept" })
        val json = WireJson.encodeToString(SearchQueryParams.serializer(), calls.first { it.source == "kept" })
        assertTrue(json.contains("\"kind\":\"messages\""))
        assertTrue(json.contains("\"source\":\"kept\""))
    }

    // The PC's table (kept-search-cases.json): older matches the server left out are said with the results, and stay said as more of the archive is loaded.
    // It is no failure, so it is never the warning that offers to try again.
    @Test fun olderMatchesLeftOutAreSaidAsOnThePc() = runBlocking {
        val cases = Json.parseToJsonElement(File("../../tests/MessageLink.ContractTests/Fixtures/kept-search-cases.json").readText())
            .jsonObject.getValue("cases").jsonArray.map { it.jsonObject.only("name found leftOut notice") }
        assertTrue("the table is there", cases.size >= 3)
        for (case in cases) {
            val name = case.getValue("name").jsonPrimitive.content
            val found = case.getValue("found").jsonArray.map { it.jsonPrimitive.content }
            val notice = case.getValue("notice").jsonPrimitive.contentOrNull
            val search = HistorySearch { p -> when {
                p.source == "kept" -> Page(found.mapIndexed { i, id -> hit(id, 1000L - i) }, hasMore = case.getValue("leftOut").jsonPrimitive.boolean)
                p.cursor == null -> Page(hasMore = true, oldestCursor = "next")
                else -> Page(listOf(hit("older", 0)))
            } }
            val first = search.first("sample", null)
            assertEquals(name, found, first.hits.map { it.message!!.id })
            assertEquals(name, notice, first.notice)
            assertNull(name, first.warning)
            assertEquals(name, notice, search.more("sample", null, first).notice)
        }
    }

    @Test fun sourceFailureKeepsOtherResultsAndCanBeRetried() = runBlocking {
        val search = HistorySearch { if (it.source == "kept") throw java.io.IOException() else Page(listOf(hit("archive"))) }
        val found = search.first("sample", null)
        assertEquals(1, found.hits.size)
        assertNotNull(found.warning)
    }

    // The Linux server keeps no searchable Messenger history: its not_supported is a source it lacks, not one that failed.
    @Test fun sourceTheServerLacksIsNoWarning() = runBlocking {
        val search = HistorySearch { if (it.source == "kept") throw ServerRefused(ProtocolError(code = ErrorCodes.NotSupported)) else Page(listOf(hit("archive"))) }
        val found = search.first("sample", null)
        assertEquals(1, found.hits.size)
        assertNull(found.warning)
    }

    @Test fun slowSourceDoesNotDiscardOtherSourcesResults() = runTest {
        val search = HistorySearch(sourceTimeoutMs = 100) {
            if (it.source == "kept") delay(2000)
            Page(listOf(hit(if (it.source == "kept") "late" else "archive")))
        }
        val found = search.first("sample", null)
        assertEquals(listOf("archive"), found.hits.map { it.message!!.id })
        assertNotNull(found.warning)
    }

    @Test fun servicesUseOnlyTheirAvailableSources() = runBlocking {
        val calls = mutableListOf<SearchQueryParams>()
        val search = HistorySearch { calls += it; Page() }
        search.first("a", Service.Messenger)
        assertEquals("kept", calls.single().source)
        assertEquals("Messenger", calls.single().request.filters!!.service)
        calls.clear()
        search.first("a", Service.GoogleMessages)
        assertNull(calls.single().source)
        calls.clear()
        search.first("a", Service.Instagram)
        search.first("a", Service.GoogleVoice)
        assertTrue(calls.isEmpty())
    }

    @Test fun repeatedOrCyclingCursorStopsAndFailedPageRetainsRetryCursor() = runBlocking {
        var fail = true
        val search = HistorySearch { p -> when {
            p.source == "kept" -> Page()
            p.cursor == null -> Page(listOf(hit("first")), true, "a")
            fail -> { fail = false; throw java.io.IOException() }
            p.cursor == "a" -> Page(listOf(hit("second")), true, "b")
            else -> Page(listOf(hit("third")), true, "a")
        } }
        val first = search.first("a", null)
        val failed = search.more("a", null, first)
        assertEquals("a", failed.cursor)
        assertNotNull(failed.warning)
        val second = search.more("a", null, failed)
        assertNull(second.warning)
        val third = search.more("a", null, second)
        assertNull(third.cursor)
        assertNotNull(third.warning)
        assertEquals(3, third.hits.size)
    }

    @Test fun cancellationStopsBothSourcesAndOldQueryCannotFinish() = runBlocking {
        val started = CompletableDeferred<Unit>()
        val stopped = java.util.concurrent.atomic.AtomicInteger()
        val search = HistorySearch {
            try { started.complete(Unit); awaitCancellation() } finally { stopped.incrementAndGet() }
        }
        val old = launch { search.first("old", null); fail("A canceled query returned results") }
        started.await()
        yield()
        old.cancelAndJoin()
        assertEquals(2, stopped.get())
    }
}
