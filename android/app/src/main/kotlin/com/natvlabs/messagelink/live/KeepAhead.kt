package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.model.Chat
import com.natvlabs.messagelink.model.InboxView
import com.natvlabs.messagelink.protocol.ChatSummary
import com.natvlabs.messagelink.protocol.HELD_SYNC
import com.natvlabs.messagelink.protocol.HistorySyncParams
import com.natvlabs.messagelink.protocol.HistorySyncResult
import com.natvlabs.messagelink.protocol.ServerRefused
import kotlinx.coroutines.delay
import kotlinx.serialization.SerializationException
import java.io.IOException

/** Keep histories together in the order a person sees the inbox, even when one member last spoke months ago. */
internal object KeepAhead {
    private const val HISTORIES = 200
    private const val PACE_MS = 150L

    fun wanted(chats: List<Chat>, summaries: Map<String, ChatSummary>): List<String> {
        val wanted = LinkedHashSet<String>()
        val inbox = chats.filter { InboxViews.lists(it, InboxView.All) }
        for (row in InboxOrder.of(inbox, promoted = null)) {
            for (id in row.sourceChatIds.ifEmpty { listOf(row.id) }) {
                val member = summaries[id] ?: continue
                if (serviceOf(id) != null && !member.isSpam && !MergeEdits.isCall(member)) wanted += id
            }
            if (wanted.size >= HISTORIES) break
        }
        return wanted.toList()
    }

    /** One request per missing copy. A refusal leaves it for another visit. A lost connection ends the walk. */
    suspend fun run(
        version: Int, wanted: List<String>, copies: ThreadCopy, ask: suspend (HistorySyncParams) -> HistorySyncResult?,
        prepareLinks: (List<String>) -> Unit, log: (String) -> Unit,
        photos: List<String> = emptyList(), preparePhotos: () -> Unit = {},
    ) {
        if (version < HELD_SYNC) return preparePhotos()
        val missing = copies.notKept(wanted)
        val recent = wanted.filter(LinkPictures::supports).take(LinkPictures.CHATS)
        val lastPhoto = missing.indexOfLast { it in photos }
        if (lastPhoto < 0) preparePhotos()
        val lastRecent = missing.indexOfLast { it in recent }
        if (recent.isNotEmpty() && lastRecent < 0) prepareLinks(recent)
        if (missing.isEmpty()) return
        val clock = System.nanoTime()
        var kept = 0
        var refused = 0
        for ((index, id) in missing.withIndex()) {
            val result = try {
                ask(HistorySyncParams(id, heldOnly = true)) ?: break
            } catch (e: ServerRefused) {
                refused++; null
            } catch (e: IOException) {
                break
            } catch (e: SerializationException) {
                refused++; null
            }
            if (result != null && result.messages.isNotEmpty() && copies.readAhead(id, null, result)) kept++
            if (index == lastPhoto) preparePhotos()
            if (index == lastRecent) prepareLinks(recent)
            if (result != null) delay(PACE_MS)
        }
        log("live kept ahead wanted=${wanted.size} missing=${missing.size} kept=$kept refused=$refused ms=${(System.nanoTime() - clock) / 1_000_000}")
    }
}
