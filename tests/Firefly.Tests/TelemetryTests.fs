module Firefly.Tests.TelemetryTests

open Xunit
open FsUnit.Xunit
open Firefly
open Microsoft.Extensions.DependencyInjection
open OpenTelemetry.Trace
open OpenTelemetry.Metrics

[<Fact>]
let ``Telemetry source and meter names are Firefly`` () =
    Telemetry.sourceName |> should equal "Firefly"
    Telemetry.meterName |> should equal "Firefly"

[<Fact>]
let ``Otlp.exporter returns a raw service registration`` () =
    match Otlp.exporter "svc" with
    | RawConfigure _ -> ()
    | other -> failwithf "expected RawConfigure, got %A" other

[<Fact>]
let ``Otlp.exporter registers tracer and meter providers`` () =
    let services = ServiceCollection()
    match Otlp.exporter "test-service" with
    | RawConfigure configure -> configure services
    | _ -> failwith "expected RawConfigure"
    use provider = services.BuildServiceProvider()
    provider.GetService<TracerProvider>() |> should not' (be Null)
    provider.GetService<MeterProvider>() |> should not' (be Null)
