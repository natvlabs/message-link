package com.natvlabs.messagelink.ui.conversation

import com.natvlabs.messagelink.live.FileRefusal
import com.natvlabs.messagelink.model.Member
import com.natvlabs.messagelink.model.OutgoingFile

/** An answer from the route left behind, or for a file already sent or unpicked, cannot remove a chip or put up a refusal now. */
internal fun currentFileRefusals(checked: Member, current: Member, attached: List<OutgoingFile>, refusals: List<Pair<OutgoingFile, FileRefusal?>>): List<Pair<OutgoingFile, FileRefusal>> =
    if (checked.chatId != current.chatId || checked.service != current.service || checked.route != current.route) emptyList()
    else refusals.mapNotNull { (file, reason) -> reason?.takeIf { attached.any { it === file } }?.let { file to it } }
