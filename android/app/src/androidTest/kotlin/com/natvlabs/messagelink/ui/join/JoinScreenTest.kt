package com.natvlabs.messagelink.ui.join

import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.safeDrawingPadding
import androidx.compose.material3.Surface
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.ui.Modifier
import androidx.lifecycle.ViewModelProvider
import androidx.test.core.app.ActivityScenario
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import androidx.test.uiautomator.By
import androidx.test.uiautomator.UiDevice
import androidx.test.uiautomator.Until
import com.natvlabs.messagelink.InboxStore
import com.natvlabs.messagelink.TailnetStep
import com.natvlabs.messagelink.protocol.JoinLink
import com.natvlabs.messagelink.protocol.PairFailure
import com.natvlabs.messagelink.ui.theme.MessagesTheme
import org.junit.Assert.*
import org.junit.Test
import org.junit.runner.RunWith

/** The join screen's Tailscale steps and a followed code's panel, drawn from a given state: nothing starts Tailscale or opens a page. Run on an unjoined emulator install only. */
@RunWith(AndroidJUnit4::class)
class JoinScreenTest {
    private val device = UiDevice.getInstance(InstrumentationRegistry.getInstrumentation())

    private fun tailscaleStep(step: TailnetStep, check: () -> Unit) = drawn(check) { store ->
        TailscalePanel(store, step, "messagelink", onServerName = {}, error = null, onAsk = { fail("Nothing asks a server here") })
    }

    private fun drawn(check: () -> Unit, content: @Composable (InboxStore) -> Unit) {
        check(android.os.Build.FINGERPRINT.contains("generic") || android.os.Build.MODEL.contains("sdk")) { "Emulator only" }
        // The store opens a joined installation's server as it is made.
        val context = InstrumentationRegistry.getInstrumentation().targetContext
        check(!java.io.File(context.noBackupFilesDir, "server.json").exists()) { "Use an unjoined installation" }
        ActivityScenario.launch(ComponentActivity::class.java).use { scenario ->
            scenario.onActivity { activity ->
                val store = ViewModelProvider(activity)[InboxStore::class.java]
                // The activity draws edge to edge: kept clear of the status bar, the top row counts as visible.
                activity.setContent {
                    MessagesTheme {
                        Surface { Box(Modifier.safeDrawingPadding()) { content(store) } }
                    }
                }
            }
            check()
        }
    }

    @Test fun signInStepSaysItIsWaitingForTailscale() = tailscaleStep(TailnetStep.SignIn("https://login.tailscale.invalid/a/test")) {
        val waiting = device.wait(Until.findObject(By.text("Waiting for Tailscale…")), 5_000)
        assertNotNull("The sign-in step shows that it is waiting for Tailscale", waiting)
        val words = device.findObject(By.text("Finish signing in to Tailscale on its page, then come back here."))
        assertNotNull("The sign-in step says to come back once signed in", words)
        assertNotNull(device.findObject(By.text("Open the sign-in page")))
        assertTrue("The waiting row sits above the words", waiting.visibleBounds.bottom <= words.visibleBounds.top)
    }

    // By either route: no Join, no Try again, and no other route, which would only try the same code there.
    private fun spentCode(byAddress: Boolean) {
        val link = (JoinLink.parse("https://messagelink.natvlabs.com/join#v=1&n=messagelink-server&a=server.lan%3A8787&f=${"ab".repeat(32)}&c=ABCDE-FGHJK") as JoinLink.Parsed.Link).link
        drawn({
            assertNotNull("A new code can be scanned", device.wait(Until.findObject(By.text(JoinWords.ScanAgain)), 5_000))
            for (words in listOf(JoinWords.Join, JoinWords.TryAgain, JoinWords.SignIn, JoinWords.UseTailscale, JoinWords.UseHomeAddress))
                assertNull("The spent code is offered again: $words", device.findObject(By.text(words)))
        }) { store ->
            LaunchedEffect(Unit) {
                store.codeByAddress = byAddress
                store.refuseJoin(PairFailure.Interrupted())
            }
            if (store.joinFailure != null) Column { CodePanel(store, link, null, onJoin = { fail("Nothing joins here") }, onScan = {}) }
        }
    }

    @Test fun aSpentCodeAsksOnlyForANewOneThroughTailscale() = spentCode(byAddress = false)
    @Test fun aSpentCodeAsksOnlyForANewOneByAddress() = spentCode(byAddress = true)
}
