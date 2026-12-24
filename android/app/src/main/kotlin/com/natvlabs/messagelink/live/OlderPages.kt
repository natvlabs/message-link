package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.model.Chat
import com.natvlabs.messagelink.model.Service
import kotlinx.coroutines.delay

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

/**
 * Reads a conversation's older pages for a screen that is looking for something in them, a page at a time until it is there. The one place that says how
 * many ([OlderFor]) and whether Instagram is involved. A page that did not come ends it, never asked for again by itself.
 */
class OlderPages(
    /** A conversation as its open thread draws it now; null once the list no longer shows it. */
    private val chat: (String) -> Chat?,
    /** Reads its next older page; false when it did not come. */
    private val load: suspend (String) -> Boolean,
) {
    /** [found] is asked again as each page is drawn, on the caller's thread. */
    suspend fun look(id: String, reason: OlderFor, found: () -> Boolean): OlderEnd {
        var read = 0
        while (true) {
            if (found()) return OlderEnd.Found
            val now = chat(id)
            if (now?.olderAvailable != true) return OlderEnd.Start
            if (read++ >= if (readsInstagram(now)) reason.instagramPages else reason.pages) return OlderEnd.Limit
            if (!load(id)) return OlderEnd.Failed
            // The rows are drawn from what that read, a few frames after it answers.
            var waited = 0L
            while (!found() && waited < DRAWN_MS) { delay(STEP_MS); waited += STEP_MS }
        }
    }

    private companion object {
        /** How long a page's rows may take to be drawn before it is taken to hold nothing looked for. */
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
