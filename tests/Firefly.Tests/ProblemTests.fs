module Firefly.Tests.ProblemTests

open System
open System.Text.Json
open Xunit
open FsUnit.Xunit
open Firefly

let private header (name: string) (r: TestResponse) =
    r.Headers
    |> List.tryFind (fun (k, _) -> String.Equals(k, name, StringComparison.OrdinalIgnoreCase))
    |> Option.map snd

let private json (r: TestResponse) = JsonDocument.Parse(r.Body).RootElement

type NewUser = { Name: string }

[<Fact>]
let ``Problem.toResponse writes RFC 9457 members and content type`` () = task {
    let routes =
        Route.start
        |> Route.get "/conflict" (fun _ -> task {
            return
                Problem.ofStatus 409
                |> Problem.detail "Email already taken"
                |> Problem.type' "https://example.com/problems/duplicate"
                |> Problem.extend "field" (box "email")
                |> Problem.toResponse
        })
    let! r = TestClient.create routes |> TestClient.get "/conflict"
    r.Status |> should equal 409
    header "Content-Type" r |> should equal (Some "application/problem+json")
    let body = json r
    body.GetProperty("type").GetString() |> should equal "https://example.com/problems/duplicate"
    body.GetProperty("title").GetString() |> should equal "Conflict"
    body.GetProperty("status").GetInt32() |> should equal 409
    body.GetProperty("detail").GetString() |> should equal "Email already taken"
    body.GetProperty("field").GetString() |> should equal "email"
}

[<Fact>]
let ``problemDetails turns an unmatched route into a 404 problem`` () = task {
    let config = App.defaults |> App.problemDetails
    let client = TestClient.createWith Route.start config
    let! r = client |> TestClient.get "/nope"
    r.Status |> should equal 404
    header "Content-Type" r |> should equal (Some "application/problem+json")
    let body = json r
    body.GetProperty("title").GetString() |> should equal "Not Found"
    body.GetProperty("instance").GetString() |> should equal "/nope"
    body.TryGetProperty("traceId") |> fst |> should be True
}

[<Fact>]
let ``problemDetails leaves responses that already have a body alone`` () = task {
    let routes =
        Route.start
        |> Route.get "/custom" (fun _ -> task {
            return Response.json {| message = "mine" |} |> Response.status 400
        })
    let client = TestClient.createWith routes (App.defaults |> App.problemDetails)
    let! r = client |> TestClient.get "/custom"
    r.Status |> should equal 400
    (json r).GetProperty("message").GetString() |> should equal "mine"
}

[<Fact>]
let ``problemDetails keeps the original headers such as Retry-After`` () = task {
    let config =
        App.defaults
        |> App.middleware (RateLimit.fixedWindow 1 (TimeSpan.FromMinutes 1.0) (fun _ -> "problem-429"))
        |> App.problemDetails
    let routes = Route.start |> Route.get "/" (fun _ -> task { return Response.text "ok" })
    let client = TestClient.createWith routes config
    let! _ = client |> TestClient.get "/"
    let! r = client |> TestClient.get "/"
    r.Status |> should equal 429
    header "Retry-After" r |> Option.isSome |> should be True
    (json r).GetProperty("title").GetString() |> should equal "Too Many Requests"
}

[<Fact>]
let ``problemDetails maps unhandled exceptions to a 500 problem without leaking the message`` () = task {
    let routes =
        Route.start
        |> Route.get "/boom" (fun _ -> task { return failwith "secret connection string" })
    let client = TestClient.createWith routes (App.defaults |> App.problemDetails)
    let! r = client |> TestClient.get "/boom"
    r.Status |> should equal 500
    header "Content-Type" r |> should equal (Some "application/problem+json")
    r.Body |> should not' (haveSubstring "secret")
}

[<Fact>]
let ``problemDetails does not replace an existing onError handler`` () = task {
    let custom = fun (_: exn) (_: Request) -> task { return Response.text "custom" |> Response.status 503 }
    let config = App.defaults |> App.onError custom |> App.problemDetails
    let routes = Route.start |> Route.get "/boom" (fun _ -> task { return failwith "x" })
    let! r = TestClient.createWith routes config |> TestClient.get "/boom"
    r.Status |> should equal 503
    r.Body |> should equal "custom"
}

[<Fact>]
let ``Problem.validation carries errors as an array`` () = task {
    let routes = Route.start |> Route.get "/v" (fun _ -> task { return Problem.validation [ "name is required"; "age must be >= 0" ] })
    let! r = TestClient.create routes |> TestClient.get "/v"
    r.Status |> should equal 400
    let errors = (json r).GetProperty("errors")
    errors.GetArrayLength() |> should equal 2
    errors.[0].GetString() |> should equal "name is required"
}

[<Fact>]
let ``Schema.validated rejects with a validation problem`` () = task {
    let s = Flame.Schema.fromType<NewUser> ()
    let routes = Route.start |> Route.post "/users" (Schema.validated s (fun _ -> task { return Response.ok }))
    let! r = TestClient.create routes |> TestClient.post "/users" "{}"
    r.Status |> should equal 400
    header "Content-Type" r |> should equal (Some "application/problem+json")
    (json r).GetProperty("errors").GetArrayLength() |> should be (greaterThan 0)
}
