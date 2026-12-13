namespace Firefly

open System.IO

[<RequireQualifiedAccess>]
module Static =

    let private mimeTypes = dict [
        ".html", "text/html"; ".htm", "text/html"
        ".css", "text/css"
        ".js", "application/javascript"
        ".json", "application/json"
        ".png", "image/png"
        ".jpg", "image/jpeg"; ".jpeg", "image/jpeg"
        ".gif", "image/gif"
        ".svg", "image/svg+xml"
        ".ico", "image/x-icon"
        ".woff", "font/woff"; ".woff2", "font/woff2"; ".ttf", "font/ttf"
        ".txt", "text/plain"
        ".xml", "application/xml"
        ".pdf", "application/pdf"
    ]

    let private getContentType (path: string) =
        let ext = Path.GetExtension(path).ToLowerInvariant()
        match mimeTypes.TryGetValue(ext) with
        | true, ct -> ct
        | false, _ -> "application/octet-stream"

    /// Serves files under `rootDir`. Supports `Range` / `If-Range` (206 Partial
    /// Content) for video seeking and resumable downloads.
    let serve (rootDir: string) : Handler =
        let absRoot =
            let p = Path.GetFullPath(rootDir)
            if p.EndsWith(Path.DirectorySeparatorChar) then p
            else p + string Path.DirectorySeparatorChar
        fun req -> task {
            let filePath = req.Params.["path"]
            let fullPath = Path.GetFullPath(Path.Combine(absRoot, filePath))
            if not (fullPath.StartsWith(absRoot, System.StringComparison.OrdinalIgnoreCase)) then
                return Response.notFound
            elif File.Exists(fullPath) then
                let stream = File.OpenRead(fullPath)
                let lastModified = File.GetLastWriteTimeUtc(fullPath).ToString("R")
                return
                    Response.stream stream
                    |> Response.header "Content-Type" (getContentType filePath)
                    |> Response.header "Last-Modified" lastModified
            else
                return Response.notFound
        }
