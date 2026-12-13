module Firefly.Tests.GrpcTests

open System
open System.Buffers.Binary
open System.Net
open System.Net.Http
open System.Threading
open Xunit
open FsUnit.Xunit
open Firefly

/// Minimal stand-in for a protoc-generated message: Firefly.Grpc only needs
/// ToByteArray / MergeFrom(byte[]), so raw bytes are enough to test the wiring.
type Blob() =
    member val Data : byte[] = [||] with get, set
    member this.ToByteArray() = this.Data
    member this.MergeFrom(bytes: byte[]) = this.Data <- bytes

let private echo = grpcService "test.Echo" {
    unary "Reverse" (fun (req: Blob) _ -> task { return Blob(Data = Array.rev req.Data) })
}

let private frame (payload: byte[]) =
    let buf = Array.zeroCreate<byte> (5 + payload.Length)
    BinaryPrimitives.WriteInt32BigEndian(Span(buf, 1, 4), payload.Length)
    payload.CopyTo(buf, 5)
    buf

let private send (client: HttpClient) (msg: HttpRequestMessage) =
    msg.Version <- HttpVersion.Version20
    msg.VersionPolicy <- HttpVersionPolicy.RequestVersionExact
    client.SendAsync(msg)

[<Fact>]
let ``Grpc.service serves unary calls next to HTTP routes, without endpoint routing`` () = task {
    let routes = Route.start |> Route.get "/health" (fun _ -> task { return Response.text "ok" })
    let config = App.defaults |> App.protocols Protocol.Http2 |> Grpc.service echo
    let! (port, stop) = App.runTest routes config CancellationToken.None
    use client = new HttpClient()
    let call = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/test.Echo/Reverse")
    call.Content <- new ByteArrayContent(frame [| 1uy; 2uy; 3uy |])
    call.Content.Headers.ContentType <- Headers.MediaTypeHeaderValue("application/grpc")
    let! resp = send client call
    let! body = resp.Content.ReadAsByteArrayAsync()
    resp.Content.Headers.ContentType.MediaType |> should equal "application/grpc"
    body.[5..] |> should equal [| 3uy; 2uy; 1uy |]
    let! health = send client (new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/health"))
    let! text = health.Content.ReadAsStringAsync()
    text |> should equal "ok"
    do! stop()
}

[<Fact>]
let ``unknown gRPC paths and non-POSTs fall through to Firefly's router`` () = task {
    let config = App.defaults |> App.protocols Protocol.Http2 |> Grpc.service echo
    let! (port, stop) = App.runTest Route.start config CancellationToken.None
    use client = new HttpClient()
    let! wrongMethod = send client (new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/test.Echo/Reverse"))
    wrongMethod.StatusCode |> should equal HttpStatusCode.NotFound
    let! unknown = send client (new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/test.Echo/Nope"))
    unknown.StatusCode |> should equal HttpStatusCode.NotFound
    do! stop()
}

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
