package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.model.Chat
import com.natvlabs.messagelink.model.Service
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.first

/**
 * What a screen reads a conversation's older pages for, other than the reader's own scroll, and the most it reads each time it asks: [instagramPages] where
 * Instagram is part of the conversation. Its every read is made on a real account with limits of its own, and one page here can be several of them.
 */
enum class OlderFor(internal val pages: Int, internal val instagramPages: Int) {
    /** Details filling its grid with nobody asking, as far as the PC's gallery does (PhotoGalleryDialog.AutomaticFills). */
    Filling(5, 0),
    /** An earlier photo the person asked for: a swipe past the viewer's first one, or Details' Load earlier photos. */
    Photo(10, 3),
    /** A saved message or a search result the server keeps no history around. */
    Message(10, 3),
    /** A tapped quote's original (the PC's QuotePaging). */
    Quote(3, 0),
}

/** How a look through older pages ended: what it was for is there, nothing older is left, it read all it may for now, or a page did not come. */
enum class OlderEnd { Found, Start, Limit, Failed }

/** How a screen that fills itself stands: short of what it could show, filled, or covered by something open over it, which pauses it and settles neither. */
enum class OlderRoom { Short, Filled, Covered }

/**
 * Reads a conversation's older pages for a screen that is looking for something in them, a page at a time until it is there. The one place that says how
 * many ([OlderFor]) and whether Instagram is involved. A page that did not come ends a look.
 */
class OlderPages(
    /** A conversation as its open thread draws it now; null once the list no longer shows it. */
    private val chat: (String) -> Chat?,
    /** Reads its next older page; false when it did not come. */
    private val load: suspend (String) -> Boolean,
) {
    /** [found] is asked again as each page is drawn, on the caller's thread. */
    suspend fun look(id: String, reason: OlderFor, found: () -> Boolean): OlderEnd = look(id, reason, Count(), found)

    /**
     * Fills a screen with nobody asking, for as long as it is open: one call is one opening, and [OlderFor.Filling]'s pages are all it reads in it. It
     * reads while [room] is short and goes on from the count it had when it is short again, so neither something opened over the screen and closed nor a
     * scroll away and back starts another few pages. [told] hears null as it begins to read, and how that ended: any end but Found leaves the screen
     * short and the rest for the person to ask for. After a page that did not come it reads on only once the screen has been filled.
     */
    suspend fun fill(id: String, room: StateFlow<OlderRoom>, told: (OlderEnd?) -> Unit) {
        val count = Count()
        while (true) {
            room.first { it == OlderRoom.Short }
            told(null)
            // Covered stops it too: what is under it is not being looked at.
            val end = look(id, OlderFor.Filling, count) { room.value != OlderRoom.Short }
            told(end)
            if (end == OlderEnd.Limit) return
            if (end != OlderEnd.Found) room.first { it == OlderRoom.Filled }
        }
    }

    private class Count(var pages: Int = 0)

    private suspend fun look(id: String, reason: OlderFor, count: Count, found: () -> Boolean): OlderEnd {
        while (true) {
            if (found()) return OlderEnd.Found
            val now = chat(id)
            if (now?.olderAvailable != true) return OlderEnd.Start
            if (count.pages >= if (readsInstagram(now)) reason.instagramPages else reason.pages) return OlderEnd.Limit
            count.pages++
            if (!load(id)) return OlderEnd.Failed
            // The conversation is made again from what that read, which a slow phone can take a second over, and its rows are drawn a few frames after.
            // Asked for between the two, [found] would miss them and another page be read for nothing.
            if (within(MADE_MS) { found() || !reachesAs(now, chat(id)) }) within(DRAWN_MS, found)
        }
    }

    private suspend fun within(ms: Long, done: () -> Boolean): Boolean {
        var waited = 0L
        while (!done()) {
            if (waited >= ms) return false
            delay(STEP_MS)
            waited += STEP_MS
        }
        return true
    }

    // Whether [now] goes back as far as [before] did, whatever else in it changed (a new message, someone typing).
    private fun reachesAs(before: Chat, now: Chat?) =
        now != null && now.messages.firstOrNull()?.id == before.messages.firstOrNull()?.id && now.olderAvailable == before.olderAvailable

    private companion object {
        /** How long a page may take to be in the conversation once it is read, and its rows to be drawn from there, before it is taken to hold nothing looked for. */
        const val MADE_MS = 1_500L
        const val DRAWN_MS = 300L
        const val STEP_MS = 20L

        /**
         * Whether reading [chat]'s older pages could ask Instagram: one of its conversations is Instagram's, read-only ones included (a merge sends through
         * its others but pages them all).
         */
        fun readsInstagram(chat: Chat) =
            (chat.sourceChatIds + chat.id).any { serviceOf(it) == Service.Instagram } || chat.members.any { it.service == Service.Instagram }
    }
}
