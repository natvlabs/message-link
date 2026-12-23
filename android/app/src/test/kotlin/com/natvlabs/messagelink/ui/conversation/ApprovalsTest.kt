package com.natvlabs.messagelink.ui.conversation

import com.natvlabs.messagelink.protocol.AgentApproval
import com.natvlabs.messagelink.protocol.ApprovalState
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.boolean
import kotlinx.serialization.json.double
import kotlinx.serialization.json.int
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.File

/** How a command waiting for approval is drawn and when Approve can be pressed, held to the table the PC's harness (HermesApprovalChecks) reads. */
class ApprovalsTest {
    // Gradle runs unit tests from the app module's folder.
    private val table = Json.parseToJsonElement(File("../../tests/MessageLink.ContractTests/Fixtures/approval-command-cases.json").readText()).jsonObject

    @Test
    fun aCommandIsDrawnWholeWithItsLongGapsSaid() {
        val cases = table.getValue("commands").jsonArray.map { it.jsonObject }
        assertTrue("the table is there", cases.size >= 10)
        for (case in cases) {
            val name = case.getValue("name").jsonPrimitive.content
            val (shown, lines) = Approvals.command(AgentApproval(command = case.getValue("command").jsonPrimitive.content, state = ApprovalState.Pending))
            assertEquals(name, case.getValue("shown").jsonPrimitive.content, shown)
            assertEquals(name, case.getValue("lines").jsonPrimitive.int, lines)
        }
    }

    @Test
    fun approveWaitsForTheCommandsEnd() {
        val cases = table.getValue("views").jsonArray.map { it.jsonObject }
        assertTrue("the table is there", cases.size >= 8)
        val waiting = AgentApproval(command = "ls", state = ApprovalState.Pending)
        for (case in cases) {
            val name = case.getValue("name").jsonPrimitive.content
            val reports = case.getValue("reports").jsonArray.map { report ->
                val (extent, height, offset, top, bottom) = report.jsonArray.map { it.jsonPrimitive.double }
                Approvals.Box(extent, height, offset, top, bottom)
            }
            val view = reports.fold<_, Approvals.View?>(null) { before, box -> Approvals.seen(before, box) }
            val lines = case.getValue("lines").jsonPrimitive.int
            assertEquals(name, case.getValue("read").jsonPrimitive.boolean, Approvals.read(view))
            assertEquals(name, case.getValue("text").jsonPrimitive.content, Approvals.lengthText(view, lines, approvable = true))
            assertEquals(name, case.getValue("textDenyOnly").jsonPrimitive.content, Approvals.lengthText(view, lines, approvable = false))
            assertEquals(name, case.getValue("up").jsonPrimitive.boolean, Approvals.status(waiting, view) == Approvals.READ_FIRST)
            assertEquals(name, Approvals.status(waiting), Approvals.status(waiting.copy(cut = true), view))
            case["next"]?.jsonArray?.let { next -> assertEquals(name, next[0].jsonPrimitive.double to next[1].jsonPrimitive.double, Approvals.next(reports.last())) }
        }
    }
}
