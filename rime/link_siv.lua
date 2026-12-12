-- RFC 5297 AES-128-SIV. Lua 5.4, big-endian 32-bit words.
local pack, unpack = string.pack, string.unpack
local fmt = ">I4I4I4I4"
local zero = string.rep("\0", 16)
local function xtime(x)
    return ((x << 1) ~ (x >= 128 and 0x11b or 0))
end
local function rotate(x, n)
    return ((x >> n) | (x << (32 - n))) & 0xffffffff
end
local s, t0, t1, t2, t3 = {}, {}, {}, {}, {}
local p, q = 1, 1
s[0] = 0x63
for i = 1, 255 do
    p = p ~ xtime(p)
    q = q ~ ((q << 1) & 255)
    q = q ~ ((q << 2) & 255)
    q = q ~ ((q << 4) & 255)
    if q >= 128 then q = q ~ 0x09 end
    local v = q | (q << 8)
    s[p] = (v ~ (v >> 7) ~ (v >> 6) ~ (v >> 5) ~ (v >> 4) ~ 0x63) & 255
end
for i = 0, 255 do
    local x = s[i]
    local w = (xtime(x) << 24) | (x << 16) | (x << 8) | (xtime(x) ~ x)
    t0[i], t1[i], t2[i], t3[i] = w, rotate(w,8), rotate(w,16), rotate(w,24)
end
local function sub(a,b,c,d)
    return (s[a >> 24] << 24) | (s[(b >> 16) & 255] << 16) |
           (s[(c >> 8) & 255] << 8) | s[d & 255]
end
local function round(a,b,c,d)
    return t0[a >> 24] ~ t1[(b >> 16) & 255] ~ t2[(c >> 8) & 255] ~ t3[d & 255]
end
local function aes(key)
    local k = {unpack(fmt, key)}
    local rc = 1
    for i = 5, 44 do
        local x = k[i-1]
        if i % 4 == 1 then
            x = rotate(sub(x,x,x,x),24) ~ (rc << 24)
            rc = xtime(rc)
        end
        k[i] = k[i-4] ~ x
    end
    return function(block)
        local a,b,c,d = unpack(fmt,block)
        a,b,c,d = a ~ k[1], b ~ k[2], c ~ k[3], d ~ k[4]
        for i = 5, 37, 4 do
            a,b,c,d = round(a,b,c,d) ~ k[i], round(b,c,d,a) ~ k[i+1],
                      round(c,d,a,b) ~ k[i+2], round(d,a,b,c) ~ k[i+3]
        end
        return pack(fmt,sub(a,b,c,d) ~ k[41],sub(b,c,d,a) ~ k[42],
                        sub(c,d,a,b) ~ k[43],sub(d,a,b,c) ~ k[44])
    end
end
local function xor(a,b)
    local x,y = unpack(">i8i8", a)
    local u,v = unpack(">i8i8", b)
    return pack(">i8i8", x ~ u, y ~ v)
end
local function dbl(a)
    local x,y = unpack(">i8i8", a)
    return pack(">i8i8", (x << 1) | (y >> 63), (y << 1) ~ (x < 0 and 135 or 0))
end
local function pad(x)
    return x .. "\128" .. zero:sub(1,15-#x)
end
return function(key)
    assert(#key == 32)
    local mac, enc = aes(key:sub(1,16)), aes(key:sub(17))
    local k1 = dbl(mac(zero))
    local k2 = dbl(k1)
    local function cmac(data)
        local block, pos = zero, 1
        while pos + 15 < #data do
            block = mac(xor(block,data:sub(pos,pos+15)))
            pos = pos + 16
        end
        local tail = data:sub(pos)
        return mac(xor(block,#tail == 16 and xor(tail,k1) or xor(pad(tail),k2)))
    end
    local base = dbl(cmac(zero))
    local function tag(ad,data)
        local d = xor(base,cmac(ad))
        if #data < 16 then return cmac(xor(dbl(d),pad(data))) end
        return cmac(data:sub(1,-17) .. xor(data:sub(-16),d))
    end
    local function crypt(iv,data)
        local prefix, counter = unpack(">i8i8",iv)
        counter = counter & 0x7fffffff7fffffff
        local out = {}
        for i = 1,#data,16 do
            local block = data:sub(i,i+15)
            local mask = enc(pack(">i8i8",prefix,counter))
            out[#out+1] = xor(block .. zero,mask):sub(1,#block)
            counter = counter + 1
        end
        return table.concat(out)
    end
    local function seal(ad,data)
        local iv = tag(ad,data)
        return iv .. crypt(iv,data)
    end
    local function open(ad,box)
        if not box or #box < 16 then return nil end
        local iv = box:sub(1,16)
        local data = crypt(iv,box:sub(17))
        local a,b = unpack(">i8i8",xor(tag(ad,data),iv))
        if (a | b) == 0 then return data end
    end
    return seal,open
end
