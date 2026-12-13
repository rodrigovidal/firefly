module GrpcGreeter.App

open System.Threading.Tasks
open Grpc.Core
open Greet
open Firefly

let greeter = grpcService "greet.Greeter" {
    unary "SayHello" (fun (req: HelloRequest) (_ctx: ServerCallContext) -> task {
        return HelloReply(Message = $"Hello, {req.Name}!")
    })
    serverStream "SayHelloStream" (fun (req: HelloRequest) (writer: IServerStreamWriter<HelloReply>) (_ctx: ServerCallContext) -> task {
        for i in 1..5 do
            do! writer.WriteAsync(HelloReply(Message = $"Hello #{i}, {req.Name}!"))
            do! Task.Delay(200)
    })
}

let routes =
    Route.start
    |> Route.get "/health" (fun _ -> task { return Response.text "ok" })
    |> Grpc.mount greeter

let create () =
    let config =
        App.defaults
        |> App.port 5000
        // gRPC needs HTTP/2. Without TLS, accept HTTP/2 only (h2c); for HTTPS use
        // App.https (Tls.pem "cert.pem" "key.pem") instead and both versions work.
        |> App.protocols Protocol.Http2
    (routes, config)
