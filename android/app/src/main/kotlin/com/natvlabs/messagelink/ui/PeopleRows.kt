package com.natvlabs.messagelink.ui

import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.offset
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.text.BasicTextField
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.SolidColor
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import com.natvlabs.messagelink.model.Person
import com.natvlabs.messagelink.protocol.ContactPerson
import com.natvlabs.messagelink.ui.theme.Grid
import com.natvlabs.messagelink.ui.theme.Symbols

/** The search field at the top of a sheet of people. [onClear] offers a Clear button while something is typed, for a list whose words stay after a pick. */
@Composable
internal fun SearchPill(query: String, hint: String, tag: String, onClear: (() -> Unit)? = null, onQuery: (String) -> Unit) {
    Surface(
        color = MaterialTheme.colorScheme.surfaceContainerHighest,
        shape = CircleShape,
        modifier = Modifier.padding(horizontal = Grid.margin).fillMaxWidth().height(Grid.search),
    ) {
        Row(verticalAlignment = Alignment.CenterVertically, modifier = Modifier.padding(start = Grid.margin, end = Grid.margin)) {
            Icon(Symbols.Search, null, tint = MaterialTheme.colorScheme.onSurfaceVariant)
            Spacer(Modifier.width(Grid.margin))
            Box(Modifier.weight(1f)) {
                if (query.isEmpty()) Text(hint, color = MaterialTheme.colorScheme.onSurfaceVariant, style = MaterialTheme.typography.bodyLarge, maxLines = 1,
                    overflow = TextOverflow.Ellipsis)
                BasicTextField(
                    value = query, onValueChange = onQuery, singleLine = true,
                    textStyle = MaterialTheme.typography.bodyLarge.copy(color = MaterialTheme.colorScheme.onSurface),
                    cursorBrush = SolidColor(MaterialTheme.colorScheme.primary),
                    modifier = Modifier.fillMaxWidth().testTag(tag),
                )
            }
            if (onClear != null && query.isNotEmpty()) IconButton(onClick = onClear, Modifier.offset(12.dp).testTag("$tag.clear")) {
                Icon(Symbols.Close, "Clear", tint = MaterialTheme.colorScheme.onSurfaceVariant)
            }
        }
    }
}

@Composable
internal fun Header(title: String, start: Dp = Grid.margin + 8.dp) {
    Text(title, style = MaterialTheme.typography.labelLarge, color = MaterialTheme.colorScheme.primary,
        modifier = Modifier.padding(start = start, top = 12.dp, bottom = 4.dp))
}

/** The way into New group, first in New chat and in Send to. */
@Composable
internal fun NewGroupRow(onClick: () -> Unit) {
    PersonRow(title = "New group", subtitle = null, onClick = onClick) {
        Box(
            Modifier.size(Grid.avatar).clip(CircleShape).background(MaterialTheme.colorScheme.secondaryContainer),
            contentAlignment = Alignment.Center,
        ) { Icon(Symbols.GroupAdd, null, tint = MaterialTheme.colorScheme.onSecondaryContainer) }
    }
}

@Composable
internal fun PersonRow(title: String, subtitle: String?, onClick: () -> Unit, leading: @Composable () -> Unit) {
    Row(
        verticalAlignment = Alignment.CenterVertically,
        modifier = Modifier.fillMaxWidth().clickable(onClick = onClick).height(if (subtitle == null) 56.dp else Grid.row)
            .padding(horizontal = Grid.margin),
    ) {
        leading()
        Spacer(Modifier.width(Grid.textStart - Grid.margin - Grid.avatar))
        Column(Modifier.weight(1f)) {
            Text(title, style = MaterialTheme.typography.titleMedium, maxLines = 1, overflow = TextOverflow.Ellipsis)
            subtitle?.let {
                // Two lines, which the row has room for, so a merge of several services still shows that it is archived.
                Text(it, style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant, maxLines = 2, overflow = TextOverflow.Ellipsis)
            }
        }
    }
}

internal fun personOf(person: ContactPerson) = Person(person.id, person.name, Math.floorMod(person.id.hashCode(), 8))

// [on]: the service, and the account where that has to be said.
internal fun detailOf(person: ContactPerson, on: String): String {
    val number = person.phone?.let { android.telephony.PhoneNumberUtils.formatNumber(it, java.util.Locale.getDefault().country) ?: it }
    return listOfNotNull(number ?: person.username?.let { "@$it" } ?: person.email, on, "Can't message".takeIf { person.cannotMessage }).joinToString(" · ")
}
