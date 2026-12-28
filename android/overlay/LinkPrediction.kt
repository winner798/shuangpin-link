package com.osfans.trime.link

/** A long press is valid only for the engine response that produced the row. */
class LinkPrediction(
    val revision: Long,
    val index: Int,
    val text: String,
    private val hasNext: Boolean,
    private val typed: Boolean,
) {
    enum class Action(val title: String, val token: String) {
        PIN("置顶", "pin"),
        UP("上移一位", "up"),
        DOWN("下移一位", "down"),
        DELETE("屏蔽此候选", "delete"),
        UNDO("撤销最近调整", "undo"),
    }

    fun enabled(action: Action): Boolean = when (action) {
        Action.UP -> index > 0
        Action.DOWN -> hasNext && index < LIMIT - 1
        Action.UNDO -> typed
        else -> true
    }

    // Only an action and a bounded slot cross the option channel, never the word.
    fun option(action: Action): String {
        val prefix = if (typed) "link_typed_" else "link_predict_"
        return "$prefix${action.token}_$index"
    }

    companion object {
        const val LIMIT = 256
    }
}
