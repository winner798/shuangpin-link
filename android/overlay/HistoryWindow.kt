package com.osfans.trime.link

import android.graphics.Typeface
import android.text.TextUtils
import android.view.Gravity
import android.view.View
import android.widget.BaseAdapter
import android.widget.HorizontalScrollView
import android.widget.ListView
import android.widget.LinearLayout
import android.view.ViewGroup
import android.text.Spanned
import android.text.Spannable
import android.text.style.BackgroundColorSpan
import android.widget.ScrollView
import android.widget.TextView
import androidx.lifecycle.lifecycleScope
import com.osfans.trime.data.theme.ThemeScope
import com.osfans.trime.ime.core.TrimeInputMethodService
import com.osfans.trime.ime.keyboard.KeyboardWindow
import com.osfans.trime.ime.window.BoardWindow
import com.osfans.trime.ime.window.BoardWindowManager
import kotlinx.coroutines.Job
import kotlinx.coroutines.flow.distinctUntilChanged
import kotlinx.coroutines.flow.map
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import kotlinx.coroutines.launch
import org.kodein.di.DI
import org.kodein.di.instance
import kotlin.math.roundToInt

internal class HistoryWindow(di: DI) : BoardWindow.BarBoardWindow(di) {
    override val title = "剪贴板历史"
    private val service: TrimeInputMethodService by instance()
    private val manager: BoardWindowManager by instance()
    private val theme: ThemeScope by instance()
    private val history get() = service.linkHistory
    private lateinit var panel: LinearLayout
    private var updates: Job? = null
    private var recognition: Job? = null
    private var confirming = false
    private var expanded: Long? = null

    override fun onCreateView(): View = LinearLayout(context).also {
        panel = it
        it.orientation = LinearLayout.VERTICAL
        it.setPadding(dp(8), 0, dp(8), 0)
    }

    override fun onAttached() {
        history.refresh()
        updates = service.lifecycleScope.launch { history.view.map { it.copy(preview = null) }.distinctUntilChanged().collect { render(it) } }
    }

    override fun onDetached() {
        updates?.cancel()
        recognition?.cancel()
        expanded = null
        confirming = false
        panel.removeAllViews()
    }

    override fun refreshColors() = render(history.view.value)

    private fun render(state: HistoryView) {
        panel.removeAllViews()
        recognition?.cancel()
        panel.background = keyboardGlass(theme)
        if (!history.enabled) {
            panel.addView(label("历史已暂停。在设置中开启本机剪贴板历史后即可查看。"))
            return
        }
        if (confirming) {
            panel.addView(label("清空这台手机上的剪贴板历史？"))
            val actions = LinearLayout(context)
            actions.addView(button("取消") { confirming = false; render(history.view.value) })
            actions.addView(button("确认清空") { confirming = false; expanded = null; history.clear() })
            panel.addView(actions)
            return
        }
        val entry = state.items.find { it.time == expanded }
        if (entry != null) {
            val actions = LinearLayout(context)
            actions.addView(button("返回列表") { expanded = null; render(history.view.value) })
            actions.addView(button("粘贴") { paste(entry) })
            actions.addView(button("删除") { history.remove(entry) })
            panel.addView(actions)
            val body = label(entry.text).apply {
                setText(entry.text, TextView.BufferType.SPANNABLE)
            }
            val content = body.text as Spannable
            val highlight = BackgroundColorSpan(0x6684BFFF)
            var start = -1
            var end = -1
            val selected = button("粘贴选段") {
                if (start >= 0 && end > start) paste(entry, entry.text.substring(start, end))
            }.apply { isEnabled = false }
            val hint = label("依次点选起止字符").apply { textSize = 13f }
            val tools = LinearLayout(context)
            tools.addView(hint, LinearLayout.LayoutParams(0, -2, 1f))
            tools.addView(selected)
            panel.addView(tools)
            // IME windows may not take focus. Taps survive scrolling between endpoints.
            var offset = -1
            body.setOnTouchListener { _, event ->
                offset = body.getOffsetForPosition(event.x, event.y)
                val layout = body.layout
                if (layout != null && offset > 0 &&
                    layout.getPrimaryHorizontal(offset) > event.x - body.totalPaddingLeft + body.scrollX &&
                    !layout.isRtlCharAt(offset - 1)) offset--
                false
            }
            body.setOnClickListener {
                if (offset < 0 || content.isEmpty()) return@setOnClickListener
                val pos = offset.coerceAtMost(content.lastIndex)
                val point = if (pos > 0 && content[pos].isLowSurrogate()) pos - 1 else pos
                if (start < 0 || end >= 0) {
                    start = point
                    end = -1
                    hint.text = "再点最后一个字"
                } else {
                    end = Character.offsetByCodePoints(content, maxOf(start, point), 1)
                    start = minOf(start, point)
                    hint.text = "已选 ${Character.codePointCount(content, start, end)} 字 · 点正文重选"
                }
                selected.isEnabled = end > start
                content.removeSpan(highlight)
                content.setSpan(highlight, start, if (end > start) end else Character.offsetByCodePoints(content, start, 1), Spanned.SPAN_EXCLUSIVE_EXCLUSIVE)
            }
            panel.addView(ScrollView(context).apply { addView(body) }, LinearLayout.LayoutParams(-1, 0, 1f))
            return
        }
        expanded = null
        val header = LinearLayout(context)
        val info = when {
            state.error -> "历史读取失败"
            state.items.isEmpty() -> "暂无剪贴板历史"
            else -> "最近 ${state.items.size} 条"
        }
        header.addView(label(info), LinearLayout.LayoutParams(0, -2, 1f))
        if (state.error) header.addView(button("重试") { history.refresh() })
        if (state.items.isNotEmpty() || state.error) header.addView(button("清空") {
            confirming = true
            render(history.view.value)
        })
        panel.addView(header)
        val list = ListView(context)
        list.adapter = object : BaseAdapter() {
            override fun getCount() = state.items.size
            override fun getItem(position: Int) = state.items[position]
            override fun getItemId(position: Int) = getItem(position).time
            override fun hasStableIds() = true
            override fun getView(position: Int, reused: View?, parent: ViewGroup): View {
                val item = getItem(position)
                val row = reused as? LinearLayout ?: LinearLayout(context).apply {
                    val excerpt = button("") { paste(tag as HistoryItem) }.apply {
                        maxLines = 2
                        ellipsize = TextUtils.TruncateAt.END
                    }
                    addView(excerpt, LinearLayout.LayoutParams(0, -2, 1f))
                    addView(button("选段") { expanded = (tag as HistoryItem).time; render(history.view.value) })
                    addView(button("删除") { history.remove(tag as HistoryItem) })
                }
                row.tag = item
                (row.getChildAt(0) as TextView).text = item.text.take(160)
                return row
            }
        }
        panel.addView(list, LinearLayout.LayoutParams(-1, 0, 1f))
        recognition = service.lifecycleScope.launch {
            val parts = withContext(Dispatchers.Default) {
                state.items.take(3).flatMap { item -> ClipParts.extract(item.text).map { item to it } }
                    .distinctBy { it.second }.take(8)
            }
            if (parts.isEmpty() || list.parent !== panel || state.error) return@launch
            val shortcuts = LinearLayout(context)
            for ((item, value) in parts) {
                shortcuts.addView(button(value) { paste(item, value) }.apply {
                    maxWidth = dp(220)
                    maxLines = 1
                    ellipsize = TextUtils.TruncateAt.MIDDLE
                })
            }
            header.removeViewAt(0)
            header.addView(HorizontalScrollView(context).apply { addView(shortcuts) }, 0, LinearLayout.LayoutParams(0, -2, 1f))
        }
    }

    private fun paste(item: HistoryItem, value: String = item.text) {
        if (!history.enabled || item !in history.view.value.items || !item.text.contains(value)) return
        service.commitText(value)
        manager.attachWindow(KeyboardWindow)
    }

    private fun label(value: String) = TextView(context).apply {
        text = value
        textSize = 15f
        minHeight = dp(48)
        setTextColor(theme.colors.candidateTextColor)
        gravity = Gravity.CENTER_VERTICAL
        setPadding(dp(8), dp(4), dp(8), dp(4))
    }

    private fun button(value: String, action: () -> Unit) = label(value).apply {
        isFocusable = true
        minWidth = dp(48)
        typeface = Typeface.create("sans-serif-medium", Typeface.NORMAL)
        val attr = android.util.TypedValue()
        if (context.theme.resolveAttribute(android.R.attr.selectableItemBackground, attr, true)) setBackgroundResource(attr.resourceId)
        setOnClickListener { if (history.enabled) action() }
    }

    private fun dp(value: Int) = (context.resources.displayMetrics.density * value).roundToInt()
}
