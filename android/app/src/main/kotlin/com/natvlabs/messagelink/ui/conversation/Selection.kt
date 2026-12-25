package com.natvlabs.messagelink.ui.conversation

import com.natvlabs.messagelink.ui.theme.Symbols
import androidx.compose.foundation.border
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.material3.DropdownMenu
import androidx.compose.material3.DropdownMenuItem
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.material3.TopAppBar
import androidx.compose.material3.TopAppBarDefaults
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.unit.dp
import com.natvlabs.messagelink.model.Body
import com.natvlabs.messagelink.model.Chat
import com.natvlabs.messagelink.model.Message
import com.natvlabs.messagelink.protocol.MessageActionOptions
import com.natvlabs.messagelink.ui.common.Tip

/** The check beside a message picked in selection mode, as Google Messages marks one: a filled circle in the accent colour, ringed in the thread's. */
@Composable
fun PickMark(modifier: Modifier = Modifier, ring: Color = MaterialTheme.colorScheme.surface) {
    Box(
        contentAlignment = Alignment.Center,
        modifier = modifier
            .size(24.dp)
            .border(2.dp, ring, CircleShape)
            .padding(2.dp)
            .background(MaterialTheme.colorScheme.primary, CircleShape)
            .testTag("select.mark"),
    ) { Icon(Symbols.Check, "Selected", Modifier.size(16.dp), MaterialTheme.colorScheme.onPrimary) }
}

/**
 * What every picked message allows together: [words] for Copy, [ownWords] for Forward, and [forward] only with all of their words whole. A message whose options
 * the server has not answered yet (or could not) allows no delete.
 */
class PickedAllow(val words: String?, val ownWords: String?, val forward: Boolean, val deleteForMe: Boolean, val deleteForEveryone: Boolean)

/**
 * The picked messages' words in thread order, one per line, each after its sender's name in a group (You for this account's), as Google Messages copies
 * several; null when none of them has any.
 */
private fun pickedWords(chat: Chat, picked: Set<String>, of: (com.natvlabs.messagelink.model.Message) -> String?): String? {
    val lines = chat.messages.filter { it.wholeId in picked }.mapNotNull { m ->
        val words = of(m) ?: return@mapNotNull null
        if (!chat.group) words else "${if (m.outgoing) "You" else m.sender?.name ?: "Unknown"}: $words"
    }
    return lines.takeIf { it.isNotEmpty() }?.joinToString("\n")
}

fun pickedAllow(chat: Chat, picked: Set<String>, options: Map<String, MessageActionOptions?>): PickedAllow {
    val answered = picked.map { options[it] }
    val all = picked.isNotEmpty() && answered.none { it == null }
    return PickedAllow(
        pickedWords(chat, picked, ::wordsOf),
        ownWords = pickedWords(chat, picked, ::ownWordsOf),
        forward = chat.messages.none { it.wholeId in picked && isShortened(ownWordsOf(it).orEmpty()) },
        deleteForMe = all && answered.all { it!!.canDeleteForMe },
        deleteForEveryone = all && answered.all { it!!.canDeleteForEveryone },
    )
}

/**
 * [picked] ([Message.wholeId]) after a tap on [message] while picking: picked, or unpicked where it was; null once none is, which leaves selection mode.
 * Every photo of one message is picked and unpicked with it: a delete takes them all.
 */
internal fun pickedAfter(picked: Set<String>, message: Message): Set<String>? {
    val id = message.wholeId
    return (if (id in picked) picked - id else picked + id).takeIf { it.isNotEmpty() }
}

/**
 * [picked] as [messages] have it now: one that went meanwhile (deleted elsewhere, taken back) is no longer picked, and a photo picked while its set was being
 * sent is the message the set has become. Null once none is picked.
 */
internal fun picksNow(picked: Set<String>, messages: List<Message>): Set<String>? {
    val wholes = messages.filter { it.id in picked }.associate { it.id to it.wholeId }
    return picked.mapNotNullTo(LinkedHashSet()) { wholes[it] }.takeIf { it.isNotEmpty() }
}

/**
 * The [picked] messages whose options are still to be asked of the server, one part standing for each: not asked yet, or asked while they were the phone's
 * own and not the service's. [asked]: each message ([Message.wholeId]) and what it was when it was asked ([askedAs]).
 */
internal fun picksToAsk(picked: Set<String>, messages: List<Message>, asked: Map<String, String>): List<Message> =
    messages.filter { it.wholeId in picked && asked[it.wholeId] != askedAs(it) }.distinctBy { it.wholeId }

internal fun askedAs(message: Message) = message.sourceId ?: message.id

/** What deleting [ids] ([Message.wholeId]) asks, its title and its text. A message of several photos or files goes whole, whichever was picked, so it says so. */
internal fun deleteQuestion(messages: List<Message>, ids: List<String>, everyone: Boolean): Pair<String, String> {
    val n = ids.size
    val title = if (n == 1) (if (everyone) "Delete for everyone?" else "Delete this message?") else if (everyone) "Delete $n messages for everyone?" else "Delete $n messages?"
    val albums = messages.filter { it.wholeId in ids }.groupBy { it.wholeId }.values.filter { it.size > 1 }
    val tiles = albums.flatten()
    val videos = tiles.count { (it.body as? Body.Photo)?.video == true }
    fun kinds(photo: String, video: String, any: String) = when {
        tiles.any { it.body !is Body.Photo } -> any
        videos == 0 -> photo
        videos == tiles.size -> video
        else -> "$photo and $video"
    }
    val with = when {
        albums.isEmpty() -> ""
        n == 1 -> ", with its ${tiles.size} ${kinds("photos", "videos", "attachments")}"
        else -> ", with every ${kinds("photo", "video", "attachment")} in them"
    }
    val one = if (albums.isEmpty()) "It" else "The whole message"
    return title to when {
        everyone -> (if (n == 1) (if (albums.isEmpty()) "It's" else "$one is") else "They're") + " taken back for everyone in the conversation$with."
        n == 1 -> "$one goes from this conversation on your devices$with. The others still have it."
        else -> "They go from this conversation on your devices$with. The others still have them."
    }
}

/**
 * The top bar while messages are picked (Google Messages' selection bar): Close, "N selected", and what every picked message allows: Copy and Forward where
 * any of them has words, and Delete, offering for me and for everyone only where every one of them allows it.
 */
@Composable
fun SelectionBar(count: Int, allow: PickedAllow, bar: Color, onClose: () -> Unit, onCopy: () -> Unit, onForward: () -> Unit, onDelete: (everyone: Boolean) -> Unit) {
    TopAppBar(
        title = { Text("$count selected", modifier = Modifier.testTag("select.count")) },
        navigationIcon = {
            Tip("Close", above = false) { IconButton(onClick = onClose, Modifier.testTag("select.close")) { Icon(Symbols.Close, "Close") } }
        },
        actions = {
            if (allow.words != null) {
                Tip("Copy", above = false) { IconButton(onClick = onCopy, Modifier.testTag("select.copy")) { Icon(Symbols.ContentCopy, "Copy") } }
                if (allow.forward) Tip("Forward", above = false) { IconButton(onClick = onForward, Modifier.testTag("select.forward")) { Icon(Symbols.Forward, "Forward") } }
            }
            if (allow.deleteForMe || allow.deleteForEveryone) Box {
                var open by remember { mutableStateOf(false) }
                Tip("Delete", above = false) { IconButton(onClick = { open = true }, Modifier.testTag("select.delete")) { Icon(Symbols.Delete, "Delete") } }
                DropdownMenu(open, onDismissRequest = { open = false }) {
                    if (allow.deleteForMe) DropdownMenuItem(text = { Text("Delete for me") }, onClick = { open = false; onDelete(false) },
                        modifier = Modifier.testTag("select.delete.me"))
                    if (allow.deleteForEveryone) DropdownMenuItem(text = { Text("Delete for everyone") }, onClick = { open = false; onDelete(true) },
                        modifier = Modifier.testTag("select.delete.all"))
                }
            }
        },
        colors = TopAppBarDefaults.topAppBarColors(containerColor = bar, scrolledContainerColor = bar),
    )
}
