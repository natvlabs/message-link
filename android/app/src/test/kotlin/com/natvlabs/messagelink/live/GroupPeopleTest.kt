package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.protocol.ChatParticipant
import com.natvlabs.messagelink.protocol.ChatSummary
import com.natvlabs.messagelink.protocol.ContactPerson
import org.junit.Assert.assertEquals
import org.junit.Test
import java.time.Instant

/** Who New group offers before and while a name is typed, from the conversations here, and that one person is one row however they were found. */
class GroupPeopleTest {
    private val google = "google-direct:paired"
    private val messenger = "messenger:account"
    private val instagram = "instagram:account"
    private val added = "instagram:account:0123456789abcdef:account"

    private fun chat(account: String, id: String, name: String, vararg people: ChatParticipant, at: Long = 0, type: String = "single") =
        ChatSummary(id = "$account:$id", accountId = account, title = name, type = type, participants = people.toList() + ChatParticipant("me", "You", isSelf = true),
            lastActivity = Instant.ofEpochSecond(at))
    private fun written(vararg chats: ChatSummary, account: String, archived: Set<String> = emptySet(), blocked: Set<String> = emptySet()) =
        GroupPeople.written(chats.toList(), account, { it.isArchived || it.id in archived }, { it.id in blocked })
    private fun names(sections: List<GroupPeople.Section>) = sections.map { section -> section.title to section.people.map { it.name } }

    @Test
    fun thoseWrittenToOnTheAccountComeNewestFirst() {
        val sam = chat(messenger, "1", "Sam", ChatParticipant("fb:100", "Sam Rivera"), at = 10)
        val kim = chat(messenger, "2", "Kim", ChatParticipant("fb:200", "Kim Novak"), at = 20)
        val elsewhere = chat(instagram, "3", "Ben", ChatParticipant("instagram:user:300", "Ben Ito"), at = 30)
        val people = written(sam, kim, elsewhere, account = messenger)
        assertEquals("by the name the list shows", listOf("Kim", "Sam"), people.map { it.name })
        assertEquals("by Facebook's own id", listOf("200", "100"), people.map { it.id })
        assertEquals(setOf(messenger), people.map { it.accountId }.toSet())
    }

    @Test
    fun aConversationThatCantBeWrittenToOrNamesNobodyOffersNobody() {
        val sam = ChatParticipant("fb:100", "Sam")
        val fine = chat(messenger, "fine", "Sam", sam)
        val none = arrayOf(
            fine.copy(id = "group", type = "group"), fine.copy(id = "spam", isSpam = true), fine.copy(id = "archived", isArchived = true),
            fine.copy(id = "put away here"), fine.copy(id = "read only", isReadOnly = true), fine.copy(id = "refused"), fine.copy(id = "calls", isCallHistory = true),
            chat(messenger, "nobody", "Lone"), chat(messenger, "two", "Pair", sam, ChatParticipant("fb:101", "Alex")),
        )
        assertEquals(emptyList<ContactPerson>(), written(*none, account = messenger, archived = setOf("put away here"), blocked = setOf("refused")))
        assertEquals(listOf("Sam"), written(*none, fine, account = messenger, archived = setOf("put away here"), blocked = setOf("refused")).map { it.name })
    }

    /** Google groups are made of numbers: the id where it is one, as the number beside it can be written without its country. */
    @Test
    fun aGooglePersonIsTheirNumber() {
        val dad = chat(google, "1", "Dad", ChatParticipant("+12025550147", "Dad", phone = "(202) 555-0147"), at = 3)
        val twice = chat(google, "2", "Mom", ChatParticipant("+12025550148", "Mom", phone = "(202) 555-0148"), ChatParticipant("x7", "Mom"), at = 2)
        val other = chat(google, "3", "Kim", ChatParticipant("person:kim", "Kim", phone = "+12025550149"), at = 1)
        val sender = chat(google, "4", "Bank", ChatParticipant("BANK", "Bank"))
        val short = chat(google, "5", "Codes", ChatParticipant("24273", "Codes", phone = "24273"))
        assertEquals(listOf("+12025550147", "+12025550148", "+12025550149"), written(dad, twice, other, sender, short, account = google).map { it.phone })
    }

    @Test
    fun oneIdHoweverItWasFound() {
        fun id(account: String, id: String) = GroupPeople.native(ContactPerson(accountId = account, id = id)).id
        assertEquals("100", id(messenger, "fb:100"))
        assertEquals("100", id(messenger, "100"))
        assertEquals("300", id(instagram, "instagram:user:300"))
        assertEquals("300", id(added, "instagram:account:0123456789abcdef:user:300"))
        assertEquals("another account's is left for the service to refuse", "instagram:user:300", id(added, "instagram:user:300"))
        assertEquals("+12025550147", id(google, "+12025550147"))
    }

    @Test
    fun beforeTypingTheRankedComeFirstAndNobodyTwice() {
        val dad = ContactPerson(google, "+12025550147", "Dad", phone = "+12025550147")
        val self = ContactPerson(google, "+12025550100", "Me", phone = "+12025550100", isSelf = true)
        val written = listOf(ContactPerson(google, "2025550147", "Dad", phone = "(202) 555-0147"), ContactPerson(google, "+12025550149", "Kim", phone = "+12025550149"))
        assertEquals(listOf("Frequent" to listOf("Dad"), "Recent" to listOf("Kim")), names(GroupPeople.sections(listOf(dad, self), written, emptyList(), " ")))
        assertEquals("nobody ranked", listOf("Recent" to listOf("Dad", "Kim")), names(GroupPeople.sections(emptyList(), written, emptyList(), "")))
        assertEquals(emptyList<GroupPeople.Section>(), GroupPeople.sections(emptyList(), emptyList(), emptyList(), ""))
    }

    /** Two countries' numbers can end alike: each is their own person, while one number written two ways is one. */
    @Test
    fun aNumberIsAllOfItsDigits() {
        fun google(number: String, name: String) = ContactPerson(google, number, name, phone = number)
        val us = google("+12025550147", "Dad")
        val abroad = google("+9992025550147", "Ann")
        assertEquals(listOf("Recent" to listOf("Dad", "Ann")), names(GroupPeople.sections(emptyList(), listOf(us, abroad, google("(202) 555-0147", "Dad again")), emptyList(), "")))
    }

    /** A whole number typed comes back first as itself, then as whose it is: they are listed by name, which the question before a group is made says. */
    @Test
    fun aTypedNumberIsListedAsWhoseItIs() {
        val typed = ContactPerson(google, "2025550147", "2025550147", phone = "2025550147")
        val dad = ContactPerson(google, "+12025550147", "Dad", phone = "+12025550147")
        assertEquals(listOf(null to listOf("Dad")), names(GroupPeople.sections(emptyList(), emptyList(), listOf(typed, dad), "2025550147")))
        assertEquals("nobody's", listOf(null to listOf("2025550147")), names(GroupPeople.sections(emptyList(), emptyList(), listOf(typed), "2025550147")))
    }

    /** Google's name for somebody ranked and the one their conversation has here can differ: either finds them, once. */
    @Test
    fun eitherOfTheirNamesFindsThem() {
        val ranked = listOf(ContactPerson(google, "+12025550147", "Robert Hale", phone = "+12025550147"))
        val written = listOf(ContactPerson(google, "+12025550147", "Uncle Bob", phone = "+12025550147"))
        assertEquals(listOf(null to listOf("Uncle Bob")), names(GroupPeople.sections(ranked, written, emptyList(), "uncle")))
        assertEquals(listOf(null to listOf("Robert Hale")), names(GroupPeople.sections(ranked, written, emptyList(), "hale")))
        assertEquals("by the number both have", listOf(null to listOf("Robert Hale")), names(GroupPeople.sections(ranked, written, emptyList(), "555-0147")))
    }

    /** Those here are matched at once, and stay where they are as the service's answer arrives below them. */
    @Test
    fun typingMatchesThoseHereAheadOfTheServicesAnswer() {
        val sam = ContactPerson(messenger, "100", "Sam Rivera")
        val kim = ContactPerson(messenger, "200", "Kim Novak", username = "kimn")
        val here = listOf(sam, kim)
        assertEquals(listOf(null to listOf("Sam Rivera")), names(GroupPeople.sections(emptyList(), here, emptyList(), "riv")))
        assertEquals(listOf(null to listOf("Kim Novak")), names(GroupPeople.sections(emptyList(), here, emptyList(), "kimn")))
        val found = listOf(ContactPerson(messenger, "fb:100", "Sam Rivera"), ContactPerson(messenger, "101", "Sam Reed"))
        val both = GroupPeople.sections(emptyList(), here, found, "sam")
        assertEquals(listOf(null to listOf("Sam Rivera", "Sam Reed")), names(both))
        assertEquals(listOf("100", "101"), both.single().people.map { it.id })
        val dad = ContactPerson(google, "+12025550147", "Dad", phone = "+12025550147")
        assertEquals("by number", listOf(null to listOf("Dad")), names(GroupPeople.sections(listOf(dad), emptyList(), emptyList(), "555-0147")))
    }
}
