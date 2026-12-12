local siv = require("link_siv")
local vault = {}
local secret
local function hex(data)
    return (data:gsub(".", function(c) return string.format("%02x",c:byte()) end))
end
local function binary(str)
    if not str or #str % 2 ~= 0 or str:find("[^0-9a-f]") then return nil end
    return (str:gsub("..",function(pair) return string.char(tonumber(pair,16)) end))
end
local function database(name)
    local db = LevelDb("link_habits/" .. name)
    assert(db and db:open())
    return db
end
function vault.open(ctx, supplied)
    local encoded = supplied or secret
    if not encoded or #encoded ~= 64 then return nil end
    local key = binary(encoded)
    if not key then return nil end
    local seal, open = siv(key)
    local store, old
    local damaged = {}
    local function index(k) return "i" .. hex(seal("index-v1",k)) end
    local function fetch(_,k)
        local id = index(k)
        local value = store:fetch(id)
        if not value then return nil end
        return assert(open(id,binary(value)))
    end
    local function update(_,k,v)
        local id = index(k)
        assert(store:update(id,hex(seal(id,v))))
    end
    local function initialize()
        store = database("sealed-v1")
        local check = hex(seal("vault-v1","key check"))
        local previous = store:fetch("check")
        if not previous then
            for k in store:query(""):iter() do assert(k:byte(1) == 1) end
            assert(store:update("check",check))
        else
            assert(previous == check)
        end
        local done = hex(seal("vault-v1","verified"))
        if store:fetch("migration") ~= done then
            old = database("choices")
            for k,v in old:query(""):iter() do
                if k:byte(1) ~= 1 then update(nil,k,v) end
            end
            collectgarbage("collect")
            store:close()
            store = database("sealed-v1")
            assert(store:fetch("check") == check)
            for k,v in old:query(""):iter() do
                if k:byte(1) ~= 1 then assert(fetch(nil,k) == v) end
            end
            collectgarbage("collect")
            old:close()
            old = nil
            assert(store:update("migration",done))
            collectgarbage("collect")
            store:close()
            store = database("sealed-v1")
            assert(store:fetch("migration") == done)
        end
        secret = encoded
        ctx:set_option("link_vault_ready",true)
    end
    if not pcall(initialize) then
        collectgarbage("collect")
        if old then old:close() end
        if store then store:close() end
        return nil
    end
    return {
        fetch = function(_,k)
            local ok, result = pcall(fetch,nil,k)
            if ok then return result end
            damaged[k] = true
        end,
        update = function(_,k,v)
            if damaged[k] then return false end
            return pcall(update,nil,k,v)
        end,
        close = function() store:close() end
    }
end
return vault
