package com.natvlabs.messagelink.ui

import androidx.compose.runtime.saveable.SaverScope
import com.natvlabs.messagelink.live.LiveInbox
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
