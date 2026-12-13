---
title: "Deployment"
description: "Ship Firefly apps to production."
group: "Production"
order: 2
---

# Deployment

## Docker

Generate Docker files with the CLI:

```bash
firefly gen docker
```

Or create a `Dockerfile` manually:

```dockerfile
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY . .
RUN dotnet publish src/MyApp/MyApp.fsproj -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
EXPOSE 8080
ENV ASPNETCORE_ENVIRONMENT=Production
ENTRYPOINT ["dotnet", "MyApp.dll"]
```

Build and run:

```bash
docker build -t myapp .
docker run -p 8080:8080 --env-file .env.production myapp
```

## Production Configuration

### Bind to All Interfaces

```fsharp
let config =
    App.defaults
    |> App.host "0.0.0.0"
    |> App.port 8080
```

### HTTPS

Serve TLS directly from Kestrel with a PEM certificate and key (as issued by Let's Encrypt), a PFX file, or a loaded `X509Certificate2`:

```fsharp
App.defaults
|> App.host "0.0.0.0"
|> App.port 443
|> App.https (Tls.pem "/etc/certs/fullchain.pem" "/etc/certs/privkey.pem")
|> App.httpRedirect 80      // plain HTTP on :80 gets a 308 to https://
```

| Source | Use |
|---|---|
| `Tls.pem certPath keyPath` | PEM chain + private key |
| `Tls.pfx path password` | PKCS#12 file (`""` when unprotected) |
| `Tls.certificate cert` | An `X509Certificate2` you loaded yourself (key vault, cert store) |
| `Tls.devCert` | The ASP.NET Core dev certificate (`dotnet dev-certs https --trust`), local only |

The certificate is loaded at startup, so a wrong path fails immediately instead of on the first request. Over HTTPS, HTTP/1.1 and HTTP/2 are negotiated automatically.

To choose the protocols yourself, use `App.protocols`:

```fsharp
App.protocols Protocol.Http1AndHttp2AndHttp3   // HTTP/3 needs TLS and msquic on the host
App.protocols Protocol.Http2                   // HTTP/2 without TLS (h2c), e.g. internal gRPC
```

If a reverse proxy or load balancer terminates TLS in front of the app, you don't need any of this.

### Graceful Shutdown

Configure a shutdown timeout so in-flight requests can complete:

```fsharp
App.defaults
|> App.shutdownTimeout (TimeSpan.FromSeconds 30.0)
```

The server waits up to the specified duration for active requests to finish before forcing shutdown.

### Error Handling

`App.problemDetails` gives every error the same [RFC 9457](https://www.rfc-editor.org/rfc/rfc9457) JSON shape (`application/problem+json`): unmatched routes, empty 401/403/429 responses, and unhandled exceptions, which become a 500 that includes the exception message only in Development.

```fsharp
App.defaults |> App.problemDetails
```

```json
{ "type": "about:blank", "title": "Not Found", "status": 404, "instance": "/nope", "traceId": "4bf92f..." }
```

Return your own problems from handlers with the `Problem` module:

```fsharp
Problem.ofStatus 409
|> Problem.detail "Email already taken"
|> Problem.extend "field" (box "email")
|> Problem.toResponse

// or the short form
Problem.response 409 "Email already taken"
```

Responses that already have a body are left untouched. To handle errors yourself instead, configure a global error handler:

```fsharp
App.defaults
|> App.onError (fun ex req -> task {
    // Log the error (use your logging library)
    printfn $"Error: {ex.Message}"
    return Response.json {| error = "Internal server error" |} |> Response.status 500
})
|> App.notFound (fun req -> task {
    return Response.json {| error = "Not found" |} |> Response.status 404
})
```

### Recommended Middleware Stack

```fsharp
let config =
    App.defaults
    |> App.port 8080
    |> App.host "0.0.0.0"
    |> App.middleware RequestId.middleware
    |> App.middleware CorrelationId.middleware
    |> App.middleware Telemetry.middleware
    |> App.middleware SecureHeaders.middleware
    |> App.middleware Compress.auto
    |> App.onError errorHandler
    |> App.notFound notFoundHandler
    |> App.shutdownTimeout (TimeSpan.FromSeconds 30.0)
```

## Health Checks

Register a health endpoint for container orchestrators and load balancers:

```fsharp
let healthHandler =
    Health.handler [
        Health.ping
        Health.check "database" (fun () -> task {
            do! db.PingAsync()
        })
    ]

Route.start
|> Route.get "/health" healthHandler
|> Route.get "/healthz" healthHandler  // common k8s convention
```

Response when healthy (200):

```json
{
  "status": "healthy",
  "checks": [
    { "name": "ping", "status": "healthy", "duration": "00:00:00.001", "error": null },
    { "name": "database", "status": "healthy", "duration": "00:00:00.015", "error": null }
  ],
  "totalDuration": "00:00:00.016"
}
```

Response when unhealthy (503):

```json
{
  "status": "unhealthy",
  "checks": [
    { "name": "ping", "status": "healthy", "duration": "00:00:00.001", "error": null },
    { "name": "database", "status": "unhealthy", "duration": "00:00:05.000", "error": "Connection refused" }
  ],
  "totalDuration": "00:00:05.001"
}
```

## Environment Variables

Use `Env.load` for typed configuration. Environment variables always override `.env` file values, so you can use `.env` for local development and real env vars in production:

```fsharp
type ProdConfig = {
    DatabaseUrl: string
    Port: int
    JwtSecret: string
    CorsOrigins: string option
}

let config = Env.load<ProdConfig>()
```

Set in your container orchestrator:

```yaml
# docker-compose.yml
services:
  app:
    image: myapp
    environment:
      DATABASE_URL: postgres://db:5432/myapp
      PORT: "8080"
      JWT_SECRET: ${JWT_SECRET}
    ports:
      - "8080:8080"
```

## Observability

### OpenTelemetry

Enable tracing and metrics with one line, using the opt-in `Firefly.OpenTelemetry` package. `Otlp.exporter` registers an OTLP
exporter for Firefly's spans and metrics; the endpoint, headers, and protocol are
read from the standard `OTEL_EXPORTER_OTLP_*` environment variables (default
endpoint `http://localhost:4317`):

```fsharp
App.defaults
|> App.services [ Otlp.exporter "my-service" ]
|> App.middleware Telemetry.middleware
```

Prefer to wire the exporters yourself (for a non-OTLP exporter, sampling, or extra
sources)? `Telemetry.sourceName` and `Telemetry.meterName` give you the names to
register:

```fsharp
App.defaults
|> App.middleware Telemetry.middleware
|> App.services [
    Service.raw (fun services ->
        services.AddOpenTelemetry()
            .WithTracing(fun builder ->
                builder
                    .AddSource(Telemetry.sourceName)
                    .AddOtlpExporter()
                |> ignore
            )
            .WithMetrics(fun builder ->
                builder
                    .AddMeter(Telemetry.meterName)
                    .AddOtlpExporter()
                |> ignore
            )
        |> ignore
    )
]
```

### Request Tracing

Use Request ID and Correlation ID middleware for distributed tracing:

```fsharp
App.defaults
|> App.middleware RequestId.middleware
|> App.middleware CorrelationId.middleware
```

Access in handlers:

```fsharp
let handler (req: Request) = task {
    let requestId = req.RequestId      // string option
    let correlationId = req.CorrelationId  // string option
    return Response.ok
}
```

