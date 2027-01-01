package com.natvlabs.messagelink.ui.conversation

import com.natvlabs.messagelink.live.ComposerRoute
import com.natvlabs.messagelink.live.DraftHost
import com.natvlabs.messagelink.live.DraftRows
import com.natvlabs.messagelink.live.DraftWriter
import com.natvlabs.messagelink.live.Drafts
import com.natvlabs.messagelink.live.FileRefusal
import com.natvlabs.messagelink.live.SharedView
import com.natvlabs.messagelink.live.WordsBack
import com.natvlabs.messagelink.model.Body
import com.natvlabs.messagelink.model.Chat
import com.natvlabs.messagelink.model.DraftReply
import com.natvlabs.messagelink.model.Member
import com.natvlabs.messagelink.model.Message
import com.natvlabs.messagelink.model.MessageEdit
import com.natvlabs.messagelink.model.OutgoingFile
import com.natvlabs.messagelink.model.Service
import com.natvlabs.messagelink.protocol.AttachmentMeta
import com.natvlabs.messagelink.protocol.ChatMessage
import kotlinx.coroutines.test.TestScope
import kotlinx.coroutines.test.advanceTimeBy
import kotlinx.coroutines.test.runTest
import kotlinx.serialization.json.JsonElement
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test
import java.time.Instant
import java.time.LocalDateTime

/**
 * An open conversation's box and its shared draft: the real composer (ComposerSession) over the real drafts (Drafts), with the shared rows a map. Words
 * nobody changed here since they were shared give way to what another device made of the draft; words changed here and not yet shared never do. Run by
 * android/Test-Protocol.ps1.
 */
@OptIn(kotlinx.coroutines.ExperimentalCoroutinesApi::class)
class OpenDraftTest {
    private val sam = "google-direct:sam"
    private val samOnVoice = "google-voice:sam"
    private val merge = "merged:00000000000000000000000000000001"
    private fun key(chatId: String) = DraftRows.key("profile", chatId, null)!!

    // What the screen keeps in its saved state: a copy is the box as Android brings it back.
    private data class Box(override var text: String = "", override var editMark: String? = null, override var shared: String? = null) : ComposerBox {
        override fun put(text: String) { this.text = text }
    }

    /** One run of the app with [id] open, over the server's [rows]. */
    private inner class Phone(private val scope: TestScope, val rows: HashMap<String, JsonElement> = HashMap(), private val id: String = sam) : ComposerPort, DraftWriter, DraftHost {
        var pending = false
        var refused = false
        var current = true
        var whole = true
        val drafts = Drafts(this, this, scope, clock = { 1_800_000_000_000L + scope.testScheduler.currentTime })
        val session = ComposerSession(id, this, { LocalDateTime.of(2026, 11, 26, 12, 0) }) { it() }
        lateinit var box: Box
        private var seen: Pair<String, DraftReply?>? = null
        // Each drawing the drafts asked for, as it was then: the screen can draw any of them, so the box is shown every one, in order.
        private val drawn = ArrayList<Chat>()
        /** What the last send has still to do once the phone has kept it. */
        var kept: () -> Unit = {}

        /** The conversation's screen comes up with [box]: new, or as its saved state brings it back. */
        fun open(box: Box? = null) {
            this.box = box ?: Box(chat(id).draft.orEmpty())
            session.visit(chat(id), this.box, fresh = box == null)
            session.opened()
            seen = this.box.text to session.reply.value
            draw()
        }
        fun draw(chat: Chat? = null) {
            while (drawn.isNotEmpty()) show(drawn.removeAt(0))
            show(chat ?: chat(id))
        }
        private fun show(chat: Chat) { session.drawn(chat); session.draftMoved(); settle() }
        /** What the screen says of its box and reply once they changed. */
        fun settle() {
            val now = box.text to session.reply.value
            if (now != seen) { seen = now; session.changed(now.first, now.second) }
        }
        fun type(words: String) { box.text = words; settle(); draw() }
        /** Typed, and the pause and the server's answer are over. */
        fun share(words: String) { type(words); scope.advanceTimeBy(3_000); drafts.letGo(); draw() }
        /** Another device writes the draft of [chatId], or takes it away. */
        fun elsewhere(words: String, reply: String? = null, chatId: String = sam) {
            DraftRows.value(words, reply, reply?.let { "Dinner?" }).let { if (it == null) rows.remove(key(chatId)) else rows[key(chatId)] = it }
            drafts.letGo()
        }
        fun shared(chatId: String = sam) = view().draftRow(chatId)?.text

        override fun chat(id: String) = drafts.shown(id, view()).let {
            Chat(id, "Synthetic Sam", emptyList(), membersOf(id).map { member -> Member(Service.GoogleMessages, chatId = member) }, messages = listOf(question),
                draft = it.text, draftReply = it.reply, draftStanding = it.standing, draftFrom = it.from)
        }
        override fun setDraft(id: String, text: String, reply: DraftReply?, route: ComposerRoute?) = drafts.set(id, text, reply, route)
        override fun composerRoute(id: String, route: ComposerRoute) = drafts.route(id, route)
        override fun draftTaken(id: String, from: String) = drafts.taken(id, from)
        override fun keepDraft(id: String) = drafts.keep(id)
        override fun composerLeft(id: String) = drafts.left(id)
        override fun composing(chatId: String, via: Member, text: String) {}
        override fun composerCleared(chatId: String) {}
        override fun send(chatId: String, text: String, via: Member, replyTo: String?): String {
            val edit = drafts.edit(chatId)
            kept = { drafts.clearSent(chatId, edit) }
            return "local:1"
        }
        override fun sendFiles(chatId: String, files: List<OutgoingFile>, caption: String, via: Member) = listOf("local:2")
        override fun schedule(chatId: String, text: String, due: LocalDateTime, via: Member, replyTo: String?, files: List<OutgoingFile>) {}
        override fun saveEdit(chatId: String, edit: MessageEdit, words: String) {}
        override suspend fun fileRefusal(chatId: String, via: Member, file: OutgoingFile): FileRefusal? = null
        override suspend fun fileRefusal(chatId: String, via: Member, file: AttachmentMeta): FileRefusal? = null
        override fun prepareFiles(chatId: String, via: Member, files: List<OutgoingFile>) {}

        override fun row(key: String) = rows[key]
        override fun set(key: String, value: JsonElement?) { if (value == null) rows.remove(key) else rows[key] = value }
        override fun pending(key: String) = pending
        override fun refused(key: String) = refused
        override suspend fun flush() {}

        override val profile = "profile"
        override val messengerScope: String? = null
        override fun view() = SharedView(rows.toMap(), "profile")
        override fun membersOf(id: String) = if (id == merge) listOf(sam, samOnVoice) else listOf(id)
        override fun filingRoute(mergeId: String): String? = sam
        override fun held(chatId: String) = emptyList<ChatMessage>()
        override fun shownId(real: String) = real
        override fun realOf(shown: String) = shown
        override fun isOpen(id: String) = id == this.id
        override val rowsWhole get() = whole
        override val rowsCurrent get() = current && whole
        override fun redraw(id: String) { drawn += chat(id) }
        override fun redrawAll() {}
        override suspend fun ready() {}
        override suspend fun keepWrites() = true
    }

    private val question = Message("m1", false, null, Service.GoogleMessages, null, Body.Text("Dinner?"), Instant.EPOCH, chatId = sam)

    /** Shared here, then sent from another device: back in the conversation the box is empty, or Send would send the same words again. */
    @Test
    fun wordsSentElsewhereLeaveTheBoxOnReturn() = runTest {
        val phone = Phone(this)
        phone.open()
        phone.session.caret(true)
        phone.share("See you at six")
        phone.session.behind()
        phone.elsewhere("")
        phone.draw()
        assertEquals("", phone.box.text)
        advanceTimeBy(5_000)
        assertNull("nothing is written back", phone.shared())
    }

    /** Made longer on another device, the box holds the longer draft, and the next key adds to it rather than writing over it. */
    @Test
    fun aDraftMadeLongerElsewhereIsInTheBoxOnReturn() = runTest {
        val phone = Phone(this)
        phone.open()
        phone.share("See you")
        phone.session.behind()
        phone.elsewhere("See you at six")
        phone.draw()
        assertEquals("See you at six", phone.box.text)
        phone.elsewhere("See you at six, by the door")
        advanceTimeBy(5_000)
        assertEquals("taking it writes nothing", "See you at six, by the door", phone.shared())
        phone.draw()
        phone.share(phone.box.text + "!")
        assertEquals("See you at six, by the door!", phone.shared())
    }

    /** Typed and left at once: the words are shared, and sent elsewhere, with the screen drawing none of it in between. */
    @Test
    fun wordsLeftAtOnceAndSentElsewhereGo() = runTest {
        val phone = Phone(this)
        phone.open()
        phone.box.text = "See you at six"
        phone.settle()
        phone.session.behind()
        phone.drafts.keepAll()
        assertEquals("See you at six", phone.shared())
        phone.elsewhere("")
        phone.draw()
        assertEquals("", phone.box.text)
    }

    /** Android ended the app: the box comes back with its old words, which stay until the server's rows are known, and then give way. */
    @Test
    fun aBoxBroughtBackAfterTheAppEndedFollowsTheDraft() = runTest {
        for (now in listOf("", "See you at six, by the door")) {
            val before = Phone(this)
            before.open()
            before.share("See you at six")
            before.session.behind()

            val after = Phone(this, before.rows)
            after.current = false
            after.open(before.box.copy())
            assertEquals("See you at six", after.box.text)
            after.elsewhere(now)
            after.draw()
            assertEquals("the server's row is not known yet", "See you at six", after.box.text)
            after.current = true
            after.draw()
            assertEquals(now, after.box.text)
        }
    }

    /**
     * Words typed back to an older draft, which the phone's copy of the list still has, and never shared: that old copy is no word of the server's on them,
     * and they stand over the shorter draft it has.
     */
    @Test
    fun aBoxBroughtBackLikeAnOldCopyStands() = runTest {
        val before = Phone(this)
        before.open()
        before.share("See you at six")
        val copy = HashMap(before.rows)
        before.share("See you")
        before.type("See you at six")
        before.session.behind()

        val after = Phone(this, copy)
        after.current = false
        after.open(before.box.copy())
        after.draw()
        after.elsewhere("See you")
        after.current = true
        after.draw()
        assertEquals("See you at six", after.box.text)
    }

    /** Opened on the phone's copy of the list, before the server is heard from, the box has a draft nobody typed in it: it follows the server's. */
    @Test
    fun aBoxOpenedOnAnOldCopyFollowsTheServer() = runTest {
        val phone = Phone(this)
        phone.current = false
        phone.elsewhere("See you at six")
        phone.open()
        assertEquals("See you at six", phone.box.text)
        assertNull("the server has not said so", phone.box.shared)
        phone.elsewhere("")
        phone.current = true
        phone.draw()
        assertEquals("", phone.box.text)
    }

    /** Android ended the app after the words were shared and the box said so: another device's word on them since is taken, though no draft drawn has them. */
    @Test
    fun aBoxBroughtBackWithSharedWordsGivesWay() = runTest {
        val before = Phone(this)
        before.open()
        before.share("See you at six")
        before.session.behind()
        assertEquals("See you at six", before.box.shared)
        before.elsewhere("")
        val after = Phone(this, before.rows)
        after.open(before.box.copy())
        assertEquals("", after.box.text)
    }

    /** Android ended the app before the words were kept in the phone's own queue: they are in the box alone, and stand over the server's older draft. */
    @Test
    fun aBoxBroughtBackWithWordsNeverKeptStands() = broughtBack(refused = false)

    /** As words never kept: the server refused them once the box was saved, and Android ended the app before the box could hear of it. */
    @Test
    fun aBoxBroughtBackWithWordsRefusedSinceStands() = broughtBack(refused = true)

    // Words never shared before, and ones shared once before the draft the server has.
    private fun broughtBack(refused: Boolean) = runTest {
        for (last in listOf("See you at six", "See")) {
            val before = Phone(this)
            before.open()
            before.share("See")
            before.share("See you")
            before.type(last)
            before.session.behind()
            before.draw()
            val saved = before.box.copy()
            if (refused) {
                val server = HashMap(before.rows)
                before.drafts.keepAll()
                before.rows.clear()
                before.rows.putAll(server)
                before.refused = true
                before.drafts.letGo()
                before.draw()
            }
            val after = Phone(this, HashMap(before.rows))
            after.open(saved.copy())
            after.draw()
            assertEquals(last, after.box.text)
            advanceTimeBy(3_000)
            assertEquals("See you", after.shared())
        }
    }

    /** Settings over the conversation on a wide screen takes its screen away, and the box comes back with the words it had. */
    @Test
    fun aBoxUncoveredFollowsTheDraft() = runTest {
        val phone = Phone(this)
        phone.open()
        phone.share("See you at six")
        phone.session.left {}
        phone.elsewhere("")
        phone.open(phone.box.copy())
        assertEquals("", phone.box.text)
    }

    /** Covered at once after the last key, the words are shared behind the cover and sent elsewhere: this run told the drafts of them, so they give way. */
    @Test
    fun aBoxCoveredAtOnceFollowsTheDraft() = runTest {
        val phone = Phone(this)
        phone.open()
        phone.type("See you at six")
        phone.session.left {}
        assertEquals("See you at six", phone.shared())
        phone.elsewhere("")
        phone.open(phone.box.copy())
        assertEquals("", phone.box.text)
    }

    /** Words changed here and not yet shared stand, whatever another device writes, and are shared over it: before the pause, offline, and on their way. */
    @Test
    fun wordsNotYetSharedStand() = runTest {
        val phone = Phone(this)
        phone.open()
        phone.share("See you")
        phone.type("See you at six")
        phone.session.behind()
        phone.elsewhere("")
        phone.draw()
        assertEquals("before the pause", "See you at six", phone.box.text)
        phone.pending = true
        advanceTimeBy(3_000)
        phone.elsewhere("Theirs")
        phone.draw()
        assertEquals("on its way", "See you at six", phone.box.text)
        phone.pending = false
        phone.current = false
        phone.elsewhere("Theirs")
        phone.draw()
        assertEquals("offline", "See you at six", phone.box.text)

        // A write kept from the last run still goes out: the words stay after the app ended too.
        val after = Phone(this, phone.rows)
        after.pending = true
        after.open(phone.box.copy())
        after.draw()
        assertEquals("See you at six", after.box.text)
    }

    /** Words the server refused are on this phone alone: they stay in the box, after the app ended too. */
    @Test
    fun wordsTheServerRefusedStand() = runTest {
        val phone = Phone(this)
        phone.open()
        phone.type("Refused")
        advanceTimeBy(3_000)
        phone.rows.clear()
        phone.refused = true
        phone.drafts.letGo()
        phone.draw()
        phone.session.behind()
        assertEquals("Refused", phone.box.text)
        val after = Phone(this, phone.rows)
        after.open(phone.box.copy())
        assertEquals("Refused", after.box.text)
    }

    /** Merely open, a box nobody writes in follows the draft as it changes. One with the caret in it waits until it leaves, and words typed by then stand. */
    @Test
    fun anOpenBoxFollowsUnlessSomeoneIsWritingInIt() = runTest {
        val phone = Phone(this)
        phone.open()
        phone.elsewhere("From the PC")
        phone.draw()
        assertEquals("From the PC", phone.box.text)

        phone.session.caret(true)
        phone.elsewhere("From the PC, longer")
        phone.draw()
        assertEquals("the caret is in it", "From the PC", phone.box.text)
        phone.session.caret(false)
        phone.settle()
        assertEquals("From the PC, longer", phone.box.text)

        phone.session.caret(true)
        phone.elsewhere("")
        phone.draw()
        phone.share("From the PC, longer, and here")
        phone.session.caret(false)
        assertEquals("From the PC, longer, and here", phone.box.text)
        assertEquals("From the PC, longer, and here", phone.shared())
    }

    /** Back in the app with the caret still in the box, the newer draft is taken until the next key, and the words typed then stand. */
    @Test
    fun theCaretKeptOverALeavingHoldsNothingUntilAKey() = runTest {
        val phone = Phone(this)
        phone.open()
        phone.session.caret(true)
        phone.share("See you")
        phone.session.behind()
        phone.elsewhere("See you at six")
        phone.draw()
        assertEquals("See you at six", phone.box.text)
        phone.share("See you at seven")
        phone.elsewhere("Theirs")
        phone.draw()
        assertEquals("written in again, it waits for the caret", "See you at seven", phone.box.text)
        // The last key can be heard of after the caret has gone.
        phone.box.text = "See you at eight"
        phone.session.caret(false)
        phone.settle()
        advanceTimeBy(3_000)
        phone.drafts.letGo()
        phone.draw()
        phone.elsewhere("")
        phone.draw()
        assertEquals("", phone.box.text)
    }

    /** The conversation as drawn before the last key says nothing of the box: typed back to what was shared, the words are this phone's own again. */
    @Test
    fun aConversationDrawnBeforeTheLastKeySaysNothing() = runTest {
        val phone = Phone(this)
        phone.open()
        phone.share("See you")
        val old = phone.chat(sam).copy(draft = "Older")
        phone.box.text = "See you at six"
        phone.settle()
        phone.box.text = "See you"
        phone.settle()
        phone.draw(old)
        assertEquals("See you", phone.box.text)
    }

    /** The message the draft answers comes and goes with it. A reply chosen here and not yet shared stands with its words. */
    @Test
    fun theReplyGoesWithTheDraft() = runTest {
        val phone = Phone(this)
        phone.open()
        phone.share("Yes")
        phone.elsewhere("Yes, at six", reply = "m1")
        phone.session.caret(false)
        phone.draw()
        assertEquals("Yes, at six", phone.box.text)
        assertEquals("m1", phone.session.reply.value?.messageId)
        phone.elsewhere("Yes, at six")
        phone.draw()
        assertNull("canceled elsewhere", phone.session.reply.value)
        assertEquals("Yes, at six", phone.box.text)

        phone.session.answer(question)
        phone.elsewhere("")
        phone.draw(phone.chat(sam))
        assertEquals("Yes, at six", phone.box.text)
        assertEquals("m1", phone.session.reply.value?.messageId)
    }

    /** While a message is edited, the draft it set aside follows, and the edit's own words stay. One something joined since stands. */
    @Test
    fun whatAnEditSetAsideFollowsTheDraft() = runTest {
        val phone = Phone(this)
        phone.open()
        phone.share("See you at six")
        phone.session.beginEdit(question.copy(id = "mine"), "old words")
        phone.settle()
        phone.elsewhere("")
        phone.draw()
        assertEquals("old words", phone.box.text)
        phone.session.endEdit()
        phone.settle()
        assertEquals("", phone.box.text)

        phone.share("See you")
        phone.session.beginEdit(question.copy(id = "mine"), "old words")
        phone.session.share("shared words", emptyList(), null)
        phone.elsewhere("Theirs")
        phone.draw()
        phone.session.endEdit()
        assertEquals("See you\nshared words", phone.box.text)
    }

    /** Files and a Send later time waiting by the box stay as its words go. */
    @Test
    fun filesStayByTheBox() = runTest {
        val phone = Phone(this)
        phone.open()
        phone.share("See you at six")
        val photo = OutgoingFile("photo.jpg", "image/jpeg", ByteArray(4))
        val due = LocalDateTime.of(2026, 11, 27, 9, 0)
        phone.session.attached.value = listOf(photo)
        phone.session.schedule.value = due
        phone.session.caret(false)
        phone.elsewhere("")
        phone.draw()
        assertEquals("", phone.box.text)
        assertEquals(listOf(photo), phone.session.attached.value)
        assertEquals(due, phone.session.schedule.value)
    }

    /** Sent from here, the words don't come back from a row not cleared yet; turned down, they do, and are this phone's own until shared again. */
    @Test
    fun wordsSentFromHereDontComeBackUnlessTurnedDown() = runTest {
        val phone = Phone(this)
        phone.open()
        phone.share("See you at six")
        val shared = phone.chat(sam)
        phone.session.sendNow()
        phone.draw(shared)
        assertEquals("", phone.box.text)
        phone.session.behind()
        phone.draw()
        assertEquals("the row still holds them", "", phone.box.text)
        advanceTimeBy(3_000)
        phone.draw()
        assertNull(phone.shared())

        phone.pending = true
        phone.drafts.giveBack(sam, sam, "See you at six")
        phone.session.wordsBack(WordsBack(sam, "See you at six"))
        phone.settle()
        phone.elsewhere("")
        phone.draw()
        assertEquals("See you at six", phone.box.text)
    }

    /** Erased or sent with the caret out of the box, the words don't come back from the row before it is cleared, or Send would send them twice. */
    @Test
    fun wordsTakenOutWithTheCaretAwayStayOut() = runTest {
        val phone = Phone(this)
        phone.open()
        phone.share("See you at six")
        phone.session.caret(false)
        phone.session.sendNow()
        phone.settle()
        phone.draw()
        assertEquals("the phone has not kept the send yet", "", phone.box.text)
        phone.kept()
        phone.draw()
        advanceTimeBy(3_000)
        phone.drafts.letGo()
        phone.draw()
        assertEquals("", phone.box.text)
        assertNull(phone.shared())

        // A reply chosen with no words, canceled.
        phone.session.answer(question)
        phone.settle()
        advanceTimeBy(3_000)
        phone.drafts.letGo()
        phone.draw()
        phone.session.cancelReply()
        phone.settle()
        phone.draw()
        assertNull(phone.session.reply.value)
    }

    /**
     * In a merge the draft shared here was sent elsewhere while the caret keeps the box as it is: the next key is no word on the draft another of the merge's
     * conversations holds. Once the box has taken that one, what is typed on it moves it, and leaves no copy behind.
     */
    @Test
    fun aMergesOtherDraftIsMovedOnlyOnceTheBoxHasIt() = runTest {
        for (caret in listOf(true, false)) {
            val phone = Phone(this, id = merge)
            phone.open()
            phone.session.via = phone.session.sender()
            phone.session.caret(true)
            phone.share("See you at six")
            phone.elsewhere("Kept on Voice", chatId = samOnVoice)
            phone.elsewhere("", chatId = sam)
            phone.draw()
            assertEquals("the caret is in it", "See you at six", phone.box.text)
            if (!caret) {
                phone.session.caret(false)
                phone.settle()
                assertEquals("Kept on Voice", phone.box.text)
                phone.session.caret(true)
            }
            val typed = phone.box.text + "!"
            phone.share(typed)
            assertEquals(typed, phone.box.text)
            assertEquals(typed, phone.shared(sam))
            assertEquals(if (caret) "Kept on Voice" else null, phone.shared(samOnVoice))
        }
    }

    /** In an open merge holding nothing, a draft that comes in another device's hand while the caret is in the box is not the next key's to take away. */
    @Test
    fun aDraftTheBoxNeverTookStaysWhereItIs() = runTest {
        val phone = Phone(this, id = merge)
        phone.open()
        phone.session.via = phone.session.sender()
        phone.session.caret(true)
        phone.elsewhere("Kept on Voice", chatId = samOnVoice)
        phone.draw()
        phone.share("See you at six")
        assertEquals("See you at six", phone.shared(sam))
        assertEquals("Kept on Voice", phone.shared(samOnVoice))
    }

    /** A merge opened on a draft another of its conversations holds has it in the box from the first frame: sent or written on, it leaves that conversation. */
    @Test
    fun aMergeOpenedOnADraftMovesIt() = runTest {
        val phone = Phone(this, id = merge)
        phone.elsewhere("Kept on Voice", chatId = samOnVoice)
        phone.open()
        phone.session.via = phone.session.sender()
        phone.share("Kept on Voice!")
        assertEquals("Kept on Voice!", phone.shared(sam))
        assertNull(phone.shared(samOnVoice))
    }

    /**
     * In a merge the draft shared here went, sent elsewhere (with the caret away or in the box) or from here. One another device then writes in the same
     * conversation is its own: typed through another of the merge's conversations, the words are written there alone.
     */
    @Test
    fun aDraftWrittenAfreshStaysWhereItIs() = runTest {
        val cases = listOf("sent elsewhere", "sent elsewhere, the caret in the box", "sent here")
        val held = cases.associateWith { went ->
            val phone = Phone(this, id = merge)
            phone.open()
            phone.session.via = phone.session.sender()
            phone.session.caret(true)
            phone.share("See you at six")
            if (went == "sent here") { phone.session.sendNow(); phone.share("") } else {
                if (went == "sent elsewhere") phone.session.caret(false)
                phone.elsewhere("", chatId = sam)
                phone.draw()
            }
            phone.session.caret(true)
            phone.elsewhere("Afresh", chatId = sam)
            phone.draw()
            phone.session.via = phone.chat(merge).members.single { it.chatId == samOnVoice }
            phone.share("On Voice")
            phone.shared(sam) to phone.shared(samOnVoice)
        }
        assertEquals(cases.associateWith { "Afresh" to "On Voice" }, held)
    }

    /** The shared rows are read anew while a merge's draft is written on: its row, not come yet, hasn't gone, so the words still leave it as they move. */
    @Test
    fun aDraftWhoseRowIsReadAnewStillMoves() = runTest {
        val phone = Phone(this, id = merge)
        phone.open()
        phone.session.via = phone.session.sender()
        phone.session.caret(true)
        phone.share("See you")
        val row = phone.rows.remove(key(sam))!!
        phone.whole = false
        phone.type("See you at six")
        phone.drafts.letGo()
        phone.rows[key(sam)] = row
        phone.whole = true
        phone.drafts.letGo()
        phone.draw()
        phone.session.via = phone.chat(merge).members.single { it.chatId == samOnVoice }
        phone.share("See you at six")
        assertEquals(null to "See you at six", phone.shared(sam) to phone.shared(samOnVoice))
    }

    /** Another device moved the same words to another of the merge's conversations: the box has them already, and written on they leave that one. */
    @Test
    fun aMergesDraftMovedElsewhereIsStillTheBoxes() = runTest {
        val phone = Phone(this, id = merge)
        phone.open()
        phone.session.via = phone.session.sender()
        phone.share("See you")
        phone.rows[key(samOnVoice)] = phone.rows.remove(key(sam))!!
        phone.drafts.letGo()
        phone.draw()
        phone.share("See you at six")
        assertEquals("See you at six", phone.shared(sam))
        assertNull(phone.shared(samOnVoice))
    }

    /** In a merge the draft is found through whichever of its conversations holds it, and another's shows once the one shared here was sent elsewhere. */
    @Test
    fun aMergesBoxFollowsTheDraftThroughItsMembers() = runTest {
        val phone = Phone(this, id = merge)
        phone.open()
        phone.session.via = phone.session.sender()
        phone.share("See you at six")
        assertEquals("See you at six", phone.shared(sam))
        phone.session.behind()
        phone.elsewhere("Kept on Voice", chatId = samOnVoice)
        phone.draw()
        assertEquals("the one shared here is still the draft", "See you at six", phone.box.text)
        phone.elsewhere("", chatId = sam)
        phone.draw()
        assertEquals("Kept on Voice", phone.box.text)
        phone.elsewhere("", chatId = samOnVoice)
        phone.draw()
        assertEquals("", phone.box.text)
    }
}
