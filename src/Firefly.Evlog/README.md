# Firefly.Evlog

[Evlog](https://www.nuget.org/packages/Evlog) request logging for [Firefly](https://github.com/rodrigovidal/firefly).

```bash
dotnet add package Firefly.Evlog
```

```fsharp
open Firefly
open Evlog

App.defaults
|> App.services [ Service.raw (fun s -> s.AddEvlog(...) |> ignore) ]
|> App.configure (fun app -> app.UseEvlog() |> ignore)

// in a handler
req.Evlog
```
