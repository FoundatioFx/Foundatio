-- Preceded by: local QUEUED, RUNNING, SUCCEEDED, FAILED, CANCELLED = '<status>', '<status>', '<status>', '<status>', '<status>'
-- Every key a script touches is passed in KEYS; scripts never build key names. The store's keys share one hash tag.
local time = redis.call('TIME')
local now = tonumber(time[1]) * 1000000 + tonumber(time[2])

local function str(number)
    return string.format('%.0f', number)
end

local function isExpired(expiresAt)
    return expiresAt and tonumber(expiresAt) <= now
end

-- Tells the workers waiting for jobs of the name that one may have become claimable. publish is the command (PUBLISH,
-- or SPUBLISH on a cluster, where the channel shares the store's hash tag), or '' when nothing listens.
local function wake(publish, channelPrefix, name)
    if publish ~= '' then
        redis.call(publish, channelPrefix .. name, '')
    end
end
