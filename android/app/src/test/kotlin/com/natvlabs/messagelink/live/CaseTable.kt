package com.natvlabs.messagelink.live

import kotlinx.serialization.json.JsonObject

/**
 * An item of a table of cases the harness shares, with the keys its test reads: one with any other says less here than it seems to, so a misspelled key, or
 * one only the PC's check reads, fails (the PC's TestKit.Only).
 */
internal fun JsonObject.only(keys: String): JsonObject = also { item ->
    val known = keys.split(' ')
    for (key in item.keys) if (key !in known) throw AssertionError("\"$key\" is no key these cases have, in $item")
}
