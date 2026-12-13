namespace Firefly

open System
open System.Threading.Tasks
open Microsoft.AspNetCore.Builder
open Microsoft.Extensions.DependencyInjection

type Handler = Request -> Task<Response>
type Middleware = Handler -> Handler

type Pipeline = {
    Name: string
    Middlewares: Middleware list
}

[<RequireQualifiedAccess>]
module Pipeline =
    let create (name: string) : Pipeline =
        { Name = name; Middlewares = [] }

    let plug (mw: Middleware) (pipeline: Pipeline) : Pipeline =
        { pipeline with Middlewares = pipeline.Middlewares @ [ mw ] }

    let empty : Pipeline =
        { Name = "empty"; Middlewares = [] }

type ServiceRegistration =
    | Singleton of serviceType: Type * implType: Type
    | SingletonFactory of serviceType: Type * factory: (IServiceProvider -> obj)
    | SingletonInstance of serviceType: Type * instance: obj
    | Transient of serviceType: Type * implType: Type
    | TransientFactory of serviceType: Type * factory: (IServiceProvider -> obj)
    | Scoped of serviceType: Type * implType: Type
    | ScopedFactory of serviceType: Type * factory: (IServiceProvider -> obj)
    | RawConfigure of configure: (IServiceCollection -> unit)

[<RequireQualifiedAccess>]
module Service =
    /// Singleton registered by type. The container constructs 'TImpl by
    /// reflection (ActivatorUtilities). For NativeAOT/trim, prefer singletonFactory.
    let singleton<'TService, 'TImpl> =
        Singleton(typeof<'TService>, typeof<'TImpl>)

    /// Singleton built by an explicit factory — reflection-free, AOT/trim-safe.
    let singletonFactory (factory: IServiceProvider -> 'T) =
        SingletonFactory(typeof<'T>, fun sp -> box (factory sp))

    /// Register a pre-built instance — reflection-free, AOT/trim-safe.
    let instance (value: 'T) =
        SingletonInstance(typeof<'T>, box value)

    /// Transient registered by type. The container constructs 'TImpl by
    /// reflection (ActivatorUtilities). For NativeAOT/trim, prefer transientFactory.
    let transient<'TService, 'TImpl> =
        Transient(typeof<'TService>, typeof<'TImpl>)

    /// Transient built by an explicit factory — reflection-free, AOT/trim-safe.
    let transientFactory (factory: IServiceProvider -> 'T) =
        TransientFactory(typeof<'T>, fun sp -> box (factory sp))

    /// Scoped registered by type. The container constructs 'TImpl by
    /// reflection (ActivatorUtilities). For NativeAOT/trim, prefer scopedFactory.
    let scoped<'TService, 'TImpl> =
        Scoped(typeof<'TService>, typeof<'TImpl>)

    /// Scoped built by an explicit factory — reflection-free, AOT/trim-safe.
    let scopedFactory (factory: IServiceProvider -> 'T) =
        ScopedFactory(typeof<'T>, fun sp -> box (factory sp))

    let raw (fn: IServiceCollection -> unit) =
        RawConfigure fn

/// HTTP versions a listener accepts. Without TLS, HTTP/2 needs `Http2` alone
/// (prior knowledge / h2c): browsers can't negotiate it, but gRPC clients can.
[<RequireQualifiedAccess>]
type Protocol =
    | Http1
    | Http2
    | Http1AndHttp2
    /// HTTP/3 needs TLS and QUIC support on the host (msquic); Kestrel falls back
    /// to HTTP/1.1 + HTTP/2 where QUIC isn't available.
    | Http1AndHttp2AndHttp3

/// Where the HTTPS certificate comes from.
type TlsCertificate =
    /// The ASP.NET Core development certificate (`dotnet dev-certs https --trust`).
    | DevCertificate
    | PfxFile of path: string * password: string
    | PemFiles of certPath: string * keyPath: string
    | Certificate of System.Security.Cryptography.X509Certificates.X509Certificate2

type FireConfig = {
    Port: int
    Host: string
    /// When set, the main listener serves HTTPS.
    Tls: TlsCertificate option
    /// None = Kestrel's default (HTTP/1.1 + HTTP/2, the latter over TLS only).
    Protocols: Protocol option
    /// Extra plain-HTTP port that redirects to HTTPS (needs Tls).
    HttpRedirectPort: int option
    OnError: (exn -> Request -> Task<Response>) option
    NotFound: (Request -> Task<Response>) option
    Middlewares: Middleware list
    ShutdownTimeout: TimeSpan option
    Services: ServiceRegistration list
    /// ASP.NET pipeline hooks, run in order before Firefly's router. This is how
    /// opt-in packages (Firefly.Grpc, Evlog, ...) plug in without core knowing them.
    Configure: (IApplicationBuilder -> unit) list
}
