package com.natvlabs.messagelink

import android.net.Uri
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import androidx.compose.runtime.snapshots.Snapshot
import com.natvlabs.messagelink.live.LiveInbox
import com.natvlabs.messagelink.model.OutgoingFile
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.test.TestScope
import kotlinx.coroutines.test.UnconfinedTestDispatcher
import kotlinx.coroutines.test.runTest
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

/** Shares and conversations asked for as the phone leaves one server and joins another, whose conversations can go by the same ids. */
@OptIn(ExperimentalCoroutinesApi::class)
class PendingSharesTest {
    private val photo = OutgoingFile("photo.jpg", "image/jpeg", ByteArray(4))

    /** A phone and the server it has: every server here lists its conversations as "1", "2" and so on. */
    private inner class Phone(scope: TestScope) : SharePort {
        var list by mutableStateOf<List<String>>(emptyList())
        override var opening by mutableStateOf(false)
        override fun listIdOf(chatId: String) = chatId.takeIf { it in list }
        override fun isHermes(id: String) = false
        override val listed get() = list.isNotEmpty()
        override fun warm(chatId: String) {}
        override var serverTurn = 0
        override suspend fun read(files: List<Uri>) = listOf(photo) to null
        val pending = PendingShares(scope.backgroundScope, this)

        fun joined(vararg chats: String) = also { list = chats.toList() }
        fun forgets() { list = emptyList(); pending.serverChanged() }
        /** What is asked about, each in turn as the ones before it are answered. */
        fun askedAbout() = generateSequence { pending.unplaced.current?.also(pending.unplaced::settle) }.toList()
    }

    private fun check(body: suspend TestScope.() -> Unit) = runTest(UnconfinedTestDispatcher(), testBody = body)

    // A photo from the cloud can take minutes to read, long enough to forget one server and join another.
    @Test fun aShareStillBeingReadGoesToNoConversationOfTheNextServer() = check {
        val phone = Phone(this).joined("1", "2")
        val reading = CompletableDeferred<Unit>()
        phone.pending.receive("Photo", to = "1") { reading.await(); TakenIn(emptyList()) }
        phone.forgets()
        phone.joined("1", "2")
        reading.complete(Unit)
        assertEquals("nothing opens", null, phone.pending.requests.current)
        assertEquals(emptyList<InboxStore.Shared>(), phone.pending.take("1"))
        val asked = phone.askedAbout().single()
        assertEquals("Photo", asked.text)
        assertEquals("with its files", listOf(photo), asked.files)
    }

    // On a cold start its conversation is waited for: the server can be forgotten meanwhile (the screen of a saved server that would not open).
    @Test fun aShareWaitingForTheListIsNotFoundInTheNextOne() = check {
        val phone = Phone(this).apply { opening = true }
        phone.pending.receive("Words", to = "1")
        phone.forgets()
        phone.joined("1")
        Snapshot.sendApplyNotifications()
        testScheduler.advanceUntilIdle()
        assertEquals(null, phone.pending.requests.current)
        assertEquals(listOf("Words"), phone.askedAbout().map { it.text })
    }

    // One asked for and not listed yet, one it took the place of, waiting for its composer, and one with no conversation chosen: all are asked about.
    @Test fun sharesWithAConversationAreAskedAboutAgain() = check {
        val phone = Phone(this).joined("1", "2")
        phone.pending.receive("Asked")
        phone.pending.unplaced.asked(phone.pending.unplaced.current!!)
        phone.pending.receive("First", to = "1")
        phone.pending.receive("Second", to = "2")
        assertEquals("2", phone.pending.requests.current?.chatId)
        phone.forgets()
        phone.joined("1", "2")
        assertEquals(null, phone.pending.requests.listed)
        assertEquals(emptyList<InboxStore.Shared>(), phone.pending.take("1") + phone.pending.take("2"))
        val asked = phone.askedAbout()
        assertEquals("none takes another's place", listOf("Asked", "First", "Second"), asked.map { it.text })
        assertEquals(List(3) { listOf(photo) }, asked.map { it.files })
    }

    // A notification or a search result of the server left: nothing was sent with it, and opened on the next it would mark another person's messages read.
    @Test fun aConversationAskedForOnTheLastServerNeverOpens() = check {
        val phone = Phone(this)
        phone.pending.requestOpen("1", OpenRequest.Via.Notification)
        phone.forgets()
        phone.joined("1")
        assertEquals(null, phone.pending.requests.current)
        assertEquals(emptyList<InboxStore.Shared>(), phone.askedAbout())
    }

    private val unsure = LiveInbox.Started.Unsure(LiveInbox.GROUP_UNKNOWN)
    private fun Phone.makeGroup(scope: TestScope, make: suspend () -> LiveInbox.Started) =
        pending.unplaced.current!!.let { sent -> pending.unplaced.make(sent, scope.backgroundScope, make) { pending.requestOpen(it, OpenRequest.Via.Group, sent) } }

    // Both servers can be signed in to the same accounts: a group that may have been made for a share is not made for it again, and its share goes nowhere.
    @Test fun aGroupThatMayHaveBeenMadeIsNotMadeAgainOnTheNextServer() = check {
        val answers = mapOf<String, (CompletableDeferred<LiveInbox.Started>) -> Unit>(
            "its answer lost" to { it.completeExceptionally(CancellationException("the inbox closed")) },
            "its answer late" to { it.complete(LiveInbox.Started.Opened("1")) },
            "refused late" to { it.complete(LiveInbox.Started.Failed("No.")) },
        )
        for ((case, answer) in answers) for (answeredFirst in listOf(true, false)) {
            if (answeredFirst && case != "its answer lost") continue
            val phone = Phone(this).joined("1")
            val made = CompletableDeferred<LiveInbox.Started>()
            phone.pending.receive("Photo")
            assertTrue(phone.makeGroup(this) { made.await() })
            if (answeredFirst) answer(made)
            phone.forgets()
            phone.joined("1")
            if (!answeredFirst) answer(made)
            assertEquals(case, null, phone.pending.requests.current)
            assertFalse(case, phone.makeGroup(this) { error("a second group") })
            assertEquals(case, unsure, phone.pending.unplaced.making(phone.pending.unplaced.current!!)?.outcome)
            assertEquals("$case: still asked about", listOf("Photo"), phone.askedAbout().map { it.text })
        }
    }

    // Made, and the server forgotten before its conversation opened, or while its share waits behind another conversation the person went to.
    @Test fun aGroupMadeIsNotMadeAgainOnTheNextServer() = check {
        for (left in listOf(false, true)) {
            val phone = Phone(this).joined("1")
            phone.pending.receive("Photo")
            assertTrue(phone.makeGroup(this) { LiveInbox.Started.Opened("9") })
            if (left) phone.pending.requestOpen("1", OpenRequest.Via.Notification)
            phone.forgets()
            phone.joined("1", "9")
            assertEquals(null, phone.pending.requests.current)
            assertFalse("left=$left", phone.makeGroup(this) { error("a second group") })
            assertEquals(listOf("Photo"), phone.askedAbout().map { it.text })
        }
    }

    // Perhaps made, its share then sent to a conversation instead, whose composer did not have it yet as the server was forgotten.
    @Test fun aShareSentElsewhereRemembersTheGroupThatMayHaveBeenMade() = check {
        val phone = Phone(this).joined("1")
        phone.pending.receive("Photo")
        assertTrue(phone.makeGroup(this) { unsure })
        val sent = phone.pending.unplaced.current!!
        assertTrue(phone.pending.unplaced.settle(sent))
        phone.pending.hand("1", sent)
        val back = phone.endedAndOpened(this, phone.pending.kept())
        for (each in listOf(phone, back)) {
            each.forgets()
            each.joined("1")
            assertFalse(each.makeGroup(this) { error("a second group") })
        }
    }

    // The last server certainly made none, and its words are nothing to the next.
    @Test fun aGroupRefusedCanBeMadeOnTheNextServer() = check {
        val phone = Phone(this).joined("1")
        phone.pending.receive("Photo")
        assertTrue(phone.makeGroup(this) { LiveInbox.Started.Failed("No.") })
        phone.forgets()
        assertEquals(null, phone.pending.unplaced.making(phone.pending.unplaced.current!!))
        assertTrue(phone.makeGroup(this) { LiveInbox.Started.Failed("Not here either.") })
    }

    /** The app ended by Android behind another one, and opened again with what it kept. */
    private fun Phone.endedAndOpened(scope: TestScope, saved: String?) = Phone(scope).also {
        it.serverTurn = serverTurn
        it.list = list
        it.pending.restore(saved) { TakenIn(emptyList()) }
    }

    @Test fun onTheSameServerSharesComeBackToTheirConversations() = check {
        val phone = Phone(this).joined("1", "2")
        phone.pending.receive("Waiting", to = "1")
        phone.pending.requests.went()
        phone.pending.receive("Opening", to = "2")
        val back = phone.endedAndOpened(this, phone.pending.kept())
        assertEquals("2", back.pending.requests.current?.chatId)
        assertEquals(listOf("Waiting"), back.pending.take("1").map { it.text })
        assertEquals(emptyList<InboxStore.Shared>(), back.askedAbout())
    }

    // Kept for a server left since, or by a version of the app that did not say which: asked about, in order, and no group made twice.
    @Test fun sharesKeptForAnotherServerAreAskedAbout() = check {
        val older = """[{"text":"Waiting","to":"1","placed":true},{"text":"Asked","asked":true},{"text":"Opening","to":"2","tried":true},{"text":"Coming","to":"1","coming":true}]"""
        val left = Phone(this).joined("1", "2").apply { pending.receive("Waiting", to = "1"); pending.receive("Opening", to = "2") }
        val saved = left.pending.kept()
        left.forgets()
        left.joined("1", "2")
        for ((kept, words) in listOf(saved to listOf("Waiting", "Opening"), older to listOf("Waiting", "Asked", "Opening", "Coming"))) {
            val back = left.endedAndOpened(this, kept)
            assertEquals(null, back.pending.requests.current)
            assertEquals(emptyList<InboxStore.Shared>(), back.pending.take("1") + back.pending.take("2"))
            val again = back.endedAndOpened(this, back.pending.kept())
            for (phone in listOf(back, again)) assertEquals(words, generateSequence { phone.pending.unplaced.current }.map { sent ->
                assertEquals(sent.text, kept == older && sent.text == "Opening", phone.pending.unplaced.making(sent) != null)
                sent.text.also { phone.pending.unplaced.settle(sent) }
            }.toList())
        }
    }

    // What Android keeps while a share is still being read says no more than where it goes now.
    @Test fun aShareStillBeingReadIsKeptWithNowhereToGo() = check {
        val phone = Phone(this).joined("1")
        phone.pending.receive("Photo", to = "1") { TakenIn<Uri>(emptyList(), refused = 1) }
        val slow = Phone(this).joined("1")
        slow.pending.restore(phone.pending.kept()) { CompletableDeferred<TakenIn<Uri>>().await() }
        slow.forgets()
        assertEquals(listOf(KeptShare("Photo", refused = 1)), KeptShares.decode(slow.pending.kept()))
    }
}
