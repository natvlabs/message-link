package com.natvlabs.messagelink.live

/**
 * What a file that came in a message is called when another app opens it, and on its card: the PC's rule (ReceivedFiles.cs), held to the same rows
 * (tests/MessageLink.ContractTests/Fixtures/received-file-names.json, ReceivedNamesTest). The name is the sender's, so format characters, folders and
 * anything Windows refuses in a name go; a name that is only the service's own identifier (Google Messages names some files with a bare GUID) is no
 * name, and "Attachment" stands in for it. The name's own ending wins; a type names one only when it has none, and application/octet-stream never does.
 */
object ReceivedNames {
    const val UNNAMED = "Attachment"

    /**
     * The name another app sees. [lookup] names an ending for a type the shared table does not know (the phone's MimeTypeMap); never "bin", and never
     * an ending Windows runs ([RUNNABLE]): a declared type never makes a file a program.
     */
    fun saved(name: String?, mime: String?, lookup: (String) -> String? = { null }): String {
        val clean = clean(name)
        val ending = ending(clean)?.let { clean.substring(clean.length - it.length - 1) } ?: ""
        var stem = clean.substring(0, clean.length - ending.length)
        if (isPlaceholderStem(stem)) stem = UNNAMED
        // Cut to a hundred characters, never through a surrogate pair, as on the PC; then to what a 255-byte file name holds with room to spare.
        if (stem.length > NAME_LIMIT) stem = stem.substring(0, if (stem[NAME_LIMIT - 1].isHighSurrogate()) NAME_LIMIT - 1 else NAME_LIMIT).trimEnd('.', ' ')
        val typed = if (ending.isNotEmpty()) ending else baseType(mime)?.let { type ->
            (EXTENSIONS[type] ?: lookup(type)?.lowercase()?.takeIf { it != "bin" && isEnding(it) && it !in RUNNABLE })?.let { ".$it" }
        } ?: ""
        while (stem.length > 1 && (stem + typed).toByteArray(Charsets.UTF_8).size > NAME_BYTES)
            stem = stem.substring(0, stem.length - if (stem.length >= 2 && stem[stem.length - 1].isLowSurrogate()) 2 else 1).trimEnd('.', ' ')
        // A cut can leave a name that had no ending with one ("….exe and more words"): its dot is written "_", or the file would open by that.
        if (typed.isEmpty() && ending(stem) != null) stem = stem.lastIndexOf('.').let { stem.replaceRange(it, it + 1, "_") }
        return stem + typed
    }

    private const val NAME_LIMIT = 100
    private const val NAME_BYTES = 200

    /** Whether the sender gave no name a person wrote: none, only an ending, or one of the service's identifiers. */
    fun isPlaceholder(name: String?): Boolean {
        val clean = clean(name)
        return isPlaceholderStem(ending(clean)?.let { clean.substring(0, clean.length - it.length - 1) } ?: clean)
    }

    /** What a file card shows: the name without format characters, or for a placeholder what sort of file it is ("ZIP file"). */
    fun shown(name: String?, mime: String?, lookup: (String) -> String? = { null }): String =
        if (!isPlaceholder(name)) visible(name) else ending(saved(name, mime, lookup))?.let { it.uppercase() + " file" } ?: UNNAMED

    /**
     * The type to open [saved] as, so that the app offered is one for the file its card shows: what its ending says, from the shared table or [lookup] (the
     * phone's MimeTypeMap), and the generic type for an ending neither knows. The declared type speaks only for a name with no ending.
     */
    fun viewType(mime: String?, saved: String, lookup: (String) -> String? = { null }): String =
        (ending(saved)?.let { TYPES[it] ?: lookup(it) ?: GENERIC }) ?: baseType(mime) ?: GENERIC

    /**
     * The ending of [name], lower case and without its dot, after the trailing dots and spaces Windows drops, when it reads as one: up to ten letters and
     * digits, at least one a letter, or one Windows runs ([RUNNABLE]), some of which are longer or have a dash.
     */
    fun ending(name: String): String? {
        val kept = name.trimEnd('.', ' ')
        val at = kept.lastIndexOf('.')
        if (at < 0) return null
        val ending = kept.substring(at + 1).lowercase()
        return ending.takeIf { isEnding(it) || it in RUNNABLE }
    }

    private fun isEnding(value: String) = value.length in 1..10 && value.all { it in 'a'..'z' || it in 'A'..'Z' || it in '0'..'9' } && value.any { it.isLetter() }

    /** The name without Unicode format characters (bidi overrides and isolates, zero-width characters), which can make "Invoice_[RLO]fdp.exe" read as a PDF. */
    fun visible(name: String?): String = name.orEmpty().filterNot { Character.getType(it) == Character.FORMAT.toInt() }

    // The visible name after its last folder, with what Windows refuses in a name made "_", and none of the trailing dots and spaces Windows drops.
    private fun clean(name: String?): String {
        val visible = visible(name)
        val last = visible.substring(maxOf(visible.lastIndexOf('/'), visible.lastIndexOf('\\')) + 1)
        return last.map { if (it.code < 32 || it in "\"<>|:*?") '_' else it }.joinToString("").trim().trimEnd('.', ' ')
    }

    private fun isPlaceholderStem(stem: String) = stem.isBlank() || isIdentifier(stem.trim())

    // Hexadecimal and separators, and long enough that nobody typed it: a GUID with or without its dashes (RecordingLabel.IsIdentifier on the PC).
    private fun isIdentifier(value: String): Boolean {
        if (value.length < 16) return false
        var digits = 0
        for (character in value) {
            if (character == '-' || character == '_') continue
            if (character !in '0'..'9' && character !in 'a'..'f' && character !in 'A'..'F') return false
            digits++
        }
        return digits >= 16
    }

    private fun baseType(mime: String?) = mime?.substringBefore(';')?.trim()?.lowercase()?.takeIf { it.isNotEmpty() }

    private const val GENERIC = "application/octet-stream"

    /**
     * The PC's table (FileTypes.cs), held to it by Fixtures/file-types.json (ReceivedNamesTest): each kind's endings, the first being what a save adds, and
     * the types a received file is saved with that ending for, the first being what a file with one of those endings opens as. A kind Windows runs has none.
     */
    internal val ROWS: List<Pair<List<String>, List<String>>> = listOf(
        row("jpg", "jpeg", "jpe", "jfif", saved = "image/jpeg"), row("png", saved = "image/png"), row("webp", saved = "image/webp"),
        row("gif", saved = "image/gif"), row("heic", saved = "image/heic"), row("heif", saved = "image/heif"), row("avif", saved = "image/avif"),
        row("bmp", saved = "image/bmp"), row("tif", "tiff", saved = "image/tiff"),
        row("mp4", "m4v", saved = "video/mp4"), row("mov", saved = "video/quicktime"), row("webm", saved = "video/webm"), row("avi", saved = "video/x-msvideo"),
        row("mkv", saved = "video/x-matroska"), row("3gp", saved = "video/3gpp"), row("3g2", saved = "video/3gpp2"), row("mpg", "mpeg", saved = "video/mpeg"),
        row("wmv", saved = "video/x-ms-wmv"),
        row("mp3", saved = "audio/mpeg"), row("m4a", saved = "audio/mp4"), row("ogg", "opus", saved = "audio/ogg"), row("wav", saved = "audio/wav"),
        row("amr", saved = "audio/amr"), row("aac", saved = "audio/aac"), row("flac", saved = "audio/flac"), row("wma", saved = "audio/x-ms-wma"),
        row("mid", "midi", saved = "audio/midi"),
        row("zip", saved = listOf("application/zip", "application/x-zip-compressed")), row("7z", saved = "application/x-7z-compressed"),
        row("rar", saved = listOf("application/vnd.rar", "application/x-rar-compressed")),
        row("gz", saved = listOf("application/gzip", "application/x-gzip")), row("tar", saved = "application/x-tar"), row("bz2", saved = "application/x-bzip2"),
        row("xz", saved = "application/x-xz"),
        row("pdf", saved = "application/pdf"), row("rtf", saved = listOf("application/rtf", "text/rtf")),
        row("doc", saved = "application/msword"), row("docx", saved = "application/vnd.openxmlformats-officedocument.wordprocessingml.document"),
        row("xls", saved = "application/vnd.ms-excel"), row("xlsx", saved = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"),
        row("ppt", saved = "application/vnd.ms-powerpoint"), row("pptx", saved = "application/vnd.openxmlformats-officedocument.presentationml.presentation"),
        row("odt", saved = "application/vnd.oasis.opendocument.text"), row("ods", saved = "application/vnd.oasis.opendocument.spreadsheet"),
        row("odp", saved = "application/vnd.oasis.opendocument.presentation"), row("epub", saved = "application/epub+zip"),
        row("txt", "log", saved = "text/plain"), row("csv", saved = "text/csv"), row("tsv", saved = "text/tab-separated-values"), row("md", saved = "text/markdown"),
        row("html", "htm", saved = "text/html"), row("ics", saved = "text/calendar"),
        row("vcf", "vcard", saved = listOf("text/x-vcard", "text/vcard", "text/directory")),
        row("json", saved = "application/json"), row("xml", saved = listOf("application/xml", "text/xml")),
        row("apk", saved = "application/vnd.android.package-archive"),
        row("jar", saved = emptyList()),
    )

    /**
     * What Windows runs, installs, mounts or follows when the file is opened (AttachmentLabel on the PC, held to it by Fixtures/file-types.json in
     * ReceivedNamesTest). Android's MimeTypeMap names exe, bat, msi and others for program types, and a file keeps its ending when moved to a PC.
     */
    internal val RUNNABLE: Set<String> = setOf(
        "exe", "scr", "com", "bat", "cmd", "ps1", "vbs", "vbe", "js", "jse", "wsf", "wsh", "hta", "msi", "msix", "appx", "appinstaller",
        "lnk", "url", "pif", "cpl", "reg", "jar", "iso", "img", "vhd", "vhdx", "dll", "sys", "chm", "scf", "application", "gadget", "msc",
        "ws", "psc1", "settingcontent-ms", "library-ms", "search-ms",
        // The rest of the types Windows itself holds dangerous to open (its AssocIsDangerous).
        "ade", "adp", "app", "appcontent-ms", "appref-ms", "asp", "bas", "cdxml", "cer", "cnt", "crt", "csh", "der", "fxp", "grp", "hlp", "hpj",
        "inf", "ins", "isp", "its", "ksh", "mad", "maf", "mag", "mam", "maq", "mar", "mas", "mat", "mau", "mav", "maw", "mcf", "mda", "mdb",
        "mde", "mdt", "mdw", "mdz", "msh", "msh1", "msh1xml", "msh2", "msh2xml", "mshxml", "msp", "mst", "msu", "ocx", "ops", "pcd", "pl", "plg",
        "ppkg", "prf", "prg", "printerexport", "ps1xml", "ps2", "ps2xml", "psc2", "psd1", "psm1", "pssc", "pst", "sct", "shb", "shs", "theme",
        "tmp", "udl", "vb", "vbp", "vsmacros", "vsw", "webpnp", "website", "wsb", "wsc", "xnk",
        // And those it does not name but opens all the same: installers, theme packs, troubleshooters, remote desktops, Office add-ins, Java and Python.
        "appxbundle", "msixbundle", "vsix", "vsto", "deskthemepack", "themepack", "diagcab", "diagcfg", "diagpkg", "jnlp", "osd", "rdp",
        "searchconnector-ms", "xbap", "xla", "xlam", "xll", "wll", "py", "pyc", "pyo", "pyw", "pyz", "pyzw",
    )

    private fun row(vararg endings: String, saved: String) = endings.toList() to listOf(saved)
    private fun row(vararg endings: String, saved: List<String>) = endings.toList() to saved

    private val EXTENSIONS = ROWS.flatMap { (endings, types) -> types.map { it to endings[0] } }.toMap()
    private val TYPES = ROWS.filter { (_, types) -> types.isNotEmpty() }.flatMap { (endings, types) -> endings.map { it to types[0] } }.toMap()
}
