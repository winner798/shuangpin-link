local rejected, accepted, noop = 0, 1, 2
local domains = require("link_domains")
local prediction = require("link_prediction")

local function domain_prefix(prefix)
    for _, domain in ipairs(domains) do
        if domain:sub(1, #prefix) == prefix then return true end
    end
    return false
end

return function(key, env)
    if key:release() then return noop end
    local ctx = env.engine.context
    local code = key.keycode
    if key:ctrl() and key:shift() and not key:alt() and not key:super() and
        code >= 48 and code <= 57 and ctx:get_option("link_vault_ready") and
        not ctx:get_option("link_private") and not ctx:get_option("incognito_mode") and
        not ctx:get_option("ascii_mode") then
        local segment = ctx.composition:back()
        local slot = code - 49
        local size = env.engine.schema.page_size
        if code == 48 and ctx.input:match("^[a-z;']+$") then
            local name = "link_typed_undo_0"
            ctx:set_option(name, not ctx:get_option(name))
            return ctx:get_property("link_edit_result") == "1" and accepted or rejected
        end
        if segment and slot >= 0 and slot < size and
            (ctx.input == "" or ctx.input:match("^[a-z;']+$")) then
            local index = segment.selected_index - segment.selected_index % size + slot
            local candidate = segment:get_candidate_at(index)
            if candidate and candidate:get_genuine().type ~= "link_shortcut" then
                local prefix = ctx.input == "" and "link_predict_" or "link_typed_"
                local name = prefix .. "delete_" .. index
                ctx:set_option(name, not ctx:get_option(name))
                return (prefix == "link_predict_" or ctx:get_property("link_edit_result") == "1")
                    and accepted or rejected
            end
        end
    end
    if prediction.process_key(ctx, key, env.engine.schema) then return accepted end
    if ctx:get_option("link_private") then return noop end
    local digit = prediction.digit(key)
    if digit and ctx.input == "" then
        ctx:set_property("link_break", "1")
        return rejected -- Plain digits belong to the editor until there is a candidate to select.
    end
    local segment = ctx.composition:back()
    local identifier = segment and segment:has_tag("link_identifier")
    local shortcut = key:ctrl() or key:alt() or key:super()
    if identifier and shortcut and not (code >= 0xffe1 and code <= 0xffee) then
        ctx:commit()
        return rejected -- Pass the original shortcut to the editor, bypassing the selector.
    end
    if not ctx:get_option("ascii_mode") and not shortcut then
        local digit = code >= 48 and code <= 57 and code or
                      (code >= 0xffb0 and code <= 0xffb9 and 48 + code - 0xffb0)
        if digit and (identifier or (ctx.caret_pos == #ctx.input and ctx.input:match("^[A-Z][A-Za-z]*$"))) then
            ctx:push_input(string.char(digit))
            return accepted
        elseif identifier then
            if (code >= 65 and code <= 90) or (code >= 97 and code <= 122) then
                ctx:push_input(string.char(code))
                return accepted
            elseif code == 32 or code == 0xff0d or code == 0xff8d then -- Space, Return, KP_Enter
                ctx:commit()
                return accepted
            elseif code >= 33 and code <= 126 then
                ctx:commit() -- Punctuation and @ keep their regular processing below.
                segment = nil
            end
        end
    end
    if segment and segment:has_tag("link_email") then
        if digit then
            local literal = ctx.input .. tostring(digit)
            if ctx.caret_pos == #ctx.input and domain_prefix(literal:sub(2):lower()) then
                ctx:push_input(tostring(digit))
                return accepted
            end
            if segment:get_candidate_at(1) and prediction.select_digit(ctx, segment, env.engine.schema, digit) then
                return accepted
            end
        end
        if key:ctrl() or key:alt() or key:super() then
            env.engine:commit_text(ctx.input)
            ctx:clear()
            return noop
        end
        if code == 0xff08 then -- Backspace
            if #ctx.input == 1 then ctx:clear() else ctx:pop_input(1) end
            return accepted
        elseif code == 0xff1b then
            ctx:clear()
            return accepted
        elseif code == 0xff09 then -- Tab accepts the first matching domain.
            if segment:get_candidate_at(1) then ctx:select(1) else ctx:commit() end
            return accepted
        elseif code == 32 or code == 0xff0d then
            if segment.selected_index > 0 then
                ctx:select(segment.selected_index)
            else
                env.engine:commit_text(ctx.input .. (code == 32 and " " or ""))
                ctx:clear()
            end
            return accepted
        elseif code == 0xff52 or code == 0xff54 then -- Up / Down, including in ASCII mode.
            local index = math.max(0, segment.selected_index + (code == 0xff54 and 1 or -1))
            if segment:get_candidate_at(index) then segment.selected_index = index end
            return accepted
        elseif code >= 32 and code < 128 and string.char(code):match("[A-Za-z0-9.%-]") and #ctx.input < 64
           and (ctx:get_option("ascii_mode") or domain_prefix((ctx.input:sub(2) .. string.char(code)):lower())) then
            ctx:push_input(string.char(code))
            return accepted
        elseif code >= 97 and code <= 122 and ctx.input:match("^@[a-z]*$") and not ctx:get_option("ascii_mode") then
            local pending = ctx.input:sub(2)
            env.engine:commit_text("@")
            ctx:clear()
            for i = 1, #pending do env.engine:process_key(KeyEvent(pending:byte(i), 0)) end
            return noop
        else
            -- Keep ordinary @mentions, custom domains and punctuation intact.
            env.engine:commit_text(ctx.input)
            ctx:clear()
            segment = nil
        end
    end
    if not key:ctrl() and not key:alt() and not key:super() and code == 64 then
        ctx:set_property("link_break", "1")
        -- In Chinese mode a Latin username may still be in the preedit.
        if ctx.input ~= "" then env.engine:commit_text(ctx.input) end
        ctx:clear()
        ctx:push_input("@")
        return accepted
    end
    if key:ctrl() or key:alt() or key:super() or
       code == 0xff0d or code == 0xff1b or code == 0xff09 or
       (ctx.input == "" and ((code >= 32 and code < 127 and (code < 97 or code > 122)) or
         code == 0xff08 or code == 0xffff or (code >= 0xff50 and code <= 0xff57))) then
        ctx:set_property(ctx.input == "" and code == 0xff08 and not shortcut and
            not key:shift() and "link_backspace" or "link_break", "1")
    end
    return noop
end
