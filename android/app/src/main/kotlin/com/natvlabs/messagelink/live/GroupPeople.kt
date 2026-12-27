package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.model.Service
import com.natvlabs.messagelink.protocol.ChatSummary
import com.natvlabs.messagelink.protocol.ContactPerson
import java.time.Instant

/**
 * The people New group offers. Before anything is typed, those the service ranks and those lately written to on the account, from the conversations this
 * phone already has: no service is asked. Typing matches the same people at once, ahead of what the service's own search finds. Everybody is under their
 * service's own id ([native]), so one person found two ways is one row, and is picked and sent once.
 */
object GroupPeople {
    /** One run of rows; [title] is null once something is typed, when they are all one list. */
    data class Section(val title: String?, val people: List<ContactPerson>)

    const val FREQUENT = "Frequent"
    const val RECENT = "Recent"
    /** As many as New chat ranks, and a few screens of the rest: past that, a name is quicker typed than found. */
    private const val MOST_FREQUENT = 5
    private const val MOST_RECENT = 20

    /**
     * [person] under their service's own id, as the PC's PersonIds.Native: a conversation names them "fb:<id>" on Messenger and "<account>:user:<id>" on
     * Instagram, and a search by the id alone. Anybody else is unchanged.
     */
    fun native(person: ContactPerson): ContactPerson {
        val account = person.accountId
        val prefix = when {
            account.startsWith("messenger:") -> "fb:"
            account.startsWith("instagram:") && account.endsWith(INSTAGRAM_ACCOUNT) -> account.dropLast(INSTAGRAM_ACCOUNT.length) + "user:"
            else -> return person
        }
        return person.copy(id = person.id.removePrefix(prefix))
    }

    /**
     * What makes two entries one person on their account: a Google Messages number however it is written, otherwise the service's own id. All of the number,
     * as a group's people are counted: two countries' numbers can end alike, and one of them would hide the other.
     */
    fun key(person: ContactPerson): String =
        (if (serviceOf(person.accountId) == Service.GoogleMessages) countedNumber(person.phone.orEmpty()).ifEmpty { null } else null) ?: native(person).id

    /**
     * Everybody on [accountId] with a conversation of their own among [chats], newest first. Not from a conversation that takes no message ([blocked]), is
     * archived or spam, or doesn't say which one person it is with.
     */
    fun written(chats: Iterable<ChatSummary>, accountId: String, archived: (ChatSummary) -> Boolean, blocked: (ChatSummary) -> Boolean): List<ContactPerson> = chats
        .filter { !it.isGroup && it.accountId == accountId && !it.isSpam && !it.isReadOnly && !MergeEdits.isCall(it) && !archived(it) && !blocked(it) }
        .sortedByDescending { it.lastActivity ?: Instant.EPOCH }
        .mapNotNull(::personOf)
        .distinctBy(::key)

    /** What the form lists for what is [typed]: [frequent] and [written] apart, or those of them it matches and then everybody the service [found]. */
    fun sections(frequent: List<ContactPerson>, written: List<ContactPerson>, found: List<ContactPerson>, typed: String): List<Section> {
        val query = typed.trim()
        if (query.isEmpty()) {
            val top = distinct(frequent).take(MOST_FREQUENT)
            val shown = top.mapTo(HashSet(), ::key)
            return listOf(Section(FREQUENT, top), Section(RECENT, distinct(written).filter { key(it) !in shown }.take(MOST_RECENT))).filter { it.people.isNotEmpty() }
        }
        val matcher = SearchText.Matcher(query)
        // Matched before each is taken once: Google's name for somebody and the one their conversation has here can differ, and either finds them.
        val here = (frequent + written).filter { matcher.matches(listOf(it.name, it.username)) || SearchText.phoneMatches(query, listOf(it.phone)) }
        return listOf(Section(null, distinct(here + found))).filter { it.people.isNotEmpty() }
    }

    // Each once, where they first come, by a name rather than the bare number Google's search puts first when a whole number is typed.
    private fun distinct(people: List<ContactPerson>) = people.filter { !it.isSelf && it.id.isNotBlank() }.map(::native).groupBy(::key).values
        .map { same -> same.firstOrNull { it.phone.isNullOrBlank() || countedNumber(it.name) != countedNumber(it.phone) } ?: same.first() }

    // The one other person of a one-to-one conversation, by the name the list shows for it. Google lists some people twice, once without a number
    // (memberOf); a group there is made of numbers, so somebody without one can't be in it.
    private fun personOf(chat: ChatSummary): ContactPerson? {
        val others = chat.participants.filter { it.isSelf != true && it.id != chat.accountId && it.id.isNotBlank() }
        val google = serviceOf(chat.accountId) == Service.GoogleMessages
        val other = others.singleOrNull() ?: others.filter { !it.phone.isNullOrBlank() }.singleOrNull() ?: return null
        val number = if (!google) null else other.id.takeIf(NUMBER::matches) ?: other.phone?.takeIf { MergeSuggestions.phoneKey(it) != null } ?: return null
        val name = chat.title.ifBlank { other.displayName }.ifBlank { return null }
        return native(ContactPerson(accountId = chat.accountId, id = other.id, name = name, username = other.username, phone = number))
    }

    private const val INSTAGRAM_ACCOUNT = "account"
    // Google's id for a person is their number; [ChatParticipant.phone] is that number as the phone writes it, which can lack its country.
    private val NUMBER = Regex("""\+?\d{7,15}""")
}
