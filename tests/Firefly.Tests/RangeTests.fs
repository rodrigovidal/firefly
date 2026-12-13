module Firefly.Tests.RangeTests

open System
open System.IO
open System.Net
open System.Net.Http
open System.Net.Http.Headers
open System.Threading
open Xunit
open FsUnit.Xunit
open Firefly

/// A read-only stream that can't seek (like a network or generated stream).
type NonSeekable(inner: Stream) =
    inherit Stream()
    override _.CanRead = true
    override _.CanSeek = false
    override _.CanWrite = false
    override _.Length = raise (NotSupportedException())
    override _.Position with get () = raise (NotSupportedException()) and set _ = raise (NotSupportedException())
    override _.Flush() = ()
    override _.Read(buffer, offset, count) = inner.Read(buffer, offset, count)
    override _.Seek(_, _) = raise (NotSupportedException())
    override _.SetLength(_) = raise (NotSupportedException())
    override _.Write(_, _, _) = raise (NotSupportedException())

let private withServer (f: HttpClient -> string -> Threading.Tasks.Task) = task {
    let dir = Path.Combine(Path.GetTempPath(), "firefly-range-" + Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory(dir) |> ignore
    let file = Path.Combine(dir, "digits.txt")
    File.WriteAllText(file, "0123456789")
    try
        let routes =
            Route.start
            |> Route.get "/static/*path" (Static.serve dir)
            |> Route.get "/download" (fun _ -> task { return Response.file file |> Response.download "digits.txt" })
        let! (port, stop) = App.runTest routes App.defaults CancellationToken.None
        use client = new HttpClient()
        try
            do! f client $"http://127.0.0.1:{port}"
        finally
            stop().Wait()
    finally
        Directory.Delete(dir, true)
}

let private get (client: HttpClient) (url: string) (configure: HttpRequestMessage -> unit) = task {
    let msg = new HttpRequestMessage(HttpMethod.Get, url)
    configure msg
    let! resp = client.SendAsync(msg)
    let! body = resp.Content.ReadAsStringAsync()
    return resp, body
}

let private range (spec: string) (msg: HttpRequestMessage) =
    msg.Headers.TryAddWithoutValidation("Range", spec) |> ignore

let private contentRange (resp: HttpResponseMessage) =
    match resp.Content.Headers.ContentRange with
    | null -> ""
    | cr -> cr.ToString()

[<Fact>]
let ``full response advertises byte ranges and sets Content-Length`` () =
    withServer (fun client baseUrl -> task {
        let! (resp, body) = get client $"{baseUrl}/static/digits.txt" ignore
        resp.StatusCode |> should equal HttpStatusCode.OK
        body |> should equal "0123456789"
        resp.Headers.AcceptRanges |> Seq.toList |> should equal [ "bytes" ]
        resp.Content.Headers.ContentLength |> should equal (Nullable 10L)
        resp.Content.Headers.LastModified.HasValue |> should be True
    })

[<Fact>]
let ``bounded range returns 206 with the slice`` () =
    withServer (fun client baseUrl -> task {
        let! (resp, body) = get client $"{baseUrl}/static/digits.txt" (range "bytes=2-5")
        resp.StatusCode |> should equal HttpStatusCode.PartialContent
        body |> should equal "2345"
        contentRange resp |> should equal "bytes 2-5/10"
        resp.Content.Headers.ContentLength |> should equal (Nullable 4L)
    })

[<Fact>]
let ``open-ended and suffix ranges`` () =
    withServer (fun client baseUrl -> task {
        let! (_, fromSeven) = get client $"{baseUrl}/static/digits.txt" (range "bytes=7-")
        fromSeven |> should equal "789"
        let! (_, lastThree) = get client $"{baseUrl}/static/digits.txt" (range "bytes=-3")
        lastThree |> should equal "789"
        let! (resp, clamped) = get client $"{baseUrl}/static/digits.txt" (range "bytes=8-100")
        clamped |> should equal "89"
        contentRange resp |> should equal "bytes 8-9/10"
    })

[<Fact>]
let ``unsatisfiable range returns 416`` () =
    withServer (fun client baseUrl -> task {
        let! (resp, body) = get client $"{baseUrl}/static/digits.txt" (range "bytes=20-")
        resp.StatusCode |> should equal HttpStatusCode.RequestedRangeNotSatisfiable
        body |> should equal ""
        contentRange resp |> should equal "bytes */10"
    })

[<Fact>]
let ``multiple ranges fall back to the full body`` () =
    withServer (fun client baseUrl -> task {
        let! (resp, body) = get client $"{baseUrl}/static/digits.txt" (range "bytes=0-1,4-5")
        resp.StatusCode |> should equal HttpStatusCode.OK
        body |> should equal "0123456789"
    })

[<Fact>]
let ``If-Range honours the range only while the file is unchanged`` () =
    withServer (fun client baseUrl -> task {
        let! (first, _) = get client $"{baseUrl}/static/digits.txt" ignore
        let lastModified = first.Content.Headers.LastModified.Value.ToString("R")
        let! (fresh, freshBody) =
            get client $"{baseUrl}/static/digits.txt" (fun m ->
                range "bytes=0-1" m
                m.Headers.TryAddWithoutValidation("If-Range", lastModified) |> ignore)
        fresh.StatusCode |> should equal HttpStatusCode.PartialContent
        freshBody |> should equal "01"
        let! (stale, staleBody) =
            get client $"{baseUrl}/static/digits.txt" (fun m ->
                range "bytes=0-1" m
                m.Headers.TryAddWithoutValidation("If-Range", "Thu, 01 Jan 1970 00:00:00 GMT") |> ignore)
        stale.StatusCode |> should equal HttpStatusCode.OK
        staleBody |> should equal "0123456789"
    })

[<Fact>]
let ``Response.file supports ranges for resumable downloads`` () =
    withServer (fun client baseUrl -> task {
        let! (resp, body) = get client $"{baseUrl}/download" (range "bytes=5-")
        resp.StatusCode |> should equal HttpStatusCode.PartialContent
        body |> should equal "56789"
        resp.Content.Headers.ContentDisposition.DispositionType |> should equal "attachment"
    })

[<Fact>]
let ``non-seekable streams are written without range handling`` () = task {
    let routes =
        Route.start
        |> Route.get "/gen" (fun _ -> task {
            let inner = new MemoryStream(Text.Encoding.UTF8.GetBytes("abcdef"))
            return Response.stream (new NonSeekable(inner))
        })
    let client = TestClient.create routes |> TestClient.withHeader "Range" "bytes=0-1"
    let! r = client |> TestClient.get "/gen"
    r.Status |> should equal 200
    r.Body |> should equal "abcdef"
}

[<Theory>]
[<InlineData("bytes=5-2")>]
[<InlineData("items=0-1")>]
[<InlineData("bytes=a-b")>]
[<InlineData("bytes=-")>]
let ``malformed ranges are ignored`` (spec: string) =
    Internal.parseRange spec 10L |> should equal None

[<Fact>]
let ``zero-length suffix is unsatisfiable`` () =
    (Internal.parseRange "bytes=-0" 10L = Some None) |> should be True
