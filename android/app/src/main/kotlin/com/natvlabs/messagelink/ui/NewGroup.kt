package com.natvlabs.messagelink.ui

import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ColumnScope
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.imePadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.itemsIndexed
import androidx.compose.foundation.lazy.rememberLazyListState
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.FilterChip
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.InputChip
import androidx.compose.material3.InputChipDefaults
import androidx.compose.material3.LinearWavyProgressIndicator
import androidx.compose.material3.ListItemDefaults
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.SegmentedListItem
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.hapticfeedback.HapticFeedbackType
import androidx.compose.ui.platform.LocalHapticFeedback
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import com.natvlabs.messagelink.InboxStore
import com.natvlabs.messagelink.live.GroupPeople
import com.natvlabs.messagelink.model.Service
import com.natvlabs.messagelink.protocol.ContactPerson
import com.natvlabs.messagelink.protocol.Link
import com.natvlabs.messagelink.ui.common.PersonAvatar
import com.natvlabs.messagelink.ui.common.ServiceGlyph
import com.natvlabs.messagelink.ui.theme.Grid
import com.natvlabs.messagelink.ui.theme.Symbols
import kotlinx.coroutines.delay
import kotlinx.coroutines.withTimeoutOrNull

/** How long typing must stop before a service is searched over the network (RemoteSearchRules.Idle); the conversations here are matched at once. */
internal const val QUIET_MS = 700L

/** How long the people already written to wait for Google's ranking, which goes above them. */
private const val FREQUENT_MS = 1_500L

private class Known(val frequent: List<ContactPerson>, val written: List<ContactPerson>)

/**
 * The accounts people can be found on (InboxStore.directories); null until they are read. Asked for while [wanted] and once the phone is connected (it may
 * still be reconnecting as a sheet opens), and again when it reconnects, or they are [wanted] again, with none of them [read].
 */
@Composable
internal fun rememberDirectories(
    store: InboxStore, wanted: Boolean = true, read: (InboxStore.Directory) -> Boolean = { it.contacts != null || it.groups != null },
): List<InboxStore.Directory>? {
    var directories by remember { mutableStateOf<List<InboxStore.Directory>?>(null) }
    val connected = store.link is Link.Connected
    LaunchedEffect(connected, wanted) {
        if (connected && wanted && directories.orEmpty().none(read)) {
            directories = null
            directories = store.directories()
        }
    }
    return directories
}

/**
 * New group, in New chat's sheet and in Send to's: a service, its people (on that service only), and a name where it takes one. Those already written to
 * are listed before anything is typed (GroupPeople). Creating it is seen by everybody in it at once and cannot be taken back from here, so it is confirmed,
 * and never tried twice: [onCreate] makes it, and [making] holds the form still meanwhile. [directories] is null until they are read; [shared] waits for the
 * group, when something does, and what of it can't go there is said before the group is made (cannotGo).
 */
@Composable
internal fun ColumnScope.NewGroup(
    store: InboxStore, state: NewChatState, directories: List<InboxStore.Directory>?, shared: InboxStore.Shared?, making: Boolean,
    onBack: () -> Unit,
    onCreate: (accountId: String, people: List<ContactPerson>, title: String) -> Unit,
) {
    val query = state.groupQuery
    val title = state.groupTitle
    val people = state.groupPeople
    val problem = state.groupProblem
    val settled = state.groupAttempted
    val list = rememberLazyListState()
    val offered = directories?.filter { it.groups?.allowed == true }.orEmpty()
    val directory = if (state.groupAccountId == null) offered.firstOrNull() else offered.firstOrNull { it.accountId == state.groupAccountId }
    LaunchedEffect(directory?.accountId) { if (state.groupAccountId == null) state.groupAccountId = directory?.accountId }
    // Those written to are here already. Google's ranking goes above them, so both are shown together once it answers, or without it when it is slow.
    var known by remember(directory?.accountId) { mutableStateOf<Known?>(null) }
    LaunchedEffect(directory?.accountId) {
        if (directory == null) return@LaunchedEffect
        val frequent = if (directory.service == Service.GoogleMessages) withTimeoutOrNull(FREQUENT_MS) { store.frequentPeople(directory.accountId) } else null
        known = Known(frequent.orEmpty(), store.writtenOn(directory.accountId))
    }
    var found by remember(directory?.accountId) { mutableStateOf(emptyList<ContactPerson>()) }
    LaunchedEffect(query, directory?.accountId) {
        found = emptyList()
        val words = query.trim()
        if (directory == null || words.isEmpty()) return@LaunchedEffect
        delay(QUIET_MS)
        found = store.findPeople(directory.accountId, words)
    }
    val sections = remember(known, found, query) { known?.let { GroupPeople.sections(it.frequent, it.written, found, query) }.orEmpty() }
    Row(verticalAlignment = Alignment.CenterVertically, modifier = Modifier.padding(start = 4.dp, bottom = 8.dp)) {
        IconButton(onClick = onBack, enabled = !making) { Icon(Symbols.ArrowBack, "Back") }
        Column {
            Text("New group", style = MaterialTheme.typography.titleLarge)
            shared?.let { Text(what(it), style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant, maxLines = 1, overflow = TextOverflow.Ellipsis) }
        }
    }
    if (directory == null) {
        if (directories == null && store.link is Link.Connected) {
            LinearWavyProgressIndicator(Modifier.fillMaxWidth().padding(horizontal = Grid.margin, vertical = 16.dp))
            return
        }
        Text(
            when {
                store.link !is Link.Connected && directories.orEmpty().all { it.groups == null } -> "Message Link Server isn't connected. You can make a group once it is."
                directories.orEmpty().let { asked -> asked.isNotEmpty() && asked.all { it.groups == null } } -> "Couldn't check your services. Go back and try again."
                state.groupAccountId != null -> "The account you selected is no longer available."
                else -> "None of your services makes groups from here."
            },
            modifier = Modifier.padding(horizontal = Grid.margin + 8.dp, vertical = 16.dp),
        )
        if (!settled && offered.isNotEmpty()) TextButton(
            onClick = { state.chooseGroupAccount(offered.first().accountId) },
            modifier = Modifier.padding(horizontal = Grid.margin),
        ) { Text("Choose another account") }
        if (settled) problem?.let { Text(it, modifier = Modifier.padding(horizontal = Grid.margin + 8.dp, vertical = 8.dp)) }
        return
    }
    // The service: changing it starts the group again, since people are found per service.
    Row(Modifier.horizontalScroll(rememberScrollState()).padding(horizontal = Grid.margin), horizontalArrangement = Arrangement.spacedBy(8.dp)) {
        offered.forEach { option ->
            FilterChip(
                selected = option.accountId == directory.accountId,
                onClick = { state.chooseGroupAccount(option.accountId) },
                enabled = !settled,
                label = { Text(option.title) },
                leadingIcon = { ServiceGlyph(option.service, MaterialTheme.colorScheme.onSurfaceVariant, size = 18.dp) },
            )
        }
    }
    val options = directory.groups!!
    // Under the services, since another one may take it.
    val cannotGo = shared?.let { cannotGo(it, directory.service.title, options.fileBytesMaximum) }
    cannotGo?.let {
        Text(it, color = MaterialTheme.colorScheme.error, style = MaterialTheme.typography.bodyMedium,
            modifier = Modifier.padding(horizontal = Grid.margin + 8.dp, vertical = 6.dp).testTag("newgroup.cannotgo"))
    }
    // The people picked so far as pills with their faces, as Google Messages' To field shows them.
    if (people.isNotEmpty()) Row(
        Modifier.horizontalScroll(rememberScrollState()).padding(horizontal = Grid.margin, vertical = 4.dp),
        horizontalArrangement = Arrangement.spacedBy(8.dp),
    ) {
        people.forEach { person ->
            InputChip(
                selected = true, onClick = { people.remove(person) }, enabled = !settled, label = { Text(person.name, maxLines = 1) },
                shapes = InputChipDefaults.shapes(selectedShape = CircleShape),
                avatar = { PersonAvatar(personOf(person), InputChipDefaults.AvatarSize) },
                trailingIcon = { Icon(Symbols.Close, "Remove ${person.name}", Modifier.size(InputChipDefaults.IconSize)) },
            )
        }
    }
    if (options.nameAllowed) OutlinedTextField(
        value = title, onValueChange = { state.groupTitle = it; state.groupProblem = null }, enabled = !settled, singleLine = true,
        label = { Text(if (options.nameRequired) "Group name" else "Group name (optional)") },
        keyboardOptions = androidx.compose.foundation.text.KeyboardOptions(capitalization = androidx.compose.ui.text.input.KeyboardCapitalization.Words),
        modifier = Modifier.fillMaxWidth().padding(horizontal = Grid.margin, vertical = 4.dp),
    )
    Spacer(Modifier.height(8.dp))
    // Back to the top as the words change, with the best matches there, as New chat goes.
    fun type(words: String) { state.groupQuery = words; list.requestScrollToItem(0) }
    SearchPill(query, "Add people on ${directory.title}", "newgroup.search", onClear = { type("") }, onQuery = ::type)
    if (making) LinearWavyProgressIndicator(Modifier.fillMaxWidth().padding(horizontal = Grid.margin, vertical = 3.dp))
    val refusal = options.refusal(people, directory.accountId, title.trim())
    (problem?.takeIf { !making } ?: refusal?.takeIf { people.isNotEmpty() })?.let {
        Text(it, color = if (problem != null) MaterialTheme.colorScheme.error else MaterialTheme.colorScheme.onSurfaceVariant,
            style = MaterialTheme.typography.bodyMedium, modifier = Modifier.padding(horizontal = Grid.margin + 8.dp, vertical = 6.dp))
    }
    // The words stay after a pick, so the row is seen turning into a pill and more people can be picked from the same answer; Clear takes them away.
    // It takes the height left over, so the sheet and Create group stay where they are as the list grows and shrinks.
    LazyColumn(
        Modifier.weight(1f).padding(top = 8.dp), state = list,
        contentPadding = PaddingValues(horizontal = Grid.margin),
        verticalArrangement = Arrangement.spacedBy(ListItemDefaults.SegmentedGap),
    ) {
        for (section in sections) {
            section.title?.let { item(key = "header:$it") { Header(it, start = 8.dp) } }
            itemsIndexed(section.people, key = { _, person -> GroupPeople.key(person) }) { index, person ->
                val same = { other: ContactPerson -> GroupPeople.key(other) == GroupPeople.key(person) }
                val picked = people.any(same)
                PickRow(person, directory.service, picked, index, section.people.size) {
                    if (settled) return@PickRow
                    if (picked) people.removeAll(same)
                    else if (people.size < options.maximum) people.add(person)
                }
            }
        }
    }
    Row(Modifier.fillMaxWidth().imePadding().padding(horizontal = Grid.margin, vertical = 12.dp), horizontalArrangement = Arrangement.End) {
        Button(onClick = { state.confirmingGroup = true }, enabled = refusal == null && !settled, modifier = Modifier.testTag("newgroup.create")) { Text("Create group") }
    }
    if (state.confirmingGroup) AlertDialog(
        onDismissRequest = { state.confirmingGroup = false },
        title = { Text("Create this group?") },
        text = { Text(listOfNotNull("${namesOf(people)} will see it in their conversations right away. It can't be undone from here.", cannotGo).joinToString("\n\n")) },
        confirmButton = {
            TextButton(onClick = { onCreate(directory.accountId, people.toList(), title) }) { Text("Create") }
        },
        dismissButton = { TextButton(onClick = { state.confirmingGroup = false }) { Text("Cancel") } },
    )
}

/**
 * What of [shared] can't go to a group on [service], which takes files up to [most] bytes: the files the phone could not take in ([InboxStore.Shared.problem],
 * those over its own limit among them), and those the service won't take. Null when all of it can, as far as is known: an older server does not say [most].
 * Only said: the rest can still go, and the group's composer asks the server about each file once it is made.
 */
internal fun cannotGo(shared: InboxStore.Shared, service: String, most: Long?): String? =
    listOfNotNull(shared.problem, tooLarge(shared, service, most)).joinToString("\n").ifEmpty { null }

private fun tooLarge(shared: InboxStore.Shared, service: String, most: Long?): String? {
    val files = shared.files
    val over = files.filter { most != null && it.length > most }
    if (over.isEmpty()) return null
    val which = when {
        files.size > 1 && over.size == files.size -> "These files are"
        files.size > 1 -> "${over.size} of these ${files.size} files ${if (over.size == 1) "is" else "are"}"
        // By name after one that was left out, or both would seem to be about the same file.
        shared.problem != null -> "${over[0].name} is"
        over[0].isPicture -> "This photo is"
        over[0].isVideo -> "This video is"
        else -> "This file is"
    }
    return "$which too large for $service, which takes files up to ${most!! / (1024 * 1024)} MB."
}

/**
 * Somebody found for a new group, as Google Messages' Start chat lists them since 2025: a segment of one rounded group that turns into a tinted pill
 * with a tick when picked (the list item's own shape morph, from its rounded rectangle) and back when picked again.
 */
@Composable
private fun PickRow(person: ContactPerson, service: Service, picked: Boolean, index: Int, count: Int, onPick: () -> Unit) {
    val haptics = LocalHapticFeedback.current
    val colours = MaterialTheme.colorScheme
    SegmentedListItem(
        checked = picked,
        onCheckedChange = { on -> haptics.performHapticFeedback(if (on) HapticFeedbackType.ToggleOn else HapticFeedbackType.ToggleOff); onPick() },
        shapes = ListItemDefaults.segmentedShapes(index, count, ListItemDefaults.shapes(selectedShape = CircleShape)),
        // Segments in the search field's tone; a picked one in the tone the picked chips above share.
        colors = ListItemDefaults.segmentedColors(containerColor = colours.surfaceContainerHighest, selectedContainerColor = colours.secondaryContainer),
        enabled = !person.cannotMessage,
        leadingContent = { PersonAvatar(personOf(person), Grid.avatar) },
        supportingContent = { Text(detailOf(person, service.title), maxLines = 1, overflow = TextOverflow.Ellipsis) },
        trailingContent = {
            // The row says whether it is picked to TalkBack itself, as a toggle.
            if (picked) Icon(Symbols.CheckCircle, null, tint = colours.primary)
            else Icon(Symbols.RadioButtonUnchecked, null, tint = colours.onSurfaceVariant)
        },
        modifier = Modifier.testTag("newgroup.person"),
    ) { Text(person.name, maxLines = 1, overflow = TextOverflow.Ellipsis) }
}

// "Sam", "Sam and Ben", "Sam, Ben and Kim".
private fun namesOf(people: List<ContactPerson>): String {
    val names = people.map { it.name }
    return if (names.size <= 1) names.joinToString() else names.dropLast(1).joinToString(", ") + " and " + names.last()
}
