namespace Firefly

open System
open System.Collections.Generic
open System.Net
open System.Threading
open System.Threading.Tasks
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Hosting
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.Hosting.Server
open Microsoft.AspNetCore.Hosting.Server.Features
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting

[<RequireQualifiedAccess>]
module App =

    let defaults = {
        Port = 3000
        Host = "localhost"
        Tls = None
        Protocols = None
        HttpRedirectPort = None
        OnError = None
        NotFound = None
        Middlewares = []
        ShutdownTimeout = None
        Services = []
        Configure = []
    }

    let port p config = { config with Port = p }
    let host h config = { config with Host = h }
    let onError handler config = { config with OnError = Some handler }
    let notFound handler config = { config with NotFound = Some handler }
    let middleware mw (config: FireConfig) = { config with Middlewares = config.Middlewares @ [mw] }
    let shutdownTimeout ts config = { config with ShutdownTimeout = Some ts }
    let services (registrations: ServiceRegistration list) config = { config with Services = config.Services @ registrations }
    /// Add an ASP.NET pipeline hook (e.g. `app.UseEvlog()`). Hooks compose: each
    /// call appends, and they run in order before Firefly's router.
    let configure (fn: IApplicationBuilder -> unit) config = { config with Configure = config.Configure @ [ fn ] }

    /// Serve HTTPS on the main port: `App.https (Tls.pem "cert.pem" "key.pem")`.
    /// HTTP/1.1 and HTTP/2 are negotiated via ALPN, so gRPC works out of the box.
    let https (certificate: TlsCertificate) config = { config with Tls = Some certificate }

    /// Choose the HTTP versions the listener accepts. Over plain HTTP, use
    /// `Protocol.Http2` to serve gRPC (h2c); it then refuses HTTP/1.1.
    let protocols (protocol: Protocol) config = { config with Protocols = Some protocol }

    /// Uniform RFC 9457 error bodies: empty-bodied error responses (unmatched
    /// routes, 401/403/429, ...) become `application/problem+json`, and unhandled
    /// exceptions a 500 problem, unless an `App.onError` handler is already set.
    /// Runs outermost, so it also covers errors from other global middleware.
    let problemDetails (config: FireConfig) =
        { config with
            Middlewares = Problem.middleware :: config.Middlewares
            OnError = config.OnError |> Option.orElse (Some Problem.onError) }

    /// Also listen for plain HTTP on `port` and redirect it (308) to HTTPS.
    /// Requires `App.https`.
    let httpRedirect (port: int) config = { config with HttpRedirectPort = Some port }

    /// Wire the Vite dev proxy with an auto-detected port, but only when running
    /// in Development (ASPNETCORE_ENVIRONMENT/DOTNET_ENVIRONMENT). A no-op in
    /// production so the same pipeline is safe to ship.
    let vite config =
        if Vite.isDevelopment () then middleware (Vite.devAuto ()) config
        else config

    /// Serve a live metrics dashboard at `mount` (page) and `mount/stream` (SSE):
    /// request rate, latency percentiles, error rate, in-flight, and system stats.
    /// Add it early so it measures the full pipeline; protect the route in production.
    let dashboard (mount: string) config =
        middleware (Dashboard.middleware mount) config

    let private buildTrie (routes: RouteTable) : TrieNode =
        let mutable trie = Trie.empty
        for entry in routes.Routes |> List.rev do
            trie <- Trie.add entry.Method entry.Pattern entry.Middlewares entry.Handler trie
        trie

    let private handleRequest (trie: TrieNode) (config: FireConfig) (ctx: HttpContext) = task {
        let baseHandler : Handler = fun _req -> Internal.dispatchRequest trie config ctx

        let composed = List.foldBack (fun (mw: Middleware) (h: Handler) -> mw h) config.Middlewares baseHandler

        let req = Request(ctx, Internal.emptyParams)
        try
            let! response = composed req
            do! Internal.writeResponse ctx response
        with ex ->
            match config.OnError with
            | Some errorHandler ->
                try
                    let errorReq =
                        match ctx.Items.TryGetValue("fire.current.request") with
                        | true, r -> r :?> Request
                        | false, _ -> req
                    let! response = errorHandler ex errorReq
                    do! Internal.writeResponse ctx response
                with _ ->
                    ctx.Response.StatusCode <- 500
            | None ->
                ctx.Response.StatusCode <- 500
    }

    let private resolveHost (host: string) =
        if host = "localhost" then IPAddress.Loopback
        else IPAddress.Parse(host)

    let private toKestrel (protocol: Protocol) =
        match protocol with
        | Protocol.Http1 -> Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols.Http1
        | Protocol.Http2 -> Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols.Http2
        | Protocol.Http1AndHttp2 -> Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols.Http1AndHttp2
        | Protocol.Http1AndHttp2AndHttp3 -> Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols.Http1AndHttp2AndHttp3

    /// Binds the main listener (HTTPS when configured) and, if asked, the plain-HTTP
    /// redirect listener. Shared by `run` and `runTest`; the certificate is loaded
    /// once here so a bad path fails at startup.
    let private configureListeners (config: FireConfig) (address: IPAddress) (port: int) (redirectPort: int option) (builder: WebApplicationBuilder) =
        if config.HttpRedirectPort.IsSome && config.Tls.IsNone then
            invalidOp "App.httpRedirect requires App.https: there is no HTTPS listener to redirect to."
        let certificate = config.Tls |> Option.map Tls.load
        // The slim builder ships Kestrel without HTTPS/QUIC; opt in only when used.
        if config.Tls.IsSome then
            builder.WebHost.UseKestrelHttpsConfiguration() |> ignore
        if config.Protocols = Some Protocol.Http1AndHttp2AndHttp3 then
            builder.WebHost.UseQuic() |> ignore
        builder.WebHost.ConfigureKestrel(fun opts ->
            opts.Listen(address, port, fun listen ->
                config.Protocols |> Option.iter (fun p -> listen.Protocols <- toKestrel p)
                match certificate with
                | Some (Some cert) -> listen.UseHttps(cert) |> ignore
                | Some None -> listen.UseHttps() |> ignore
                | None -> ())
            redirectPort |> Option.iter (fun p -> opts.Listen(address, p))
        ) |> ignore


    let private applyConfig (builder: WebApplicationBuilder) (config: FireConfig) =
        match config.ShutdownTimeout with
        | Some ts ->
            builder.Services.Configure<HostOptions>(fun (opts: HostOptions) ->
                opts.ShutdownTimeout <- ts
            ) |> ignore
        | None -> ()
        for reg in config.Services do
            match reg with
            | Singleton (svc, impl) -> builder.Services.AddSingleton(svc, impl) |> ignore
            | SingletonFactory (svc, factory) -> builder.Services.AddSingleton(svc, factory) |> ignore
            | SingletonInstance (svc, inst) -> builder.Services.AddSingleton(svc, inst) |> ignore
            | Transient (svc, impl) -> builder.Services.AddTransient(svc, impl) |> ignore
            | TransientFactory (svc, factory) -> builder.Services.AddTransient(svc, factory) |> ignore
            | Scoped (svc, impl) -> builder.Services.AddScoped(svc, impl) |> ignore
            | ScopedFactory (svc, factory) -> builder.Services.AddScoped(svc, factory) |> ignore
            | RawConfigure configure -> configure builder.Services

    let private isDevelopment () =
        let env = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT")
        String.Equals(env, "Development", StringComparison.OrdinalIgnoreCase)
        || String.Equals(env, "dev", StringComparison.OrdinalIgnoreCase)

    /// Builds the app on the slim host: Kestrel, configuration, console logging
    /// and DI, without the defaults Firefly doesn't use (IIS, static web assets,
    /// hosting startup, endpoint routing).
    let private build (routes: RouteTable) (config: FireConfig) (address: IPAddress) (port: int) (redirectPort: int option) (devMode: bool) =
        let trie = buildTrie routes
        let builder = WebApplication.CreateSlimBuilder()
        configureListeners config address port redirectPort builder
        applyConfig builder config
        let app = builder.Build()
        let pipeline = app :> IApplicationBuilder
        // First in the pipeline: nothing (hooks, gRPC, live reload, Firefly's
        // router) may answer a plain-HTTP request when a redirect listener is bound.
        if redirectPort.IsSome then
            pipeline.Use(Func<HttpContext, RequestDelegate, Task>(fun ctx next ->
                if ctx.Request.IsHttps then next.Invoke(ctx)
                else
                    ctx.Response.StatusCode <- 308
                    ctx.Response.Headers.Location <- Tls.httpsUrl ctx.Request port
                    Task.CompletedTask)) |> ignore
        pipeline.UseWebSockets() |> ignore
        if devMode then
            pipeline.Map(PathString "/__fire/livereload", fun branch ->
                branch.Run(RequestDelegate(LiveReload.endpoint))) |> ignore
        for hook in config.Configure do
            hook pipeline
        pipeline.Run(RequestDelegate(fun ctx -> handleRequest trie config ctx))
        app

    /// Starts the server. Pass CancellationToken to stop.
    /// In Development mode, automatically enables live reload (SSE + script injection).
    let run (routes: RouteTable) (config: FireConfig) (ct: CancellationToken) : Task =
        let devMode = isDevelopment ()
        let config =
            if devMode then config |> middleware LiveReload.middleware
            else config
        let app = build routes config (resolveHost config.Host) config.Port config.HttpRedirectPort devMode
        (app :> IHost).RunAsync(ct)

    /// Test helper: starts on port 0, returns (actualPort, stopTask).
    /// The caller should cancel the CancellationTokenSource when done, then await the stop task.
    let runTest (routes: RouteTable) (config: FireConfig) (ct: CancellationToken) : Task<int * (unit -> Task)> = task {
        let app = build routes config IPAddress.Loopback 0 None false
        do! app.StartAsync(ct)
        let server = app.Services.GetRequiredService<IServer>()
        let serverAddresses = server.Features.Get<IServerAddressesFeature>()
        let address = serverAddresses.Addresses |> Seq.head
        let uri = System.Uri(address)
        return (uri.Port, fun () -> app.StopAsync(CancellationToken.None))
    }
