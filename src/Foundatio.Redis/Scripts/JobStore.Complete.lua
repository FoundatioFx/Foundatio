-- Completes a batch of runs, those workers finish at the same time, in one call.
-- KEYS: for each run, 13 keys: job, running, queued, expiring, running index, running name index, target status index,
--       target status name index, holders (the name's concurrency keys), waiting (the name's jobs waiting for a
--       concurrency key), concurrency keys (the name's unfinished jobs' concurrency keys, by id), index, name index
-- ARGV: publish command ('' for none), wake channel prefix, then for each run, 11 values: id, claim token, status, retry
--       delay us, refund attempt, retain us, has message, message, has error, error, name
-- Returns, for each run, 1 when it was completed and 0 when its claim token no longer holds the job.
-- Releases each job's concurrency key, making the job waiting longest for it claimable. A finished job is kept for the
-- retention given, or until its 'retain' time if later; one whose retention has already run out is deleted at once,
-- rather than left for a sweep. Wakes the waiting workers of each name a run made a job
-- claimable for: one retried at once or released, or one that was waiting for the concurrency key.
local function complete(k, a)
    local id, status = ARGV[a + 1], ARGV[a + 3]
    local job = redis.call('HMGET', KEYS[k + 1], 'status', 'token', 'name', 'index', 'attempt', 'available', 'scheduled', 'ckey', 'retain')
    local concurrencyKey = present(job[8])
    if job[1] ~= RUNNING or job[2] ~= ARGV[a + 2] or job[3] ~= ARGV[a + 11] then
        return 0, false
    end

    redis.call('HDEL', KEYS[k + 1], 'token', 'lease', 'worker')
    redis.call('HSET', KEYS[k + 1], 'status', status, 'updated', str(now))
    redis.call('ZREM', KEYS[k + 2], id)
    local claimable = false
    if concurrencyKey then
        claimable = releaseKey(KEYS[k + 9], KEYS[k + 10], KEYS[k + 3], concurrencyKey, id)
    end

    if status == QUEUED then
        local delay = tonumber(ARGV[a + 4])
        local availableAt = now + delay
        if not job[7] and job[6] then
            -- A job stored before 'scheduled' existed: keep its first due time before 'available' moves.
            redis.call('HSET', KEYS[k + 1], 'scheduled', job[6])
        end
        redis.call('HSET', KEYS[k + 1], 'available', str(availableAt))
        if ARGV[a + 5] == '1' then
            redis.call('HSET', KEYS[k + 1], 'attempt', math.max(0, tonumber(job[5]) - 1))
        end
        if ARGV[a + 9] == '1' then
            redis.call('HSET', KEYS[k + 1], 'error', ARGV[a + 10])
        end
        redis.call('ZADD', KEYS[k + 3], availableAt, id)
        claimable = claimable or delay == 0
    else
        local expiresAt = math.max(now + tonumber(ARGV[a + 6]), tonumber(job[9] or 0))
        if expiresAt <= now then
            redis.call('ZREM', KEYS[k + 5], job[4])
            redis.call('ZREM', KEYS[k + 6], job[4])
            redis.call('ZREM', KEYS[k + 12], job[4])
            redis.call('ZREM', KEYS[k + 13], job[4])
            redis.call('HDEL', KEYS[k + 11], id)
            redis.call('DEL', KEYS[k + 1])
            return 1, claimable
        end
        redis.call('HSET', KEYS[k + 1], 'completed', str(now), 'expires', str(expiresAt))
        if ARGV[a + 7] == '1' then
            redis.call('HSET', KEYS[k + 1], 'message', ARGV[a + 8])
        end
        if ARGV[a + 9] == '1' then
            redis.call('HSET', KEYS[k + 1], 'error', ARGV[a + 10])
        elseif status == SUCCEEDED then
            redis.call('HDEL', KEYS[k + 1], 'error')
        end
        if status == SUCCEEDED then
            redis.call('HDEL', KEYS[k + 1], 'payload')
        end
        redis.call('ZADD', KEYS[k + 4], expiresAt, id)
        if concurrencyKey then
            redis.call('HDEL', KEYS[k + 11], id)
        end
    end

    redis.call('ZREM', KEYS[k + 5], job[4])
    redis.call('ZREM', KEYS[k + 6], job[4])
    redis.call('ZADD', KEYS[k + 7], 0, job[4])
    redis.call('ZADD', KEYS[k + 8], 0, job[4])
    return 1, claimable
end

local results, woken = {}, {}
for run = 0, #KEYS / 13 - 1 do
    local completed, claimable = complete(run * 13, 2 + run * 11)
    results[run + 1] = completed
    local name = ARGV[2 + run * 11 + 11]
    if claimable and not woken[name] then
        woken[name] = true
        wake(ARGV[1], ARGV[2], name)
    end
end
return results
