package com.natvlabs.messagelink.ui

import androidx.activity.compose.BackHandler
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.imePadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.lazy.rememberLazyListState
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.ModalBottomSheet
import androidx.compose.material3.ModalBottomSheetProperties
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.ui.Modifier
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import com.natvlabs.messagelink.InboxStore
import com.natvlabs.messagelink.Mode
import com.natvlabs.messagelink.live.ConversationTargets
import com.natvlabs.messagelink.ui.common.ChatAvatar
import com.natvlabs.messagelink.ui.common.rememberWholeSheetState
import com.natvlabs.messagelink.ui.theme.Grid

/**
 * Sharing into Message Link: which conversation it goes to (ConversationTargets), with a search, or a new group made for it here (NewGroup, as New chat
 * makes one, but made by the store, which opens it with the share); what was shared then waits in that conversation's composer until Send. Nothing is sent
 * from here. A group that was not made, or may have been, leaves the share here. One with nothing in it to send only says why.
 */
@Composable
fun ShareSheet(store: InboxStore, shared: InboxStore.Shared, onPick: (String) -> Unit, onDismiss: () -> Unit) {
    LaunchedEffect(Unit) { store.shareAsked(shared) }
    if (shared.isEmpty) {
        AlertDialog(
            onDismissRequest = onDismiss,
            title = { Text("Can't send this") },
            text = { Text(shared.problem.orEmpty()) },
            confirmButton = { TextButton(onClick = onDismiss) { Text("Close") } },
        )
        return
    }
    val state = rememberSaveable(saver = NewChatState.Saver) { NewChatState() }
    val query = state.query
    // Asked for only on the way to a group, so an ordinary share asks no account anything.
    val directories = rememberDirectories(store, wanted = state.group) { it.groups != null }
    // Read from the store, so a sheet rebuilt meanwhile (a change of theme) is as busy as the one that asked, and hears what it came to.
    val group = store.groupFor(shared)
    fun busy() = store.groupFor(shared).let { it != null && it.outcome == null }
    val making = busy()
    LaunchedEffect(group, group?.outcome) { group?.outcome?.let(state::finishGroup) }
    val sheet = MaterialTheme.colorScheme.surfaceContainerLow
    val chats = remember(store.chats, query) { ConversationTargets.toShare(store.chats, query) }
    val list = rememberLazyListState()
    // Closing the sheet lets the share go, so nothing closes it while the group is made for it, and Back from the form is back to the conversations.
    ModalBottomSheet(
        onDismissRequest = onDismiss, containerColor = sheet, sheetState = rememberWholeSheetState(mayClose = { !busy() }), sheetGesturesEnabled = !making,
        properties = ModalBottomSheetProperties(shouldDismissOnBackPress = !state.group, shouldDismissOnClickOutside = !making),
    ) {
        BackHandler(enabled = state.group) { if (!making) state.group = false }
        if (state.group) {
            NewGroup(store, state, directories, shared = shared, making = making, onBack = { state.group = false }) { accountId, people, title ->
                if (store.makeGroupFor(shared, accountId, people, title)) state.beginGroup()
            }
            return@ModalBottomSheet
        }
        Text("Send to", style = MaterialTheme.typography.titleLarge, modifier = Modifier.padding(start = Grid.margin + 8.dp))
        Text(
            what(shared), style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant, maxLines = 2,
            overflow = TextOverflow.Ellipsis, modifier = Modifier.padding(start = Grid.margin + 8.dp, end = Grid.margin, top = 4.dp, bottom = 16.dp),
        )
        // Back to the top: the list would otherwise hold on to the row it was showing, an archived one included, with the active matches a shorter name
        // brings back out of sight above it.
        SearchPill(query, "Search conversations", "share.search") { state.query = it; list.requestScrollToItem(0) }
        Spacer(Modifier.height(8.dp))
        LazyColumn(Modifier.padding(bottom = 16.dp).imePadding(), state = list) {
            // There from the start, whatever the accounts turn out to offer: arriving later, it would move the conversations under a finger. The demo makes none.
            if (query.isBlank() && store.mode is Mode.Live) item(key = "group") { NewGroupRow { state.group = true } }
            items(chats, key = { it.id }) { chat ->
                PersonRow(chat.title, ConversationTargets.detail(chat), { onPick(chat.id) }) { ChatAvatar(chat, Grid.avatar, ring = sheet) }
            }
        }
    }
}

// "2 photos and some words", "A link", "notes.pdf".
internal fun what(shared: InboxStore.Shared): String {
    val files = shared.files
    val pictures = files.count { it.isPicture }
    val things = when {
        files.isEmpty() -> null
        files.size == 1 -> if (pictures == 1) "A photo" else files[0].name
        pictures == files.size -> "${files.size} photos"
        else -> "${files.size} files"
    }
    val text = shared.text.takeIf { it.isNotBlank() }?.let { if (it.startsWith("http")) "a link" else "some words" }
    return listOfNotNull(things, text).joinToString(" and ").replaceFirstChar { it.uppercase() }
}
