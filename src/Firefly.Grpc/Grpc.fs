namespace Firefly

open System
open System.Buffers.Binary
open System.Collections.Generic
open System.Text
open System.Threading
open System.Threading.Tasks
open Grpc.Core
open Microsoft.AspNetCore.Http

type GrpcMethod =
    | GrpcUnary of name: string * handler: (obj -> ServerCallContext -> Task<obj>) * requestType: Type * responseType: Type
    | GrpcServerStream of name: string * handler: (obj -> obj -> ServerCallContext -> Task) * requestType: Type * responseType: Type

type GrpcServiceConfig = {
    ServiceName: string
    Methods: GrpcMethod list
}

/// gRPC-over-HTTP/2 wire details: framing, metadata, timeouts, status trailers.
[<RequireQualifiedAccess>]
module internal GrpcWire =

    /// Largest request message accepted (same default as grpc-dotnet).
    let maxReceiveMessageSize = 4 * 1024 * 1024

    /// Transport headers that aren't call metadata.
    let private reserved =
        HashSet<string>(
            [ "content-type"; "te"; "host"; "connection"; "content-length"
              "grpc-timeout"; "grpc-encoding"; "grpc-accept-encoding"; "grpc-message-type" ],
            StringComparer.OrdinalIgnoreCase)

    let private fromBase64 (value: string) =
        // gRPC sends binary metadata base64 without padding.
        let padded = match value.Length % 4 with 2 -> value + "==" | 3 -> value + "=" | _ -> value
        Convert.FromBase64String(padded)

    let metadataOf (headers: IHeaderDictionary) : Metadata =
        let md = Metadata()
        for kvp in headers do
            let key = kvp.Key.ToLowerInvariant()
            if not (key.StartsWith(":")) && not (reserved.Contains key) then
                for value in kvp.Value do
                    if key.EndsWith(Metadata.BinaryHeaderSuffix) then md.Add(key, fromBase64 value)
                    else md.Add(key, value)
        md

    let headerValue (entry: Metadata.Entry) =
        if entry.IsBinary then Convert.ToBase64String(entry.ValueBytes) else entry.Value

    /// `grpc-timeout`: up to 8 digits and a unit (H, M, S, m, u, n).
    let parseTimeout (value: string) : TimeSpan option =
        if String.IsNullOrEmpty value || value.Length < 2 || value.Length > 9 then None
        else
            match Int64.TryParse(value.AsSpan(0, value.Length - 1), Globalization.NumberStyles.None, Globalization.CultureInfo.InvariantCulture) with
            | false, _ -> None
            | true, amount ->
                match value.[value.Length - 1] with
                | 'H' -> Some (TimeSpan.FromHours(float amount))
                | 'M' -> Some (TimeSpan.FromMinutes(float amount))
                | 'S' -> Some (TimeSpan.FromSeconds(float amount))
                | 'm' -> Some (TimeSpan.FromMilliseconds(float amount))
                | 'u' -> Some (TimeSpan.FromTicks(amount * 10L))
                | 'n' -> Some (TimeSpan.FromTicks(amount / 100L))
                | _ -> None

    /// `grpc-message` is percent-encoded UTF-8 (everything outside printable ASCII, and '%').
    let encodeMessage (message: string) =
        let sb = StringBuilder()
        for b in Encoding.UTF8.GetBytes(message) do
            if b >= 0x20uy && b <= 0x7Euy && b <> byte '%' then sb.Append(char b) |> ignore
            else sb.Append('%').Append(b.ToString("X2")) |> ignore
        sb.ToString()

    let readMessage (ctx: HttpContext) (deserialize: byte[] -> obj) (ct: CancellationToken) = task {
        let body = ctx.Request.Body
        let header = Array.zeroCreate<byte> 5
        try
            do! body.ReadExactlyAsync(header, 0, 5, ct)
        with :? IO.EndOfStreamException ->
            raise (RpcException(Status(StatusCode.Internal, "Incomplete message.")))
        if header.[0] <> 0uy then
            raise (RpcException(Status(StatusCode.Unimplemented, "Compressed messages are not supported.")))
        let length = BinaryPrimitives.ReadInt32BigEndian(ReadOnlySpan(header, 1, 4))
        if length < 0 || length > maxReceiveMessageSize then
            raise (RpcException(Status(StatusCode.ResourceExhausted, $"Received message larger than max ({maxReceiveMessageSize} bytes).")))
        let payload = Array.zeroCreate<byte> length
        try
            do! body.ReadExactlyAsync(payload, 0, length, ct)
        with :? IO.EndOfStreamException ->
            raise (RpcException(Status(StatusCode.Internal, "Incomplete message.")))
        return deserialize payload
    }

    let writeMessage (ctx: HttpContext) (serialize: obj -> byte[]) (msg: obj) (ct: CancellationToken) = task {
        let payload = serialize msg
        let header = Array.zeroCreate<byte> 5
        BinaryPrimitives.WriteInt32BigEndian(Span(header, 1, 4), payload.Length)
        do! ctx.Response.Body.WriteAsync(header, ct)
        do! ctx.Response.Body.WriteAsync(payload, ct)
        do! ctx.Response.Body.FlushAsync(ct)
    }

/// The ServerCallContext Firefly hands to gRPC handlers: request metadata,
/// deadline, cancellation, response headers/trailers, and the Firefly Request
/// (for Jwt.claims, DI, etc.) via `Grpc.request`.
type FireflyServerCallContext internal (req: Request, methodName: string, deadline: DateTime, cancellation: CancellationToken) =
    inherit ServerCallContext()
    let http = req.Raw
    let requestHeaders = lazy (GrpcWire.metadataOf http.Request.Headers)
    let trailers = Metadata()
    let mutable status = Status.DefaultSuccess
    let mutable writeOptions : WriteOptions = null

    /// The Firefly request this call arrived on.
    member _.Request = req

    override _.MethodCore = methodName
    override _.HostCore = http.Request.Host.Value
    override _.PeerCore =
        match http.Connection.RemoteIpAddress with
        | null -> "unknown"
        | ip when ip.AddressFamily = Net.Sockets.AddressFamily.InterNetworkV6 -> $"ipv6:[{ip}]:{http.Connection.RemotePort}"
        | ip -> $"ipv4:{ip}:{http.Connection.RemotePort}"
    override _.DeadlineCore = deadline
    override _.RequestHeadersCore = requestHeaders.Value
    override _.CancellationTokenCore = cancellation
    override _.ResponseTrailersCore = trailers
    override _.StatusCore with get () = status and set v = status <- v
    override _.WriteOptionsCore with get () = writeOptions and set v = writeOptions <- v
    override _.AuthContextCore = AuthContext(null, Dictionary<string, List<AuthProperty>>())
    override _.CreatePropagationTokenCore(_) =
        raise (NotSupportedException("Context propagation is not supported by Firefly.Grpc."))
    override _.WriteResponseHeadersAsyncCore(headers) =
        if http.Response.HasStarted then
            invalidOp "Response headers can only be written once, before the first message."
        for entry in headers do
            http.Response.Headers.Append(entry.Key, GrpcWire.headerValue entry)
        http.Response.StartAsync(cancellation)

[<RequireQualifiedAccess>]
module GrpcRuntime =

    let buildMarshaller (t: Type) : Marshaller<obj> =
        let toBytes (msg: obj) : byte[] =
            let m = msg.GetType().GetMethod("ToByteArray")
            m.Invoke(msg, [||]) :?> byte[]
        let fromBytes (bytes: byte[]) : obj =
            let msg = Activator.CreateInstance(t)
            let mergeFrom = t.GetMethod("MergeFrom", [| typeof<byte[]> |])
            mergeFrom.Invoke(msg, [| box bytes |]) |> ignore
            msg
        Marshallers.Create(Func<obj, byte[]>(toBytes), Func<byte[], obj>(fromBytes))

    let private isGrpcContentType (ct: string) =
        not (isNull ct) && ct.StartsWith("application/grpc", StringComparison.OrdinalIgnoreCase)

    /// Runs one call and always finishes with grpc-status / grpc-message trailers.
    /// Handler exceptions never leak their message to the client.
    let private runCall (req: Request) (methodName: string) (body: FireflyServerCallContext -> Task) (ctx: HttpContext) : Task<unit> = task {
        let timeout = GrpcWire.parseTimeout (ctx.Request.Headers.["grpc-timeout"].ToString())
        let deadline =
            match timeout with
            | Some t -> DateTime.UtcNow + t
            | None -> DateTime.MaxValue
        use cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted)
        timeout |> Option.iter (fun t -> cts.CancelAfter(t))
        let call = FireflyServerCallContext(req, methodName, deadline, cts.Token)
        let mutable status = Status.DefaultSuccess
        try
            do! body call
            status <- call.Status
        with
        | :? RpcException as ex ->
            status <- ex.Status
            for entry in ex.Trailers do call.ResponseTrailers.Add(entry)
        | :? OperationCanceledException when ctx.RequestAborted.IsCancellationRequested ->
            status <- Status(StatusCode.Cancelled, "Call canceled by the client.")
        | :? OperationCanceledException when cts.IsCancellationRequested ->
            status <- Status(StatusCode.DeadlineExceeded, "Deadline Exceeded")
        | _ ->
            status <- Status(StatusCode.Unknown, "Exception was thrown by handler.")
        if not ctx.RequestAborted.IsCancellationRequested then
            ctx.Response.AppendTrailer("grpc-status", string (int status.StatusCode))
            if not (String.IsNullOrEmpty status.Detail) then
                ctx.Response.AppendTrailer("grpc-message", GrpcWire.encodeMessage status.Detail)
            for entry in call.ResponseTrailers do
                ctx.Response.AppendTrailer(entry.Key, GrpcWire.headerValue entry)
    }

    /// Wraps a call as an ordinary Firefly handler, so global and route
    /// middleware (auth, rate limiting, logging, ...) run before it. A middleware
    /// rejection reaches the client as its HTTP status, which gRPC clients map
    /// (401 -> Unauthenticated, 403 -> PermissionDenied, 429 -> Unavailable, ...).
    let private asHandler (methodName: string) (body: HttpContext -> FireflyServerCallContext -> Task) : Handler =
        fun req ->
            let http = req.Raw
            if not (HttpProtocol.IsHttp2 http.Request.Protocol || HttpProtocol.IsHttp3 http.Request.Protocol) then
                Task.FromResult(
                    { Status = 426; Headers = [ "Upgrade", "h2"; "Connection", "Upgrade" ]; Body = ResponseBody.Empty })
            elif not (isGrpcContentType http.Request.ContentType) then
                Task.FromResult({ Status = 415; Headers = []; Body = ResponseBody.Empty })
            else
                Response.streamCallback (fun ctx -> runCall req methodName (body ctx) ctx)
                |> Response.header "Content-Type" "application/grpc"
                |> Task.FromResult

    /// One Firefly handler per gRPC method, keyed by its `/package.Service/Method` path.
    let handlers (config: GrpcServiceConfig) : (string * Handler) list =
        [ for m in config.Methods do
            match m with
            | GrpcUnary(name, handler, reqType, respType) ->
                let path = $"/{config.ServiceName}/{name}"
                let reqM = buildMarshaller reqType
                let respM = buildMarshaller respType
                path, asHandler path (fun ctx call -> task {
                    let! request = GrpcWire.readMessage ctx reqM.Deserializer.Invoke call.CancellationToken
                    let! response = handler request (call :> ServerCallContext)
                    if call.Status.StatusCode = StatusCode.OK then
                        do! GrpcWire.writeMessage ctx respM.Serializer.Invoke response call.CancellationToken
                })
            | GrpcServerStream(name, handler, reqType, respType) ->
                let path = $"/{config.ServiceName}/{name}"
                let reqM = buildMarshaller reqType
                let respM = buildMarshaller respType
                path, asHandler path (fun ctx call -> task {
                    let! request = GrpcWire.readMessage ctx reqM.Deserializer.Invoke call.CancellationToken
                    let writer =
                        { new IServerStreamWriter<obj> with
                            member _.WriteAsync(msg) =
                                GrpcWire.writeMessage ctx respM.Serializer.Invoke msg call.CancellationToken :> Task
                            member _.WriteOptions
                                with get () = call.WriteOptions
                                and set v = call.WriteOptions <- v }
                    do! handler request (box writer) (call :> ServerCallContext)
                }) ]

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
    /// Add a gRPC service's methods to the route table, next to your HTTP routes.
    /// They are ordinary Firefly routes, so global middleware and any
    /// `Route.middleware` before this call (Jwt.validate, RateLimit, ...) apply:
    ///
    ///   Route.start
    ///   |> Route.middleware (Jwt.defaults key |> Jwt.validate)
    ///   |> Grpc.mount greeter
    ///
    /// gRPC paths are absolute (`/package.Service/Method`), so mount at the root,
    /// not inside a prefixed `Route.group`. gRPC needs HTTP/2: serve HTTPS, or
    /// use `App.protocols Protocol.Http2` for plaintext.
    let mount (service: GrpcServiceConfig) (routes: RouteTable) : RouteTable =
        if routes.Prefix <> "" then
            invalidArg (nameof routes)
                $"Grpc.mount can't be used inside Route.group \"{routes.Prefix}\": gRPC clients call /{service.ServiceName}/<Method> at the root. Use Route.middleware at the root instead."
        GrpcRuntime.handlers service |> List.fold (fun table (path, handler) -> Route.method' "POST" path handler table) routes

    /// The Firefly Request behind a gRPC call: use it for `Jwt.claims`, DI
    /// (`req.Raw.RequestServices`), cookies, the request ID, ...
    let request (context: ServerCallContext) : Request =
        match context with
        | :? FireflyServerCallContext as c -> c.Request
        | _ -> invalidArg (nameof context) "Not a Firefly gRPC call context."
