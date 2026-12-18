-- Local edits are scoped to the previous committed word. The encrypted row only
-- records explicit overrides, so untouched alternatives can still learn and age.
local priority = {}

function priority.parse(row)
    local ranks = {}
    for word, rank in row:gmatch("([^:%s]+):(%d+)") do
        ranks[word] = tonumber(rank) -- zero hides the suggestion from every source
    end
    return ranks
end

function priority.order(words, ranks, single_first)
    local ordered, later, slots = {}, {}, {}
    for _, word in ipairs(words) do
        local rank = ranks[word]
        if not rank then
            local group = single_first and utf8.len(word) > 1 and later or ordered
            group[#group + 1] = word
        elseif rank > 0 then
            slots[#slots + 1] = word
        end
    end
    for _, word in ipairs(later) do ordered[#ordered + 1] = word end
    table.sort(slots, function(a, b) return ranks[a] < ranks[b] end)
    for _, word in ipairs(slots) do
        table.insert(ordered, math.min(#ordered + 1, ranks[word]), word)
    end
    return ordered
end

function priority.edit(words, ranks, action, index)
    local word = words[index]
    if not word then return end
    local target
    if action == "delete" then target = 0
    elseif action == "pin" then target = 1
    elseif action == "down" then target = index + 1
    elseif action == "up" and index > 1 then target = index - 1
    else return end
    if target > #words then return end

    local moved, updated = {}, {}
    for i, text in ipairs(words) do moved[i] = text end
    table.remove(moved, index)
    if target > 0 then table.insert(moved, target, word) end
    -- Keep hidden words and explicit slots, including those temporarily absent
    -- from the current menu. A newly occupied slot supersedes an absent one.
    local occupied, present = {}, {}
    for i, text in ipairs(moved) do
        present[text] = true
        if ranks[text] or text == word then
            updated[text], occupied[i] = i, true
        end
    end
    for text, rank in pairs(ranks) do
        if not present[text] and not occupied[rank] then updated[text] = rank end
    end
    updated[word] = target
    local parts = {}
    for text, position in pairs(updated) do
        parts[#parts + 1] = text .. ":" .. position
    end
    table.sort(parts)
    return moved, table.concat(parts, " ")
end

return priority
