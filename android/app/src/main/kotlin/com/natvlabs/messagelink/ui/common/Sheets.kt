package com.natvlabs.messagelink.ui.common

import androidx.compose.material3.ListItemColors
import androidx.compose.material3.ListItemDefaults
import androidx.compose.material3.SheetState
import androidx.compose.material3.SheetValue
import androidx.compose.material3.rememberBottomSheetState
import androidx.compose.runtime.Composable
import androidx.compose.runtime.remember
import androidx.compose.ui.graphics.Color

/**
 * A bottom sheet that opens straight to its whole height, without the half-way stop. [mayClose] is asked as anything would close it, a tap on its handle
 * included, which ModalBottomSheet's own switches leave on; the first one given is kept, so it reads what it goes by.
 */
@Composable
fun rememberWholeSheetState(mayClose: () -> Boolean = { true }): SheetState {
    val allows = remember { { to: SheetValue -> to != SheetValue.Hidden || mayClose() } }
    return rememberBottomSheetState(SheetValue.Hidden, setOf(SheetValue.Hidden, SheetValue.Expanded), confirmValueChange = allows)
}

/** List rows drawn on the sheet's own colour. */
@Composable
fun SheetRowColours(): ListItemColors = ListItemDefaults.colors(containerColor = Color.Transparent)
