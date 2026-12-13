namespace Firefly

[<RequireQualifiedAccess>]
module Upload =
    let maxSize (maxBytes: int64) : Middleware =
        fun next req -> task {
            match req.Raw.Request.ContentLength with
            | v when v.HasValue && v.Value > maxBytes ->
                return Problem.response 413 $"Request body exceeds the {maxBytes}-byte limit"
            | _ ->
                let bodyFeature = req.Raw.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>()
                if bodyFeature <> null then
                    bodyFeature.MaxRequestBodySize <- System.Nullable(maxBytes)
                return! next req
        }
