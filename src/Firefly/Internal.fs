namespace Firefly

open System
open System.Collections.Generic
open System.Threading.Tasks
open Microsoft.AspNetCore.Http

[<RequireQualifiedAccess>]
module Internal =

    /// Shared read-only empty route-params dictionary. Used for the throwaway
    /// pre-routing Request and the not-found path so they don't each allocate
    /// a fresh Dictionary. Safe: exposed only as IReadOnlyDictionary, never mutated.
    let emptyParams : IReadOnlyDictionary<string, string> =
        Dictionary<string, string>() :> IReadOnlyDictionary<_, _>

    /// Per-thread reusable Utf8JsonWriter for the deferred-JSON write path, so
    /// serializing a response doesn't allocate a writer per request. Reset onto
    /// the target buffer on each rent. Mirrors the pooling spirit of Trie's
    /// ArrayPool usage. Only used by writeResponse (single-threaded per request).
    [<Sealed; AbstractClass>]
    type private JsonWriterPool =
        [<System.ThreadStatic; DefaultValue>]
        static val mutable private writer : System.Text.Json.Utf8JsonWriter

        static member Rent (bw: System.Buffers.IBufferWriter<byte>) : System.Text.Json.Utf8JsonWriter =
            match JsonWriterPool.writer with
            | null ->
                let w = new System.Text.Json.Utf8JsonWriter(bw)
                JsonWriterPool.writer <- w
                w
            | w ->
                w.Reset(bw)
                w

    /// Runs a deferred-JSON closure into a byte[] so body-reading middleware
    /// (compression, ETag, idempotency) can treat it as `Json bytes`. Uses the
    /// same JsonSerializer.Serialize(writer, value) overload as the write path,
    /// so the bytes are identical to what would be written to the wire.
    let materializeJson (response: Response) : Response =
        match response.Body with
        | JsonDeferred serialize ->
            let abw = System.Buffers.ArrayBufferWriter<byte>()
            use w = new System.Text.Json.Utf8JsonWriter(abw)
            serialize w
            w.Flush()
            { response with Body = Json (abw.WrittenSpan.ToArray()) }
        | _ -> response

    /// Parses a single `bytes=` range against a body of `length` bytes.
    /// None: no usable Range (absent, malformed, or multi-range: serve the full body,
    /// which RFC 9110 allows). Some None: unsatisfiable (416). Some (Some (start, end)).
    let parseRange (header: string) (length: int64) : (int64 * int64) option option =
        if String.IsNullOrEmpty header
           || not (header.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
           || header.IndexOf(',') >= 0 then None
        else
            let spec = header.Substring(6).Trim()
            let dash = spec.IndexOf('-')
            if dash < 0 then None
            else
                let first = spec.Substring(0, dash).Trim()
                let last = spec.Substring(dash + 1).Trim()
                let parse (s: string) =
                    match Int64.TryParse(s, Globalization.NumberStyles.None, Globalization.CultureInfo.InvariantCulture) with
                    | true, v -> Some v
                    | false, _ -> None
                match first, last with
                | "", "" -> None
                | "", suffix ->
                    match parse suffix with
                    | None -> None
                    | Some 0L -> Some None
                    | Some _ when length = 0L -> Some None
                    | Some n -> Some (Some (max 0L (length - n), length - 1L))
                | start, "" ->
                    match parse start with
                    | None -> None
                    | Some a when a >= length -> Some None
                    | Some a -> Some (Some (a, length - 1L))
                | start, finish ->
                    match parse start, parse finish with
                    | Some a, Some b when a <= b ->
                        if a >= length then Some None
                        else Some (Some (a, min b (length - 1L)))
                    | _ -> None

    /// If-Range: honour the Range only when the validator still matches the
    /// representation (strong ETag comparison, or exact Last-Modified date).
    let private ifRangeMatches (ctx: HttpContext) =
        let ifRange = ctx.Request.Headers.IfRange.ToString()
        if String.IsNullOrEmpty ifRange then true
        elif ifRange.StartsWith("\"") then
            ctx.Response.Headers.ETag.ToString() = ifRange
        elif ifRange.StartsWith("W/") then false
        else ctx.Response.Headers.LastModified.ToString() = ifRange

    let private copyBytes (source: IO.Stream) (dest: IO.Stream) (count: int64) (ct: Threading.CancellationToken) = task {
        let buffer = Buffers.ArrayPool<byte>.Shared.Rent(81920)
        try
            let mutable remaining = count
            while remaining > 0L do
                let! read = source.ReadAsync(buffer, 0, int (min remaining (int64 buffer.Length)), ct)
                if read = 0 then remaining <- 0L
                else
                    do! dest.WriteAsync(buffer, 0, read, ct)
                    remaining <- remaining - int64 read
        finally
            Buffers.ArrayPool<byte>.Shared.Return(buffer)
    }

    /// Seekable bodies (files) advertise byte ranges and answer `Range` requests
    /// with 206 Partial Content, or 416 when the range can't be satisfied.
    let private writeSeekable (ctx: HttpContext) (stream: IO.Stream) = task {
        let origin = stream.Position
        let length = stream.Length - origin
        if not (ctx.Response.Headers.ContainsKey("Accept-Ranges")) then
            ctx.Response.Headers.AcceptRanges <- "bytes"
        let method' = ctx.Request.Method
        let rangeable =
            ctx.Response.StatusCode = 200
            && (HttpMethods.IsGet method' || HttpMethods.IsHead method')
            && ifRangeMatches ctx
        let range =
            if rangeable then parseRange (ctx.Request.Headers.Range.ToString()) length
            else None
        match range with
        | Some None ->
            ctx.Response.StatusCode <- 416
            ctx.Response.Headers.ContentRange <- $"bytes */{length}"
            ctx.Response.ContentLength <- Nullable 0L
        | Some (Some (first, last)) ->
            let count = last - first + 1L
            ctx.Response.StatusCode <- 206
            ctx.Response.Headers.ContentRange <- $"bytes {first}-{last}/{length}"
            ctx.Response.ContentLength <- Nullable count
            stream.Seek(origin + first, IO.SeekOrigin.Begin) |> ignore
            do! copyBytes stream ctx.Response.Body count ctx.RequestAborted
        | None ->
            ctx.Response.ContentLength <- Nullable length
            do! copyBytes stream ctx.Response.Body length ctx.RequestAborted
    }

    let writeResponse (ctx: HttpContext) (response: Response) = task {
        ctx.Response.StatusCode <- response.Status
        for (key, value) in response.Headers do
            ctx.Response.Headers.Append(key, value)
        let hasContentType = ctx.Response.Headers.ContainsKey("Content-Type")
        match response.Body with
        | Empty -> ()
        | Text s ->
            if not hasContentType then
                ctx.Response.ContentType <- "text/plain; charset=utf-8"
            // Encode straight into the response PipeWriter — no intermediate byte[].
            // Content-Length is left to Kestrel (buffered for small responses), as
            // with the deferred-JSON path.
            let bw = ctx.Response.BodyWriter
            System.Text.EncodingExtensions.GetBytes(System.Text.Encoding.UTF8, s.AsSpan(), bw) |> ignore
            let! _ = bw.FlushAsync()
            ()
        | Json bytes ->
            if not hasContentType then
                ctx.Response.ContentType <- "application/json; charset=utf-8"
            ctx.Response.ContentLength <- Nullable(int64 bytes.Length)
            do! ctx.Response.Body.WriteAsync(ReadOnlyMemory(bytes))
        | JsonDeferred serialize ->
            // Serialize straight into the response PipeWriter via a pooled writer,
            // avoiding a payload-sized byte[]. Content-Length is left to Kestrel
            // (buffered + set for small responses, chunked for large) like ASP.NET.
            if not hasContentType then
                ctx.Response.ContentType <- "application/json; charset=utf-8"
            let bw = ctx.Response.BodyWriter
            let w = JsonWriterPool.Rent bw
            serialize w
            w.Flush()
            let! _ = bw.FlushAsync()
            ()
        | Stream stream ->
            use stream = stream
            if stream.CanSeek then
                do! writeSeekable ctx stream
            else
                do! stream.CopyToAsync(ctx.Response.Body)
        | StreamCallback callback ->
            do! callback ctx
    }

    // Not a task{} computation expression: the only async work is the handler's
    // own Task, which we return directly. Avoids an extra per-request state machine.
    let dispatchRequest (trie: TrieNode) (config: FireConfig) (ctx: HttpContext) : Task<Response> =
        let path = ctx.Request.Path.Value
        let method' = ctx.Request.Method
        match Trie.lookup method' path trie with
        | ValueSome (handler, ps) ->
            let req = Request(ctx, ps)
            // Only stashed for the OnError handler to recover the current request.
            // Writing it lazily allocates ctx.Items, so skip when no handler reads it.
            if config.OnError.IsSome then
                ctx.Items.["fire.current.request"] <- box req
            handler req
        | ValueNone ->
            match config.NotFound with
            | Some nfHandler ->
                let req = Request(ctx, emptyParams)
                nfHandler req
            | None ->
                Task.FromResult { Status = 404; Headers = []; Body = Empty }
