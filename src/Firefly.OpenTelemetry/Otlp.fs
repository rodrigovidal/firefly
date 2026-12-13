namespace Firefly

open Microsoft.Extensions.DependencyInjection
open OpenTelemetry
open OpenTelemetry.Metrics
open OpenTelemetry.Resources
open OpenTelemetry.Trace

[<RequireQualifiedAccess>]
module Otlp =

    /// Registers OpenTelemetry tracing + metrics for Firefly's ActivitySource and
    /// Meter, exporting over OTLP. Endpoint, headers, and protocol are read from the
    /// standard OTEL_EXPORTER_OTLP_* environment variables (default endpoint
    /// http://localhost:4317). Pair with Telemetry.middleware (in core) to emit
    /// per-request data.
    ///
    ///   App.defaults
    ///   |> App.services [ Otlp.exporter "my-service" ]
    ///   |> App.middleware Telemetry.middleware
    let exporter (serviceName: string) : ServiceRegistration =
        Service.raw (fun services ->
            services.AddOpenTelemetry()
                .ConfigureResource(fun r -> r.AddService(serviceName) |> ignore)
                .WithTracing(fun t -> t.AddSource(Telemetry.sourceName).AddOtlpExporter() |> ignore)
                .WithMetrics(fun m -> m.AddMeter(Telemetry.meterName).AddOtlpExporter() |> ignore)
            |> ignore)
