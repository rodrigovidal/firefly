module Firefly.Tests.RateLimitTests

open System
open System.Net
open System.Net.Http
open System.Threading
open Xunit
open FsUnit.Xunit
open Firefly

[<Fact>]
let ``RateLimit allows requests within limit`` () = task {
    let routes =
        Route.start
        |> Route.middleware (RateLimit.fixedWindow 5 (TimeSpan.FromMinutes 1.0) (fun _ -> "rtest-1"))
        |> Route.get "/api" (fun _ -> task { return Response.ok })
    let config = App.defaults |> App.port 0
    let! (port, stop) = App.runTest routes config CancellationToken.None
    use client = new HttpClient()
    for _ in 1..5 do
        let! response = client.GetAsync($"http://127.0.0.1:{port}/api")
        response.StatusCode |> should equal HttpStatusCode.OK
    do! stop()
}

[<Fact>]
let ``RateLimit returns 429 when limit exceeded`` () = task {
    let routes =
        Route.start
        |> Route.middleware (RateLimit.fixedWindow 3 (TimeSpan.FromMinutes 1.0) (fun _ -> "rtest-2"))
        |> Route.get "/api" (fun _ -> task { return Response.ok })
    let config = App.defaults |> App.port 0
    let! (port, stop) = App.runTest routes config CancellationToken.None
    use client = new HttpClient()
    for _ in 1..3 do
        let! response = client.GetAsync($"http://127.0.0.1:{port}/api")
        response.StatusCode |> should equal HttpStatusCode.OK
    let! response = client.GetAsync($"http://127.0.0.1:{port}/api")
    response.StatusCode |> should equal HttpStatusCode.TooManyRequests
    do! stop()
}

[<Fact>]
let ``RateLimit returns Retry-After header on 429`` () = task {
    let routes =
        Route.start
        |> Route.middleware (RateLimit.fixedWindow 1 (TimeSpan.FromSeconds 60.0) (fun _ -> "rtest-3"))
        |> Route.get "/api" (fun _ -> task { return Response.ok })
    let config = App.defaults |> App.port 0
    let! (port, stop) = App.runTest routes config CancellationToken.None
    use client = new HttpClient()
    let! _ = client.GetAsync($"http://127.0.0.1:{port}/api")
    let! response = client.GetAsync($"http://127.0.0.1:{port}/api")
    response.StatusCode |> should equal HttpStatusCode.TooManyRequests
    response.Headers.Contains("Retry-After") |> should be True
    do! stop()
}

[<Fact>]
let ``RateLimit resets window after expiry`` () = task {
    let routes =
        Route.start
        |> Route.middleware (RateLimit.fixedWindow 1 (TimeSpan.FromMilliseconds 200.0) (fun _ -> "rtest-reset"))
        |> Route.get "/api" (fun _ -> task { return Response.ok })
    let config = App.defaults |> App.port 0
    let! (port, stop) = App.runTest routes config CancellationToken.None
    use client = new HttpClient()
    // Exhaust the limit
    let! r1 = client.GetAsync($"http://127.0.0.1:{port}/api")
    r1.StatusCode |> should equal HttpStatusCode.OK
    let! r2 = client.GetAsync($"http://127.0.0.1:{port}/api")
    r2.StatusCode |> should equal HttpStatusCode.TooManyRequests
    // Wait for window to expire
    do! System.Threading.Tasks.Task.Delay(300)
    // Should be allowed again
    let! r3 = client.GetAsync($"http://127.0.0.1:{port}/api")
    r3.StatusCode |> should equal HttpStatusCode.OK
    do! stop()
}

[<Fact>]
let ``RateLimit.byIp returns unknown for null IP`` () =
    // Test the byIp function with a request that has no remote IP
    let ctx = Microsoft.AspNetCore.Http.DefaultHttpContext()
    ctx.Connection.RemoteIpAddress <- null
    let req = Firefly.Request(ctx, System.Collections.Generic.Dictionary<string, string>() :> System.Collections.Generic.IReadOnlyDictionary<_, _>)
    let key = RateLimit.byIp req
    key |> should equal "unknown"

[<Fact>]
let ``RateLimit.byIp returns IP string for set IP`` () =
    let ctx = Microsoft.AspNetCore.Http.DefaultHttpContext()
    ctx.Connection.RemoteIpAddress <- System.Net.IPAddress.Loopback
    let req = Firefly.Request(ctx, System.Collections.Generic.Dictionary<string, string>() :> System.Collections.Generic.IReadOnlyDictionary<_, _>)
    let key = RateLimit.byIp req
    key |> should equal "127.0.0.1"

[<Fact>]
let ``RateLimit isolates keys`` () = task {
    let routes =
        Route.start
        |> Route.middleware (RateLimit.fixedWindow 1 (TimeSpan.FromMinutes 1.0)
            (fun req -> req.Header "X-Key" |> Option.defaultValue "default"))
        |> Route.get "/api" (fun _ -> task { return Response.ok })
    let config = App.defaults |> App.port 0
    let! (port, stop) = App.runTest routes config CancellationToken.None
    use client = new HttpClient()
    // First key exhausts limit
    let req1 = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/api")
    req1.Headers.Add("X-Key", "user-a")
    let! r1 = client.SendAsync(req1)
    r1.StatusCode |> should equal HttpStatusCode.OK
    let req2 = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/api")
    req2.Headers.Add("X-Key", "user-a")
    let! r2 = client.SendAsync(req2)
    r2.StatusCode |> should equal HttpStatusCode.TooManyRequests
    // Second key still has quota
    let req3 = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/api")
    req3.Headers.Add("X-Key", "user-b")
    let! r3 = client.SendAsync(req3)
    r3.StatusCode |> should equal HttpStatusCode.OK
    do! stop()
}

// --- Algorithms (deterministic, fake clock) ---

type FakeClock(start: DateTimeOffset) =
    inherit TimeProvider()
    let mutable now = start
    member _.Advance(by: TimeSpan) = now <- now + by
    override _.GetUtcNow() = now

// Midnight UTC: aligned to any whole-minute window.
let private epoch = DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)

let private acquire (limiter: IRateLimiter) key = (limiter.Acquire key).Result

let private allowedCount (limiter: IRateLimiter) key n =
    [ for _ in 1..n -> acquire limiter key ] |> List.filter (fun d -> d.Allowed) |> List.length

[<Fact>]
let ``fixed window resets at the window boundary`` () =
    let clock = FakeClock(epoch)
    let limiter = FixedWindowLimiter(3, TimeSpan.FromMinutes 1.0, clock) :> IRateLimiter
    allowedCount limiter "k" 5 |> should equal 3
    let denied = acquire limiter "k"
    denied.RetryAfter |> should equal (TimeSpan.FromMinutes 1.0)
    clock.Advance(TimeSpan.FromMinutes 1.0)
    allowedCount limiter "k" 5 |> should equal 3

[<Fact>]
let ``sliding window weights the previous window by its overlap`` () =
    let clock = FakeClock(epoch)
    let limiter = SlidingWindowLimiter(10, TimeSpan.FromMinutes 1.0, clock) :> IRateLimiter
    allowedCount limiter "k" 12 |> should equal 10
    // Halfway into the next window, the previous 10 still count as 5.
    clock.Advance(TimeSpan.FromSeconds 90.0)
    allowedCount limiter "k" 10 |> should equal 5
    // Once both windows have passed, the full quota is back.
    clock.Advance(TimeSpan.FromMinutes 2.0)
    allowedCount limiter "k" 12 |> should equal 10

[<Fact>]
let ``sliding window blocks the boundary burst a fixed window allows`` () =
    let clock = FakeClock(epoch + TimeSpan.FromSeconds 59.0)
    let fixedW = FixedWindowLimiter(10, TimeSpan.FromMinutes 1.0, clock) :> IRateLimiter
    let sliding = SlidingWindowLimiter(10, TimeSpan.FromMinutes 1.0, clock) :> IRateLimiter
    allowedCount fixedW "k" 10 |> should equal 10
    allowedCount sliding "k" 10 |> should equal 10
    clock.Advance(TimeSpan.FromSeconds 2.0)
    allowedCount fixedW "k" 10 |> should equal 10
    allowedCount sliding "k" 10 |> should equal 0

[<Fact>]
let ``sliding window retry-after points at when a slot frees up`` () =
    let clock = FakeClock(epoch)
    let limiter = SlidingWindowLimiter(10, TimeSpan.FromMinutes 1.0, clock) :> IRateLimiter
    allowedCount limiter "k" 10 |> ignore
    clock.Advance(TimeSpan.FromMinutes 1.0)
    let denied = acquire limiter "k"
    denied.Allowed |> should be False
    // Previous 10 must decay to 9: 10% into the window = 6 seconds.
    denied.RetryAfter |> should equal (TimeSpan.FromSeconds 6.0)
    clock.Advance(denied.RetryAfter)
    (acquire limiter "k").Allowed |> should be True

[<Fact>]
let ``token bucket allows a burst then refills steadily`` () =
    let clock = FakeClock(epoch)
    let limiter = TokenBucketLimiter(3, 1, TimeSpan.FromSeconds 1.0, clock) :> IRateLimiter
    allowedCount limiter "k" 5 |> should equal 3
    let denied = acquire limiter "k"
    denied.RetryAfter |> should equal (TimeSpan.FromSeconds 1.0)
    clock.Advance(TimeSpan.FromSeconds 1.0)
    allowedCount limiter "k" 3 |> should equal 1
    clock.Advance(TimeSpan.FromSeconds 10.0)
    // Never more than capacity, however long it sat idle.
    allowedCount limiter "k" 5 |> should equal 3

[<Fact>]
let ``limiters isolate keys`` () =
    let limiter = TokenBucketLimiter(1, 1, TimeSpan.FromMinutes 1.0, FakeClock(epoch)) :> IRateLimiter
    (acquire limiter "a").Allowed |> should be True
    (acquire limiter "a").Allowed |> should be False
    (acquire limiter "b").Allowed |> should be True

[<Fact>]
let ``replicated limiter shares counts across nodes`` () =
    let pubsub = PubSub.inProcess ()
    let clock = FakeClock(epoch)
    use nodeA = new ReplicatedLimiter(pubsub, "api", 3, TimeSpan.FromMinutes 1.0, clock)
    use nodeB = new ReplicatedLimiter(pubsub, "api", 3, TimeSpan.FromMinutes 1.0, clock)
    let a = nodeA :> IRateLimiter
    let b = nodeB :> IRateLimiter
    (acquire a "user").Allowed |> should be True
    (acquire a "user").Allowed |> should be True
    (acquire b "user").Allowed |> should be True
    (acquire a "user").Allowed |> should be False
    (acquire b "user").Allowed |> should be False

[<Fact>]
let ``replicated limiters with different names don't share counts`` () =
    let pubsub = PubSub.inProcess ()
    let clock = FakeClock(epoch)
    use nodeA = new ReplicatedLimiter(pubsub, "login", 1, TimeSpan.FromMinutes 1.0, clock)
    use nodeB = new ReplicatedLimiter(pubsub, "search", 1, TimeSpan.FromMinutes 1.0, clock)
    (acquire nodeA "user").Allowed |> should be True
    (acquire nodeB "user").Allowed |> should be True

[<Fact>]
let ``middleware adds RateLimit headers to allowed and denied responses`` () = task {
    let routes =
        Route.start
        |> Route.middleware (RateLimit.tokenBucket 2 1 (TimeSpan.FromMinutes 1.0) (fun _ -> "hdr"))
        |> Route.get "/api" (fun _ -> task { return Response.ok })
    let client = TestClient.create routes
    let value name (r: TestResponse) = r.Headers |> List.find (fun (k, _) -> k = name) |> snd
    let! r1 = client |> TestClient.get "/api"
    value "RateLimit-Limit" r1 |> should equal "2"
    value "RateLimit-Remaining" r1 |> should equal "1"
    let! _ = client |> TestClient.get "/api"
    let! r3 = client |> TestClient.get "/api"
    r3.Status |> should equal 429
    value "RateLimit-Remaining" r3 |> should equal "0"
    value "Retry-After" r3 |> should equal "60"
}

[<Fact>]
let ``slidingWindow middleware limits requests`` () = task {
    let routes =
        Route.start
        |> Route.middleware (RateLimit.slidingWindow 2 (TimeSpan.FromMinutes 1.0) (fun _ -> "sw"))
        |> Route.get "/api" (fun _ -> task { return Response.ok })
    let client = TestClient.create routes
    let! _ = client |> TestClient.get "/api"
    let! _ = client |> TestClient.get "/api"
    let! r = client |> TestClient.get "/api"
    r.Status |> should equal 429
}
