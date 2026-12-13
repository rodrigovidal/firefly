namespace Firefly

open System
open System.Buffers.Binary
open System.Threading.Tasks
open Grpc.Core
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Http

type GrpcMethod =
    | GrpcUnary of name: string * handler: (obj -> ServerCallContext -> Task<obj>) * requestType: Type * responseType: Type
    | GrpcServerStream of name: string * handler: (obj -> obj -> ServerCallContext -> Task) * requestType: Type * responseType: Type

type GrpcServiceConfig = {
    ServiceName: string
    Methods: GrpcMethod list
}

[<RequireQualifiedAccess>]
module GrpcRuntime =

    let buildMarshaller (t: Type) : Marshaller<obj> =
        let toBytes (msg: obj) : byte[] =
            let m = t.GetMethod("ToByteArray")
            m.Invoke(msg, [||]) :?> byte[]
        let fromBytes (bytes: byte[]) : obj =
            let msg = Activator.CreateInstance(t)
            let mergeFrom = t.GetMethod("MergeFrom", [| typeof<byte[]> |])
            mergeFrom.Invoke(msg, [| box bytes |]) |> ignore
            msg
        Marshallers.Create(Func<obj, byte[]>(toBytes), Func<byte[], obj>(fromBytes))

    let build (config: GrpcServiceConfig) : ServerServiceDefinition =
        let mutable builder = ServerServiceDefinition.CreateBuilder()
        for m in config.Methods do
            match m with
            | GrpcUnary(name, handler, reqType, respType) ->
                let method = Method<obj, obj>(MethodType.Unary, config.ServiceName, name, buildMarshaller reqType, buildMarshaller respType)
                builder <- builder.AddMethod(method, UnaryServerMethod<obj, obj>(fun req ctx -> handler req ctx))
            | GrpcServerStream(name, handler, reqType, respType) ->
                let method = Method<obj, obj>(MethodType.ServerStreaming, config.ServiceName, name, buildMarshaller reqType, buildMarshaller respType)
                builder <- builder.AddMethod(method, ServerStreamingServerMethod<obj, obj>(fun req writer ctx -> handler req (box writer) ctx))
        builder.Build()

    let private readGrpcMessage (ctx: HttpContext) (deserialize: byte[] -> obj) = task {
        let body = ctx.Request.Body
        let header = Array.zeroCreate<byte> 5
        do! body.ReadExactlyAsync(header, 0, 5)
        let length = BinaryPrimitives.ReadInt32BigEndian(ReadOnlySpan(header, 1, 4))
        let payload = Array.zeroCreate<byte> length
        do! body.ReadExactlyAsync(payload, 0, length)
        return deserialize payload
    }

    let private writeGrpcMessage (ctx: HttpContext) (serialize: obj -> byte[]) (msg: obj) = task {
        let payload = serialize msg
        let header = Array.zeroCreate<byte> 5
        header.[0] <- 0uy
        BinaryPrimitives.WriteInt32BigEndian(Span(header, 1, 4), payload.Length)
        do! ctx.Response.Body.WriteAsync(header)
        do! ctx.Response.Body.WriteAsync(payload)
    }

    /// One RequestDelegate per gRPC method, keyed by its `/package.Service/Method` path.
    let handlers (config: GrpcServiceConfig) : (string * RequestDelegate) list =
        [ for m in config.Methods do
            match m with
            | GrpcUnary(name, handler, reqType, _respType) ->
                let path = $"/{config.ServiceName}/{name}"
                let toBytes (msg: obj) : byte[] =
                    let meth = msg.GetType().GetMethod("ToByteArray")
                    meth.Invoke(msg, [||]) :?> byte[]
                let fromBytes (bytes: byte[]) : obj =
                    let msg = Activator.CreateInstance(reqType)
                    let mergeFrom = reqType.GetMethod("MergeFrom", [| typeof<byte[]> |])
                    mergeFrom.Invoke(msg, [| box bytes |]) |> ignore
                    msg
                path, RequestDelegate(fun ctx -> task {
                    ctx.Response.ContentType <- "application/grpc"
                    ctx.Response.AppendTrailer("grpc-status", "0")
                    let! reqMsg = readGrpcMessage ctx fromBytes
                    let callContext = Unchecked.defaultof<ServerCallContext>
                    let! respMsg = handler reqMsg callContext
                    do! writeGrpcMessage ctx toBytes respMsg
                })
            | GrpcServerStream(name, handler, reqType, _respType) ->
                let path = $"/{config.ServiceName}/{name}"
                let toBytes (msg: obj) : byte[] =
                    let meth = msg.GetType().GetMethod("ToByteArray")
                    meth.Invoke(msg, [||]) :?> byte[]
                let fromBytes (bytes: byte[]) : obj =
                    let msg = Activator.CreateInstance(reqType)
                    let mergeFrom = reqType.GetMethod("MergeFrom", [| typeof<byte[]> |])
                    mergeFrom.Invoke(msg, [| box bytes |]) |> ignore
                    msg
                path, RequestDelegate(fun ctx -> task {
                    ctx.Response.ContentType <- "application/grpc"
                    ctx.Response.AppendTrailer("grpc-status", "0")
                    let! reqMsg = readGrpcMessage ctx fromBytes
                    let callContext = Unchecked.defaultof<ServerCallContext>
                    let streamWriter = { new IServerStreamWriter<obj> with
                        member _.WriteAsync(msg) =
                            writeGrpcMessage ctx toBytes msg
                        member _.WriteOptions
                            with get() = Unchecked.defaultof<WriteOptions>
                            and set(_) = ()
                    }
                    do! handler reqMsg (box streamWriter) callContext
                }) ]

    /// Branches POSTs to a known method path off to its handler; everything else
    /// continues to Firefly's router. Exact path match, no endpoint routing needed.
    let mount (app: IApplicationBuilder) (config: GrpcServiceConfig) =
        let table = Collections.Generic.Dictionary<string, RequestDelegate>(StringComparer.Ordinal)
        for (path, handler) in handlers config do
            table.[path] <- handler
        let isGrpcCall (ctx: HttpContext) =
            HttpMethods.IsPost ctx.Request.Method && table.ContainsKey(ctx.Request.Path.Value)
        app.MapWhen(Func<HttpContext, bool>(isGrpcCall), fun branch ->
            branch.Run(RequestDelegate(fun ctx -> table.[ctx.Request.Path.Value].Invoke(ctx)))) |> ignore

type GrpcServiceBuilder(serviceName: string) =
    member _.Yield(_) = { ServiceName = serviceName; Methods = [] }

    [<CustomOperation("unary")>]
    member _.Unary(state: GrpcServiceConfig, name: string, handler: 'TReq -> ServerCallContext -> Task<'TResp>) : GrpcServiceConfig =
        let wrapped = fun (req: obj) (ctx: ServerCallContext) -> task {
            let! result = handler (req :?> 'TReq) ctx
            return box result
        }
        { state with Methods = GrpcUnary(name, wrapped, typeof<'TReq>, typeof<'TResp>) :: state.Methods }

    [<CustomOperation("serverStream")>]
    member _.ServerStream(state: GrpcServiceConfig, name: string, handler: 'TReq -> IServerStreamWriter<'TResp> -> ServerCallContext -> Task) : GrpcServiceConfig =
        let wrapped = fun (req: obj) (writer: obj) (ctx: ServerCallContext) ->
            handler (req :?> 'TReq) (writer :?> IServerStreamWriter<'TResp>) ctx
        { state with Methods = GrpcServerStream(name, wrapped, typeof<'TReq>, typeof<'TResp>) :: state.Methods }

    member _.Run(state) = state

[<AutoOpen>]
module GrpcCE =
    let grpcService (serviceName: string) = GrpcServiceBuilder(serviceName)

[<RequireQualifiedAccess>]
module Grpc =
    /// Serve a gRPC service alongside your HTTP routes:
    ///
    ///   App.defaults |> App.https (Tls.pem "cert.pem" "key.pem") |> Grpc.service greeter
    ///
    /// gRPC needs HTTP/2: serve HTTPS, or use `App.protocols Protocol.Http2` for plaintext.
    ///
    /// Security: calls are answered before Firefly's router, so Firefly middleware
    /// (Jwt, RateLimit, Cors, ...) does NOT run for them, and the ServerCallContext
    /// handlers receive is not populated. Don't expose services that need per-caller
    /// authorization to untrusted networks; protect them at the transport level.
    let service (svc: GrpcServiceConfig) (config: FireConfig) : FireConfig =
        config |> App.configure (fun app -> GrpcRuntime.mount app svc)
