-- Generated from public words at build time. One shared lookup table per Lua VM.
local loaded, entries = pcall(require, "link_public_words_data")
local public = {}
local dictionary = loaded and (entries.dictionary or entries)
local curated = loaded and entries.curated or {}
local max_context = loaded and entries.max_context or 6
local sentence_openers = {
    ["我"] = true, ["你"] = true, ["您"] = true, ["他"] = true, ["她"] = true,
    ["我们"] = true, ["你们"] = true, ["大家"] = true,
    ["请"] = true, ["麻烦"] = true, ["可以"] = true, ["能不能"] = true,
}

function public.following(history_text, last_word)
    if not loaded then return {} end
    local text = history_text and history_text ~= "" and history_text or last_word
    if not text or text == "" then return {} end
    local length = utf8.len(text)
    local last_length = utf8.len(last_word or "")
    if not length or not last_length then return {} end
    -- Cross commit boundaries freely. Inside the last commit, accept only a
    -- curated context after a known sentence opener, up to three characters.
    for n = math.min(length, max_context), math.max(last_length - 3, 2), -1 do
        local offset = utf8.offset(text, -n)
        local context = text:sub(offset)
        local words = curated[context]
        if n >= last_length then
            words = words or dictionary[context]
        elseif words then
            local opener_end = utf8.offset(last_word, -n) - 1
            if not sentence_openers[last_word:sub(1, opener_end)] then words = nil end
        end
        if words then
            local result = {}
            for word in words:gmatch("%S+") do result[#result + 1] = word end
            return result, n, curated[context] ~= nil
        end
    end
    return {}
end

return public
