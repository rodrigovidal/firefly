namespace Firefly

open System.IO
open System.Security.Cryptography.X509Certificates

[<RequireQualifiedAccess>]
module Tls =

    /// The ASP.NET Core development certificate. Create and trust it once with
    /// `dotnet dev-certs https --trust`. For local development only.
    let devCert : TlsCertificate = DevCertificate

    /// A PKCS#12 (.pfx / .p12) file. Pass "" when it has no password.
    let pfx (path: string) (password: string) : TlsCertificate = PfxFile(path, password)

    /// PEM certificate (chain) + private key, as issued by Let's Encrypt and most CAs.
    let pem (certPath: string) (keyPath: string) : TlsCertificate = PemFiles(certPath, keyPath)

    /// An already-loaded certificate (key vault, cert store, tests).
    let certificate (cert: X509Certificate2) : TlsCertificate = Certificate cert

    let private requireFile (kind: string) (path: string) =
        if not (File.Exists path) then
            raise (FileNotFoundException($"TLS {kind} file not found: {Path.GetFullPath path}", path))

    /// Loads the certificate. None means "use Kestrel's development certificate".
    /// Fails at startup (not on the first request) when a file is missing or invalid.
    let load (source: TlsCertificate) : X509Certificate2 option =
        match source with
        | DevCertificate -> None
        | Certificate cert -> Some cert
        | PfxFile (path, password) ->
            requireFile "certificate" path
            let password = if System.String.IsNullOrEmpty password then null else password
            Some (X509CertificateLoader.LoadPkcs12FromFile(path, password))
        | PemFiles (certPath, keyPath) ->
            requireFile "certificate" certPath
            requireFile "key" keyPath
            use pemCert = X509Certificate2.CreateFromPemFile(certPath, keyPath)
            // A PEM-loaded key is ephemeral; SslStream on Windows can't use those,
            // so round-trip through PKCS#12 to get a persisted key on every OS.
            Some (X509CertificateLoader.LoadPkcs12(pemCert.Export(X509ContentType.Pkcs12), null))

    /// The same URL over HTTPS on `httpsPort` (default port omitted).
    let httpsUrl (r: Microsoft.AspNetCore.Http.HttpRequest) (httpsPort: int) =
        let port = if httpsPort = 443 then "" else $":{httpsPort}"
        $"https://{r.Host.Host}{port}{r.PathBase}{r.Path}{r.QueryString}"

    /// Middleware: plain-HTTP requests get a 308 to the same URL over HTTPS on
    /// `httpsPort` (308 keeps the method and body, unlike 301/302).
    /// `App.httpRedirect` doesn't use this: it redirects at the very start of the
    /// ASP.NET pipeline so App.configure hooks (gRPC, ...) are covered too.
    let redirectToHttps (httpsPort: int) : Middleware =
        fun next req ->
            let r = req.Raw.Request
            if r.IsHttps then next req
            else
                System.Threading.Tasks.Task.FromResult(
                    { Status = 308; Headers = [ "Location", httpsUrl r httpsPort ]; Body = Empty })
