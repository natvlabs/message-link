package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.model.NotSent
import com.natvlabs.messagelink.model.SendNote
import com.natvlabs.messagelink.model.Status
import com.natvlabs.messagelink.protocol.ChatMessage
import com.natvlabs.messagelink.protocol.ChatParticipant
import com.natvlabs.messagelink.protocol.ChatSummary
import com.natvlabs.messagelink.protocol.MessageDelivery
import com.natvlabs.messagelink.protocol.MessageReaction
import com.natvlabs.messagelink.protocol.SharedKeys
import kotlinx.serialization.json.JsonElement
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.time.Instant

/** The rows drawn from one snapshot, with every other module's part given as plain values: no server, no inbox. */
class RowDrawingTest {
    private val now = Instant.parse("2026-11-29T12:00:00Z")
    private val profile = SharedKeys.profileOf("row-drawing")!!

    private fun chat(id: String, minute: Long, unread: Int = 0) = ChatSummary(id = id, accountId = "a", title = id, network = "Google Messages", type = "single",
        lastActivity = now.plusSeconds(minute * 60), unreadCount = unread, preview = message(id, "$id-last", minute),
        participants = listOf(ChatParticipant("me", "Me", isSelf = true), ChatParticipant("p-$id", "Person $id")), participantCount = 2)

    private fun message(chat: String, id: String, minute: Long, outgoing: Boolean = false, state: String? = null, reactions: List<String> = emptyList()) =
        ChatMessage(id = id, chatId = chat, senderId = if (outgoing) "me" else "p-$chat", timestamp = now.plusSeconds(minute * 60), sortKey = "%04d".format(minute),
            text = id, isOutgoing = outgoing, delivery = MessageDelivery(sendState = state), reactions = reactions.map { MessageReaction(it, "p-$chat") })

    // Every other module's part: each conversation's thread is its [copies] (else its preview), nothing pending, nothing drafted or typed.
    private class Parts(val copies: Map<String, List<ChatMessage>> = emptyMap(), val pending: List<PendingSend> = emptyList()) : RowDrawing.Parts {
        override fun copy(chats: List<ChatSummary>, merge: MergedConversation?) = RowDrawing.Copy(
            ThreadCopy.Drawn(chats.flatMap { copies[it.id] ?: listOfNotNull(it.preview) }, emptySet(), loaded = true, fresh = true, olderAvailable = false),
            OutboxMatches(emptyList(), emptyMap(), emptySet()))
        override fun pending() = pending
        override fun dressed(message: ChatMessage) = message
        override fun route(merge: MergeRow, routes: List<ChatSummary>): MergedRoute? = null
        override fun routeWait(mergeId: String, route: MergedRoute?, members: List<String>, provisional: Boolean): com.natvlabs.messagelink.model.RouteWait? = null
        override fun draft(id: String, view: SharedView, members: List<String>) = ShownDraft(null, null)
        override fun typers(chats: List<ChatSummary>, now: Instant) = emptyList<Typing.Typer>()
        override fun shown(chat: ChatSummary, view: SharedView) = ShownUnread.of(chat, false, null)
        override fun notes(ids: List<String>, view: SharedView) = emptyList<SendNote>()
        override fun notSent(send: PendingSend): NotSent? = null
        override fun scheduled(ids: List<String>, rows: List<ScheduledRow>) = emptyList<StandIn>()
    }

    private fun snapshot(chats: List<ChatSummary>, shared: Map<String, JsonElement> = emptyMap(), aliases: Map<String, String> = emptyMap(),
        reacting: Map<String, Reacting> = emptyMap(), started: Set<String> = emptySet()) =
        RowDrawing.Snapshot(SharedView(shared, profile), chats.associateBy { it.id }, aliases, emptyMap(), started, reacting, now)

    private fun merged(vararg members: ChatSummary) = mapOf(SharedKeys.Merges.keyOf(profile) to MergeEdits.create(null, "merged:m", "Merged", members.map(MergeEdits::snapshot)))

    @Test
    fun aMergeIsOneRowOfItsMembersInReadingOrder() {
        val a = chat("google-direct:a", 1, unread = 2)
        val b = chat("google-direct:b", 3, unread = 1)
        val c = chat("google-direct:c", 2)
        val frame = RowDrawing().frame(snapshot(listOf(a, b, c), merged(a, b)), Parts(mapOf(a.id to listOf(message(a.id, "a1", 0), a.preview!!))))
        val rows = frame.all()
        assertEquals(listOf("merged:m", c.id), rows.map { it.id })
        val merge = rows.first()
        assertEquals(listOf("a1", "${a.id}-last", "${b.id}-last"), merge.messages.map { it.id })
        // Its count and time are MergedRow's, held to merged-row-cases.json.
        assertEquals(3, merge.unread)
        assertEquals(b.lastActivity, merge.lastActivity)
        assertEquals(listOf(a.id, b.id), merge.sourceChatIds)
        assertEquals("merged:m", frame.listIdOf(a.id))
        assertNull(frame.row(a.id))
        assertEquals(c.id, frame.row(c.id)?.id)
    }

    @Test
    fun aConversationWithNothingToShowIsListedOnlyWhereItStarts() {
        val empty = chat("google-direct:e", 1).copy(preview = null)
        assertEquals(emptyList<String>(), RowDrawing().frame(snapshot(listOf(empty)), Parts()).all().map { it.id })
        assertEquals(listOf(empty.id), RowDrawing().frame(snapshot(listOf(empty), started = setOf(empty.id)), Parts()).all().map { it.id })
    }

    /** What the inbox keeps from a drawing comes back to it: the drawing changes nothing it is handed. */
    @Test
    fun whatTheInboxKeepsComesBackRatherThanBeingWritten() {
        val a = chat("google-direct:a", 1)
        val sent = message(a.id, "server-id", 2, outgoing = true, state = "SUCCESS", reactions = listOf("👍"))
        val aliases = mapOf("server-id" to "local:1")
        val asked = Reacting("❤", remove = false, before = emptyList())
        val reacting = mapOf("server-id" to asked)
        val frame = RowDrawing().frame(snapshot(listOf(a), aliases = aliases, reacting = reacting), Parts(mapOf(a.id to listOf(sent, sent.copy()))))
        val row = frame.all().single()
        // Shown under its send's id, and never twice under one id.
        assertEquals(listOf("local:1"), row.messages.map { it.id })
        assertEquals(mapOf("local:1" to "server-id"), frame.effects.shownAs)
        assertEquals(listOf("send"), frame.effects.repeated)
        // The copy's reactions moved on from those the reaction was asked over: the copy is believed, and the inbox is told to let it go.
        assertEquals(listOf("👍"), row.messages.single().reactions)
        assertEquals(mapOf("server-id" to asked), frame.effects.reactionsMoved)
        assertEquals(mapOf("server-id" to asked), reacting)
    }

    /** The drawing remembers how far each sent message got, so a staler copy drawn later never takes its words back a step. */
    @Test
    fun aSentMessageDrawnAgainFromAStalerCopyKeepsItsStep() {
        val a = chat("google-direct:a", 1)
        val drawing = RowDrawing()
        fun drawn(state: String?) = drawing.frame(snapshot(listOf(a)), Parts(mapOf(a.id to listOf(message(a.id, "m", 1, outgoing = true, state = state).let {
            if (state == "READ") it.copy(delivery = MessageDelivery(sendState = "SUCCESS", seen = true)) else it
        })))).all().single().messages.single().status
        assertEquals(Status.Read, drawn("READ"))
        assertEquals(Status.Read, drawn("SUCCESS"))
        assertTrue(RowDrawing().frame(snapshot(listOf(a)), Parts(mapOf(a.id to listOf(message(a.id, "m", 1, outgoing = true, state = "SUCCESS"))))).all()
            .single().messages.single().status == Status.Sent)
    }

    /** SharedView skips map lookups (and key hashing) for categories not present in its rows, while reading categories that are present. */
    @Test
    fun sharedViewShortCircuitsAbsentCategories() {
        var gets = 0
        val emptyMap = object : Map<String, JsonElement> by mapOf("malformed" to kotlinx.serialization.json.JsonPrimitive(true)) {
            override fun get(key: String): JsonElement? {
                gets++
                return null
            }
        }
        val empty = SharedView(emptyMap, profile, messengerScope = "ms")
        assertEquals(false, empty.hasNames)
        assertEquals(false, empty.hasPreferences)
        assertEquals(false, empty.hasSnoozes)
        assertEquals(false, empty.hasDrafts)
        assertEquals(false, empty.hasAvatars)
        assertNull(empty.name("contact:a:1"))
        assertNull(empty.preference("google-direct:a", "Pinned"))
        assertNull(empty.snooze("google-direct:a"))
        assertNull(empty.draftRow("google-direct:a"))
        assertNull(empty.avatar("contact:a:1"))
        assertEquals("absent categories never touch rows[key]", 0, gets)

        val snoozeAt = now.plusSeconds(3600)
        val present = SharedView(
            mapOf(
                NameRows.key(profile, "contact:a:1") to NameRows.value("Custom")!!,
                PreferenceRows.key(profile, "google-direct:a", "Pinned") to PreferenceRows.on(),
                SharedKeys.Snooze.keyOf(profile, "google-direct:a") to PreferenceRows.snooze(profile, "google-direct:a", snoozeAt),
                DraftRows.key(profile, "google-direct:a", null)!! to DraftRows.value("Draft words")!!,
                AvatarRows.key(profile, "contact:a:1") to AvatarRows.value(byteArrayOf(1, 2, 3)),
            ),
            profile,
        )
        assertTrue(present.hasNames && present.hasPreferences && present.hasSnoozes && present.hasDrafts && present.hasAvatars)
        assertEquals("Custom", present.name("contact:a:1"))
        assertEquals(true, present.preference("google-direct:a", "Pinned")?.value)
        assertEquals(snoozeAt, present.snooze("google-direct:a"))
        assertEquals("Draft words", present.draftRow("google-direct:a")?.text)
        assertTrue(present.avatar("contact:a:1") is AvatarRows.Choice.Photo)
    }

    /**
     * Merge topology is cached across RowDrawing frames over RowList, refreshing member summaries when unread/preview changes
     * and invalidating whenever topology-relevant fields (new/deleted rows, spam, isReadOnly, Voice callKind, or SharedView) change.
     */
    @Test
    fun cachedMergeTopologyRefreshesSummariesAndInvalidatesOnTopologyChanges() {
        val voiceAccount = "gvoice:1234567890abcdef"
        val manualPhone = "+12025550101"
        val autoPhone = "+12025550102"
        val manualVoicePerson = ChatParticipant("$voiceAccount:person:$manualPhone", "Manual Person", phone = manualPhone)
        val autoVoicePerson = ChatParticipant("$voiceAccount:person:$autoPhone", "Auto Person", phone = autoPhone)
        val self = ChatParticipant("me", "Me", isSelf = true)

        val gmManual = chat("google-direct:m1", 1, unread = 1)
        val gvManual = ChatSummary(
            id = "$voiceAccount:t.m1", accountId = voiceAccount, title = "Manual Person", network = "Google Voice", type = "single",
            lastActivity = now.plusSeconds(120), preview = message("$voiceAccount:t.m1", "gv-1", 2),
            participants = listOf(self, manualVoicePerson), participantCount = 2,
        )
        val gmAuto = chat("google-direct:auto", 1, unread = 0)
        val autoCall = ChatSummary(
            id = "$voiceAccount:c.auto1", accountId = voiceAccount, title = "Auto Person", network = "Google Voice", type = "single",
            lastActivity = now.plusSeconds(180), unreadCount = 1, isCallHistory = true,
            preview = ChatMessage(id = "ac-1", chatId = "$voiceAccount:c.auto1", timestamp = now.plusSeconds(180), callKind = "missed"),
            participants = listOf(self, autoVoicePerson), participantCount = 2,
        )

        val rows = RowList()
        rows.changedHere(gmManual.id, gmManual)
        rows.changedHere(gvManual.id, gvManual)
        rows.changedHere(gmAuto.id, gmAuto)
        rows.changedHere(autoCall.id, autoCall)

        val callerHash = VoiceLinkIndex.callerHash(autoPhone)
        val mergesRow = MergeEdits.create(null, "merged:m1", "Manual", listOf(gmManual, gvManual).map(MergeEdits::snapshot))
        val voiceLinksRow = com.natvlabs.messagelink.protocol.RowJson.encodeToJsonElement(
            VoiceLinkIndex.serializer(),
            VoiceLinkIndex(enabled = listOf("1234567890abcdef"), targets = mapOf(callerHash to gmAuto.id)),
        )
        val view = SharedView(mapOf(SharedKeys.Merges.keyOf(profile) to mergesRow, SharedKeys.VoiceLinks.keyOf(profile) to voiceLinksRow), profile)
        val drawing = RowDrawing()
        fun frame(v: SharedView = view) = drawing.frame(RowDrawing.Snapshot(v, rows, emptyMap(), emptyMap(), emptySet(), emptyMap(), now), Parts())

        // Initial topology: manual merge + automatic voice link.
        val f1 = frame()
        assertEquals("merged:m1", f1.listIdOf(gmManual.id))
        assertEquals(gmAuto.id, f1.listIdOf(autoCall.id))
        assertEquals(1, f1.row("merged:m1")!!.unread)
        assertEquals(1, f1.row(gmAuto.id)!!.unread)

        // 1. Same merge shape update (unreadCount, preview, lastActivity): topologyVersion unchanged, member summaries still refreshed!
        val topoBefore = rows.topologyVersion
        val updatedGm = gmManual.copy(unreadCount = 4, lastActivity = now.plusSeconds(300), preview = message(gmManual.id, "gm-new", 5))
        rows.changedHere(gmManual.id, updatedGm)
        assertEquals("same-shape update keeps topologyVersion", topoBefore, rows.topologyVersion)
        val f2 = frame()
        val updatedRow = f2.row("merged:m1")!!
        assertEquals(4, updatedRow.unread)
        assertEquals(updatedGm.lastActivity, updatedRow.lastActivity)
        assertTrue(updatedRow.messages.any { it.id == "gm-new" })
        // Second same-shape update after row() refreshed byListId alone, followed by all() then row(): byListId must stay in sync with all().
        val updatedGm2 = updatedGm.copy(unreadCount = 7, lastActivity = now.plusSeconds(330), preview = message(gmManual.id, "gm-newest", 6))
        rows.changedHere(gmManual.id, updatedGm2)
        assertEquals("second same-shape update keeps topologyVersion", topoBefore, rows.topologyVersion)
        val f3 = frame()
        assertEquals(7, f3.all().single { it.id == "merged:m1" }.unread)
        assertEquals(7, frame().row("merged:m1")!!.unread)
        assertEquals(7, drawing.merged("merged:m1", view, rows)!!.members.first { it.id == gmManual.id }.unreadCount)

        // 2. Adding a folded Voice call record invalidates topology and folds into manual merge.
        val foldedCall = ChatSummary(
            id = "$voiceAccount:c.m1", accountId = voiceAccount, title = "Manual Person", network = "Google Voice", type = "single",
            lastActivity = now.plusSeconds(360), isCallHistory = true,
            preview = ChatMessage(id = "mc-1", chatId = "$voiceAccount:c.m1", timestamp = now.plusSeconds(360), callKind = "missed"),
            participants = listOf(self, manualVoicePerson), participantCount = 2,
        )
        rows.changedHere(foldedCall.id, foldedCall)
        assertTrue(rows.topologyVersion > topoBefore)
        assertEquals("merged:m1", frame().listIdOf(foldedCall.id))

        // 3. Marking folded call as spam removes it from the manual merge.
        rows.changedHere(foldedCall.id, foldedCall.copy(isSpam = true))
        assertEquals(foldedCall.id, frame().listIdOf(foldedCall.id))

        // 4. Deleting the folded call removes it cleanly.
        rows.changedHere(foldedCall.id, null)
        assertNull(frame().row(foldedCall.id))

        // 5. Changing autoCall preview.callKind from "missed" to "answered" dissolves auto voice link.
        rows.changedHere(autoCall.id, autoCall.copy(preview = autoCall.preview!!.copy(callKind = "answered")))
        assertEquals(autoCall.id, frame().listIdOf(autoCall.id))
        assertNull(drawing.merged(gmAuto.id, view, rows))

        // Restore missed call, then mark auto owner isReadOnly -> dissolves auto voice link.
        rows.changedHere(autoCall.id, autoCall)
        assertEquals(gmAuto.id, frame().listIdOf(autoCall.id))
        rows.changedHere(gmAuto.id, gmAuto.copy(isReadOnly = true))
        assertEquals(autoCall.id, frame().listIdOf(autoCall.id))
        rows.changedHere(gmAuto.id, gmAuto)
        assertEquals(gmAuto.id, frame().listIdOf(autoCall.id))

        // 6. Changing SharedView (excluding caller) invalidates topology cache immediately.
        val excluded = SharedView(
            mapOf(
                SharedKeys.Merges.keyOf(profile) to MergeEdits.excludeCaller(mergesRow, callerHash),
                SharedKeys.VoiceLinks.keyOf(profile) to voiceLinksRow,
            ),
            profile,
        )
        assertEquals(autoCall.id, frame(excluded).listIdOf(autoCall.id))
    }

    /** LiveInbox.timerExpired returns only rows whose snooze or timed mute expired at [now], or that currently show typing. */
    @Test
    fun timerExpiredSelectsOnlyRowsWithDueTimeDependentState() {
        fun row(id: String, snoozedUntil: Instant? = null, muted: Boolean = false, mutedUntil: Instant? = null, typing: Boolean = false) =
            com.natvlabs.messagelink.model.Chat(
                id = id, title = id, people = emptyList(), members = emptyList(), messages = emptyList(),
                snoozed = snoozedUntil != null, snoozedUntil = snoozedUntil,
                muted = muted, mutedUntil = mutedUntil,
                typing = if (typing) listOf(com.natvlabs.messagelink.model.Person("p", "P", 0)) else emptyList(),
            )
        val rows = listOf(
            row("plain"),
            row("indefinite-mute", muted = true, mutedUntil = null),
            row("future-snooze", snoozedUntil = now.plusSeconds(1)),
            row("future-mute", muted = true, mutedUntil = now.plusSeconds(60)),
            row("due-snooze", snoozedUntil = now),
            row("past-snooze", snoozedUntil = now.minusSeconds(5)),
            row("due-mute", muted = true, mutedUntil = now),
            row("typing", typing = true),
        )
        assertEquals(emptyList<String>(), LiveInbox.timerExpired(rows.take(4), now))
        assertEquals(listOf("due-snooze", "past-snooze", "due-mute", "typing"), LiveInbox.timerExpired(rows, now))
    }
}
