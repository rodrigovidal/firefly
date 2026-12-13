---
title: "gRPC"
description: "Serve gRPC endpoints alongside HTTP."
group: "Features"
order: 3
---

# gRPC

The opt-in `Firefly.Grpc` package adds a gRPC server with a computation expression for defining services. It isn't part of the core package, so apps that don't use gRPC don't carry its dependencies.

```bash
dotnet add package Firefly.Grpc
```

## Setup

Add Protobuf references to your `.fsproj`:

```xml
<ItemGroup>
    <PackageReference Include="Google.Protobuf" Version="3.*" />
    <PackageReference Include="Grpc.Core.Api" Version="2.*" />
    <PackageReference Include="Grpc.Tools" Version="2.*" PrivateAssets="All" />
</ItemGroup>

<ItemGroup>
    <Protobuf Include="Protos/*.proto" GrpcServices="Server" />
</ItemGroup>
```

Define your service in a `.proto` file:

```protobuf
syntax = "proto3";

package greeter;

service Greeter {
    rpc SayHello (HelloRequest) returns (HelloReply);
    rpc StreamGreetings (HelloRequest) returns (stream HelloReply);
}

message HelloRequest {
    string name = 1;
}

message HelloReply {
    string message = 1;
}
```

## Defining a gRPC Service

Use the `grpcService` computation expression:

```fsharp
open Firefly
open Grpc.Core
open Greeter  // generated from .proto

let greeterService =
    grpcService "greeter.Greeter" {
        unary "SayHello" (fun (req: HelloRequest) (ctx: ServerCallContext) -> task {
            let reply = HelloReply()
            reply.Message <- $"Hello, {req.Name}!"
            return reply
        })

        serverStream "StreamGreetings" (fun (req: HelloRequest) (writer: IServerStreamWriter<HelloReply>) (ctx: ServerCallContext) -> task {
            for i in 1..5 do
                let reply = HelloReply()
                reply.Message <- $"Hello #{i}, {req.Name}!"
                do! writer.WriteAsync(reply)
                do! System.Threading.Tasks.Task.Delay(500)
        })
    }
```

## Registering the Service

Register gRPC services with `Grpc.service`:

```fsharp
let config =
    App.defaults
    |> App.port 5000
    |> Grpc.service greeterService

App.run routes config CancellationToken.None
```

gRPC runs over HTTP/2. On a plain-HTTP listener there's no TLS handshake to negotiate the HTTP version, so Kestrel's default (HTTP/1.1 + HTTP/2) ends up serving HTTP/1.1 only and gRPC calls fail. Either serve HTTPS, where both versions are negotiated so REST routes keep working:

```fsharp
App.defaults
|> App.https (Tls.pem "cert.pem" "key.pem")
|> Grpc.service greeterService
```

or, for internal plaintext traffic, accept HTTP/2 only (h2c). That listener then refuses HTTP/1.1:

```fsharp
App.defaults
|> App.protocols Protocol.Http2
|> Grpc.service greeterService
```

Multiple gRPC services can be registered:

```fsharp
App.defaults
|> Grpc.service greeterService
|> Grpc.service orderService
|> Grpc.service userService
```

## Security: what does and doesn't apply to gRPC calls

gRPC calls are answered before Firefly's router, so **Firefly middleware doesn't run for them**: not `Jwt.validate`, `RateLimit`, `Cors`, `Problem`, `Log` or anything added with `App.middleware` or `Route.middleware`. The `ServerCallContext` passed to handlers is currently not populated either, so a handler can't read request headers or metadata to authenticate the caller.

What does apply:

- `App.https` and `App.httpRedirect`: the redirect runs first in the pipeline, so plain-HTTP gRPC calls are redirected too.
- Anything you add with `App.configure` *before* `Grpc.service`, since hooks run in order.

Until gRPC calls go through the middleware chain, don't expose a gRPC service that needs per-caller authorization to untrusted networks. Put it on an internal network, or protect it at the transport level (mutual TLS, or a gateway that authenticates).

## Method Types

| CE Operation | gRPC Type | Signature |
|-------------|-----------|-----------|
| `unary` | Unary | `'TReq -> ServerCallContext -> Task<'TResp>` |
| `serverStream` | Server streaming | `'TReq -> IServerStreamWriter<'TResp> -> ServerCallContext -> Task` |

The service name in `grpcService "package.ServiceName"` must match the fully-qualified service name from the `.proto` file.

## How It Works

Firefly maps gRPC methods to HTTP/2 POST handlers following the gRPC-over-HTTP/2 protocol. For `greeter.Greeter/SayHello`, a POST route is created at `/greeter.Greeter/SayHello` that handles the length-prefixed Protobuf wire format. The framework uses `MergeFrom`/`ToByteArray` on the generated message types for serialization.

