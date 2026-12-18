package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.protocol.ChatMessage
import com.natvlabs.messagelink.protocol.ChatParticipant
import com.natvlabs.messagelink.protocol.ChatSummary
import com.natvlabs.messagelink.protocol.SharedKeys
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.boolean
import kotlinx.serialization.json.contentOrNull
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.File
import java.time.Instant

/**
 * A merge's read held to the harness's table of cases (tests/MessageLink.ContractTests/Fixtures/merge-read-cases.json, which MergeReadChecks holds the
 * PC's MergedConversations to): the same members are reached, each up to the same message for the phone's open, its Mark as read and the car's.
 */
class MergedConversationTest {
    private val at = Instant.parse("2026-11-29T12:00:00Z")

    @Test
    fun theTableOfCasesGivesEachReadsMembersAndMessages() {
        val file = File("../../tests/MessageLink.ContractTests/Fixtures/merge-read-cases.json")
        val cases = Json.parseToJsonElement(file.readText()).jsonObject.getValue("cases").jsonArray.map { it.jsonObject }
        assertTrue("the table is there", cases.size >= 15)
        for (case in cases) {
            val name = case.getValue("name").jsonPrimitive.content
            val sources = case.getValue("members").jsonArray.map { it.jsonObject }
            val members = sources.map(::memberOf)
            val listed = members.filterIndexed { i, _ -> sources[i]["listed"]?.jsonPrimitive?.boolean != false }.associateBy { it.id }
            val copies = sources.withIndex().mapNotNull { (i, source) -> source["copy"]?.let { members[i].id to it.jsonArray.map { m -> messageOf(members[i].id, m.jsonObject) } } }.toMap()
            val merge = MergedConversation.of(MergeRow(id = "merged:case", members = members), listed)
            val expect = case.getValue("expect").jsonObject
            assertEquals(name, expect.getValue("reached").jsonArray.map { it.jsonPrimitive.content }, merge.toRead.map { it.title })
            for ((member, readers) in expect["upTo"]?.jsonObject.orEmpty()) {
                for ((reader, key) in listOf(MergedConversation.Reader.Opening to "open", MergedConversation.Reader.MarkAsRead to "markAsRead", MergedConversation.Reader.Car to "car")) {
                    val read = merge.reads(reader) { copies[it] }.single { it.chat.title == member }
                    assertEquals("$name: $member by $key", readers.jsonObject.getValue(key).jsonPrimitive.contentOrNull, read.upTo?.id)
                }
            }
        }
    }

    /**
     * A member the device holds no row of marks the merge with its own mark as unread only where the rows are the inbox cache's newest (the car, the
     * notifications): it may still be on the phone's list. On the whole list it is not shown, so its mark does not count (conversation-preferences-cases.json).
     */
    @Test
    fun aMemberNotHeldMarksTheMergeOnlyWhereTheRowsAreTheNewest() {
        val profile = SharedKeys.profileOf("merged-conversation")!!
        val held = chat("google-direct:held")
        val older = chat("messenger:older")
        val view = SharedView(mapOf(PreferenceRows.key(profile, older.id, "MarkedUnread") to PreferenceRows.on()), profile)
        val merge = MergeRow(id = "merged:a", members = listOf(held, older))
        val rows = mapOf(held.id to held)
        assertFalse(MergedConversation.of(merge, rows).preferences(view, at).markedUnread)
        assertTrue(MergedConversation.of(merge, rows, MergedConversation.Rows.Newest).preferences(view, at).markedUnread)
        // Either way the member is the merge's saved copy, never read from here.
        assertEquals(listOf(held.id), MergedConversation.of(merge, rows, MergedConversation.Rows.Newest).toRead.map { it.id })
    }

    /** A merge is found by its own id or by any member's, the Voice conversations it folds in included, as the list shows them. */
    @Test
    fun aMergeIsFoundByAnyMemberTheListFoldsIn() {
        val profile = SharedKeys.profileOf("merged-conversation")!!
        val people = listOf(ChatParticipant("me", "Me", isSelf = true), ChatParticipant("p", "Person"))
        val texts = chat("google-direct:texts")
        val call = chat("gvoice:me:c.p").copy(network = "Google Voice", accountId = "me", type = "single", participants = people, isCallHistory = true)
        val voiceTexts = call.copy(id = "gvoice:me:t.p", isCallHistory = false)
        val row = MergeEdits.create(null, "merged:p", "P", listOf(texts, call).map(MergeEdits::snapshot))
        val view = SharedView(mapOf(SharedKeys.Merges.keyOf(profile) to row), profile)
        val chats = listOf(texts, call, voiceTexts).associateBy { it.id }
        assertEquals("merged:p", MergedConversation.holding(voiceTexts.id, view, chats)?.id)
        assertEquals("merged:p", MergedConversation.holding("merged:p", view, chats)?.id)
        assertEquals(null, MergedConversation.holding("google-direct:other", view, chats))
        assertTrue(MergedConversation.holding(voiceTexts.id, view, chats)!!.holds(voiceTexts.id))
    }

    @Test
    fun automaticCallsKeepOnlyGoogleMessagesForTextsAndRememberUnmerge() {
        val profile = SharedKeys.profileOf("merged-conversation")!!
        val text = chat("google-direct:1").copy(isMuted = true, isPinned = true, isArchived = true)
        val number = "+12025550110"
        val account = "gvoice:1234567890abcdef"
        val call = chat("$account:mail").copy(accountId = account, network = "Google Voice", type = "single",
            participants = listOf(com.natvlabs.messagelink.protocol.ChatParticipant("$account:person:$number", phone = number)),
            isCallHistory = true, preview = ChatMessage(id = "mail", callKind = "voicemail"), unreadCount = 1, lastActivity = at.minusSeconds(60))
        val voiceText = call.copy(id = "$account:t.other", isCallHistory = false, preview = null)
        val key = SharedKeys.VoiceLinks.keyOf(profile)
        val caller = com.natvlabs.messagelink.protocol.Hex.upper(java.security.MessageDigest.getInstance("SHA-256").digest(number.toByteArray()))
        val row = Json.parseToJsonElement("""{"Enabled":["1234567890abcdef"],"Targets":{"$caller":"${text.id}"},
            "Unread":[{"Owner":"${text.id}","Chat":"$account:older","Message":"old","At":"2026-01-01T00:00:00Z","Kind":"missed"}]}""")
        val view = SharedView(mapOf(key to row, PreferenceRows.key(profile, text.id, "Muted") to PreferenceRows.on(),
            PreferenceRows.key(profile, text.id, "Pinned") to PreferenceRows.on()), profile)
        val preview = requireNotNull(call.preview)
        for (invalid in listOf(preview.copy(isDeleted = true), preview.copy(isHidden = true), preview.copy(id = ""))) {
            val rows = mapOf(text.id to text, call.id to call.copy(preview = invalid))
            assertTrue(view.links.copy(unread = emptyList()).groups(rows, emptyList()).isEmpty())
        }
        val chats = listOf(text, call, voiceText).associateBy { it.id }
        val merge = MergedConversation.all(view, chats).single()
        assertEquals(text.id, merge.id)
        assertEquals(listOf(text.id, call.id), merge.ids)
        assertEquals(listOf(text.id), merge.members.filterNot(MergeEdits::isCall).map { it.id })
        assertTrue(merge.preferences(view, at).muted)
        assertTrue(merge.preferences(view, at).pinned)
        assertTrue(merge.preferences(view, at).archived)
        val inbox = OfflineInbox(Remembered(listOf(text, call), mapOf(key to row), profile = profile))
        assertTrue(com.natvlabs.messagelink.car.CarConversations.pick(inbox).isEmpty())
        assertEquals(listOf(text.id, call.id, "$account:older"), merge.reads(MergedConversation.Reader.Opening) { null }.map { it.chat.id })
        val packed = java.io.ByteArrayOutputStream()
        java.util.zip.GZIPOutputStream(packed).use { it.write(row.toString().toByteArray()) }
        val encoded = kotlinx.serialization.json.JsonPrimitive(java.util.Base64.getEncoder().encodeToString(packed.toByteArray()))
        assertEquals(view.links, VoiceLinkIndex.decode(encoded))
        val changed = MergeEdits.excludeCaller(null, caller)
        assertTrue(MergedConversation.all(SharedView(mapOf(key to row, SharedKeys.Merges.keyOf(profile) to changed), profile), chats).isEmpty())
    }

    /** Voice person indexing preserves exact multiplicity, spam exclusion, and chats iteration order across multiple Voice members. */
    @Test
    fun voiceIndexingMatchesSameVoicePersonMultiplicityAndOrder() {
        val profile = SharedKeys.profileOf("merged-voice-multiplicity")!!
        val self = ChatParticipant("me", "Me", isSelf = true)
        val pA = ChatParticipant("a", "A")
        val pB = ChatParticipant("b", "B")

        fun gv(id: String, participants: List<ChatParticipant>, spam: Boolean = false) = chat(id).copy(
            network = "Google Voice", accountId = "gv:1", type = "single", participants = participants, isSpam = spam,
        )

        val vDup = gv("gv:1:t.dup", listOf(self, pA, pA))
        val vPair = gv("gv:1:t.pair", listOf(self, pA, pB))
        val vPairReversed = gv("gv:1:c.pair-rev", listOf(self, pB, pA))
        val vDupCall = gv("gv:1:c.dup", listOf(self, pA, pA))
        val vSpam = gv("gv:1:c.spam", listOf(self, pA, pA), spam = true)
        val vEmpty = gv("gv:1:c.empty", listOf(self))

        assertEquals(MergeEdits.voicePersonKey(vPair), MergeEdits.voicePersonKey(vPairReversed))
        assertTrue(MergeEdits.voicePersonKey(vDup) != MergeEdits.voicePersonKey(vPair))
        assertEquals(null, MergeEdits.voicePersonKey(vEmpty))

        val row = MergeEdits.create(null, "merged:two", "Two", listOf(vDup, vPair).map(MergeEdits::snapshot))
        val view = SharedView(mapOf(SharedKeys.Merges.keyOf(profile) to row), profile)
        // Put vPairReversed before vDupCall in chats to verify iteration order is preserved when a merge has two Voice keys.
        val chats = linkedMapOf(
            vDup.id to vDup,
            vPair.id to vPair,
            vPairReversed.id to vPairReversed,
            vSpam.id to vSpam,
            vDupCall.id to vDupCall,
            vEmpty.id to vEmpty,
        )
        val resolved = MergedConversation.all(view, chats).single()
        assertEquals(listOf(vDup.id, vPair.id, vPairReversed.id, vDupCall.id), resolved.ids)
    }

    private fun chat(id: String) = ChatSummary(id = id, title = id, network = "Google Messages", lastActivity = at,
        preview = ChatMessage(id = "$id-last", chatId = id, text = "Synthetic words", timestamp = at))

    // As MergeReadChecks makes each member: a text on Google Messages, or a call record on Google Voice.
    private fun memberOf(source: JsonObject): ChatSummary {
        val name = source.getValue("name").jsonPrimitive.content
        val call = source["call"]?.jsonPrimitive?.contentOrNull
        val id = if (call != null) "gvoice:case:c.$name" else "google-direct:case-$name"
        val activity = time(source, "at") ?: at
        val line = source["preview"]?.takeIf { it !is JsonNull }?.jsonObject
        val preview = ChatMessage(id = line?.get("id")?.jsonPrimitive?.content ?: "m-$name", chatId = id, senderId = "person-$name",
            timestamp = line?.let { time(it, "at") } ?: activity, sortKey = "0001", text = if (call == null) "Synthetic words" else null,
            type = if (call == null) "text" else "system", isOutgoing = line?.let { flag(it, "outgoing") } ?: false, callKind = call)
        return ChatSummary(id = id, accountId = "case", title = name, network = if (call != null) "Google Voice" else "Google Messages", type = "single",
            lastActivity = activity, isSpam = flag(source, "spam"), isCallHistory = call != null, preview = preview,
            participants = listOf(ChatParticipant("person-$name", "Synthetic $name")), participantCount = 1)
    }

    private fun messageOf(chatId: String, source: JsonObject) = ChatMessage(id = source.getValue("id").jsonPrimitive.content, chatId = chatId,
        timestamp = time(source, "at") ?: at, sortKey = "0001", text = "Synthetic words", type = "text", isOutgoing = flag(source, "outgoing"),
        isHidden = flag(source, "hidden"))

    private fun flag(item: JsonObject, name: String) = item[name]?.jsonPrimitive?.boolean ?: false
    private fun time(item: JsonObject, name: String) = item[name]?.jsonPrimitive?.contentOrNull?.let(Instant::parse)
}
