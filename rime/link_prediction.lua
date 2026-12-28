local prediction = {}

local function current_segment(ctx)
    if ctx.input ~= "" then return nil end
    local segment = ctx.composition:back()
    if segment and (segment:has_tag("prediction") or segment:has_tag("link_personal")) then
        return segment
    end
end

local function clear(ctx, backspace)
    if not backspace then ctx:set_property("link_break", "1") end
    -- A "thru" record prevents the predictor from recreating the old menu when
    -- a host subsequently refreshes composition or the editor selection.
    ctx.commit_history:push("thru", "")
    ctx:clear()
end

function prediction.dismiss(ctx)
    if not current_segment(ctx) then return false end
    clear(ctx)
    return true
end

function prediction.digit(key)
    if key:ctrl() or key:alt() or key:super() or key:shift() then return nil end
    local code = key.keycode
    if code >= 48 and code <= 57 then return code - 48 end
    if code >= 0xffb0 and code <= 0xffb9 then return code - 0xffb0 end
end

function prediction.select_digit(ctx, segment, schema, digit)
    local slot = (digit + 9) % 10 -- Labels run from 1 to 9, then 0.
    local size = schema.page_size
    local index = segment.selected_index - segment.selected_index % size + slot
    if slot < size and segment:get_candidate_at(index) then
        ctx:select(index)
        return true
    end
    return false
end

function prediction.process_key(ctx, key, schema)
    local segment = current_segment(ctx)
    if not segment then return false end
    local code = key.keycode
    local plain = not (key:ctrl() or key:alt() or key:super() or key:shift())
    local digit = prediction.digit(key)
    if digit and not ctx:get_option("link_private") and prediction.select_digit(ctx, segment, schema, digit) then
        return true
    end
    if plain and code >= 97 and code <= 122 then
        -- The same key will start a fresh spelling. Remove the placeholder without
        -- breaking word-to-word learning or firing an empty-composition update.
        ctx.composition:pop_back()
    else
        clear(ctx, plain and code == 0xff08)
    end
    return false
end

return prediction
