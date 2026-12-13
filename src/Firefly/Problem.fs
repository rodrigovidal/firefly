namespace Firefly

open System
open System.Text.Json
open System.Threading.Tasks
open Microsoft.AspNetCore.WebUtilities

/// An RFC 9457 (formerly 7807) problem details object: the one JSON error shape
/// for validation failures, 404s, 429s and unhandled exceptions.
type Problem = {
    /// URI identifying the problem type. "about:blank" means "see the status code".
    Type: string
    Title: string
    Status: int
    Detail: string option
    Instance: string option
    /// Extra members, written at the top level next to the standard ones.
    Extensions: (string * obj) list
}

[<RequireQualifiedAccess>]
module Problem =

    let contentType = "application/problem+json"

    let private reasonPhrase (status: int) =
        match ReasonPhrases.GetReasonPhrase(status) with
        | null | "" -> "Error"
        | phrase -> phrase

    /// A problem for a status code, titled with the standard reason phrase.
    let ofStatus (status: int) : Problem =
        { Type = "about:blank"
          Title = reasonPhrase status
          Status = status
          Detail = None
          Instance = None
          Extensions = [] }

    let title (value: string) (p: Problem) = { p with Title = value }
    let detail (value: string) (p: Problem) = { p with Detail = Some value }
    let type' (uri: string) (p: Problem) = { p with Type = uri }
    let instance (uri: string) (p: Problem) = { p with Instance = Some uri }

    /// Add a top-level extension member (e.g. "errors", "traceId").
    let extend (key: string) (value: obj) (p: Problem) =
        { p with Extensions = p.Extensions @ [ key, value ] }

    let private write (p: Problem) (w: Utf8JsonWriter) =
        w.WriteStartObject()
        w.WriteString("type", p.Type)
        w.WriteString("title", p.Title)
        w.WriteNumber("status", p.Status)
        p.Detail |> Option.iter (fun d -> w.WriteString("detail", d))
        p.Instance |> Option.iter (fun i -> w.WriteString("instance", i))
        for (key, value) in p.Extensions do
            w.WritePropertyName(key)
            match value with
            | null -> w.WriteNullValue()
            | v -> JsonSerializer.Serialize(w, v, v.GetType())
        w.WriteEndObject()

    /// Render as an `application/problem+json` response with the problem's status.
    let toResponse (p: Problem) : Response =
        { Status = p.Status
          Headers = [ "Content-Type", contentType ]
          Body = JsonDeferred(write p) }

    /// Shortcut: `Problem.response 409 "Email already taken"`.
    let response (status: int) (detailText: string) : Response =
        ofStatus status |> detail detailText |> toResponse

    /// 400 validation problem carrying the error messages under "errors".
    let validation (errors: string list) : Response =
        ofStatus 400
        |> title "Validation failed"
        |> extend "errors" (box (List.toArray errors))
        |> toResponse

    let private traceId (req: Request) =
        match Diagnostics.Activity.Current with
        | null -> req.Raw.TraceIdentifier
        | a -> a.TraceId.ToString()

    let private isDevelopment () =
        let env =
            match Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") with
            | null -> Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT")
            | e -> e
        String.Equals(env, "Development", StringComparison.OrdinalIgnoreCase)
        || String.Equals(env, "dev", StringComparison.OrdinalIgnoreCase)

    /// Middleware: any error response (status >= 400) without a body becomes a
    /// problem details response. Responses that already carry a body are left as-is,
    /// so handlers stay free to return their own error payloads.
    let middleware : Middleware =
        fun next req -> task {
            let! response = next req
            match response.Body with
            | Empty when response.Status >= 400 ->
                let problem =
                    ofStatus response.Status
                    |> fun p -> if isNull req.Path then p else instance req.Path p
                    |> extend "traceId" (box (traceId req))
                    |> toResponse
                // Keep the handler's headers (Retry-After, WWW-Authenticate, ...).
                return { problem with Headers = problem.Headers @ response.Headers }
            | _ -> return response
        }

    /// Error handler for `App.onError`: unhandled exceptions become a 500 problem.
    /// The exception message is included only in Development.
    let onError (ex: exn) (req: Request) : Task<Response> =
        let p =
            ofStatus 500
            |> fun p -> if isNull req.Path then p else instance req.Path p
            |> extend "traceId" (box (traceId req))
        let p = if isDevelopment () then p |> detail ex.Message else p
        Task.FromResult(toResponse p)
