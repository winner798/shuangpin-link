package com.osfans.trime.link

// Scan only a bounded preview. Never resolve links or send the text to a classifier.
internal object ClipParts {
    private val tokens = Regex(
        """(?i)https?://[^\s<>"'，。；！？、【】（）]+|(?<![a-z0-9._%+-])(?:[a-z0-9._%+-]{1,64}@)?(?:[a-z0-9-]{1,63}\.){1,32}[a-z]{2,24}(?:/[^\s<>"'，。；！？、【】（）]*)?|(?<![a-z0-9])(?:1[3-9]\d{9}|\d{4,8})(?![a-z0-9])""",
    )
    private val code = Regex("""(?i)(?:验证码|校验码|动态码|口令|OTP|code)[\s:：为是-]{0,8}([a-z0-9]{4,8})(?![a-z0-9])""")

    fun extract(text: String): List<String> {
        val input = text.take(4096)
        val values = linkedSetOf<String>()
        fun add(value: String, end: Int) {
            if (end == input.length && input.length < text.length) return
            if (value.isNotEmpty() && value != text) values.add(value)
        }
        for (match in code.findAll(input).take(3)) add(match.groupValues[1], match.range.last + 1)
        for (match in tokens.findAll(input)) {
            add(match.value.trimEnd('.', ',', ';', '!', '?', '。'), match.range.last + 1)
            if (values.size >= 6) break
        }
        return values.toList()
    }
}
