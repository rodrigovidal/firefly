# Firefly.Jwt

JWT bearer-token validation (JWS and JWE) for [Firefly](https://github.com/rodrigovidal/firefly).

```bash
dotnet add package Firefly.Jwt
```

```fsharp
open Firefly

Route.start
|> Route.group "/api" (fun api ->
    api
    |> Route.middleware (Jwt.defaults "secret-key-32-chars-minimum!!" |> Jwt.validate)
    |> Route.get "/me" (fun req -> task { return Response.json (Jwt.claims req) }))
```
