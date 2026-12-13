module Firefly.Tests.GrpcTests

open System
open System.Buffers.Binary
open System.Net
open System.Net.Http
open System.Threading
open System.Threading.Tasks
open Grpc.Core
open Xunit
open FsUnit.Xunit
open Firefly

/// Minimal stand-in for a protoc-generated message: Firefly.Grpc only needs
/// ToByteArray / MergeFrom(byte[]), so raw bytes are enough to test the wiring.
type Blob() =
    member val Data : byte[] = [||] with get, set
    member this.ToByteArray() = this.Data
    member this.MergeFrom(bytes: byte[]) = this.Data <- bytes

let private text (s: string) = Blob(Data = Text.Encoding.UTF8.GetBytes s)

let private echo = grpcService "test.Echo" {
    unary "Reverse" (fun (req: Blob) _ -> task { return Blob(Data = Array.rev req.Data) })
    // Echoes a request header and the Firefly request ID back to the caller.
    unary "WhoAmI" (fun (_: Blob) (ctx: ServerCallContext) -> task {
        let user = ctx.RequestHeaders.GetValue("x-user")
        let path = (Grpc.request ctx).Path
        ctx.ResponseTrailers.Add("x-handled-by", "firefly")
        return text $"{user}|{path}|{ctx.Method}"
    })
    unary "Fail" (fun (_: Blob) (_: ServerCallContext) -> task {
        return raise (RpcException(Status(StatusCode.NotFound, "no such thing é")))
    })
    unary "Crash" (fun (_: Blob) (_: ServerCallContext) -> task {
        return failwith "secret internals"
    })
    unary "Slow" (fun (_: Blob) (ctx: ServerCallContext) -> task {
        do! Task.Delay(TimeSpan.FromSeconds 10.0, ctx.CancellationToken)
        return Blob()
    })
    serverStream "Count" (fun (req: Blob) (writer: IServerStreamWriter<Blob>) (_: ServerCallContext) -> task {
        for i in 1uy .. req.Data.[0] do
            do! writer.WriteAsync(Blob(Data = [| i |]))
    })
}

let private frame (payload: byte[]) =
    let buf = Array.zeroCreate<byte> (5 + payload.Length)
    BinaryPrimitives.WriteInt32BigEndian(Span(buf, 1, 4), payload.Length)
    payload.CopyTo(buf, 5)
    buf

/// Splits a gRPC response body into its message payloads.
let private messages (body: byte[]) =
    let rec go offset acc =
        if offset >= body.Length then List.rev acc
        else
            let len = BinaryPrimitives.ReadInt32BigEndian(ReadOnlySpan(body, offset + 1, 4))
            go (offset + 5 + len) (body.[offset + 5 .. offset + 4 + len] :: acc)
    go 0 []

type private CallResult = { Http: HttpStatusCode; Status: string; Message: string; Trailers: Headers.HttpResponseHeaders; Messages: byte[] list }

let private withServer (routes: RouteTable) (config: FireConfig -> FireConfig) (f: HttpClient -> string -> Task) = task {
    let! (port, stop) = App.runTest routes (App.defaults |> App.protocols Protocol.Http2 |> config) CancellationToken.None
    use client = new HttpClient()
    try do! f client $"http://127.0.0.1:{port}"
    finally stop().Wait()
}

let private call (client: HttpClient) (url: string) (payload: byte[]) (headers: (string * string) list) = task {
    let msg = new HttpRequestMessage(HttpMethod.Post, url)
    msg.Version <- HttpVersion.Version20
    msg.VersionPolicy <- HttpVersionPolicy.RequestVersionExact
    msg.Content <- new ByteArrayContent(frame payload)
    msg.Content.Headers.ContentType <- Headers.MediaTypeHeaderValue("application/grpc")
    for (k, v) in headers do msg.Headers.TryAddWithoutValidation(k, v) |> ignore
    let! resp = client.SendAsync(msg)
    let! body = resp.Content.ReadAsByteArrayAsync()
    let trailer name =
        match resp.TrailingHeaders.TryGetValues(name) with
        | true, v -> Seq.head v
        | _ -> ""
    return { Http = resp.StatusCode; Status = trailer "grpc-status"; Message = trailer "grpc-message"
             Trailers = resp.TrailingHeaders; Messages = messages body }
}

let private utf8 (b: byte[]) = Text.Encoding.UTF8.GetString b
let private routes = Route.start |> Route.get "/health" (fun _ -> task { return Response.text "ok" }) |> Grpc.mount echo

[<Fact>]
let ``unary call succeeds next to HTTP routes`` () =
    withServer routes id (fun client baseUrl -> task {
        let! r = call client $"{baseUrl}/test.Echo/Reverse" [| 1uy; 2uy; 3uy |] []
        r.Status |> should equal "0"
        r.Messages |> should equal [ [| 3uy; 2uy; 1uy |] ]
        let get = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/health")
        get.Version <- HttpVersion.Version20
        get.VersionPolicy <- HttpVersionPolicy.RequestVersionExact
        let! health = client.SendAsync(get)
        let! body = health.Content.ReadAsStringAsync()
        body |> should equal "ok"
    })

[<Fact>]
let ``server streaming writes every message then OK`` () =
    withServer routes id (fun client baseUrl -> task {
        let! r = call client $"{baseUrl}/test.Echo/Count" [| 3uy |] []
        r.Status |> should equal "0"
        r.Messages |> should equal [ [| 1uy |]; [| 2uy |]; [| 3uy |] ]
    })

[<Fact>]
let ``global middleware runs for gRPC calls`` () =
    let secret = "this-is-a-test-secret-key-at-least-32-chars!!"
    let config = App.middleware (Jwt.defaults secret |> Jwt.validate)
    withServer routes config (fun client baseUrl -> task {
        let! r = call client $"{baseUrl}/test.Echo/Reverse" [| 1uy |] []
        r.Http |> should equal HttpStatusCode.Unauthorized
        r.Status |> should equal ""
    })

[<Fact>]
let ``route middleware before mount runs for gRPC calls`` () =
    let blocked =
        Route.start
        |> Route.middleware (fun _ _ -> task { return Response.forbidden })
        |> Grpc.mount echo
    withServer blocked id (fun client baseUrl -> task {
        let! r = call client $"{baseUrl}/test.Echo/Reverse" [| 1uy |] []
        r.Http |> should equal HttpStatusCode.Forbidden
    })

[<Fact>]
let ``rate limiting applies to gRPC calls`` () =
    let config = App.middleware (RateLimit.fixedWindow 1 (TimeSpan.FromMinutes 1.0) (fun _ -> "grpc-rl"))
    withServer routes config (fun client baseUrl -> task {
        let! first = call client $"{baseUrl}/test.Echo/Reverse" [| 1uy |] []
        first.Status |> should equal "0"
        let! second = call client $"{baseUrl}/test.Echo/Reverse" [| 1uy |] []
        second.Http |> should equal HttpStatusCode.TooManyRequests
    })

[<Fact>]
let ``handlers see request metadata, the Firefly request and can add trailers`` () =
    withServer routes id (fun client baseUrl -> task {
        let! r = call client $"{baseUrl}/test.Echo/WhoAmI" [||] [ "x-user", "ana" ]
        r.Status |> should equal "0"
        utf8 r.Messages.Head |> should equal "ana|/test.Echo/WhoAmI|/test.Echo/WhoAmI"
        r.Trailers.GetValues("x-handled-by") |> Seq.head |> should equal "firefly"
    })

[<Fact>]
let ``RpcException becomes its status and percent-encoded message`` () =
    withServer routes id (fun client baseUrl -> task {
        let! r = call client $"{baseUrl}/test.Echo/Fail" [||] []
        r.Http |> should equal HttpStatusCode.OK
        r.Status |> should equal (string (int StatusCode.NotFound))
        r.Message |> should equal "no such thing %C3%A9"
        r.Messages |> List.isEmpty |> should be True
    })

[<Fact>]
let ``unhandled exceptions become Unknown without leaking the message`` () =
    withServer routes id (fun client baseUrl -> task {
        let! r = call client $"{baseUrl}/test.Echo/Crash" [||] []
        r.Status |> should equal (string (int StatusCode.Unknown))
        r.Message |> should not' (haveSubstring "secret")
    })

[<Fact>]
let ``grpc-timeout is enforced as DeadlineExceeded`` () =
    withServer routes id (fun client baseUrl -> task {
        let sw = Diagnostics.Stopwatch.StartNew()
        let! r = call client $"{baseUrl}/test.Echo/Slow" [||] [ "grpc-timeout", "100m" ]
        r.Status |> should equal (string (int StatusCode.DeadlineExceeded))
        sw.Elapsed |> should be (lessThan (TimeSpan.FromSeconds 5.0))
    })

[<Fact>]
let ``oversized messages are rejected with ResourceExhausted`` () =
    withServer routes id (fun client baseUrl -> task {
        let msg = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/test.Echo/Reverse")
        msg.Version <- HttpVersion.Version20
        msg.VersionPolicy <- HttpVersionPolicy.RequestVersionExact
        let header = Array.zeroCreate<byte> 5
        BinaryPrimitives.WriteInt32BigEndian(Span(header, 1, 4), 64 * 1024 * 1024)
        msg.Content <- new ByteArrayContent(header)
        msg.Content.Headers.ContentType <- Headers.MediaTypeHeaderValue("application/grpc")
        let! resp = client.SendAsync(msg)
        let! _ = resp.Content.ReadAsByteArrayAsync()
        resp.TrailingHeaders.GetValues("grpc-status") |> Seq.head
        |> should equal (string (int StatusCode.ResourceExhausted))
    })

[<Fact>]
let ``non-POSTs and unknown methods fall through to the router`` () =
    withServer routes id (fun client baseUrl -> task {
        let get = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/test.Echo/Reverse")
        get.Version <- HttpVersion.Version20
        get.VersionPolicy <- HttpVersionPolicy.RequestVersionExact
        let! wrongMethod = client.SendAsync(get)
        wrongMethod.StatusCode |> should equal HttpStatusCode.NotFound
        let! unknown = call client $"{baseUrl}/test.Echo/Nope" [||] []
        unknown.Http |> should equal HttpStatusCode.NotFound
    })

[<Fact>]
let ``HTTP/1.1 calls are refused with 426`` () = task {
    let client = TestClient.create routes |> TestClient.withHeader "Content-Type" "application/grpc"
    let! r = client |> TestClient.post "/test.Echo/Reverse" ""
    r.Status |> should equal 426
}

[<Fact>]
let ``mount inside a prefixed group is rejected with a clear error`` () =
    let ex = Assert.Throws<ArgumentException>(fun () ->
        Route.start |> Route.group "/api" (Grpc.mount echo) |> ignore)
    ex.Message |> should haveSubstring "Route.group"

[<Fact>]
let ``App.configure hooks compose instead of replacing each other`` () = task {
    let mutable calls = []
    let config =
        App.defaults
        |> App.configure (fun _ -> calls <- calls @ [ "first" ])
        |> App.configure (fun _ -> calls <- calls @ [ "second" ])
    let! (_, stop) = App.runTest Route.start config CancellationToken.None
    calls |> should equal [ "first"; "second" ]
    do! stop()
}

// --- Interop with the official .NET gRPC client (Grpc.Net.Client) ---

let private blobMarshaller =
    Marshallers.Create(Func<Blob, byte[]>(fun b -> b.Data), Func<byte[], Blob>(fun d -> Blob(Data = d)))

let private unaryMethod name =
    Method<Blob, Blob>(MethodType.Unary, "test.Echo", name, blobMarshaller, blobMarshaller)

let private withChannel (routes: RouteTable) (config: FireConfig -> FireConfig) (f: CallInvoker -> Task) = task {
    let! (port, stop) = App.runTest routes (App.defaults |> App.protocols Protocol.Http2 |> config) CancellationToken.None
    use channel = Grpc.Net.Client.GrpcChannel.ForAddress($"http://127.0.0.1:{port}")
    try do! f (channel.CreateCallInvoker())
    finally stop().Wait()
}

[<Fact>]
let ``official client: unary call, metadata and trailers`` () =
    withChannel routes id (fun invoker -> task {
        let headers = Metadata()
        headers.Add("x-user", "ana")
        let call = invoker.AsyncUnaryCall(unaryMethod "WhoAmI", null, CallOptions(headers), Blob())
        let! reply = call.ResponseAsync
        utf8 reply.Data |> should equal "ana|/test.Echo/WhoAmI|/test.Echo/WhoAmI"
        call.GetStatus().StatusCode |> should equal StatusCode.OK
        call.GetTrailers().GetValue("x-handled-by") |> should equal "firefly"
    })

[<Fact>]
let ``official client: RpcException round-trips status and message`` () =
    withChannel routes id (fun invoker -> task {
        let call = invoker.AsyncUnaryCall(unaryMethod "Fail", null, CallOptions(), Blob())
        let! ex = Assert.ThrowsAsync<RpcException>(fun () -> call.ResponseAsync :> Task)
        ex.StatusCode |> should equal StatusCode.NotFound
        ex.Status.Detail |> should equal "no such thing é"
    })

[<Fact>]
let ``official client: middleware rejection maps to Unauthenticated`` () =
    let secret = "this-is-a-test-secret-key-at-least-32-chars!!"
    withChannel routes (App.middleware (Jwt.defaults secret |> Jwt.validate)) (fun invoker -> task {
        let call = invoker.AsyncUnaryCall(unaryMethod "Reverse", null, CallOptions(), Blob(Data = [| 1uy |]))
        let! ex = Assert.ThrowsAsync<RpcException>(fun () -> call.ResponseAsync :> Task)
        ex.StatusCode |> should equal StatusCode.Unauthenticated
    })

[<Fact>]
let ``official client: deadline is enforced`` () =
    withChannel routes id (fun invoker -> task {
        let options = CallOptions(deadline = Nullable(DateTime.UtcNow.AddMilliseconds 200.0))
        let call = invoker.AsyncUnaryCall(unaryMethod "Slow", null, options, Blob())
        let! ex = Assert.ThrowsAsync<RpcException>(fun () -> call.ResponseAsync :> Task)
        ex.StatusCode |> should equal StatusCode.DeadlineExceeded
    })

[<Fact>]
let ``official client: server streaming`` () =
    withChannel routes id (fun invoker -> task {
        let m = Method<Blob, Blob>(MethodType.ServerStreaming, "test.Echo", "Count", blobMarshaller, blobMarshaller)
        use call = invoker.AsyncServerStreamingCall(m, null, CallOptions(), Blob(Data = [| 3uy |]))
        let received = Collections.Generic.List<byte>()
        let mutable more = true
        while more do
            let! next = call.ResponseStream.MoveNext(CancellationToken.None)
            more <- next
            if next then received.Add(call.ResponseStream.Current.Data.[0])
        List.ofSeq received |> should equal [ 1uy; 2uy; 3uy ]
    })
