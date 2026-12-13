open System
open Firefly
open TodoApi

let (routes, config) = App.create ()

// HTTPS when a certificate is provided (e.g. TLS_CERT=fullchain.pem TLS_KEY=privkey.pem),
// with plain HTTP on 3080 redirecting to it. Plain HTTP on 3000 otherwise.
let tls =
    match Environment.GetEnvironmentVariable "TLS_CERT", Environment.GetEnvironmentVariable "TLS_KEY" with
    | null, _ | _, null -> None
    | cert, key -> Some (Tls.pem cert key)

let config' =
    let baseConfig = config |> App.port 3000 |> App.middleware Log.toConsole
    match tls with
    | Some cert -> baseConfig |> App.https cert |> App.httpRedirect 3080
    | None -> baseConfig

let scheme = if tls.IsSome then "https" else "http"
printfn $"Todo API running on {scheme}://localhost:3000"
printfn "  GET    /api/todos       - List todos"
printfn "  GET    /api/todos/:id   - Get todo"
printfn "  POST   /api/todos       - Create todo (auth required)"
printfn "  PUT    /api/todos/:id   - Update todo (auth required)"
printfn "  DELETE /api/todos/:id   - Delete todo (auth required)"
printfn "  POST   /auth/token      - Get JWT token"
printfn "  GET    /openapi.json    - OpenAPI spec"

App.run routes config' Threading.CancellationToken.None
|> fun t -> t.Wait()
