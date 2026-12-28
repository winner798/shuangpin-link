local shortcuts = {}
local entries = {}
local priority = require("link_priority")

function shortcuts.load(payload)
    local loaded = {}
    if payload and #payload <= 24576 then
        for code, encoded in payload:gmatch("([a-z]+)\t([0-9a-f]+)\n") do
            if #code >= 2 and #code <= 12 and #encoded <= 4096 and #encoded % 2 == 0 then
                local text = encoded:gsub("..", function(pair)
                    return string.char(tonumber(pair, 16))
                end)
                if utf8.len(text) and not text:find("[%z\r]") then
                    local row = loaded[code] or {}
                    row[#row + 1] = text
                    loaded[code] = row
                end
            end
        end
    end
    entries = loaded
end

function shortcuts.get(ctx, input)
    if ctx.input == input and ctx.caret_pos == #input and not ctx:get_option("ascii_mode")
        and not ctx:get_option("link_private") and not ctx:get_option("incognito_mode") then
        return entries[input]
    end
end

function shortcuts.expand(text)
    return (text:gsub("{换行}", "\n"):gsub("{日期}", function() return os.date("%Y-%m-%d") end)
        :gsub("{时间}", function() return os.date("%H:%M") end))
end

function shortcuts.init(env)
    local ctx = env.engine.context
    env.property = ctx.property_update_notifier:connect(function(_, name)
        if name == "link_shortcuts" then
            local payload = ctx:get_property(name)
            if payload ~= "" then shortcuts.load(payload) end
        end
    end)
    env.option = ctx.option_update_notifier:connect(function(_, name)
        if name == "link_reload_shortcuts" then
            shortcuts.load(os.getenv("SHUANGPIN_SHORTCUTS"))
        end
    end)
end

function shortcuts.fini(env)
    env.property:disconnect()
    env.option:disconnect()
end

function shortcuts.func(translation, env)
    local ctx = env.engine.context
    local segment = ctx.composition:back()
    local whole = segment and segment.start == 0 and segment._end == #ctx.input
    local row = shortcuts.get(ctx, ctx.input)
    if row and whole then
        for _, text in ipairs(row) do
            yield(Candidate("link_shortcut", 0, #ctx.input, shortcuts.expand(text), "短语"))
        end
    end
    local ranks = whole and shortcuts.typed_ranks and shortcuts.typed_ranks(ctx, env.engine.schema.schema_id) or {}
    local iter, stream = translation:iter()
    local has_positions = false
    for _, rank in pairs(ranks) do
        if rank > 0 then has_positions = true break end
    end
    if has_positions then
        local words, by_word = {}, {}
        -- Bound discovery of manually moved items. Masks apply to later pages too.
        for _ = 1, 256 do
            local candidate = iter(stream)
            if not candidate then break end
            if candidate:get_genuine().type ~= "link_shortcut" and not by_word[candidate.text] then
                words[#words + 1] = candidate.text
                by_word[candidate.text] = candidate
            end
        end
        for _, word in ipairs(priority.order(words, ranks, false)) do yield(by_word[word]) end
    end
    for candidate in iter, stream do
        if candidate:get_genuine().type ~= "link_shortcut" and ranks[candidate.text] ~= 0 then yield(candidate) end
    end
end

return shortcuts
