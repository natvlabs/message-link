package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.protocol.ChatMessage
import com.natvlabs.messagelink.protocol.ChatParticipant
import com.natvlabs.messagelink.protocol.ChatSummary
import com.natvlabs.messagelink.protocol.SharedKeys
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.boolean
import kotlinx.serialization.json.buildJsonArray
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.contentOrNull
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import kotlinx.serialization.json.put
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.File
import java.time.Instant

/**
 * Which Google Voice calls show inside which Google Messages conversation, held to the harness's table of cases
 * (tests/MessageLink.ContractTests/Fixtures/voice-link-cases.json, which VoiceLinkChecks holds the PC's MergedConversations to): the server's index and the
 * merges as the shared rows hold them, over the rows the phone holds.
 */
class VoiceLinkTest {
    private val at = Instant.parse("2026-12-20T12:00:00Z")
    private val caller = "+12025550110"
    private val sam = "google-direct:sam"
    private val profile = SharedKeys.profileOf("voice-link-cases")!!

    @Test
    fun theTableOfCasesGivesThePcsLinks() {
        val table = Json.parseToJsonElement(File("../../tests/MessageLink.ContractTests/Fixtures/voice-link-cases.json").readText()).jsonObject
        val callers = table.getValue("callers").jsonObject.mapValues { it.value.jsonPrimitive.content }
        val cases = table.getValue("cases").jsonArray.map { it.jsonObject }
        assertTrue("the table is there", cases.size >= 40)
        for (case in cases) {
            val name = word(case.only("name enabled targets texts calls unread merges unmerged expect"), "name")!!
            val texts = case["texts"]?.jsonArray?.map { textOf(it.jsonObject) } ?: listOf(textOf(JsonObject(emptyMap())))
            val rows = (texts + list(case, "calls").map { it.jsonObject }.map { voiceOf(word(it, "id")!!, it) }).associateBy { it.id }
            val targets = case["targets"]?.jsonObject?.entries?.associate { callers.getValue(it.key) to it.value.jsonPrimitive.content } ?: mapOf(callers.getValue(caller) to sam)
            val index = buildJsonObject {
                put("Enabled", case["enabled"] ?: buildJsonArray { add(JsonPrimitive("0123456789abcdef")) })
                put("Exceptions", buildJsonArray { })
                put("Targets", JsonObject(targets.mapValues { JsonPrimitive(it.value) }))
                put("Unread", buildJsonArray {
                    for (point in list(case, "unread").map { it.jsonObject.only("owner chat") }) add(buildJsonObject {
                        put("Owner", point.getValue("owner")); put("Chat", point.getValue("chat")); put("Message", "event"); put("At", at.toString()); put("Kind", "missed")
                    })
                })
            }
            var merges: JsonElement? = null
            for ((i, members) in list(case, "merges").withIndex())
                merges = MergeEdits.create(merges, "merged:$i", "Synthetic merge", members.jsonArray.map { it.jsonPrimitive.content }.map { MergeEdits.snapshot(rows[it] ?: unlisted(it)) })
            fun view() = SharedView(listOfNotNull(SharedKeys.VoiceLinks.keyOf(profile) to index, merges?.let { SharedKeys.Merges.keyOf(profile) to it }).toMap(), profile)
            // Taken apart as the phone does it (LiveInbox.unmerge): the caller, by the hash the index files it under.
            for (id in list(case, "unmerged").map { it.jsonPrimitive.content }) merges = MergeEdits.excludeCaller(merges, view().links.caller(id)!!)
            val shown = MergedConversation.all(view(), rows).filter { it.merge.voiceCalls != null }.associate { merge ->
                assertEquals("$name: the texts come first", merge.id, merge.ids.first())
                // A read reaches the texts, every call held and then the unread ones that are not, so one told twice shows here.
                merge.id to (merge.ids.drop(1).sorted() to merge.toRead.map { it.id }.drop(merge.ids.size).sorted())
            }
            val expect = case.getValue("expect").jsonObject.mapValues { (_, links) -> words(links.jsonObject.only("calls unlisted"), "calls") to words(links.jsonObject, "unlisted") }
            assertEquals(name, expect, shown)
        }
    }

    // A merge's member the phone holds no row of, as the merge saved it.
    private fun unlisted(id: String) = if (id.startsWith("gvoice:")) voiceOf(id, JsonObject(emptyMap()))
        else row(id, if (id.startsWith("messenger:")) "Messenger" else "Instagram", listOf(ChatParticipant("person", "Sam")))

    private fun textOf(source: JsonObject): ChatSummary {
        val number = word(source.only("id number group spam readOnly"), "number") ?: caller
        return row(word(source, "id") ?: sam, "Google Messages", listOf(ChatParticipant(number, "Sam", isSelf = false, phone = number)))
            .copy(type = if (flag(source, "group")) "group" else "single", isSpam = flag(source, "spam"), isReadOnly = flag(source, "readOnly"))
    }

    // As the server files a Voice row (GoogleVoiceModels.Map): every id under its account, a person by number, and a thread named t. a text conversation.
    private fun voiceOf(id: String, source: JsonObject): ChatSummary {
        source.only("id people kind outgoing hidden deleted noMessage spam group")
        val account = id.split(':').take(2).joinToString(":")
        fun person(number: String, self: Boolean) = ChatParticipant("$account:person:$number", "Sam", isSelf = self, phone = number)
        val people = source["people"]?.jsonArray?.map { it.jsonObject.only("number self") }?.map { person(word(it, "number")!!, flag(it, "self")) } ?: listOf(person(caller, self = false))
        return row(id, "Google Voice", people).copy(accountId = account, unreadCount = 1, type = if (flag(source, "group")) "group" else "single",
            isSpam = flag(source, "spam"), isCallHistory = !id.startsWith("$account:t."),
            preview = ChatMessage(id = if (flag(source, "noMessage")) "" else "$id:event", chatId = id, timestamp = at, sortKey = "0001", type = "system",
                isOutgoing = flag(source, "outgoing"), isDeleted = flag(source, "deleted"), isHidden = flag(source, "hidden"), callKind = word(source, "kind") ?: "missed"))
    }

    private fun row(id: String, network: String, people: List<ChatParticipant>) = ChatSummary(id = id, accountId = "account", title = "Sam", network = network,
        type = "single", lastActivity = at, participants = people, participantCount = people.size)

    private fun list(item: JsonObject, name: String) = item[name]?.jsonArray.orEmpty()
    private fun words(item: JsonObject, name: String) = list(item, name).map { it.jsonPrimitive.content }.sorted()
    private fun word(item: JsonObject, name: String) = item[name]?.jsonPrimitive?.contentOrNull
    private fun flag(item: JsonObject, name: String) = item[name]?.jsonPrimitive?.boolean ?: false
}
