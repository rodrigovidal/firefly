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

gRPC methods are ordinary Firefly routes. Add them to your route table with `Grpc.mount`:

```fsharp
let routes =
    Route.start
    |> Route.get "/health" (fun _ -> task { return Response.text "ok" })
    |> Grpc.mount greeterService

App.run routes config CancellationToken.None
```

Each method becomes a `POST /package.Service/Method` route. gRPC paths are absolute, so mount at the root of the route table: `Grpc.mount` inside a prefixed `Route.group` fails at startup with a clear error.

Multiple services can be mounted:

```fsharp
Route.start
|> Grpc.mount greeterService
|> Grpc.mount orderService
```

gRPC runs over HTTP/2. On a plain-HTTP listener there's no TLS handshake to negotiate the HTTP version, so Kestrel's default (HTTP/1.1 + HTTP/2) ends up serving HTTP/1.1 only and gRPC calls fail. Either serve HTTPS, where both versions are negotiated so REST routes keep working:

```fsharp
App.defaults |> App.https (Tls.pem "cert.pem" "key.pem")
```

or, for internal plaintext traffic, accept HTTP/2 only (h2c). That listener then refuses HTTP/1.1:

```fsharp
App.defaults |> App.protocols Protocol.Http2
```

A call made over HTTP/1.1 is refused with `426 Upgrade Required`.

## Middleware and authentication

Because gRPC methods are routes, everything that applies to your HTTP routes applies to them: global middleware (`App.middleware`), and any `Route.middleware` added before `Grpc.mount`:

```fsharp
Route.start
|> Route.middleware (Jwt.defaults secret |> Jwt.validate)
|> Route.middleware (RateLimit.tokenBucket 100 10 (TimeSpan.FromSeconds 1.0) RateLimit.byIp)
|> Grpc.mount orderService
```

When a middleware rejects a call, the client receives its HTTP status, which gRPC clients translate: 401 becomes `Unauthenticated`, 403 `PermissionDenied`, 429 `Unavailable`, 404 `Unimplemented`.

Skip browser-only middleware such as `Csrf` for gRPC routes: gRPC clients don't send CSRF tokens. Keep it on a separate route group.

## The call context

Handlers receive a real `ServerCallContext`:

| Member | What it holds |
|---|---|
| `RequestHeaders` | Request metadata (`-bin` keys decoded to bytes) |
| `Deadline`, `CancellationToken` | From the client's `grpc-timeout`; cancelled on deadline or client disconnect |
| `ResponseTrailers` | Extra trailers to send with the status |
| `Status` | Set it to end a unary call with a non-OK status without throwing |
| `Method`, `Host`, `Peer` | Call details |
| `WriteResponseHeadersAsync` | Send response headers before the first message |

`Grpc.request ctx` returns the Firefly `Request` behind the call, so you can use the same helpers as in HTTP handlers:

```fsharp
unary "GetOrder" (fun (req: GetOrderRequest) (ctx: ServerCallContext) -> task {
    let claims = Jwt.claims (Grpc.request ctx)
    // ...
})
```

## Errors

- Throw `RpcException(Status(StatusCode.NotFound, "..."))` to return a specific status and message.
- Any other exception becomes `Unknown` with a generic message; the exception text is never sent to the client.
- Exceeding the deadline returns `DeadlineExceeded`; messages over 4 MB return `ResourceExhausted`.

## Method Types

| CE Operation | gRPC Type | Signature |
|-------------|-----------|-----------|
| `unary` | Unary | `'TReq -> ServerCallContext -> Task<'TResp>` |
| `serverStream` | Server streaming | `'TReq -> IServerStreamWriter<'TResp> -> ServerCallContext -> Task` |

The service name in `grpcService "package.ServiceName"` must match the fully-qualified service name from the `.proto` file.

## How It Works

Firefly maps gRPC methods to HTTP/2 POST routes following the gRPC-over-HTTP/2 protocol. For `greeter.Greeter/SayHello`, a POST route is created at `/greeter.Greeter/SayHello` that handles the length-prefixed Protobuf wire format. The framework uses `MergeFrom`/`ToByteArray` on the generated message types for serialization.

