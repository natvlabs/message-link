package com.natvlabs.messagelink.ui.conversation

import com.natvlabs.messagelink.ui.theme.Symbols
import androidx.compose.foundation.lazy.LazyListState
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.rememberUpdatedState
import androidx.compose.runtime.snapshotFlow
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.withTimeoutOrNull
import com.natvlabs.messagelink.InboxStore
import com.natvlabs.messagelink.live.OlderEnd
import com.natvlabs.messagelink.live.OlderFor
import com.natvlabs.messagelink.model.Chat
import com.natvlabs.messagelink.model.Message
import com.natvlabs.messagelink.model.Status

/**
 * Star in the long-press menu (Google Messages' Star), kept in the PC's Saved Messages: Unstar on a message already saved, here or on the PC. Offered for
 * any message the server holds that is not taken back, as the PC's Save is; a send still on its way has no server copy to save yet.
 */
internal fun starAction(store: InboxStore, chatId: String, message: Message, act: (() -> Unit) -> Unit): MessageAction? {
    val saved = store.isSaved(chatId, message)
    if (!saved && (message.note || message.scheduledFor != null || message.status == Status.Sending || message.status == Status.Failed)) return null
    return if (saved) MessageAction(Symbols.Star, "Unstar", "message.unstar") { act { store.setSaved(chatId, message, false) } }
    else MessageAction(Symbols.StarOutline, "Star", "message.star") { act { store.setSaved(chatId, message, true) } }
}

/** How long the rows of a window opened around a message may take to be drawn. */
private const val WINDOW_ROWS_MS = 2_000L

/**
 * A message asked for from Saved Messages or a search result: once its row is in the thread it is scrolled to and lit, as a tapped quote is. One
 * older than what is loaded opens in a window of the history the server keeps around it, however far back it is (HistoryWindow). Where the server keeps
 * none there, it is read back to, as far as [OlderFor.Message] goes. Further back than that it says so, and the conversation stays as it opens.
 */
@Composable
internal fun OpenAtSaved(store: InboxStore, chat: Chat, listState: LazyListState, indexOf: (String) -> Int, light: (String) -> Unit, say: (String) -> Unit = {}) {
    val asked = store.openAt?.takeIf { it.listId == chat.id }
    val latest by rememberUpdatedState(chat)
    val find by rememberUpdatedState(indexOf)
    // A window's rows are a list of their own.
    val list by rememberUpdatedState(listState)
    LaunchedEffect(asked) {
        val id = asked?.messageId ?: run { store.placed(chat.id); return@LaunchedEffect }
        snapshotFlow { latest.loaded && latest.fresh }.first { it }
        if (find(id) < 0 && store.openWindow(asked) && withTimeoutOrNull(WINDOW_ROWS_MS) { snapshotFlow { find(id) }.first { it >= 0 } } == null) store.leaveWindow()
        snapshotFlow { latest.loaded && latest.fresh }.first { it }
        val end = store.lookBack(latest.id, OlderFor.Message) { find(id) >= 0 }
        store.openAt = null
        if (end == OlderEnd.Found) { list.scrollToItem(find(id)); light(id) } else notReached(end)?.let(say)
    }
}

/** What a look for a message that ended [end] says; null when it was reached, or is nowhere in the conversation, which opens as it is. */
internal fun notReached(end: OlderEnd): String? = when (end) {
    OlderEnd.Found, OlderEnd.Start -> null
    OlderEnd.Limit -> "That message is further back. Keep scrolling up to reach it."
    OlderEnd.Failed -> "That message couldn't be loaded. Try again."
}
