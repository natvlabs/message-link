package com.natvlabs.messagelink.ui

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.imePadding
import androidx.compose.foundation.layout.offset
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.lazy.rememberLazyListState
import androidx.compose.material3.Button
import androidx.compose.material3.LinearWavyProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.ModalBottomSheet
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import com.natvlabs.messagelink.ui.common.rememberWholeSheetState
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateListOf
import androidx.compose.runtime.mutableStateMapOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.unit.dp
import com.natvlabs.messagelink.InboxStore
import com.natvlabs.messagelink.live.ConversationTargets
import com.natvlabs.messagelink.live.LiveInbox
import com.natvlabs.messagelink.live.MergeSuggestions
import com.natvlabs.messagelink.model.Service
import com.natvlabs.messagelink.protocol.ContactPerson
import com.natvlabs.messagelink.ui.common.ChatAvatar
import com.natvlabs.messagelink.ui.common.PersonAvatar
import com.natvlabs.messagelink.ui.theme.Grid
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch

/**
 * New chat: the PC's people search ("Search people, phone numbers, or handles") in a sheet, on the list's grid. Before anything is typed it offers New
 * group, the people the phone ranks first, and the conversations here; typing matches those at once and, once typing stops, asks each service for the
 * people it knows (sparingly: RemoteSearchRules). Picking somebody opens the conversation with them, the one already here or a new one; Instagram, which
 * opens a conversation only by sending, asks for the first message, which the person writes and sends themselves. [onPick] gets a conversation picked,
 * [onMade] one just made here: a group, or a conversation its first message opened.
 */
@Composable
fun NewChatSheet(store: InboxStore, onPick: (String) -> Unit, onMade: (String) -> Unit, onDismiss: () -> Unit, typed: String = "") {
    val state = rememberSaveable(saver = NewChatState.Saver) { NewChatState(typed) }
    val query = state.query
    val group = state.group
    val loaded = rememberDirectories(store)
    val directories = loaded.orEmpty()
    val frequent = remember { mutableStateListOf<ContactPerson>() }
    val found = remember { mutableStateMapOf<String, List<ContactPerson>>() }
    var searching by remember { mutableStateOf(false) }
    var busy by remember { mutableStateOf(false) }
    var making by remember { mutableStateOf(false) }
    var problem by remember { mutableStateOf<String?>(null) }
    val list = rememberLazyListState()
    val scope = rememberCoroutineScope()
    LaunchedEffect(loaded) {
        frequent.clear()
        directories.filter { it.service == Service.GoogleMessages }.forEach { frequent.addAll(store.frequentPeople(it.accountId).take(5)) }
        // They arrive above the conversations, which the list would otherwise keep in place at the top.
        list.scrollToItem(0)
    }
    // Each service is asked only once typing has stopped, and one that looks over the network only for words long enough to mean something (findContacts).
    LaunchedEffect(query, loaded, group) {
        found.clear()
        val words = query.trim()
        if (words.isEmpty() || group) { searching = false; return@LaunchedEffect }
        delay(QUIET_MS)
        searching = true
        for (directory in directories.filter { it.contacts?.canSearch == true }) found[directory.accountId] = store.findPeople(directory.accountId, words)
        searching = false
    }
    val sheet = MaterialTheme.colorScheme.surfaceContainerLow
    fun start(contact: ContactPerson) {
        if (busy) return
        busy = true; problem = null
        scope.launch {
            when (val started = store.startChat(contact)) {
                is LiveInbox.Started.Opened -> onPick(started.id)
                is LiveInbox.Started.NeedsFirstMessage -> state.firstMessageFor(contact)
                is LiveInbox.Started.Failed -> problem = started.words
                is LiveInbox.Started.Unsure -> problem = started.words
            }
            busy = false
        }
    }
    ModalBottomSheet(onDismissRequest = onDismiss, containerColor = sheet, sheetState = rememberWholeSheetState()) {
        if (group) {
            NewGroup(store, state, loaded, shared = null, making = making, onBack = { state.group = false }) { accountId, people, title ->
                state.beginGroup()
                making = true
                scope.launch {
                    val made = store.createGroup(accountId, people, title)
                    making = false
                    state.finishGroup(made)
                    if (made is LiveInbox.Started.Opened) onMade(made.id)
                }
            }
            return@ModalBottomSheet
        }
        Text("New chat", style = MaterialTheme.typography.titleLarge, modifier = Modifier.padding(start = Grid.margin + 8.dp, bottom = 16.dp))
        // Short enough to show whole on a phone: the PC's "Search people, phone numbers, or handles" is cut off.
        // Back to the top on every change, as the share sheet goes: the list would otherwise hold on to a row scrolled to, with better matches above it.
        SearchPill(query, "Name, number or username", "newchat.search") { state.query = it; state.firstContact = null; problem = null; list.requestScrollToItem(0) }
        // The wavy line is 10 dp tall: with its padding it takes the 16 dp the space keeps, so nothing moves when it comes and goes.
        if (busy || searching) LinearWavyProgressIndicator(Modifier.fillMaxWidth().padding(horizontal = Grid.margin, vertical = 3.dp)) else Spacer(Modifier.height(16.dp))
        problem?.let { Text(it, color = MaterialTheme.colorScheme.error, style = MaterialTheme.typography.bodyMedium, modifier = Modifier.padding(horizontal = Grid.margin + 8.dp, vertical = 4.dp)) }
        state.firstContact?.let { contact ->
            FirstMessage(store, state, contact, onSent = onMade, onCancel = { state.firstContact = null })
            return@ModalBottomSheet
        }
        val words = query.trim()
        // Somebody frequent who already has a conversation shows as it, with its picture and service, and is not listed again under Conversations:
        // otherwise the same person shows twice, with their photo in one row and only an initial in the other.
        val known = if (words.isEmpty()) frequent.associate { person -> rowKey(person) to conversationWith(store.chats, person) } else emptyMap()
        val shown = known.values.mapNotNull { it?.id }.toSet()
        val conversations = remember(store.chats, query, shown) { ConversationTargets.toOpen(store.chats, query, besides = shown) }
        LazyColumn(Modifier.padding(bottom = 16.dp).imePadding(), state = list) {
            if (words.isEmpty() && directories.any { it.groups?.allowed == true }) item(key = "group") { NewGroupRow { state.group = true } }
            if (words.isEmpty() && frequent.isNotEmpty()) {
                item(key = "frequent") { Header("Frequent") }
                items(frequent, key = { "frequent:" + rowKey(it) }) { person ->
                    val chat = known[rowKey(person)]
                    val on = frequentOn(person, directories)
                    if (chat != null) PersonRow(person.name, detailOf(person, on), { start(person) }) { ChatAvatar(chat, Grid.avatar, ring = sheet) }
                    else ContactRow(person, Service.GoogleMessages, sheet, on) { start(person) }
                }
            }
            if (conversations.isNotEmpty()) {
                item(key = "conversations") { Header("Conversations") }
                items(conversations, key = { it.id }) { chat ->
                    PersonRow(chat.title, ConversationTargets.detail(chat), { onPick(chat.id) }) { ChatAvatar(chat, Grid.avatar, ring = sheet) }
                }
            }
            for (directory in directories) {
                val people = found[directory.accountId].orEmpty()
                if (people.isEmpty()) continue
                item(key = "header:" + directory.accountId) { Header(directory.title) }
                items(people, key = { directory.accountId + ":" + it.id }) { person -> ContactRow(person, directory.service, sheet) { start(person) } }
            }
        }
    }
}

/** The first message of an Instagram conversation, written and sent by the person: it is a real message to a real person, sent once. */
@Composable
private fun FirstMessage(store: InboxStore, state: NewChatState, contact: ContactPerson, onSent: (String) -> Unit, onCancel: () -> Unit) {
    val text = state.firstText
    var sending by remember { mutableStateOf(false) }
    val problem = state.firstProblem
    val settled = state.firstAttempted
    val scope = rememberCoroutineScope()
    val limit = store.firstMessageLimit
    val tooLong = state.firstTooLong(limit)
    Column(Modifier.padding(horizontal = Grid.margin + 8.dp, vertical = 8.dp).imePadding()) {
        Text("Instagram opens a conversation with its first message. Write it to ${contact.name}:", style = MaterialTheme.typography.bodyLarge)
        Spacer(Modifier.height(12.dp))
        OutlinedTextField(
            value = text, onValueChange = { state.firstText = it; state.firstProblem = null }, enabled = !sending && !settled,
            label = { Text("First message") }, modifier = Modifier.fillMaxWidth().testTag("newchat.first"),
            keyboardOptions = androidx.compose.foundation.text.KeyboardOptions(capitalization = androidx.compose.ui.text.input.KeyboardCapitalization.Sentences, autoCorrectEnabled = true),
            supportingText = if (tooLong) ({ Text("That message is longer than Instagram allows.") }) else null,
            isError = tooLong,
        )
        problem?.takeIf { !sending }?.let { Text(it, color = MaterialTheme.colorScheme.error, style = MaterialTheme.typography.bodyMedium) }
        Row(Modifier.fillMaxWidth().padding(top = 8.dp, bottom = 16.dp), horizontalArrangement = Arrangement.End) {
            TextButton(onClick = onCancel, enabled = !sending) { Text(if (settled) "Close" else "Cancel") }
            Spacer(Modifier.width(8.dp))
            Button(
                onClick = {
                    sending = true; state.beginFirstMessage()
                    scope.launch {
                        val started = store.startChatWithMessage(contact, text)
                        state.finishFirstMessage(started)
                        if (started is LiveInbox.Started.Opened) onSent(started.id)
                        sending = false
                    }
                },
                enabled = !sending && state.canSendFirst(limit),
            ) { Text("Send") }
        }
    }
}

// Somebody found on a service: their initial (no picture is read for somebody not yet written to), name, and how the service knows them.
// With the service's badge, as every conversation's picture beside it has one.
@Composable
private fun ContactRow(person: ContactPerson, service: Service, ring: androidx.compose.ui.graphics.Color, on: String = service.title, onClick: () -> Unit) {
    PersonRow(person.name, detailOf(person, on), onClick) {
        Box(Modifier.size(Grid.avatar)) {
            PersonAvatar(personOf(person), Grid.avatar)
            // Where ChatAvatar puts it: centered on the circle at 45 degrees.
            val outer = 16.dp + 4.dp
            val at = Grid.avatar * 0.8536f - outer / 2
            if (com.natvlabs.messagelink.ui.common.LocalServiceBadges.current) com.natvlabs.messagelink.ui.common.ServiceBadge(service, ring, Modifier.offset(at, at), size = 16.dp)
        }
    }
}

/**
 * The one-to-one conversation with [person]'s number on the Google Messages account that ranks them, or the merge that holds it; null for none. The same
 * person on another account is another conversation, with a picture of its own. A member without a number is one whose person Google lists twice
 * (memberOf): then the conversation's own numbers ([Chat.searchPhones]) say.
 */
internal fun conversationWith(chats: List<com.natvlabs.messagelink.model.Chat>, person: ContactPerson): com.natvlabs.messagelink.model.Chat? {
    val number = MergeSuggestions.phoneKey(person.phone) ?: return null
    return chats.firstOrNull { chat ->
        // Archived and read-only ones too: the face is theirs, and starting the chat opens that conversation all the same.
        !chat.group && (chat.members + chat.chosen).any { member ->
            member.service == Service.GoogleMessages && member.accountId == person.accountId &&
                (member.phone?.let(::listOf) ?: chat.searchPhones).any { MergeSuggestions.phoneKey(it) == number }
        }
    }
}

/** Where a Frequent row says its person is: the service, and which of its accounts, named as the search headers name them, when it has several here. */
internal fun frequentOn(person: ContactPerson, directories: List<InboxStore.Directory>): String =
    directories.filter { it.service == Service.GoogleMessages }.takeIf { it.size > 1 }?.firstOrNull { it.accountId == person.accountId }?.title
        ?: Service.GoogleMessages.title
