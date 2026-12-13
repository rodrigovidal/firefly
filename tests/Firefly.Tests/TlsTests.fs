module Firefly.Tests.TlsTests

open System
open System.IO
open System.Net
open System.Net.Http
open System.Security.Cryptography
open System.Security.Cryptography.X509Certificates
open System.Threading
open Xunit
open FsUnit.Xunit
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Http
open Firefly

/// Self-signed localhost certificate, generated in memory for the test run.
let private selfSigned =
    lazy (
        use rsa = RSA.Create(2048)
        let req = CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
        let san = SubjectAlternativeNameBuilder()
        san.AddDnsName("localhost")
        san.AddIpAddress(IPAddress.Loopback)
        req.CertificateExtensions.Add(san.Build())
        let serverAuth = OidCollection()
        serverAuth.Add(Oid("1.3.6.1.5.5.7.3.1")) |> ignore
        req.CertificateExtensions.Add(X509EnhancedKeyUsageExtension(serverAuth, false))
        use cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1.0), DateTimeOffset.UtcNow.AddDays(1.0))
        let pfx = cert.Export(X509ContentType.Pkcs12, "test")
        let certPem = cert.ExportCertificatePem()
        let keyPem = rsa.ExportPkcs8PrivateKeyPem()
        pfx, certPem, keyPem)

let private loadedCert () =
    let (pfx, _, _) = selfSigned.Value
    X509CertificateLoader.LoadPkcs12(pfx, "test")

let private trustingClient () =
    let handler = new HttpClientHandler()
    handler.ServerCertificateCustomValidationCallback <- fun _ _ _ _ -> true
    new HttpClient(handler)

let private schemeRoute =
    Route.start
    |> Route.get "/scheme" (fun (req: Request) -> task {
        return Response.text (if req.Raw.Request.IsHttps then "https" else "http")
    })

[<Fact>]
let ``App.https serves TLS with a provided certificate`` () = task {
    let config = App.defaults |> App.https (Tls.certificate (loadedCert ()))
    let! (port, stop) = App.runTest schemeRoute config CancellationToken.None
    use client = trustingClient ()
    let! body = client.GetStringAsync($"https://localhost:{port}/scheme")
    body |> should equal "https"
    do! stop()
}

[<Fact>]
let ``HTTPS negotiates HTTP/2 via ALPN by default`` () = task {
    let config = App.defaults |> App.https (Tls.certificate (loadedCert ()))
    let! (port, stop) = App.runTest schemeRoute config CancellationToken.None
    use client = trustingClient ()
    let msg = new HttpRequestMessage(HttpMethod.Get, $"https://localhost:{port}/scheme")
    msg.Version <- HttpVersion.Version20
    msg.VersionPolicy <- HttpVersionPolicy.RequestVersionExact
    let! resp = client.SendAsync(msg)
    resp.Version |> should equal HttpVersion.Version20
    do! stop()
}

[<Fact>]
let ``Tls.pem loads a PEM certificate and key`` () = task {
    let (_, certPem, keyPem) = selfSigned.Value
    let dir = Path.Combine(Path.GetTempPath(), "firefly-tls-" + Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory(dir) |> ignore
    try
        let certPath = Path.Combine(dir, "cert.pem")
        let keyPath = Path.Combine(dir, "key.pem")
        File.WriteAllText(certPath, certPem)
        File.WriteAllText(keyPath, keyPem)
        let config = App.defaults |> App.https (Tls.pem certPath keyPath)
        let! (port, stop) = App.runTest schemeRoute config CancellationToken.None
        use client = trustingClient ()
        let! body = client.GetStringAsync($"https://localhost:{port}/scheme")
        body |> should equal "https"
        do! stop()
    finally
        Directory.Delete(dir, true)
}

[<Fact>]
let ``Tls.pfx loads a password-protected PKCS12 file`` () =
    let (pfx, _, _) = selfSigned.Value
    let path = Path.Combine(Path.GetTempPath(), $"firefly-{Guid.NewGuid():N}.pfx")
    File.WriteAllBytes(path, pfx)
    try
        let cert = Tls.load (Tls.pfx path "test")
        cert.IsSome |> should be True
        cert.Value.HasPrivateKey |> should be True
    finally
        File.Delete(path)

[<Fact>]
let ``missing certificate file fails at startup with the path`` () =
    let ex = Assert.Throws<FileNotFoundException>(fun () -> Tls.load (Tls.pfx "nope/missing.pfx" "") |> ignore)
    ex.Message |> should haveSubstring "missing.pfx"

[<Fact>]
let ``Protocol.Http2 serves HTTP/2 over plain HTTP (h2c) for gRPC`` () = task {
    let config = App.defaults |> App.protocols Protocol.Http2
    let! (port, stop) = App.runTest schemeRoute config CancellationToken.None
    use client = new HttpClient()
    let msg = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/scheme")
    msg.Version <- HttpVersion.Version20
    msg.VersionPolicy <- HttpVersionPolicy.RequestVersionExact
    let! resp = client.SendAsync(msg)
    resp.Version |> should equal HttpVersion.Version20
    do! stop()
}

[<Fact>]
let ``redirectToHttps sends plain HTTP to the HTTPS port with 308`` () = task {
    let config = App.defaults |> App.middleware (Tls.redirectToHttps 8443)
    let client =
        TestClient.createWith schemeRoute config
        |> TestClient.withHeader "Host" "example.com:8080"
    let! r = client |> TestClient.get "/scheme?x=1"
    r.Status |> should equal 308
    r.Headers |> List.find (fun (k, _) -> k = "Location") |> snd
    |> should equal "https://example.com:8443/scheme?x=1"
}

[<Fact>]
let ``redirectToHttps omits the default port`` () = task {
    let config = App.defaults |> App.middleware (Tls.redirectToHttps 443)
    let client = TestClient.createWith schemeRoute config |> TestClient.withHeader "Host" "example.com"
    let! r = client |> TestClient.get "/a"
    r.Headers |> List.find (fun (k, _) -> k = "Location") |> snd |> should equal "https://example.com/a"
}

[<Fact>]
let ``httpRedirect without https is rejected`` () =
    let config = App.defaults |> App.httpRedirect 8080
    Assert.ThrowsAsync<InvalidOperationException>(fun () ->
        App.runTest schemeRoute config CancellationToken.None :> Threading.Tasks.Task)

let private freePort () =
    let l = new Sockets.TcpListener(IPAddress.Loopback, 0)
    l.Start()
    let p = (l.LocalEndpoint :?> IPEndPoint).Port
    l.Stop()
    p

[<Fact>]
let ``httpRedirect covers App.configure hooks such as gRPC, not just Firefly routes`` () = task {
    let httpsPort = freePort ()
    let httpPort = freePort ()
    // A hook that answers every request itself, the way Firefly.Grpc's branch does.
    let catchAll (app: Microsoft.AspNetCore.Builder.IApplicationBuilder) =
        app.Run(Microsoft.AspNetCore.Http.RequestDelegate(fun ctx ->
            Microsoft.AspNetCore.Http.HttpResponseWritingExtensions.WriteAsync(ctx.Response, "served by hook")))
    let config =
        App.defaults
        |> App.port httpsPort
        |> App.https (Tls.certificate (loadedCert ()))
        |> App.httpRedirect httpPort
        |> App.configure catchAll
    use cts = new CancellationTokenSource()
    let server = App.run schemeRoute config cts.Token
    try
        use handler = new HttpClientHandler(AllowAutoRedirect = false)
        handler.ServerCertificateCustomValidationCallback <- fun _ _ _ _ -> true
        use client = new HttpClient(handler)
        let rec waitUp attempts = task {
            try
                let! r = client.GetAsync($"http://localhost:{httpPort}/greet.Greeter/SayHello")
                return r
            with _ when attempts > 0 ->
                do! Threading.Tasks.Task.Delay(50)
                return! waitUp (attempts - 1)
        }
        let! plain = waitUp 100
        plain.StatusCode |> should equal HttpStatusCode.PermanentRedirect
        plain.Headers.Location.ToString() |> should equal $"https://localhost:{httpsPort}/greet.Greeter/SayHello"
        let! secure = client.GetStringAsync($"https://localhost:{httpsPort}/anything")
        secure |> should equal "served by hook"
    finally
        cts.Cancel()
        try server.Wait(TimeSpan.FromSeconds 10.0) |> ignore with _ -> ()
}
