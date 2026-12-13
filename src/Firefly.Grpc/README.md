# Firefly.Grpc

gRPC services for [Firefly](https://github.com/rodrigovidal/firefly), served on the same port as your HTTP routes.

```bash
dotnet add package Firefly.Grpc
```

```fsharp
open Firefly

let greeter = grpcService "greet.Greeter" {
    unary "SayHello" (fun (req: HelloRequest) _ -> task {
        return HelloReply(Message = $"Hello, {req.Name}!")
    })
}

let routes =
    Route.start
    |> Route.middleware (Jwt.defaults secret |> Jwt.validate)   // applies to gRPC calls too
    |> Grpc.mount greeter

App.defaults
|> App.https (Tls.pem "cert.pem" "key.pem")   // or App.protocols Protocol.Http2 for plaintext
|> App.run routes
```

gRPC methods are ordinary Firefly routes, so global middleware and any `Route.middleware` before `Grpc.mount` (auth, rate limiting, logging) apply to them. Handlers get a real `ServerCallContext` (metadata, deadline, cancellation, trailers), and `Grpc.request ctx` returns the Firefly `Request` behind the call.

gRPC needs HTTP/2. Over HTTPS it's negotiated automatically; over plain HTTP use `App.protocols Protocol.Http2`.
