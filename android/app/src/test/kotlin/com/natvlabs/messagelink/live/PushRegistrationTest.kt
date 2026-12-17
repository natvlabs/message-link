package com.natvlabs.messagelink.live

import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.Job
import kotlinx.coroutines.cancelChildren
import kotlinx.coroutines.test.TestScope
import kotlinx.coroutines.test.runCurrent
import kotlinx.coroutines.test.runTest
import org.junit.Assert.assertEquals
import org.junit.Test

/** When the phone's push address is registered (PushRegistration), through its interface alone: each registration is held until the test answers it. */
@OptIn(ExperimentalCoroutinesApi::class)
class PushRegistrationTest {
    private class World(private val test: TestScope) {
        val job = Job(test.coroutineContext[Job])
        /** What a registration is made of, and what each one that began read. */
        var value = 1
        val read = ArrayList<Int>()
        private var answer = CompletableDeferred<Boolean>()
        val registration = PushRegistration(CoroutineScope(test.coroutineContext + job)) {
            read += value
            answer = CompletableDeferred()
            answer.await()
        }

        fun step(act: PushRegistration.() -> Unit) { registration.act(); test.runCurrent() }
        fun change(to: Int) { value = to; step { changed() } }
        fun answer(done: Boolean) { answer.complete(done); test.runCurrent() }
    }

    private fun check(body: World.() -> Unit) = runTest { World(this).apply(body).job.cancel() }

    @Test
    fun anOrdinaryConnectionRegistersOnce() = check {
        step { expire() }
        step { ensure() }
        step { ensure() }
        answer(true)
        step { ensure() }
        assertEquals(listOf(1), read)
    }

    @Test
    fun manyChangesDuringOneRegistrationMakeOneMoreWithTheNewestValue() = check {
        step { ensure() }
        change(2); change(3); change(4)
        assertEquals("never two at once", listOf(1), read)
        answer(true)
        assertEquals(listOf(1, 4), read)
        answer(true)
        step { ensure() }
        assertEquals(listOf(1, 4), read)
    }

    @Test
    fun aChangeDuringTheSecondRegistrationIsNotLostEither() = check {
        step { ensure() }
        change(2)
        answer(true)
        change(3)
        answer(true)
        assertEquals(listOf(1, 2, 3), read)
    }

    @Test
    fun aFailedRegistrationWaitsToBeAskedAgain() = check {
        step { ensure() }
        answer(false)
        assertEquals("nothing tries again by itself", listOf(1), read)
        step { ensure() }
        assertEquals(listOf(1, 1), read)
    }

    @Test
    fun aChangeDuringARegistrationThatFailsIsRegisteredOnce() = check {
        step { ensure() }
        change(2)
        answer(false)
        assertEquals(listOf(1, 2), read)
        answer(false)
        assertEquals(listOf(1, 2), read)
    }

    /** The connection went while the phone registered: what it told the old one is told again over the new one. */
    @Test
    fun aNewConnectionDuringARegistrationIsToldAgain() = check {
        step { ensure() }
        step { expire() }
        step { ensure() }
        answer(true)
        assertEquals(listOf(1, 1), read)
    }

    @Test
    fun aCancelledRegistrationDoesNotHoldUpTheNext() = check {
        step { ensure() }
        job.cancelChildren()
        change(2)
        assertEquals(listOf(1, 2), read)
    }

    /** The server was left (its inbox closed) with a change waiting: nothing more is told to it. */
    @Test
    fun nothingIsRegisteredOnceTheScopeEnds() = check {
        step { ensure() }
        change(2)
        job.cancel()
        change(3)
        assertEquals(listOf(1), read)
    }
}
