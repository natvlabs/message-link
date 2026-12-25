package com.natvlabs.messagelink.ui

import androidx.compose.runtime.saveable.SaverScope
import com.natvlabs.messagelink.InboxStore
import com.natvlabs.messagelink.live.LiveInbox
import com.natvlabs.messagelink.model.Chat
import com.natvlabs.messagelink.model.Member
import com.natvlabs.messagelink.model.Service
import com.natvlabs.messagelink.protocol.ContactPerson
import org.junit.Assert.*
import org.junit.Test

class NewChatStateTest {
    private val person = ContactPerson(accountId = "instagram:sample", id = "sample-person", name = "Sample Person")
    private fun recreate(state: NewChatState): NewChatState {
        val saved = with(NewChatState.Saver) { object : SaverScope {
            override fun canBeSaved(value: Any) = value is String || value is Boolean
        }.save(state) }
        return NewChatState.Saver.restore(checkNotNull(saved))!!
    }

    // Two Google Messages phones can both rank one person under Frequent, by the same id: a list with one name twice closes the app.
    @Test fun onePersonOnTwoAccountsHasARowForEach() {
        val both = listOf("google-direct:one", "google-direct:two").map { ContactPerson(accountId = it, id = "+12025550147", name = "Sample Person") }
        assertEquals(2, both.map(::rowKey).distinct().size)
        assertEquals(rowKey(both[0]), rowKey(both[0].copy(name = "Renamed")))
    }

    private val one = "google-direct:paired"
    private val two = "google-direct:account:0123456789abcdef0123456789abcdef:paired"
    private fun ranked(account: String) = ContactPerson(accountId = account, id = "+12025550147", name = "Sample Person", phone = "+12025550147")
    private fun on(account: String, phone: String? = "(202) 555-0147") = Member(Service.GoogleMessages, phone = phone, accountId = account)
    private fun chat(id: String, vararg members: Member, chosen: List<Member> = emptyList(), phones: List<String> = members.mapNotNull { it.phone }) =
        Chat(id, "Sample Person", emptyList(), members.toList(), messages = emptyList(), chosen = chosen, searchPhones = phones)

    /** Each row wears the picture of the conversation it opens, which is the one on its own account. */
    @Test fun aFrequentPersonIsTheirConversationOnTheirOwnAccount() {
        val first = chat("first", on(one))
        val second = chat("second", on(two))
        assertEquals("first", conversationWith(listOf(first, second), ranked(one))?.id)
        assertEquals("second", conversationWith(listOf(first, second), ranked(two))?.id)
        assertNull("written to on the other account only", conversationWith(listOf(first), ranked(two)))
        assertNull("nor by a group's member", conversationWith(listOf(second.copy(group = true)), ranked(two)))
    }

    @Test fun aFrequentPersonIsTheMergeThatHoldsTheirConversation() {
        val messenger = Member(Service.Messenger, accountId = "messenger:sample")
        val merged = chat("merged:a", on(one), messenger)
        assertEquals("merged:a", conversationWith(listOf(merged), ranked(one))?.id)
        assertNull(conversationWith(listOf(merged), ranked(two)))
        val both = chat("merged:b", on(one), on(two))
        assertEquals(listOf("merged:b", "merged:b"), listOf(one, two).map { conversationWith(listOf(both), ranked(it))?.id })
        // The account is in the merge by somebody's other number: the conversation with this one is elsewhere, or not yet begun.
        assertNull(conversationWith(listOf(chat("merged:c", on(one), on(two, "+12025550199"))), ranked(two)))
        // One that takes no message is in the merge all the same.
        assertEquals("merged:d", conversationWith(listOf(chat("merged:d", messenger, chosen = listOf(messenger, on(two)))), ranked(two))?.id)
    }

    /** Google lists the person of some conversations twice, which leaves its member no one number: the conversation's own say. */
    @Test fun aConversationWithItsPersonListedTwiceIsStillFound() {
        val twice = chat("twice", on(two, phone = null), phones = listOf("+12025550147", "+12025550199"))
        assertEquals("twice", conversationWith(listOf(twice), ranked(two))?.id)
        assertNull(conversationWith(listOf(twice), ranked(one)))
    }

    @Test fun aFrequentRowNamesItsAccountOnceThereAreSeveral() {
        fun directory(account: String, service: Service, name: String?) = InboxStore.Directory(account, service, null, null, name)
        val first = directory(one, Service.GoogleMessages, "+12025550101")
        val second = directory(two, Service.GoogleMessages, "+12025550102")
        val messenger = directory("messenger:sample", Service.Messenger, "Sample")
        assertEquals(listOf("Google Messages - +12025550101", "Google Messages - +12025550102"),
            listOf(one, two).map { frequentOn(ranked(it), listOf(first, second, messenger)) })
        assertEquals("Google Messages", frequentOn(ranked(one), listOf(first, messenger)))
    }

    @Test fun firstMessageKeepsItsRecipientAndWordsThroughRecreation() {
        val state = NewChatState("Sample").apply {
            firstMessageFor(person)
            firstText = "A half-written first message"
        }
        val restored = recreate(state)
        assertEquals("Sample", restored.query)
        assertEquals(person, restored.firstContact)
        assertEquals("A half-written first message", restored.firstText)
        assertFalse(restored.firstAttempted)
        // A new search result must not inherit words addressed to the previous person.
        restored.firstMessageFor(person.copy(id = "another-person"))
        assertEquals("", restored.firstText)
    }

    @Test fun firstMessageInFlightOrWithAnUnknownOutcomeDoesNotBecomeSendableAgain() {
        val state = NewChatState().apply {
            firstMessageFor(person)
            firstText = "Sent once"
            beginFirstMessage()
        }
        assertTrue(recreate(state).firstAttempted)
        assertNotNull(recreate(state).firstProblem)
        state.finishFirstMessage(LiveInbox.Started.Unsure("The answer did not arrive."))
        assertTrue(recreate(state).firstAttempted)
        assertEquals("The answer did not arrive.", recreate(state).firstProblem)
        state.finishFirstMessage(LiveInbox.Started.Failed("Nothing was sent."))
        assertFalse(recreate(state).firstAttempted)
        assertEquals("Sent once", recreate(state).firstText)
    }

    @Test fun aFirstMessageTurnedDownCanBeSentAgainAsItIsWritten() {
        val state = NewChatState().apply {
            firstMessageFor(person)
            firstText = "Synthetic first message"
        }
        assertTrue(state.canSendFirst(1000))
        assertFalse("too long", state.canSendFirst(5))
        assertFalse("no first message here", state.canSendFirst(0))
        state.beginFirstMessage()
        assertFalse("on its way", state.canSendFirst(1000))
        state.finishFirstMessage(LiveInbox.Started.Failed("Nothing was sent."))
        assertEquals("Nothing was sent.", state.firstProblem)
        assertTrue("certainly not sent: Send takes the same words", state.canSendFirst(1000))
        // One that may have gone is never offered again, nor by a form made anew.
        for (outcome in listOf(LiveInbox.Started.Unsure("It may have been sent."), LiveInbox.Started.Opened("instagram:thread"))) {
            state.finishFirstMessage(outcome)
            assertFalse(state.canSendFirst(1000))
            assertFalse(recreate(state).canSendFirst(1000))
        }
        state.beginFirstMessage()
        assertFalse(recreate(state).canSendFirst(1000))
    }

    @Test fun groupSelectionAndConfirmationStayOnTheirOriginalAccount() {
        val state = NewChatState().apply {
            group = true
            groupAccountId = person.accountId
            groupQuery = "Sample"
            groupTitle = "Sample group"
            groupPeople.add(person)
            confirmingGroup = true
        }
        val restored = recreate(state)
        assertTrue(restored.group)
        assertEquals(person.accountId, restored.groupAccountId)
        assertEquals("Sample", restored.groupQuery)
        assertEquals("Sample group", restored.groupTitle)
        assertEquals(listOf(person), restored.groupPeople.toList())
        assertTrue(restored.confirmingGroup)
        assertFalse(restored.groupAttempted)
    }

    @Test fun recreatingAGroupAttemptDoesNotConfirmOrCreateItAgain() {
        val state = NewChatState().apply {
            groupPeople.add(person)
            confirmingGroup = true
            beginGroup()
        }
        val restored = recreate(state)
        assertFalse(restored.confirmingGroup)
        assertTrue(restored.groupAttempted)
        assertNotNull(restored.groupProblem)
        state.finishGroup(LiveInbox.Started.Unsure("It may have been made."))
        assertTrue(recreate(state).groupAttempted)
        state.finishGroup(LiveInbox.Started.Failed("Nothing was made."))
        assertFalse(recreate(state).groupAttempted)
    }

    @Test fun choosingAnotherAccountDropsTheOldRecipientsAndConfirmation() {
        val state = recreate(NewChatState().apply {
            groupAccountId = person.accountId
            groupPeople.add(person)
            groupTitle = "Old account group"
            groupQuery = "Sample"
            confirmingGroup = true
        })
        state.chooseGroupAccount("messenger:another-sample")
        assertEquals("messenger:another-sample", state.groupAccountId)
        assertTrue(state.groupPeople.isEmpty())
        assertEquals("", state.groupTitle)
        assertEquals("", state.groupQuery)
        assertFalse(state.confirmingGroup)
    }

    @Test fun anAttemptedGroupCannotSwitchAccountsOrBecomeSendableAgain() {
        val state = NewChatState().apply {
            groupAccountId = person.accountId
            groupPeople.add(person)
            beginGroup()
        }
        val restored = recreate(state)
        restored.chooseGroupAccount("messenger:another-sample")
        assertEquals(person.accountId, restored.groupAccountId)
        assertEquals(listOf(person), restored.groupPeople.toList())
        assertTrue(restored.groupAttempted)
        assertNotNull(restored.groupProblem)
    }
}
