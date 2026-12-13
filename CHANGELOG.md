# Changelog

All notable changes to Firefly. The packages in `src/` share one version.

## 0.1.0-alpha.4

Everything since `0.1.0-alpha.2`, the last version on nuget.org. (`v0.1.0-alpha.3` was tagged, but its publish run failed and nothing was released.)

### Breaking

- **Renamed Fire to Firefly.** The F# namespace is `Firefly`, the NuGet package is `Firefly.Server`, and the CLI command is `firefly` (shipped as the `Firefly.Cli` dotnet tool). Telemetry source and meter names are now `Firefly`.
- **Slimmer core.** `Firefly.Server` now depends only on FSharp.Core and Flame. Features with third-party dependencies moved to opt-in packages:

  | Was in core | Now |
  |---|---|
  | `App.grpc svc` | `Firefly.Grpc`: `Route.start \|> Grpc.mount svc` |
  | `Jwt` | `Firefly.Jwt` (same API) |
  | `Telemetry.otlp "svc"` | `Firefly.OpenTelemetry`: `Otlp.exporter "svc"` (`Telemetry.middleware` stays in core) |
  | `req.Evlog` | `Firefly.Evlog` (same API) |

- **Error bodies.** `Schema.validated` and `Upload.maxSize` return `application/problem+json`. Validation errors keep their `errors` array; the upload limit's `error` field is gone (the message is in `detail`).
- **`App.configure` composes.** Each call adds a hook instead of replacing the previous one.
- **`RateLimit.fixedWindow`** windows are aligned to the clock instead of starting at each key's first request.
- **React view engine removed** (hydration and client-side navigation). The server-side view DSL stays.

### Added

- **HTTPS and HTTP/2:** `App.https` with `Tls.pem`, `Tls.pfx`, `Tls.certificate` or `Tls.devCert`; `App.httpRedirect` (308 to HTTPS, applied before every other handler); `App.protocols` for HTTP/2 without TLS (h2c) or HTTP/3.
- **Problem Details (RFC 9457):** `Problem` module (`ofStatus`, `detail`, `extend`, `toResponse`, `response`, `validation`) and `App.problemDetails`, which gives unknown routes, empty-bodied 4xx/5xx and unhandled exceptions one JSON shape.
- **Rate limiting:** `RateLimit.slidingWindow`, `RateLimit.tokenBucket`, the `IRateLimiter` interface with `RateLimit.limit`, and `RateLimiter.replicated` to share counts across instances over `IPubSub`. Responses carry `RateLimit-Limit`, `RateLimit-Remaining` and `RateLimit-Reset`; stale keys are pruned.
- **Range requests** for `Static.serve`, `Response.file` and seekable streams: `206 Partial Content`, `416`, `If-Range`, `Accept-Ranges`, `Content-Length`, `Last-Modified`.
- **gRPC through middleware:** gRPC methods are Firefly routes, so global and route middleware (auth, rate limiting, logging) apply. Handlers get a real `ServerCallContext` (metadata, deadline, cancellation, trailers), and `Grpc.request ctx` returns the Firefly `Request`. Errors map to proper gRPC statuses.
- **Real-time:** typed `WsHub` with rooms and broadcast; `IPubSub` backplane with cluster-wide broadcast; `Presence` tracking.
- **Distributed sessions** over `IDistributedCache` (`Session.distributed`), with no Redis dependency in core.
- **Live metrics dashboard:** `App.dashboard "/dashboard"`.
- **Dev loop:** `.env.{environment}` profiles, Vite port auto-detection (`App.vite`), generators re-run by `firefly dev`.
- `Response.badRequest`, `Response.forbidden`.

### Changed

- Hosting uses `WebApplication.CreateSlimBuilder` and no ASP.NET endpoint routing. A hello-world publish went from 5.8 MB / 20 DLLs to 3.8 MB / 4 DLLs.
- `firefly new` generates an API-first app that builds and passes its tests without an npm build, with `App.problemDetails` on.
- Text responses are written straight to the response pipe.
- Flame upgraded to `0.1.0-alpha.12`.

### Fixed

- gRPC calls reported `OK` before the handler ran, so failures looked like successes; statuses are now sent after the handler finishes.
- The publish workflow now packs every package, including `Firefly.Cli`, which was never published before.
