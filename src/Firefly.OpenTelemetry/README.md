# Firefly.OpenTelemetry

One-line OTLP export of [Firefly](https://github.com/rodrigovidal/firefly) traces and metrics.

```bash
dotnet add package Firefly.OpenTelemetry
```

```fsharp
open Firefly

App.defaults
|> App.services [ Otlp.exporter "my-service" ]
|> App.middleware Telemetry.middleware
```

The endpoint and headers come from the standard `OTEL_EXPORTER_OTLP_*` environment variables. `Telemetry.middleware` is in the core package and has no dependencies; you only need this package to export over OTLP.
