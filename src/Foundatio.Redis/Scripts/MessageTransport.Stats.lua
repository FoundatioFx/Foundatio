-- KEYS: stream, leases, retries, delayed, held, dead-letter stream
-- ARGV: consumer group, dead letters to keep (0 = all), dead-letter retention ms (0 = forever)
-- Returns the queued, delayed, in-flight and dead-lettered counts, and when the longest-waiting queued message became
-- ready, in Unix milliseconds, or -1 when none did. Creates no key, so a missing source counts as empty.
local stream, leases, retries, delayed, held, deadLetters = KEYS[1], KEYS[2], KEYS[3], KEYS[4], KEYS[5], KEYS[6]
local now = nowMs()

-- The entries the group has not read yet: its lag where Redis reports one, else the entries that are not pending,
-- since a settled entry is acknowledged and deleted at once. Redis 6.2 has no lag, and 7+ cannot tell it after some
-- deletes, such as completing the last entry read while an earlier one is still pending.
local length = redis.call('XLEN', stream)
local unread = 0
local lastRead = nil
if length > 0 then
    unread = length
    local groups = redis.pcall('XINFO', 'GROUPS', stream)
    if not isError(groups) then
        for _, group in ipairs(groups) do
            local info = {}
            for i = 1, #group, 2 do
                info[group[i]] = group[i + 1]
            end
            if info['name'] == ARGV[1] then
                lastRead = info['last-delivered-id']
                if info['lag'] then
                    unread = tonumber(info['lag'])
                else
                    unread = math.max(0, length - tonumber(info['pending']))
                end
            end
        end
    end
end

-- A lease that lapsed, or an abandoned message that is due, waits for the next receive; a retry's lease is its delay.
local lapsed = redis.call('ZCOUNT', leases, '-inf', now)
local leased = redis.call('ZCOUNT', leases, '(' .. now, '+inf')
local retrying = redis.call('ZCOUNT', retries, '(' .. now, '+inf')
local due = redis.call('ZCOUNT', delayed, '-inf', now)
local waiting = redis.call('ZCOUNT', delayed, '(' .. now, '+inf')
trimDeadLetters(deadLetters, tonumber(ARGV[2]), tonumber(ARGV[3]))

-- The oldest of: the first entry the group has not read (its id is when it was added), the lease that lapsed first,
-- and the delayed message that came due first. Messages held behind their group's unsettled message are not looked at.
local oldest = -1
local function consider(ms)
    if ms and (oldest < 0 or ms < oldest) then
        oldest = ms
    end
end
if unread > 0 then
    local first = redis.call('XRANGE', stream, lastRead and ('(' .. lastRead) or '-', '+', 'COUNT', 1)
    if first[1] then
        consider(tonumber(string.match(first[1][1], '^(%d+)')))
    end
end
if lapsed > 0 then
    consider(tonumber(redis.call('ZRANGEBYSCORE', leases, '-inf', now, 'WITHSCORES', 'LIMIT', 0, 1)[2]))
end
if due > 0 then
    consider(tonumber(redis.call('ZRANGEBYSCORE', delayed, '-inf', now, 'WITHSCORES', 'LIMIT', 0, 1)[2]))
end

return {
    unread + lapsed + due + redis.call('HLEN', held),
    waiting + retrying,
    math.max(0, leased - retrying),
    redis.call('XLEN', deadLetters),
    oldest
}
