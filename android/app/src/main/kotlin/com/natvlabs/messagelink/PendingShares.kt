package com.natvlabs.messagelink

import android.net.Uri
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import com.natvlabs.messagelink.model.OutgoingFile
import kotlinx.coroutines.CoroutineScope

/** What [PendingShares] asks of the inbox (InboxStore on the phone, a made-up list in the checks). */
interface SharePort {
    /** The id the list shows for [chatId]: its own, or the merge it belongs to; null while the list does not have it. */
    fun listIdOf(chatId: String): String?
    fun isHermes(id: String): Boolean
    /** The list may still bring a conversation it does not have: the app is opening. */
    val opening: Boolean
    /** The list has rows. */
    val listed: Boolean
    fun warm(chatId: String)
    /**
     * Counts the times this phone left a server or took one. Another server can have a conversation by the same id, with someone else, so where a share was
     * going holds only while this stays as it was.
     */
    var serverTurn: Int
    /** The files of a share, and words for any that could not be read. */
    suspend fun read(files: List<Uri>): Pair<List<OutgoingFile>, String?>
}

/** What other apps sent, from when it comes until a composer has it, and the conversation asked for until it opens. */
class PendingShares(scope: CoroutineScope, private val port: SharePort) {
    val requests = OpenRequests(port::listIdOf, ::hand)
    val unplaced = UnplacedShares()
    private val handed = WaitingShares(port::listIdOf)
    private val shares = SharesInTurn(scope)
    private val keptOnce = KeptShares()

    val newChat = NewChat { port.serverTurn }

    /** Counts shares handed to a conversation, so one already open takes a second into its composer. */
    var handings by mutableStateOf(0)
        private set

    fun hand(chatId: String, sent: InboxStore.Shared) { handed.add(chatId, sent); handings++ }

    /** Everything shared to [chatId], once and in the order it came. */
    fun take(chatId: String): List<InboxStore.Shared> = handed.take(chatId)

    /** Opens [chatId] once the list has it, with what another app [sent] waiting in its composer. */
    fun requestOpen(chatId: String, via: OpenRequest.Via, sent: InboxStore.Shared? = null) {
        requests.ask(requestFor(chatId, via, sent))
        port.warm(chatId)
    }

    /**
     * Opens the conversation with the number of the text link that waits ([NewChat.link]), which [start] gives the id of, with the link's words waiting in its
     * composer. Nothing until the app is [ready] to ask. New chat takes the link when [start] gives none, or the list never shows it and there are no words;
     * words that came with one never shown are asked about, as a share whose conversation is gone is.
     */
    suspend fun openLink(ready: Boolean, start: suspend (String) -> String?) {
        val link = newChat.link ?: return
        if (!ready) return
        val started = start(link.number)
        // Listed as it was started (LiveInbox.opened), so found at once; one already in a merge opens as the merge.
        val id = started?.let { listedWithin(WAIT_MS) { port.listIdOf(it) } }
        if (!newChat.take(link)) return
        val sent = wordsOf(link.words)
        when {
            id != null -> requestOpen(id, OpenRequest.Via.Texting, sent)
            started != null && sent != null -> unplaced.add(sent)
            else -> newChat.openFor(link)
        }
    }

    /**
     * Opens [chatId], picked in the New chat [form], with its text link's words waiting in its composer. False, with nothing asked for, when none go there: it
     * has none, or it is a Hermes thread, which nothing from another app reaches.
     */
    fun openPicked(chatId: String, form: NewChat.Form): Boolean {
        val sent = wordsOf(form.words)?.takeUnless { port.isHermes(chatId) } ?: return false
        requestOpen(chatId, OpenRequest.Via.Texting, sent)
        return true
    }

    private fun wordsOf(link: String) = link.takeIf { it.isNotBlank() }?.let { InboxStore.Shared(it, emptyList(), null) }

    private fun requestFor(chatId: String, via: OpenRequest.Via, sent: InboxStore.Shared?) =
        OpenRequest(chatId, via, android.os.SystemClock.uptimeMillis(), listed = port.listed, sent)

    /**
     * Reads what another app shared, [files] and all, at once, while the activity may still read it; then, once the shares before it have gone where they
     * were going, asks for the conversation, or, when one of this app's conversations was picked in Android's share sheet ([to]), opens that one with the
     * share in its composer. One the list no longer has asks after all.
     */
    fun receive(text: String, to: String? = null, files: suspend () -> TakenIn<Uri> = { TakenIn(emptyList()) }) =
        share(KeptShare(text, to = to, coming = true), back = null, files = files)

    /** Every share not answered yet, for Android to keep while the app is closed ([KeptShare]), from what holds it now: an answered one is held by none. */
    fun kept(): String? = KeptShares.encode((handed.kept() + unplaced.kept() + listOfNotNull(requests.current?.kept) + shares.kept())
        .map { if (it.to == null) it else it.copy(turn = port.serverTurn) })

    /**
     * Brings back what [kept] gave Android, once for this store: a change of theme makes the activity again while the shares are still here. Their files
     * are read again, those [takeIn] takes of their addresses. One that was going to a conversation of another server is asked about.
     */
    fun restore(saved: String?, takeIn: suspend (KeptShare) -> TakenIn<Uri>) =
        keptOnce.restore(saved).map { if (it.to == null || it.turn == port.serverTurn) it else it.withoutPlace() }
            .forEach { kept -> share(kept, back = kept, visits = requests.visits) { takeIn(kept) } }

    // [visits]: OpenRequests.visits as one that comes [back] is read again.
    private fun share(kept: KeptShare, back: KeptShare?, visits: Int = 0, files: suspend () -> TakenIn<Uri>) {
        val turn = port.serverTurn
        fun stands(share: KeptShare) = if (port.serverTurn == turn) share else share.withoutPlace()
        shares.add(
            read = { keep ->
                // The person went elsewhere since it came back, so it is not to open the next time either ([OpenRequests.bring]).
                fun now(share: KeptShare) = stands(if (back != null && share.to != null && requests.visits != visits) share.copy(placed = true) else share)
                back?.let { keep { now(it) } }
                val taken = files().let { TakenIn(it.files, it.refused + kept.refused, it.vouched) }
                val read = kept.copy(addresses = taken.files.map { it.toString() }, refused = taken.refused, vouched = taken.vouched.map { it.toString() })
                keep { now(read) }
                ShareIntake.shared(kept.text, taken, port::read)
            },
            hand = hand@{ shared ->
                shared.grouped = kept.tried
                // With nothing to place it only says why, over whatever is open, wherever it was sent.
                if (shared.isEmpty) return@hand unplaced.add(shared, back)
                val to = stands(kept).to
                if (kept.placed && to != null) return@hand hand(to, shared)
                // A share is most often a cold start, with the list not read yet: its conversation is waited for a while rather than
                // asked again in the sheet. Only while the list can still bring it: a shortcut to a conversation since deleted or left
                // would otherwise hold the sheet back ten seconds with nothing shown.
                val listed = to?.let { asked -> listedWithin(WAIT_MS, coming = { port.opening && stands(kept).to != null }) { port.listIdOf(asked) } }
                // A Hermes thread is never a share target, whatever names it.
                val id = listed?.takeIf { stands(kept).to != null && !port.isHermes(it) }
                if (id == null) return@hand unplaced.add(shared, if (stands(kept) == kept) back else stands(kept))
                if (back == null) return@hand requestOpen(id, OpenRequest.Via.Share, shared)
                // As it was asked for before the app was closed: the group made for it, or the conversation another app named.
                requests.bring(requestFor(id, if (kept.tried) OpenRequest.Via.Group else OpenRequest.Via.Share, shared), visits)
                port.warm(id)
            },
        )
    }

    /** The phone left its server or took one: what was to go to a conversation is asked about again, and nothing asked for opens. */
    fun serverChanged() {
        port.serverTurn++
        newChat.serverChanged()
        unplaced.serverChanged()
        // As ones brought back, which take no other's place.
        (handed.clear() + listOfNotNull(requests.clear())).forEach { unplaced.add(it, back = it.kept()) }
    }

    companion object {
        /** How long a share to a conversation (Android's direct share) waits for the list to have it, on a cold start, before the share sheet asks instead. */
        const val WAIT_MS = 10_000L
    }
}
