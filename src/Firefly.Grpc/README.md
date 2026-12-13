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

App.defaults
|> App.https (Tls.pem "cert.pem" "key.pem")   // or App.protocols Protocol.Http2 for plaintext
|> Grpc.service greeter
```

**Security:** gRPC calls run before Firefly's router, so Firefly middleware (`Jwt.validate`, `RateLimit`, `Cors`, ...) doesn't apply to them, and handlers can't yet read request metadata. Don't expose services that need per-caller authorization to untrusted networks; protect them at the transport level (mutual TLS, an authenticating gateway). `App.https` / `App.httpRedirect` do apply.

gRPC needs HTTP/2. Over HTTPS it's negotiated automatically; over plain HTTP use `App.protocols Protocol.Http2`.
