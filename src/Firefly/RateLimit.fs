namespace Firefly

open System
open System.Collections.Concurrent
open System.Text
open System.Threading
open System.Threading.Tasks

/// The outcome of one rate-limit check.
[<Struct>]
type RateLimitDecision = {
    Allowed: bool
    Limit: int
    Remaining: int
    /// When a denied caller may retry. Zero when allowed.
    RetryAfter: TimeSpan
    /// Until the quota is fully restored (window end / bucket full).
    Reset: TimeSpan
}

/// A rate-limit algorithm. Built-ins keep state in process memory; implement this
/// over Redis or similar for a strict limit shared by every instance.
type IRateLimiter =
    abstract Acquire: key: string -> ValueTask<RateLimitDecision>

/// Drops entries that have gone stale, at most once per interval, so per-key
/// state can't grow without bound under many distinct keys (e.g. per-IP limits).
type internal Pruner<'V>(entries: ConcurrentDictionary<string, 'V>, interval: TimeSpan, isStale: int64 -> 'V -> bool) =
    let mutable lastSweep = 0L
    member _.MaybeSweep(nowTicks: int64) =
        let last = Volatile.Read(&lastSweep)
        if nowTicks - last >= interval.Ticks
           && Interlocked.CompareExchange(&lastSweep, nowTicks, last) = last then
            for kvp in entries do
                if isStale nowTicks kvp.Value then
                    entries.TryRemove(kvp) |> ignore

[<AllowNullLiteral>]
type internal WindowState(index: int64) =
    member val Index = index with get, set
    member val Current = 0 with get, set
    member val Previous = 0 with get, set

/// Fixed window: at most `limit` requests per aligned window.
type FixedWindowLimiter(limit: int, window: TimeSpan, clock: TimeProvider) =
    let entries = ConcurrentDictionary<string, WindowState>()
    let pruner = Pruner(entries, window, fun now (s: WindowState) -> now / window.Ticks > s.Index)

    new(limit, window) = FixedWindowLimiter(limit, window, TimeProvider.System)

    interface IRateLimiter with
        member _.Acquire(key) =
            let now = clock.GetUtcNow().UtcTicks
            pruner.MaybeSweep now
            let index = now / window.Ticks
            let state = entries.GetOrAdd(key, fun _ -> WindowState(index))
            let reset = TimeSpan((index + 1L) * window.Ticks - now)
            lock state (fun () ->
                if state.Index <> index then
                    state.Index <- index
                    state.Current <- 0
                if state.Current < limit then
                    state.Current <- state.Current + 1
                    ValueTask<_>({ Allowed = true; Limit = limit; Remaining = limit - state.Current
                                   RetryAfter = TimeSpan.Zero; Reset = reset })
                else
                    ValueTask<_>({ Allowed = false; Limit = limit; Remaining = 0
                                   RetryAfter = reset; Reset = reset }))

/// Sliding window (counter approximation): the previous window's count is weighted
/// by how much of it still overlaps the sliding window. Smooths the burst a fixed
/// window allows at each boundary, in O(1) memory per key.
///
/// `onHit` is called after every allowed request with (key, windowIndex); a
/// replicated limiter uses it to publish hits, and `RecordRemote` to apply
/// hits from other nodes.
type SlidingWindowLimiter(limit: int, window: TimeSpan, clock: TimeProvider, onHit: string -> int64 -> unit) =
    let entries = ConcurrentDictionary<string, WindowState>()
    let pruner = Pruner(entries, window, fun now (s: WindowState) -> now / window.Ticks > s.Index + 1L)

    let roll (state: WindowState) (index: int64) =
        if state.Index = index then ()
        elif state.Index = index - 1L then
            state.Previous <- state.Current
            state.Current <- 0
            state.Index <- index
        elif state.Index < index then
            state.Previous <- 0
            state.Current <- 0
            state.Index <- index

    new(limit, window, clock) = SlidingWindowLimiter(limit, window, clock, fun _ _ -> ())
    new(limit, window) = SlidingWindowLimiter(limit, window, TimeProvider.System, fun _ _ -> ())

    /// Count a hit another node accepted (replication). Ignored once it has
    /// slid out of the current and previous windows.
    member _.RecordRemote(key: string, index: int64) =
        let now = clock.GetUtcNow().UtcTicks
        let current = now / window.Ticks
        let state = entries.GetOrAdd(key, fun _ -> WindowState(current))
        lock state (fun () ->
            roll state current
            if index = state.Index then state.Current <- state.Current + 1
            elif index = state.Index - 1L then state.Previous <- state.Previous + 1)

    interface IRateLimiter with
        member _.Acquire(key) =
            let now = clock.GetUtcNow().UtcTicks
            pruner.MaybeSweep now
            let index = now / window.Ticks
            let intoWindow = now - index * window.Ticks
            let untilWindowEnd = TimeSpan(window.Ticks - intoWindow)
            let state = entries.GetOrAdd(key, fun _ -> WindowState(index))
            let decision =
                lock state (fun () ->
                    roll state index
                    let overlap = 1.0 - float intoWindow / float window.Ticks
                    let estimate = float state.Previous * overlap + float state.Current
                    if estimate + 1.0 <= float limit then
                        state.Current <- state.Current + 1
                        { Allowed = true; Limit = limit
                          Remaining = max 0 (int (floor (float limit - estimate - 1.0)))
                          RetryAfter = TimeSpan.Zero
                          // This window's hits stop counting once the next window ends.
                          Reset = untilWindowEnd + window }
                    else
                        // Earliest moment the weighted previous count has decayed enough
                        // for one more request; otherwise wait for the window to roll.
                        let headroom = float (limit - 1 - state.Current)
                        let retry =
                            if state.Previous > 0 && headroom >= 0.0 then
                                let neededOverlap = headroom / float state.Previous
                                let targetInto = (1.0 - neededOverlap) * float window.Ticks
                                TimeSpan(max 1L (int64 (ceil targetInto) - intoWindow))
                            else untilWindowEnd
                        { Allowed = false; Limit = limit; Remaining = 0
                          RetryAfter = retry; Reset = untilWindowEnd + window })
            if decision.Allowed then onHit key index
            ValueTask<_>(decision)

[<AllowNullLiteral>]
type internal BucketState(tokens: float, ticks: int64) =
    member val Tokens = tokens with get, set
    member val Ticks = ticks with get, set

/// Token bucket: holds up to `capacity` tokens, refilled continuously at
/// `refill` tokens per `period`. Allows bursts up to capacity, then a steady rate.
type TokenBucketLimiter(capacity: int, refill: int, period: TimeSpan, clock: TimeProvider) =
    do if refill <= 0 then invalidArg (nameof refill) "refill must be positive"
    let ratePerTick = float refill / float period.Ticks
    let fullAfterTicks = int64 (ceil (float capacity / ratePerTick))
    let entries = ConcurrentDictionary<string, BucketState>()
    // A bucket left alone long enough is full again: same as a fresh one.
    let pruner = Pruner(entries, period, fun now (s: BucketState) -> now - s.Ticks >= fullAfterTicks)

    new(capacity, refill, period) = TokenBucketLimiter(capacity, refill, period, TimeProvider.System)

    interface IRateLimiter with
        member _.Acquire(key) =
            let now = clock.GetUtcNow().UtcTicks
            pruner.MaybeSweep now
            let state = entries.GetOrAdd(key, fun _ -> BucketState(float capacity, now))
            lock state (fun () ->
                let elapsed = max 0L (now - state.Ticks)
                state.Tokens <- min (float capacity) (state.Tokens + float elapsed * ratePerTick)
                state.Ticks <- now
                let untilFull () = TimeSpan(int64 (ceil ((float capacity - state.Tokens) / ratePerTick)))
                if state.Tokens >= 1.0 then
                    state.Tokens <- state.Tokens - 1.0
                    ValueTask<_>({ Allowed = true; Limit = capacity; Remaining = int (floor state.Tokens)
                                   RetryAfter = TimeSpan.Zero; Reset = untilFull () })
                else
                    let wait = TimeSpan(int64 (ceil ((1.0 - state.Tokens) / ratePerTick)))
                    ValueTask<_>({ Allowed = false; Limit = capacity; Remaining = 0
                                   RetryAfter = wait; Reset = untilFull () }))

/// A sliding window whose counts are shared by every node on an IPubSub
/// backplane: each node publishes the hits it accepts and counts the hits the
/// others publish. Eventually consistent, so under a burst that hits several
/// nodes at once the cluster can briefly exceed the limit by the in-flight
/// messages; use an IRateLimiter over a shared store when it must be exact.
type ReplicatedLimiter(pubsub: IPubSub, name: string, limit: int, window: TimeSpan, clock: TimeProvider) =
    let nodeId = Guid.NewGuid().ToString("N")
    let topic = "firefly:ratelimit:" + name
    let publish (key: string) (index: int64) =
        pubsub.Publish(topic, Encoding.UTF8.GetBytes($"{nodeId}\n{index}\n{key}"))
    let inner = SlidingWindowLimiter(limit, window, clock, publish)
    let subscription =
        pubsub.Subscribe(topic, fun payload ->
            let parts = Encoding.UTF8.GetString(payload).Split('\n', 3)
            if parts.Length = 3 && parts.[0] <> nodeId then
                match Int64.TryParse(parts.[1]) with
                | true, index -> inner.RecordRemote(parts.[2], index)
                | false, _ -> ())

    new(pubsub, name, limit, window) = new ReplicatedLimiter(pubsub, name, limit, window, TimeProvider.System)

    interface IRateLimiter with
        member _.Acquire(key) = (inner :> IRateLimiter).Acquire(key)

    interface IDisposable with
        member _.Dispose() = subscription.Dispose()

[<RequireQualifiedAccess>]
module RateLimiter =
    let fixedWindow (limit: int) (window: TimeSpan) : IRateLimiter =
        FixedWindowLimiter(limit, window)

    let slidingWindow (limit: int) (window: TimeSpan) : IRateLimiter =
        SlidingWindowLimiter(limit, window)

    /// Bucket of `capacity` tokens refilled at `refill` tokens per `period`.
    let tokenBucket (capacity: int) (refill: int) (period: TimeSpan) : IRateLimiter =
        TokenBucketLimiter(capacity, refill, period)

    /// Sliding window shared across nodes over `pubsub`. Nodes using the same
    /// `name` share counts; give each distinct limit its own name.
    let replicated (pubsub: IPubSub) (name: string) (limit: int) (window: TimeSpan) : IRateLimiter =
        new ReplicatedLimiter(pubsub, name, limit, window)

[<RequireQualifiedAccess>]
module RateLimit =

    let private seconds (ts: TimeSpan) = string (max 1L (int64 (ceil ts.TotalSeconds)))

    let private withHeaders (d: RateLimitDecision) (r: Response) =
        r
        |> Response.header "RateLimit-Limit" (string d.Limit)
        |> Response.header "RateLimit-Remaining" (string d.Remaining)
        |> Response.header "RateLimit-Reset" (seconds d.Reset)

    /// Rate-limit with any IRateLimiter. Requests over the limit get 429 with
    /// Retry-After; every response carries RateLimit-Limit/Remaining/Reset.
    let limit (limiter: IRateLimiter) (keyFunc: Request -> string) : Middleware =
        fun next req -> task {
            let! d = limiter.Acquire(keyFunc req)
            if d.Allowed then
                let! response = next req
                return withHeaders d response
            else
                return
                    { Status = 429; Headers = []; Body = Empty }
                    |> Response.header "Retry-After" (seconds d.RetryAfter)
                    |> withHeaders d
        }

    let fixedWindow (maxRequests: int) (window: TimeSpan) (keyFunc: Request -> string) : Middleware =
        limit (RateLimiter.fixedWindow maxRequests window) keyFunc

    let slidingWindow (maxRequests: int) (window: TimeSpan) (keyFunc: Request -> string) : Middleware =
        limit (RateLimiter.slidingWindow maxRequests window) keyFunc

    let tokenBucket (capacity: int) (refill: int) (period: TimeSpan) (keyFunc: Request -> string) : Middleware =
        limit (RateLimiter.tokenBucket capacity refill period) keyFunc

    let byIp : Request -> string =
        fun req ->
            match req.Raw.Connection.RemoteIpAddress with
            | null -> "unknown"
            | ip -> ip.ToString()
