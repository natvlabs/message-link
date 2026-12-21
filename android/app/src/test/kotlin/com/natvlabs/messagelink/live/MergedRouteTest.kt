package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.protocol.ChatMessage
import com.natvlabs.messagelink.protocol.ChatSummary
import com.natvlabs.messagelink.protocol.MessageDelivery
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.boolean
import kotlinx.serialization.json.contentOrNull
import kotlinx.serialization.json.int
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
 * The merged route, held to the harness's table of cases (tests/MessageLink.ContractTests/Fixtures/merged-route-cases.json, which MergedRouteChecks holds
 * the PC's MergedRoute to), and what only the phone's rule does: a choice ended by a list preview, and how far back it looks.
 */
class MergedRouteTest {
    private val at = Instant.parse("2026-11-30T12:00:00Z")
    private fun minute(n: Int) = at.plusSeconds(60L * n)
    private fun chat(id: String, network: String, minute: Int) = ChatSummary(id = id, accountId = "account", title = "Pat", network = network, lastActivity = minute(minute))
    private val google = chat("google:pat", "Google Messages", 1)
    private val messenger = chat("messenger:pat", "Messenger", 2)
    private val voice = chat("gvoice:pat", "Google Voice", 3)
    private val routes = listOf(google, messenger, voice)

    private fun said(route: ChatSummary, id: String, minute: Int) =
        ChatMessage(id, route.id, "person", "Pat", minute(minute), "%06d".format(minute) + id, "hi", "text")
    private fun sent(route: ChatSummary, id: String, minute: Int) = said(route, id, minute).copy(senderId = "self", isOutgoing = true)

    private val plain = MergeRow(id = "merged:pat", title = "Pat", members = routes)
    private val pinned = plain.copy(pinnedRoute = PinnedRoute(voice.id, at))
    private val chosen = plain.copy(sendingRoute = RouteChoice(messenger.id, minute(10)))
    private val voiceWaits: (ChatSummary) -> Boolean = { it.id == voice.id }

    private fun of(merge: MergeRow? = plain, routes: List<ChatSummary> = this.routes, signIn: (ChatSummary) -> Boolean = { false },
        loaded: List<ChatMessage> = emptyList()) = MergedRoute.of(merge, routes, signIn, loaded)

    @Test fun theTableOfCasesGivesThePcsRoute() {
        val table = Json.parseToJsonElement(File("../../tests/MessageLink.ContractTests/Fixtures/merged-route-cases.json").readText()).jsonObject
        fun cases(name: String) = table.getValue(name).jsonArray.map { it.jsonObject }
        val reached = HashSet<MergedRouteBasis>()
        for (case in cases("cases")) {
            case.only("name pin choice members loaded sending expect")
            val differs = case["members"]?.jsonObject?.only("google-direct:pat messenger:pat gvoice:pat").orEmpty()
            val choice = case["choice"]?.jsonObject?.only("member at")?.let { RouteChoice(word(it, "member")!!, time(it, "at")) }
            val members = listOf(chat("google-direct:pat", "Google Messages", 1), messenger, voice).map { memberOf(it, differs[it.id]?.jsonObject) }
            val merge = plain.copy(members = members, pinnedRoute = word(case, "pin")?.let { PinnedRoute(it, at) }, sendingRoute = choice)
            val route = MergedRoute.of(merge, members.filter { !MergeEdits.isCall(it) && !it.isReadOnly }, { flag(differs[it.id]?.jsonObject, "waits") }, messages(case, "loaded"),
                list(case, "sending").map { it.only("on at refused") }.map { MergedSending(word(it, "on")!!, time(it, "at"), flag(it, "refused")) })
            route?.let { reached += it.basis }
            val had = route?.let { answer(it.chatId, it.basis.name, it.waitingPin, it.heard?.id, it.lastSent, it.choice) }
            val expect = case.getValue("expect").takeIf { it !is JsonNull }?.jsonObject?.only("member basis waitingPin heard lastSent")
            // The choice comes with the route it is behind, and with no other.
            assertEquals(word(case, "name"), expect?.let { answer(word(it, "member"), word(it, "basis"), word(it, "waitingPin"), word(it, "heard"),
                it["lastSent"]?.jsonObject?.only("member at message")?.let { sent -> MergedSent(word(sent, "member")!!, time(sent, "at"), word(sent, "message")?.let { id -> said(google, id, 0) }) },
                choice.takeIf { _ -> word(it, "basis") == "Chosen" }) }, had)
        }
        assertEquals("every basis is in the table", MergedRouteBasis.entries.toSet(), reached)
        for (case in cases("choiceTimes")) assertEquals(word(case.only("name now seen expect"), "name"), time(case, "expect"), MergedRoute.choiceTime(time(case, "now"), messages(case, "seen")))
        for (case in cases("carried")) assertEquals(word(case.only("name choice now shown added expect"), "name"), RouteChoice(messenger.id, time(case, "expect")),
            MergedRoute.carried(RouteChoice(messenger.id, time(case, "choice")), time(case, "now"), messages(case, "shown"), messages(case, "added")))
        assertTrue("the table is there", cases("cases").size >= 40 && cases("choiceTimes").size >= 4 && cases("carried").size >= 6)
    }

    /** The PC ends a choice in the merge as a text arrives and reads a preview apart from it, so this is not in the table. */
    @Test fun aNewerIncomingPreviewEndsSendUsing() {
        of(chosen, routes = listOf(google.copy(preview = said(google, "p", 12)), messenger, voice))!!.let {
            assertEquals(MergedRouteBasis.Answered, it.basis); assertEquals("google:pat", it.chatId)
        }
        // The newer incoming text that ended the choice is where the person last wrote, a preview too, over an older one read elsewhere.
        of(chosen, routes = listOf(google.copy(preview = said(google, "p", 12)), messenger, voice), loaded = listOf(said(voice, "older", 5)))!!.let {
            assertEquals(MergedRouteBasis.Answered, it.basis); assertEquals("google:pat", it.chatId)
        }
    }

    // A service whose clock runs ahead of the phone's: its text already on screen is stamped later than a Send using choice
    // made after it, which would end the choice at once. A choice, a pin taken off and an added conversation each count from
    // past what was shown (MergedRoute.choiceTime).
    @Test fun aChoiceCountsFromPastWhatWasShownWhenAServiceClockRunsAhead() {
        val now = minute(10)
        val shown = listOf(said(google, "ahead", 15), said(messenger, "older", 3))
        fun merge(row: kotlinx.serialization.json.JsonElement) =
            com.natvlabs.messagelink.protocol.RowJson.decodeFromJsonElement(kotlinx.serialization.builtins.ListSerializer(MergeRow.serializer()), row).single()
        val made = MergeEdits.create(null, "merged:pat", "Pat", routes.map(MergeEdits::snapshot))
        val chose = merge(MergeEdits.chooseRoute(made, "merged:pat", messenger.id, now, shown))
        assertEquals(MergedRouteBasis.Chosen, of(chose, loaded = shown)?.basis)
        val unpinned = merge(MergeEdits.unpinRoute(MergeEdits.pinRoute(made, "merged:pat", messenger.id, now), "merged:pat", now, shown))
        assertEquals(MergedRouteBasis.Chosen, of(unpinned, loaded = shown)?.basis)
        val two = MergeEdits.create(null, "merged:pat", "Pat", listOf(google, messenger).map(MergeEdits::snapshot))
        val chosenOfTwo = MergeEdits.chooseRoute(two, "merged:pat", messenger.id, now, shown)
        val addedAhead = listOf(said(voice, "added-ahead", 25))
        val added = merge(MergeEdits.add(chosenOfTwo, "merged:pat", listOf(MergeEdits.snapshot(voice)), now, shown, addedAhead))
        assertEquals(MergedRouteBasis.Chosen, of(added, loaded = shown + addedAhead)?.basis)
        // A choice a text on the merge's routes has ended stays ended when a conversation is added: the phone leaves it in the merge,
        // and counted from past that text it takes the route back from where the person last wrote.
        val wrote = shown + said(google, "wrote", 16)
        val addedAfterEnd = merge(MergeEdits.add(chosenOfTwo, "merged:pat", listOf(MergeEdits.snapshot(voice)), minute(12), wrote, addedAhead))
        assertEquals(MergedRouteBasis.Answered, of(addedAfterEnd, loaded = wrote + addedAhead)?.basis)
        assertEquals(minute(15), addedAfterEnd.sendingRoute?.chosenAt)
        // A text the person writes after the choice still ends it.
        of(chose, loaded = shown + said(google, "after", 16))!!.let { assertEquals(MergedRouteBasis.Answered, it.basis); assertEquals("google:pat", it.chatId) }
    }

    /** When older pages can change the answer (the PC's MergedRoute.LooksBack). */
    @Test fun aRouteFromThePreviewsOrAChoiceOlderThanWhatIsLoadedLooksBack() {
        val ownOnly = listOf(sent(google, "a", 20), sent(messenger, "b", 21))
        fun looks(merge: MergeRow, loaded: List<ChatMessage>, wholeFrom: Int? = null, signIn: (ChatSummary) -> Boolean = { false }) =
            of(merge, signIn = signIn, loaded = loaded)!!.looksBack(loaded, wholeFrom?.let(::minute))
        assertTrue("only the user's own loaded: from the previews", of(loaded = ownOnly)!!.fromPreviews && looks(plain, ownOnly))
        val answered = ownOnly + said(voice, "in", 5)
        assertFalse("where they last wrote is loaded, every member read past it", looks(plain, answered, wholeFrom = 4))
        assertTrue("found below where every member is read: another may hold a newer one", looks(plain, answered, wholeFrom = 15))
        assertFalse("not while a pin waits", looks(pinned, ownOnly, signIn = voiceWaits))
        assertFalse("a pin settles it", looks(pinned, ownOnly))
        // A choice made at minute 10: everything read across the members newer, so a text between could have ended it; read from before it, nothing can.
        assertTrue(looks(chosen, ownOnly))
        assertFalse(looks(chosen, ownOnly + sent(voice, "c", 9)))
        assertTrue("before it, but only on a member read further back than the others", looks(chosen, ownOnly + sent(voice, "c", 9), wholeFrom = 15))
    }

    private fun answer(member: String?, basis: String?, waiting: String?, heard: String?, sent: MergedSent?, choice: RouteChoice?) =
        "$member $basis, waiting pin ${waiting ?: "none"}, heard ${heard ?: "none"}, " +
            "last sent ${sent?.let { "${it.chatId} ${it.message?.id ?: "on its way"} at ${it.at}" } ?: "none"}, choice ${choice?.let { "${it.chatId} at ${it.chosenAt}" } ?: "none"}"

    private fun memberOf(chat: ChatSummary, differs: JsonObject?): ChatSummary = if (differs?.only("at preview readOnly waits") == null) chat else chat.copy(
        lastActivity = if ("at" !in differs) chat.lastActivity else if (differs["at"] is JsonNull) null else time(differs, "at"),
        isReadOnly = flag(differs, "readOnly"), preview = differs["preview"]?.jsonObject?.let { messageOf(it, chat.id) })

    private fun messages(item: JsonObject, name: String) = list(item, name).map { messageOf(it, word(it, "on")!!) }

    // A call record is a system line and a voicemail a message, as the server makes them (GoogleVoiceModels.Map).
    private fun messageOf(source: JsonObject, chatId: String): ChatMessage {
        val id = word(source.only("on id at key outgoing deleted hidden system edited call state"), "id")!!
        val call = word(source, "call")
        val outgoing = flag(source, "outgoing")
        return ChatMessage(id = id, chatId = chatId, senderId = if (outgoing) "self" else "person", timestamp = time(source, "at"),
            sortKey = word(source, "key") ?: ("%06d".format(source.getValue("at").jsonPrimitive.int) + id), text = "hi",
            type = if (flag(source, "system") || call != null && call != "voicemail") "system" else "text", isOutgoing = outgoing, isDeleted = flag(source, "deleted"),
            isHidden = flag(source, "hidden"), editedAt = if ("edited" in source) time(source, "edited") else null, callKind = call, delivery = MessageDelivery(word(source, "state")))
    }

    private fun list(item: JsonObject, name: String) = item[name]?.jsonArray.orEmpty().map { it.jsonObject }
    private fun word(item: JsonObject, name: String) = item[name]?.jsonPrimitive?.contentOrNull
    private fun flag(item: JsonObject?, name: String) = item?.get(name)?.jsonPrimitive?.boolean ?: false
    private fun time(item: JsonObject, name: String) = minute(item.getValue(name).jsonPrimitive.int)
}
