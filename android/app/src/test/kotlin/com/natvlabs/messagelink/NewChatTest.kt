package com.natvlabs.messagelink

import android.net.Uri
import com.natvlabs.messagelink.model.OutgoingFile
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.launch
import kotlinx.coroutines.test.TestScope
import kotlinx.coroutines.test.UnconfinedTestDispatcher
import kotlinx.coroutines.test.runTest
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertSame
import org.junit.Assert.assertTrue
import org.junit.Test

/** A text link from when it comes until its conversation opens, or the New chat it opens instead, and where its words go. */
@OptIn(ExperimentalCoroutinesApi::class)
class NewChatTest {
    private val none = emptyMap<String, List<String>>()

    private inner class Phone(private val scope: TestScope) : SharePort {
        /** The list never comes to show a conversation by this id. */
        override fun listIdOf(chatId: String) = when (chatId) { "member" -> "merge"; "unlisted" -> null; else -> chatId }
        override fun isHermes(id: String) = id.startsWith("hermes")
        override val opening = false
        override val listed = true
        override fun warm(chatId: String) {}
        override var serverTurn = 0
        override suspend fun read(files: List<Uri>) = emptyList<OutgoingFile>() to null
        val pending = PendingShares(scope.backgroundScope, this)
        val newChat get() = pending.newChat
        val form get() = newChat.form!!

        /** Looks up the link that waits, and what comes of it: [start] gives the conversation's id, or null when it can't open. */
        fun look(start: suspend (String) -> String? = { null }) = scope.backgroundScope.launch { pending.openLink(ready = true, start) }

        /** A link that can't open its conversation. */
        fun fallback(number: String, words: String) { newChat.arrived(number, words); look() }

        /** What opens now, with what waits in its composer. */
        fun opens(): Map<String, List<String>> {
            val (request, id) = pending.requests.listed ?: return none
            assertTrue(pending.requests.open(request, id) { _, byAnotherApp -> assertTrue("unread until touched", byAnotherApp) })
            return mapOf(id to pending.take(id).map { it.text })
        }

        fun pick(chatId: String, form: NewChat.Form = this.form) = if (newChat.close(form) && pending.openPicked(chatId, form)) opens() else none

        /** The app ended by Android behind another one, and opened again with what it kept. */
        fun endedAndOpened(saved: String? = newChat.kept()) = Phone(scope).also { it.serverTurn = serverTurn; it.newChat.restore(saved) }
    }

    private val number = "+12025550147"
    private val other = "+12025550199"

    private fun check(body: suspend TestScope.() -> Unit) = runTest(UnconfinedTestDispatcher(), testBody = body)

    // ---- The link's own conversation ----

    @Test fun aLinkOpensItsConversationWithItsWords() = check {
        val phone = Phone(this)
        phone.newChat.arrived(number, "On my way")
        phone.look { asked -> "member".takeIf { asked == number } }
        assertEquals(mapOf("merge" to listOf("On my way")), phone.opens())
        assertEquals(null, phone.newChat.form)
        phone.look { error("once") }
    }

    @Test fun wordsOfAConversationNeverListedAreAskedAbout() = check {
        for (words in listOf("On my way", "")) {
            val phone = Phone(this)
            phone.newChat.arrived(number, words)
            phone.look { "unlisted" }
            testScheduler.advanceTimeBy(PendingShares.WAIT_MS + 1)
            assertEquals(words.ifEmpty { null }, phone.pending.unplaced.current?.text)
            assertEquals(if (words.isEmpty()) number else null, phone.newChat.form?.typed)
        }
    }

    @Test fun aLinkWaitsUntilItCanBeAskedAbout() = check {
        val phone = Phone(this)
        phone.newChat.arrived(number, "On my way")
        phone.pending.openLink(ready = false) { error("asked") }
        assertEquals(null, phone.newChat.form)
        phone.look { "1" }
        assertEquals(mapOf("1" to listOf("On my way")), phone.opens())
    }

    // ---- New chat in its place ----

    @Test fun theWordsGoToTheConversationPicked() = check {
        val phone = Phone(this)
        phone.fallback(number, "On my way")
        assertEquals(number, phone.form.typed)
        assertEquals(mapOf("merge" to listOf("On my way")), phone.pick("member"))
        assertEquals("closed", null, phone.newChat.form)
        phone.newChat.open()
        assertEquals("once", none, phone.pick("2"))
    }

    @Test fun aNewChatDismissedTakesItsWordsWithIt() = check {
        val phone = Phone(this)
        phone.fallback(number, "On my way")
        assertTrue(phone.newChat.close(phone.form))
        phone.newChat.open()
        assertEquals("", phone.form.typed)
        assertEquals(none, phone.pick("1"))
    }

    @Test fun nothingFromALinkReachesHermes() = check {
        val phone = Phone(this)
        phone.fallback(number, "On my way")
        assertFalse(phone.pending.openPicked("hermes:1", phone.form))
        assertEquals(null, phone.pending.requests.current)
    }

    // ---- Another link ----

    // The next can wait for the connection, and then for the server: the New chat of the one before is gone from the start, with a pick under way in it.
    @Test fun aLinksNewChatGivesWayAsTheNextArrives() = check {
        val phone = Phone(this)
        phone.fallback(number, "On my way")
        val first = phone.form
        phone.newChat.arrived(other, "Running late")
        fun gone(whence: String) {
            assertEquals(whence, null, phone.newChat.form)
            assertFalse(whence, phone.newChat.holds(first))
            assertEquals(whence, none, phone.pick("1", first))
        }
        gone("arrived")
        phone.pending.openLink(ready = false) { error("asked") }
        gone("waiting")
        val found = CompletableDeferred<String?>()
        phone.look { found.await() }
        gone("looked up")
        found.complete(null)
        assertNotEquals("a sheet of its own", first.id, phone.form.id)
        assertEquals(other, phone.form.typed)
        assertEquals("a late pick", none, phone.pick("1", first))
        assertEquals(mapOf("2" to listOf("Running late")), phone.pick("2"))
    }

    // The first one's answer can come before anything stops its lookup.
    @Test fun onlyTheLastLinkOpensAnything() = check {
        for (answer in listOf("1", null, "unlisted")) {
            val phone = Phone(this)
            val found = CompletableDeferred<String?>()
            phone.newChat.arrived(number, "On my way")
            phone.look { found.await() }
            phone.newChat.arrived(other, "Running late")
            found.complete(answer)
            testScheduler.advanceTimeBy(PendingShares.WAIT_MS + 1)
            assertEquals("$answer", none, phone.opens())
            assertEquals("$answer", null, phone.newChat.form)
            assertEquals("$answer", null, phone.pending.unplaced.current)
            assertEquals("$answer", other, phone.newChat.link?.number)
            phone.look { "2" }
            assertEquals("$answer", mapOf("2" to listOf("Running late")), phone.opens())
        }
    }

    // ---- Another server ----

    // Received with the server out of reach, which the person then leaves for another: the number is as good there, and the words were not for it.
    @Test fun aLinkThatWaitedKeepsOnlyItsNumberOnTheNextServer() = check {
        for (opens in listOf(true, false)) {
            val phone = Phone(this)
            phone.newChat.arrived(number, "On my way")
            phone.pending.serverChanged()
            phone.look { asked -> "1".takeIf { opens && asked == number } }
            if (opens) assertEquals(mapOf("1" to emptyList<String>()), phone.opens())
            else {
                assertEquals(number, phone.form.typed)
                assertEquals(none, phone.pick("1"))
            }
        }
    }

    // Another server can have a conversation by the id this one answered with, with someone else.
    @Test fun aLookupOnTheLastServerOpensNothingOnTheNext() = check {
        for ((words, answer) in listOf("On my way" to "1", "" to "1", "On my way" to null)) {
            val phone = Phone(this)
            val found = CompletableDeferred<String?>()
            phone.newChat.arrived(number, words)
            phone.look { found.await() }
            phone.pending.serverChanged()
            found.complete(answer)
            assertEquals(none, phone.opens())
            assertEquals(null, phone.newChat.form)
            assertEquals("asked of the next", number, phone.newChat.link?.number)
        }
    }

    @Test fun noNewChatOutlivesItsServer() = check {
        val phone = Phone(this)
        phone.newChat.open()
        val byHand = phone.form
        phone.fallback(number, "On my way")
        val linked = phone.form
        val saved = phone.newChat.kept()
        phone.pending.serverChanged()
        for (form in listOf(byHand, linked)) assertEquals(none, phone.pick("1", form))
        assertEquals(null, phone.newChat.form)
        assertEquals("nor are its words asked about", null, phone.pending.unplaced.current)
        // Ended before Android was given anything newer.
        val back = phone.endedAndOpened(saved)
        assertEquals(null, back.newChat.form)
        back.newChat.open()
        assertTrue("no sheet is taken for an old one", back.form.id > linked.id)
    }

    // ---- One opened by hand ----

    // It can hold a group or a first message half written, or sent for all the phone knows: what is in its sheet is kept by its id for as long as it is held.
    @Test fun oneOpenedByHandWaitsUnderALinks() = check {
        for (ended in listOf(false, true)) for (picked in listOf(true, false)) {
            val before = Phone(this)
            before.newChat.open()
            val byHand = before.form.id
            before.newChat.arrived(number, "On my way")
            assertEquals("until the link needs one", byHand, before.form.id)
            before.look()
            val phone = if (ended) before.endedAndOpened() else before
            val linked = phone.form
            assertNotEquals(byHand, linked.id)
            if (picked) assertEquals(mapOf("1" to listOf("On my way")), phone.pick("1")) else phone.newChat.close(linked)
            assertFalse(phone.newChat.holds(linked))
            assertEquals(byHand, phone.form.id)
            assertTrue(phone.newChat.holds(phone.form))
            assertEquals("without the link's words", none, phone.pick("2"))
            assertEquals(null, phone.newChat.form)
        }
    }

    @Test fun oneUnderALinksIsHeldAndNotAnswered() = check {
        val phone = Phone(this)
        phone.newChat.open()
        val byHand = phone.form
        phone.fallback(number, "On my way")
        assertTrue(phone.newChat.holds(byHand))
        assertFalse(phone.newChat.close(byHand))
        phone.fallback(other, "Running late")
        assertEquals(other, phone.form.typed)
        phone.newChat.close(phone.form)
        assertSame("under each that came", byHand, phone.form)
    }

    // ---- What Android keeps ----

    @Test fun theWordsOutliveTheApp() = check {
        val phone = Phone(this)
        phone.fallback(number, "On my way")
        val id = phone.form.id
        val back = phone.endedAndOpened().endedAndOpened()
        assertEquals("the same sheet", id, back.form.id)
        assertEquals(number, back.form.typed)
        assertEquals(mapOf("1" to listOf("On my way")), back.pick("1"))
        val again = back.endedAndOpened()
        assertEquals("nor do they come back", null, again.newChat.form)
        again.fallback(other, "Running late")
        assertNotEquals(id, again.form.id)
    }

    // A change of theme makes the activity again, with what it kept, while the store still has all of it.
    @Test fun whatWasKeptComesBackOnce() = check {
        val phone = Phone(this)
        phone.newChat.restore(null)
        phone.fallback(number, "a".repeat(KeptShares.MOST + 1))
        val saved = phone.newChat.kept()
        phone.newChat.restore(saved)
        assertEquals("with words of any length", KeptShares.MOST + 1, phone.pick("1")["1"]?.single()?.length)
        phone.newChat.restore(saved)
        assertEquals(null, phone.newChat.form)
    }

    // Android ends an app that asks it to keep too much.
    @Test fun wordsTooLongToKeepAreLeftOut() = check {
        val phone = Phone(this)
        phone.fallback(number, "a".repeat(KeptShares.MOST + 1))
        assertTrue(phone.newChat.kept().length < KeptShares.MOST)
        val back = phone.endedAndOpened()
        assertEquals(number, back.form.typed)
        assertEquals(none, back.pick("1"))
    }

    @Test fun nothingUnreadableComesBack() = check {
        for (saved in listOf(null, "", "{", "[]")) assertEquals(null, Phone(this).endedAndOpened(saved).newChat.form)
    }
}
