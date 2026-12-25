package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.protocol.ChatMessage
import com.natvlabs.messagelink.protocol.ChatParticipant
import com.natvlabs.messagelink.protocol.ChatSummary
import com.natvlabs.messagelink.protocol.RowJson
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.contentOrNull
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import org.junit.Assert.assertEquals
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.File
import java.time.Instant

/**
 * What leaves a merged conversation with the one taken out, held to the harness's table of cases
 * (tests/MessageLink.ContractTests/Fixtures/merge-remove-cases.json, which MergeEditChecks holds the PC's MergedConversations to).
 */
class MergeRemoveTest {
    private val at = Instant.parse("2026-12-24T12:00:00Z")
    private val id = "merged:00112233445566778899aabbccddeeff"

    @Test
    fun theTableOfCasesTakesOutWhatThePcTakesOut() {
        val table = Json.parseToJsonElement(File("../../tests/MessageLink.ContractTests/Fixtures/merge-remove-cases.json").readText()).jsonObject
        val chats = table.getValue("chats").jsonObject.mapValues { rowOf(it.value.jsonObject.only("id person")) }
        val cases = table.getValue("cases").jsonArray.map { it.jsonObject }
        assertTrue("the table is there", cases.size >= 20)
        // Every case that fails is named, so one run says which rules differ.
        val wrong = cases.mapNotNull { case -> runCatching { hold(case, chats) }.exceptionOrNull()?.message }
        assertEquals("${wrong.size} of ${cases.size} cases:\n${wrong.joinToString("\n")}\n", 0, wrong.size)
    }

    private fun hold(case: JsonObject, chats: Map<String, ChatSummary>) {
        val name = case.only("name members listed sendUsing alwaysSendWith remove expect refused").getValue("name").jsonPrimitive.content
        fun all(of: JsonObject, key: String) = of.getValue(key).jsonArray.map { chats.getValue(it.jsonPrimitive.content) }
        fun one(of: JsonObject, key: String) = of[key]?.jsonPrimitive?.contentOrNull?.let { chats.getValue(it).id }
        val members = all(case, "members")
        val listed = (if ("listed" in case) all(case, "listed") else members).associateBy { it.id }
        val made = MergeEdits.groups(MergeEdits.create(null, id, "Synthetic", members.map(MergeEdits::snapshot))).single()
        val choices = mapOf("SendingRoute" to "sendUsing", "PinnedRoute" to "alwaysSendWith").mapValues { (_, key) ->
            one(case, key)?.let { JsonObject(mapOf("ChatId" to JsonPrimitive(it))) } ?: JsonNull
        }
        val before = JsonArray(listOf(JsonObject(made + choices)))
        val remove = one(case, "remove")!!
        if ("refused" in case) {
            val words = assertThrows(name, EditRefused::class.java) { MergeEdits.remove(before, id, remove, listed) }.message
            assertEquals(name, "A merged conversation keeps at least two conversations. Unmerge it instead.", words)
            return
        }
        val expect = case.getValue("expect").jsonObject.only("members left sendUsing alwaysSendWith")
        val left = MergeEdits.leaving(before, id, remove, listed)
        val after = MergeEdits.remove(before, id, remove, listed)
        assertEquals("$name: stays", all(expect, "members").map { it.id }, MergeEdits.memberIds(after, id))
        assertEquals("$name: left", all(expect, "left").map { it.id }.sorted(), left.sorted())
        val merge = RowJson.decodeFromJsonElement(MergeRow.serializer(), MergeEdits.groups(after).single())
        assertEquals("$name: still shown", emptyList<String>(), MergedConversation.of(merge, listed).ids.filter { it in left })
        assertEquals("$name: Send using", one(expect, "sendUsing"), merge.sendingRoute?.chatId)
        assertEquals("$name: Always send with", one(expect, "alwaysSendWith"), merge.pinnedRoute?.chatId)
        // Everything else goes back as it was, the saved copies of the members that stay included.
        val (was, now) = MergeEdits.groups(before).single() to MergeEdits.groups(after).single()
        val stay = was.getValue("Members").jsonArray.filter { it.jsonObject.getValue("Id").jsonPrimitive.content !in left }
        val changed = mapOf("Members" to JsonArray(stay)) + listOf("SendingRoute", "PinnedRoute").associateWith { now[it] ?: JsonNull }
        assertEquals("$name: the rest of the merge", JsonObject(was + changed), now)
    }

    // A Google Voice row as the server files it (GoogleVoiceModels.Map): every id under its account, a person by number, and a thread named t. a text
    // conversation.
    private fun rowOf(source: JsonObject): ChatSummary {
        val id = source.getValue("id").jsonPrimitive.content
        fun row(network: String, account: String, person: ChatParticipant, call: Boolean = false) = ChatSummary(id = id, accountId = account, title = "Synthetic",
            network = network, type = "single", lastActivity = at, participants = listOf(person), participantCount = 1, isCallHistory = call,
            preview = ChatMessage(id = "$id:event", chatId = id, timestamp = at, sortKey = "0001", type = if (call) "system" else "text", callKind = if (call) "missed" else null))
        if (!id.startsWith("gvoice:")) return row(when (id.substringBefore(':')) { "google-direct" -> "Google Messages"; "messenger" -> "Messenger"; else -> "Instagram" },
            "account", ChatParticipant("$id:person", "Synthetic person", isSelf = false))
        val account = id.split(':').take(2).joinToString(":")
        val number = source["person"]?.jsonPrimitive?.content ?: "+12025550110"
        return row("Google Voice", account, ChatParticipant("$account:person:$number", "Synthetic person", isSelf = false, phone = number), call = !id.startsWith("$account:t."))
    }
}
