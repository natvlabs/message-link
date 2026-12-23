package com.natvlabs.messagelink.ui.conversation

import androidx.compose.foundation.focusable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.relocation.BringIntoViewRequester
import androidx.compose.foundation.relocation.bringIntoViewRequester
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.selection.SelectionContainer
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.Button
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.derivedStateOf
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.runtime.snapshotFlow
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.geometry.Rect
import androidx.compose.ui.layout.boundsInWindow
import androidx.compose.ui.layout.onGloballyPositioned
import androidx.compose.ui.layout.positionInWindow
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.semantics.LiveRegionMode
import androidx.compose.ui.semantics.heading
import androidx.compose.ui.semantics.liveRegion
import androidx.compose.ui.semantics.semantics
import com.natvlabs.messagelink.ui.theme.Mono
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import com.natvlabs.messagelink.model.Message
import com.natvlabs.messagelink.protocol.AgentApproval
import com.natvlabs.messagelink.protocol.ApprovalState
import com.natvlabs.messagelink.ui.theme.Symbols
import kotlinx.coroutines.launch
import java.time.Instant
import java.time.ZoneId
import java.time.format.DateTimeFormatter
import java.time.format.FormatStyle

/**
 * The words for a command Hermes holds for approval, as the PC's AgentApprovals has them. Approve runs it once; Deny
 * refuses it. Nothing broader is offered: "for this session" and "always" reach past the one command shown.
 */
object Approvals {
    fun title(sender: String?) = (sender?.takeIf { it.isNotBlank() } ?: "Hermes") + " wants to run a command"
    fun reason(approval: AgentApproval) = approval.description?.takeIf { it.isNotBlank() }?.let { "Reason: $it" }
    const val ADVISED = "Hermes's safety check advised against running it."
    /** On a command that can only be denied here, why: Hermes named none, or what is shown isn't all of it. */
    fun cut(approval: AgentApproval) =
        if (approval.command.isBlank()) "Hermes didn't say what this command is, so it can only be denied. To run it, approve it in Hermes."
        else "This command can't be shown in full here, so it can only be denied. To run it, approve it in Hermes."

    fun answerable(approval: AgentApproval, now: Instant = Instant.now()) = approval.pending && (approval.expires?.isAfter(now) ?: true)
    /** Approve is offered only when the whole command is shown: a command cut short would run what nobody saw. The server refuses it too. */
    fun approvable(approval: AgentApproval, now: Instant = Instant.now()) = answerable(approval, now) && !approval.cut

    // The longest runs left as they are. A longer one would put what follows it out of sight, so it is said in words.
    private const val MOST_BLANK_LINES = 2
    private const val MOST_SPACES = 40
    private val spaces = Regex("""[\s\u00A0\u1680\u2000-\u200A\u202F\u205F\u3000]{${MOST_SPACES + 1},}""")

    /**
     * The command as every client draws it, and how many lines it has: whole, with each long run of blank lines or spaces said in words, so nothing after
     * one goes unnoticed. The PC's AgentApprovals.Command, held to the same cases as this whole rule is
     * (tests/MessageLink.ContractTests/Fixtures/approval-command-cases.json).
     */
    fun command(approval: AgentApproval): Pair<String, Int> {
        val lines = approval.command.replace("\r\n", "\n").replace('\r', '\n').removeSuffix("\n").split('\n')
        val shown = buildList {
            var at = 0
            while (at < lines.size) {
                var blank = 0
                while (at + blank < lines.size && lines[at + blank].isBlank()) blank++
                if (blank > MOST_BLANK_LINES) add("⋯ $blank blank lines ⋯") else repeat(blank) { add("") }
                at += blank
                if (at < lines.size) add(spaces.replace(lines[at++]) { " ⋯ ${it.value.length} spaces ⋯ " })
            }
        }
        return shown.joinToString("\n") to lines.size
    }

    /**
     * What a box holding a command reports, in dp: the command's height, the box's own, how far the command is scrolled in it, and the part of the box
     * inside the visible conversation (from its top). The rules below are the PC's AgentApprovals, held to the same cases.
     */
    data class Box(val extent: Double, val height: Double, val offset: Double, val visibleTop: Double, val visibleBottom: Double) {
        // The part of the command in view now; empty when the box is scrolled out of the conversation.
        internal val top = offset + maxOf(0.0, visibleTop)
        internal val bottom = maxOf(top, offset + minOf(height, visibleBottom))
    }

    /** What of a command has been in view: whether it is longer than its box, and whether its start and its end have been. None yet: nothing measured. */
    data class View(val overflows: Boolean, val start: Boolean, val end: Boolean) : java.io.Serializable

    // How much of the command's first or last line has to show for it to count, and how much of what was in view stays in view when the next part comes.
    private const val LINE = 24.0
    private const val KEPT = 20.0

    /** [before], given what the box reports now. What has been seen stays seen. */
    fun seen(before: View?, box: Box): View {
        val line = minOf(LINE, box.extent)
        return View(
            overflows = box.extent - box.height > 1,
            start = before?.start == true || box.top <= 1 && box.bottom >= line - 1,
            end = before?.end == true || atEnd(box) && box.top <= box.extent - line + 1,
        )
    }

    /** Whether Approve can be pressed where it is offered: only once the command's start and end have been in view. */
    fun read(view: View?) = view != null && view.start && view.end

    /** Whether the command's end is in view now: the button beside it then goes back to its start. */
    fun atEnd(box: Box) = box.bottom > box.top && box.bottom >= box.extent - 1

    /** The part of the command to bring into view next: the one after what shows, or from its end its start. */
    fun next(box: Box): Pair<Double, Double> {
        if (box.bottom <= box.top) return 0.0 to box.height
        val page = maxOf(box.bottom - box.top, 2 * KEPT)
        return if (atEnd(box)) 0.0 to minOf(box.extent, page) else box.bottom - KEPT to minOf(box.extent, box.bottom - KEPT + page)
    }

    /** Beside a command longer than its box: how many lines it has and, until its end has been in view, what to do; empty for one that fits. */
    fun lengthText(view: View?, lines: Int, approvable: Boolean): String {
        if (view?.overflows != true) return ""
        val length = if (lines == 1) "This command is one long line." else "This command has $lines lines."
        return if (view.end) length else length + if (approvable) " Scroll to the end to approve it." else " Scroll to see the rest."
    }

    const val READ_FIRST = "Scroll up to read the whole command."

    /** How the request stands on a card that has shown [view] of the command. While Approve waits for a part that [lengthText] says nothing about, this says
     *  where it is: in place of the deadline, so the buttons below don't move once it has been seen. */
    fun status(approval: AgentApproval, view: View?, now: Instant = Instant.now()): String = when {
        !approvable(approval, now) || view == null || read(view) || view.overflows && !view.end -> status(approval, now)
        approval.state == ApprovalState.Unknown -> status(approval, now) + " " + READ_FIRST
        else -> READ_FIRST
    }

    fun status(approval: AgentApproval, now: Instant = Instant.now(), zone: ZoneId = ZoneId.systemDefault()): String = when (approval.state) {
        ApprovalState.Pending -> approval.expires?.takeIf { it.isAfter(now) }
            ?.let { "Hermes waits until ${DateTimeFormatter.ofLocalizedTime(FormatStyle.SHORT).format(it.atZone(zone))}, then denies it." }
            ?: "Hermes is waiting for your answer."
        ApprovalState.Unknown -> "Your answer may not have reached Hermes. Answer again while it waits."
        ApprovalState.Approved -> "Approved to run once."
        ApprovalState.Denied -> "Denied. Hermes didn't run it."
        ApprovalState.Expired -> "No answer in time. Hermes didn't run it."
        else -> "Hermes is no longer waiting for an answer."
    }

    /** What an answer came to, when it wasn't the one asked for: Hermes had stopped waiting, or the outcome is unknown. */
    fun outcome(state: String): String? = when (state) {
        ApprovalState.Approved, ApprovalState.Denied -> null
        ApprovalState.Expired -> "Too late: Hermes had stopped waiting and didn't run it."
        ApprovalState.Unknown -> "Your answer may not have reached Hermes. Answer again while it waits."
        else -> "Hermes was no longer waiting for an answer."
    }
}

/**
 * A command Hermes holds for approval, in place of a bubble: the whole command (scrolls past a few lines), why Hermes held it, how the request stands, and
 * Approve and Deny while Hermes waits. Approve can be pressed once the command has been in view in the conversation ([Approvals.read]). The safer answer leads: Approve unless Hermes's own safety check advised against it. [answer] goes to the server and
 * returns the request's state, or null when nothing was settled (the store's notice says why); the card itself changes when the server's copy does.
 */
@Composable
internal fun ApprovalCard(message: Message, maxWidth: Dp, answer: suspend (Boolean) -> String?) {
    val approval = message.approval ?: return
    val scope = rememberCoroutineScope()
    var busy by remember(message.id) { mutableStateOf(false) }
    var said by remember(message.id, approval.state) { mutableStateOf<String?>(null) }
    val answerable = Approvals.answerable(approval)
    val (command, lines) = remember(approval.command) { Approvals.command(approval) }
    val scroll = rememberScrollState()
    var view by rememberSaveable(message.id) { mutableStateOf<Approvals.View?>(null) }
    val density = LocalDensity.current
    // The top and bottom, in the box, of what everything that scrolls around it leaves visible, in pixels.
    var visible by remember { mutableStateOf<Pair<Float, Float>?>(null) }
    val part = remember { BringIntoViewRequester() }
    val box by remember(density) {
        derivedStateOf {
            val (top, bottom) = visible ?: return@derivedStateOf null
            // maxValue is Int.MAX_VALUE until the command has been laid out.
            if (scroll.maxValue == Int.MAX_VALUE || scroll.viewportSize <= 0) return@derivedStateOf null
            fun dp(px: Number) = px.toDouble() / density.density
            Approvals.Box(dp(scroll.maxValue + scroll.viewportSize), dp(scroll.viewportSize), dp(scroll.value), dp(top), dp(bottom))
        }
    }
    val atEnd by remember { derivedStateOf { box?.let(Approvals::atEnd) == true } }
    LaunchedEffect(message.id, density) {
        snapshotFlow { box }.collect { now -> if (now != null) view = Approvals.seen(view, now) }
    }
    Surface(
        shape = RoundedCornerShape(16.dp),
        color = MaterialTheme.colorScheme.surfaceContainerHigh,
        modifier = Modifier.widthIn(max = maxWidth).padding(vertical = 4.dp).testTag("thread.approval"),
    ) {
        Column(Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
            Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                Icon(Symbols.Terminal, contentDescription = null, tint = MaterialTheme.colorScheme.tertiary, modifier = Modifier.size(20.dp))
                Text(Approvals.title(message.sender?.name), style = MaterialTheme.typography.titleSmall, modifier = Modifier.semantics { heading() })
            }
            Surface(shape = RoundedCornerShape(8.dp), color = MaterialTheme.colorScheme.surfaceContainerHighest, modifier = Modifier.fillMaxWidth()) {
                SelectionContainer {
                    Text(
                        command,
                        style = MaterialTheme.typography.bodySmall,
                        fontFamily = Mono,
                        // A stop for a keyboard, which brings the command back into the conversation.
                        modifier = Modifier.heightIn(max = 200.dp)
                            .onGloballyPositioned { at -> visible = (at.boundsInWindow().translate(-at.positionInWindow())).let { it.top to it.bottom } }
                            .focusable().verticalScroll(scroll).bringIntoViewRequester(part).padding(horizontal = 10.dp, vertical = 8.dp)
                            .testTag("thread.approval.command"),
                    )
                }
            }
            // The button stays where it is at the end, so nothing slides under the finger as Approve becomes available.
            Approvals.lengthText(view, lines, Approvals.approvable(approval)).takeIf { it.isNotEmpty() }?.let {
                Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    Text(it, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant,
                        modifier = Modifier.weight(1f).semantics { liveRegion = LiveRegionMode.Polite }.testTag("thread.approval.length"))
                    TextButton(
                        onClick = {
                            box?.let(Approvals::next)?.let { (top, bottom) ->
                                scope.launch { part.bringIntoView(with(density) { Rect(0f, top.dp.toPx(), 1f, bottom.dp.toPx()) }) }
                            }
                        },
                        modifier = Modifier.testTag("thread.approval.more"),
                    ) { Text(if (atEnd) "Back to top" else "Show more") }
                }
            }
            Approvals.reason(approval)?.let { Text(it, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant) }
            if (approval.advised) Text(Approvals.ADVISED, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.error)
            if (approval.cut) Text(Approvals.cut(approval), style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.error)
            Text(Approvals.status(approval, view), style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant,
                modifier = Modifier.testTag("thread.approval.status"))
            if (answerable) {
                fun send(approve: Boolean) {
                    if (busy) return
                    busy = true
                    said = null
                    scope.launch {
                        val state = try { answer(approve) } finally { busy = false }
                        said = state?.let { Approvals.outcome(it) }
                    }
                }
                Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    if (approval.advised || approval.cut) {
                        if (Approvals.approvable(approval)) OutlinedButton(onClick = { send(true) }, enabled = !busy && Approvals.read(view), modifier = Modifier.testTag("thread.approval.approve")) { Text("Approve") }
                        Button(onClick = { send(false) }, enabled = !busy, modifier = Modifier.testTag("thread.approval.deny")) { Text("Deny") }
                    } else {
                        Button(onClick = { send(true) }, enabled = !busy && Approvals.read(view), modifier = Modifier.testTag("thread.approval.approve")) { Text("Approve") }
                        OutlinedButton(onClick = { send(false) }, enabled = !busy, modifier = Modifier.testTag("thread.approval.deny")) { Text("Deny") }
                    }
                }
            }
            said?.let { Text(it, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.error) }
        }
    }
}
