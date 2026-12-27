-- Counts and short continuations are shared by all Rime sessions in this process.
-- Editor context and its timeout belong to one filter instance only.
local db, users = nil, 0
local MAX_CHOICES, MAX_CHARS, TIMEOUT = 16, 32, 90
local MAX_CONTEXT_WORDS, MAX_CONTEXT_CHARS = 6, 32
local MAX_CONTINUATION_WORDS, MAX_SUFFIX_CHARS = 4, 6
local RECENT_DAYS = 14
local filter = {}
local prediction_menu = require("link_prediction")
local public_words = require("link_public_words")
local priority = require("link_priority")
local shortcuts = require("link_shortcuts")

local function is_han(code)
    return (code >= 0x3400 and code <= 0x9FFF) or (code >= 0xF900 and code <= 0xFAFF)
        or (code >= 0x20000 and code <= 0x323AF)
end

local function chinese_word(text)
    if text == "" or #text > 4 * MAX_CHARS or utf8.len(text) > MAX_CHARS then return false end
    for _, code in utf8.codes(text) do
        if not is_han(code) then return false end
    end
    return true
end

-- Bounded write-through cache. Cache the serialized row, never mutable candidate lists.
local rows, ring, cursor = {}, {}, 1
local function cache(key, value)
    if rows[key] == nil then
        if ring[cursor] then rows[ring[cursor]] = nil end
        ring[cursor] = key
        cursor = cursor % 512 + 1
    end
    rows[key] = value
end

local function read_row(key)
    local row = rows[key]
    if not row then
        row = db:fetch(key) or ""
        cache(key, row)
    end
    return row
end

local function read_choices(key)
    local row = read_row(key)
    local items, today = {}, math.floor(os.time() / 86400)
    -- Old profiles have no day field. Age each alternative independently.
    for word, count, day in row:gmatch("([^:%s]+):(%d+)@?(%d*)") do
        local seen, frequency = math.min(tonumber(day) or today, today), tonumber(count)
        local weight = math.floor(frequency / 2 ^ math.floor((today - seen) / 60))
        if weight > 0 then
            local i = #items + 1
            while i > 1 and (items[i - 1].count < weight
                  or (items[i - 1].count == weight and items[i - 1].day < seen)) do
                i = i - 1
            end
            table.insert(items, i, {word = word, count = weight, frequency = frequency, day = seen})
        end
    end
    return items
end

local function count_choice(key, word)
    local items = read_choices(key)
    local count = 1
    for i, entry in ipairs(items) do
        if entry.word == word then
            count = math.min(entry.count + 1, 65535)
            table.remove(items, i)
            break
        end
    end
    local at = 1
    while at <= #items and items[at].count > count do at = at + 1 end
    -- Preserve room for recently seen alternatives even when the list is full.
    local today = math.floor(os.time() / 86400)
    table.insert(items, math.min(at, MAX_CHOICES), {word = word, frequency = count, day = today})
    local parts = {}
    for i = 1, math.min(#items, MAX_CHOICES) do
        local entry = items[i]
        parts[i] = entry.word .. ":" .. entry.frequency .. "@" .. entry.day
    end
    local value = table.concat(parts, " ")
    if value ~= rows[key] then
        if db:update(key, value) then cache(key, value) end
    end
end

local function soften_choice(key, word)
    local row = read_row(key)
    local adjusted = {}
    for entry in row:gmatch("%S+") do
        local candidate, count, day = entry:match("^([^:]+):(%d+)@?(%d*)$")
        if candidate ~= word then
            adjusted[#adjusted + 1] = entry
        elseif tonumber(count) > 1 then
            adjusted[#adjusted + 1] = candidate .. ":" .. (tonumber(count) - 1)
                .. (day ~= "" and "@" .. day or "")
        end
    end
    local value = table.concat(adjusted, " ")
    if value ~= row and db:update(key, value) then cache(key, value) end
end

local function reset(env)
    env.history, env.last_time, env.pending, env.suggestions, env.menu = {}, nil, false, nil, nil
    env.last_pick, env.retry = nil, nil
end

local function chinese_context(ctx)
    return not ctx:get_option("ascii_mode") and not ctx:get_option("link_private")
end

local function learning(ctx, env)
    return env.enabled and db and chinese_context(ctx) and not ctx:get_option("incognito_mode")
end

local function expire(env)
    if env.last_time then
        local age = os.time() - env.last_time
        if age < 0 or age > TIMEOUT then reset(env) end
    end
end

-- Index contiguous text so different commit boundaries can match the same history.
-- Longest first, with the most recent word providing the last fallback.
local function history_keys(history, last)
    local keys, text = {}, ""
    for i = last or #history, 1, -1 do
        text = history[i] .. text
        if utf8.len(text) > MAX_CONTEXT_CHARS then break end
        table.insert(keys, 1, text)
    end
    return keys
end

-- Include short suffixes whose first character falls inside a committed word.
-- Keep their evidence separate from transitions observed at an actual boundary.
local function context_keys(history)
    local keys, boundaries = history_keys(history), {}
    for _, key in ipairs(keys) do boundaries[key] = true end
    local longest = keys[1]
    if not longest then return keys, boundaries end
    for length = 2, math.min(MAX_SUFFIX_CHARS, utf8.len(longest) - 1) do
        local suffix = longest:sub(utf8.offset(longest, -length))
        if not boundaries[suffix] then keys[#keys + 1] = suffix end
    end
    -- All keys end at the same character, so byte length preserves suffix order.
    table.sort(keys, function(a, b) return #a > #b end)
    return keys, boundaries
end

-- A→B→C and A→B→C→D can later offer BC and BCD after A. Keep this
-- evidence separate from direct picks so one incidental run is never suggested.
local function learn_continuations(history, text)
    local keys, boundaries = context_keys(history)
    for _, context in ipairs(keys) do
        count_choice((boundaries[context] and "after/" or "suffix/") .. context, text)
    end
    local continuation = text
    for last = #history - 1, math.max(1, #history - MAX_CONTINUATION_WORDS + 1), -1 do
        continuation = history[last + 1] .. continuation
        if utf8.len(continuation) > MAX_CHARS then break end
        for _, context in ipairs(history_keys(history, last)) do
            count_choice("sequence/" .. context, continuation)
        end
    end
end

local function remember(ctx, env)
    local text = ctx:get_commit_text()
    local segment = ctx.composition:back()
    local selected = segment and segment:get_candidate_at(segment.selected_index)
    if selected and selected:get_genuine().type == "link_shortcut" then reset(env) return end
    for _, phrase in ipairs(shortcuts.get(ctx, ctx.input) or {}) do
        if text == shortcuts.expand(phrase) then reset(env) return end
    end
    if not chinese_context(ctx) or not chinese_word(text) then reset(env) return end
    expire(env)
    if learning(ctx, env) then
        local input = ctx.input
        if #input <= 64 and input:match("^[a-z;']+$") then
            local key = env.scheme .. input
            local retry = env.retry
            if retry and retry.key == key and retry.text ~= text and
                os.time() - retry.time >= 0 and os.time() - retry.time <= 5 then
                -- Reverse one observation so an accidental pick cannot build
                -- momentum, while preserving a long-established preference.
                soften_choice(key, retry.text)
                count_choice(key, text)
            end
            count_choice(key, text)
            env.last_pick = utf8.len(text) == 1 and {key = key, text = text, time = os.time()} or nil
        else
            env.last_pick = nil
        end
        learn_continuations(env.history, text)
        -- Recall the untyped suffix of phrases previously selected in one operation.
        for i = 1, utf8.len(text) - 1 do
            local cut = utf8.offset(text, i + 1)
            count_choice("after/" .. text:sub(1, cut - 1), text:sub(cut))
        end
    end
    env.retry = nil
    if #env.history == MAX_CONTEXT_WORDS then table.remove(env.history, 1) end
    table.insert(env.history, text)
    env.last_time, env.pending, env.suggestions, env.menu = os.time(), true, nil, nil
end

local function sequence_choices(context, direct)
    local choices = read_choices("sequence/" .. context)
    if #choices > 0 or not direct[1] or direct[1].count < 2 then return choices end
    -- Older profiles already count A→B and AB→C. Require both specific edges;
    -- a general B→C preference from some other sentence is not sufficient.
    local next_word = direct[1]
    local extended = context .. next_word.word
    if utf8.len(extended) <= MAX_CONTEXT_CHARS then
        local tail = read_choices("after/" .. extended)[1]
        if tail and tail.count >= 2 then
            local phrase = next_word.word .. tail.word
            if utf8.len(phrase) <= MAX_CHARS then
                choices[1] = {
                    word = phrase, count = math.min(next_word.count, tail.count),
                    day = math.min(next_word.day, tail.day),
                }
            end
        end
    end
    return choices
end

local function context_choices(context, boundary, ranks, legacy, single_anchor)
    local choices, by_word = {}, {}
    local function add(items, confirmed, sequence, distinct)
        for _, item in ipairs(items) do
            if ranks[item.word] ~= 0 then
                local previous = by_word[item.word]
                if previous then
                    if distinct then
                        previous.count = previous.count + item.count
                    else
                        previous.count = math.max(previous.count, item.count)
                    end
                    previous.day = math.max(previous.day, item.day)
                    previous.confirmed = previous.confirmed or confirmed
                    previous.sequence = previous.sequence or sequence
                else
                    item.confirmed, item.sequence = confirmed, sequence
                    item.order = #choices + 1
                    by_word[item.word] = item
                    choices[item.order] = item
                end
            end
        end
    end
    local direct = read_choices("after/" .. context)
    local sequences = sequence_choices(context, direct)
    add(direct, boundary, false)
    local length = utf8.len(context)
    if length >= 2 and length <= MAX_SUFFIX_CHARS then
        add(read_choices("suffix/" .. context), false, false, true)
    end
    add(sequences, false, true)
    if legacy then add(read_choices(legacy), true, false) end
    table.sort(choices, function(a, b)
        if a.count ~= b.count then return a.count > b.count end
        if a.sequence ~= b.sequence then return a.sequence end
        if single_anchor and a.count == 1 then
            local a_single, b_single = utf8.len(a.word) == 1, utf8.len(b.word) == 1
            if a_single ~= b_single then return a_single end
        end
        if a.day ~= b.day then return a.day > b.day end
        if a.confirmed ~= b.confirmed then return a.confirmed end
        return a.order < b.order
    end)
    return choices
end

local function continuations(ctx, env)
    expire(env)
    if env.suggestions then return env.suggestions end
    local history = env.history
    local result = {personal = {}, counts = {}, public = {}}
    env.suggestions = result
    if #history == 0 then return result end
    local anchor = history[#history]
    result.public, result.public_length, result.public_curated = public_words.following(table.concat(history), anchor)
    if db then result.ranks = priority.parse(read_row("priority/" .. anchor)) end
    if not learning(ctx, env) then return result end
    local single_anchor = utf8.len(anchor) == 1
    local function append(item)
        if not result.counts[item.word] then
            table.insert(result.personal, item.word)
            result.counts[item.word] = item.count
        end
    end
    local keys, boundaries = context_keys(history)
    local previous = history[#history - 1]
    local recent = math.floor(os.time() / 86400) - RECENT_DAYS
    for _, context in ipairs(keys) do
        local legacy = previous and context == previous .. anchor and "pair/" .. previous .. "/" .. anchor
        local choices = context_choices(context, boundaries[context] == true, result.ranks, legacy, single_anchor)
        local repeated = choices[1] and choices[1].count >= 2
        -- Make a little room for recent exact picks, while requiring repeated
        -- evidence when either side used a different commit boundary.
        local limit = repeated and 1 or 2
        local one_offs = 0
        for _, item in ipairs(choices) do
            if item.count >= 2 then
                append(item)
            elseif item.confirmed and one_offs < limit
                  and (not repeated or item.day >= recent or (single_anchor and utf8.len(item.word) == 1)) then
                append(item)
                one_offs = one_offs + 1
            end
        end
        if #result.personal > 0 then
            result.personal_length = utf8.len(context)
            break
        end
    end
    if next(result.ranks) then
        -- A pinned or moved option can still be relevant to its immediate anchor.
        for _, item in ipairs(read_choices("after/" .. anchor)) do
            if (result.ranks[item.word] or 0) > 0 then append(item) end
        end
    end
    return result
end

-- Erase matching learned links as well as masking public/native duplicates.
-- A deletion never touches the spelling-to-word counts or the user's dictionary.
local function forget_choice(key, word)
    local row = read_row(key)
    local keep = {}
    for entry in row:gmatch("%S+") do
        if entry:match("^([^:]+)") ~= word then keep[#keep + 1] = entry end
    end
    local value = table.concat(keep, " ")
    if value ~= row and db:update(key, value) then cache(key, value) end
end

local function forget_prediction(history, word)
    -- Inferred suffix rows can cover other anchors. Mask their output only for
    -- this anchor, through the existing priority row.
    for _, context in ipairs(history_keys(history)) do
        forget_choice("after/" .. context, word)
        forget_choice("sequence/" .. context, word)
    end
    if #history >= 2 then
        forget_choice("pair/" .. history[#history - 1] .. "/" .. history[#history], word)
    end
end

-- These overrides belong to the complete spelling in this scheme. Deleting
-- a homophone never removes it from unrelated spellings or the base dictionary.
local function spelling_key(ctx, env)
    local input = ctx.input
    if db and chinese_context(ctx) and not ctx:get_option("incognito_mode") and
        #input <= 64 and ctx.caret_pos == #input and input:match("^[a-z;']+$") then
        return env.scheme .. input
    end
end

function shortcuts.typed_ranks(ctx, schema)
    if not db or read_row("typed-edits-v1") ~= "1" then return {} end
    local key = spelling_key(ctx, {scheme = schema .. "/"})
    return key and priority.parse(read_row("typed-priority/" .. key)) or {}
end

local function edit_typed(ctx, env, action, index)
    local key = spelling_key(ctx, env)
    local segment = ctx.composition:back()
    if not key or not segment or segment.start ~= 0 or segment._end ~= #ctx.input then return false end
    local row_key = "typed-priority/" .. key
    local previous = read_row(row_key)
    if action == "undo" then
        local previous_edit = env.last_edit
        if not previous_edit or previous_edit.key ~= row_key or previous_edit.after ~= previous then return false end
        if not db:update(row_key, previous_edit.before) then return false end
        cache(row_key, previous_edit.before)
        env.last_edit = nil
    else
        local words = {}
        for i = 0, math.min(index + env.engine.schema.page_size, 255) do
            local candidate = segment:get_candidate_at(i)
            if not candidate then break end
            if chinese_word(candidate.text) and candidate:get_genuine().type ~= "link_shortcut" then
                words[i + 1] = candidate.text
            else
                -- Preserve menu indices without permitting edits to shortcut text.
                words[i + 1] = ""
            end
        end
        if not words[index + 1] or words[index + 1] == "" then return false end
        local _, row = priority.edit(words, priority.parse(previous), action, index + 1)
        if not row then return false end
        if read_row("typed-edits-v1") ~= "1" then
            if not db:update("typed-edits-v1", "1") then return false end
            cache("typed-edits-v1", "1")
        end
        if not db:update(row_key, row) then return false end
        cache(row_key, row)
        env.last_edit = {key = row_key, before = previous, after = row}
        if action == "delete" then forget_choice(key, words[index + 1]) end
    end
    ctx:refresh_non_confirmed_composition()
    return true
end

local function open_menu(ctx)
    local slot = Segment(0, 0)
    slot.tags = Set({"placeholder", "link_personal"})
    ctx.composition:push_back(slot)
    ctx.input = ""
end

local function edit_prediction(ctx, env, name)
    local action, slot = name:match("^link_predict_([a-z]+)_(%d+)$")
    local index = tonumber(slot)
    if not index or index > 255 or not db or not chinese_context(ctx) or ctx.input ~= ""
        or not ctx:get_option("prediction") or not ctx:get_option("link_vault_ready") then return end
    expire(env)
    local anchor = env.history[#env.history]
    if not anchor or not env.menu then return end
    -- Rime invalidates its non-confirmed segment before delivering option
    -- notifications. Use the exact deduplicated menu shown to the user.
    local key = "priority/" .. anchor
    local moved, row = priority.edit(env.menu, priority.parse(read_row(key)), action, index + 1)
    if moved and db:update(key, row) then
        cache(key, row)
        if action == "delete" then forget_prediction(env.history, env.menu[index + 1]) end
        env.menu, env.suggestions = moved, nil
        if action == "pin" then index = 0
        elseif action == "up" then index = index - 1
        elseif action == "down" then index = index + 1 end
    end
    local segment = ctx.composition:back()
    if segment then
        if not (segment:has_tag("prediction") or segment:has_tag("link_personal")) then return end
        ctx.composition:pop_back()
    end
    if #env.menu > 0 then
        open_menu(ctx)
        local refreshed = ctx.composition:back()
        local page = env.engine.schema.page_size
        local selected = math.min(index, #env.menu - 1)
        if refreshed and selected >= page then refreshed.selected_index = selected - selected % page end
    else
        reset(env)
        ctx.commit_history:push("thru", "")
        ctx:clear()
    end
end

function filter.init(env)
    reset(env)
    env.scheme = env.engine.schema.schema_id .. "/"
    env.han_groups = require("link_han").groups_for(env.engine.schema)
    env.enabled = env.engine.schema.config:get_bool("translator/enable_user_dict") ~= false
    if not db then db = require("link_vault").open(env.engine.context) end
    users = users + 1
    local ctx = env.engine.context
    if db and not ctx:get_option("link_vault_ready") then ctx:set_option("link_vault_ready", true) end
    env.commit = ctx.commit_notifier:connect(function(context) remember(context, env) end)
    env.option = ctx.option_update_notifier:connect(function(context, name)
        if name == "link_unlock" and not db then
            db = require("link_vault").open(context,os.getenv("SHUANGPIN_HABITS_KEY"))
        elseif name:sub(1, 13) == "link_predict_" then
            edit_prediction(context, env, name)
        elseif name:sub(1, 11) == "link_typed_" then
            local action, index = name:match("^link_typed_([a-z]+)_(%d+)$")
            index = tonumber(index)
            local edited = index and index <= 255 and edit_typed(context, env, action, index)
            context:set_property("link_edit_result", edited and "1" or "")
        elseif name == "link_dismiss_prediction" then
            if not prediction_menu.dismiss(context) and context.input == "" then reset(env) end
        elseif name == "link_new_editor" or name == "link_private" or name == "incognito_mode" or name == "ascii_mode" then
            reset(env)
        end
    end)
    env.property = ctx.property_update_notifier:connect(function(_, name)
        if name == "link_vault_key" and not db then
            db = require("link_vault").open(ctx,ctx:get_property(name))
        elseif name == "link_backspace" then
            local pick = env.last_pick
            reset(env)
            if pick and os.time() - pick.time >= 0 and os.time() - pick.time <= 2 then
                env.retry = pick
            end
        elseif name == "link_break" then reset(env) end
    end)
    env.update = ctx.update_notifier:connect(function(context)
        if context.input ~= "" then env.menu = nil return end
        if not env.pending then return end
        env.pending = false
        if not chinese_context(context) or not context:get_option("prediction")
           or not context.composition:empty() then return end
        local suggestions = continuations(context, env)
        if #suggestions.personal == 0 and #suggestions.public == 0 then return end
        -- predict.db doesn't create a placeholder for every word in the other sources.
        open_menu(context)
    end)
end

function filter.fini(env)
    env.commit:disconnect()
    env.option:disconnect()
    env.property:disconnect()
    env.update:disconnect()
    users = users - 1
    if users == 0 and db then
        db:close()
        db, rows, ring, cursor = nil, {}, {}, 1
    end
end

local function candidate_score(count, context)
    count = count or 0
    -- Diminishing returns leave room for strong contextual evidence even for
    -- spellings with a long selection history.
    return math.min(count, 8) + math.floor(math.sqrt(math.max(0, count - 8)))
        + 2 * math.min(4, context or 0)
end

function filter.func(translation, env)
    local ctx = env.engine.context
    local input = ctx.input
    local iter, stream = translation:iter()
    local first = iter(stream)
    if not first then return end
    local kind = first:get_genuine().type
    if kind == "prediction" or kind == "link_anchor" then
        if not chinese_context(ctx) or not ctx:get_option("prediction") then return end
        if env.menu and kind == "link_anchor" then
            for _, word in ipairs(env.menu) do
                yield(Candidate("prediction", first.start, first._end, word, ""))
            end
            return
        end
        local seen, words = {}, {}
        local suggestions = continuations(ctx, env)
        local ranks = suggestions.ranks or {}
        local function offer(word)
            if not seen[word] and ranks[word] ~= 0 then
                seen[word] = true
                words[#words + 1] = word
                return true
            end
            return false
        end
        local personal_first = not (suggestions.public_curated and suggestions.personal_length
            and suggestions.public_length > suggestions.personal_length)
        if personal_first then
            for _, word in ipairs(suggestions.personal) do offer(word) end
        end
        for _, word in ipairs(suggestions.public) do offer(word) end
        if not personal_first then
            for _, word in ipairs(suggestions.personal) do
                if suggestions.counts[word] >= 2 or (ranks[word] or 0) > 0 then offer(word) end
            end
        end
        local cand = first
        local native = 0
        local native_limit = #words == 0 and 6 or 3
        if suggestions.public_curated and suggestions.public_length > utf8.len(env.history[#env.history]) then
            native_limit = 0
        end
        while cand and native < native_limit do
            if chinese_word(cand.text) and offer(cand.text) then
                native = native + 1
                if native == native_limit then break end
            end
            cand = iter(stream)
        end
        local anchor = env.history[#env.history]
        if anchor then
            words = priority.order(words, ranks, utf8.len(anchor) == 1)
        end
        env.menu = words
        for _, word in ipairs(words) do
            yield(Candidate("prediction", first.start, first._end, word, ""))
        end
        return
    end
    local counts = {}
    local contextual = {}
    if learning(ctx, env) and #input <= 64 and input:match("^[a-z;']+$") then
        for _, item in ipairs(read_choices(env.scheme .. input)) do counts[item.word] = item.count end
        contextual = continuations(ctx, env).counts
    end
    if not next(counts) and not next(contextual) then
        yield(first)
    else
        local ranked = {}
        local cand = first
        for i = 1, 24 do
            if not cand then break end
            local score = 0
            if cand._end == #input then
                -- A contextual match breaks homophone ties; well-established spelling habits still count.
                score = candidate_score(counts[cand.text], contextual[cand.text])
            end
            ranked[i] = {candidate = cand, index = i, count = score}
            if i < 24 then cand = iter(stream) end
        end
        -- Reintroduce previously selected characters beyond the native learning
        -- window, using the same contextual score as candidates near the front.
        local group = env.han_groups and env.han_groups[input]
        if group and ctx.caret_pos == #input then
            local present = {}
            for _, item in ipairs(ranked) do present[item.candidate.text] = true end
            local extras = {}
            for word, count in pairs(counts) do
                if not present[word] and utf8.len(word) == 1 and group:find(word, 1, true) then
                    extras[#extras + 1] = word
                end
            end
            table.sort(extras)
            for _, word in ipairs(extras) do
                ranked[#ranked + 1] = {
                    candidate = Candidate("link_han", 0, #input, word, ""),
                    index = #ranked + 1, count = candidate_score(counts[word], contextual[word]),
                }
            end
        end
        table.sort(ranked, function(a, b)
            if a.count == b.count then return a.index < b.index end
            return a.count > b.count
        end)
        for _, item in ipairs(ranked) do yield(item.candidate) end
    end
    for candidate in iter, stream do yield(candidate) end
end

return filter
