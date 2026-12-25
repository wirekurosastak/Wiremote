using System.Collections.Frozen;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;

namespace Wiremote.Net;

/// <summary>Serves the Flutter web build that is embedded in the executable.</summary>
public sealed class WebUi
{
    private sealed class Asset(byte[] content, string mime)
    {
        public readonly byte[] Content = content;
        public readonly string Mime = mime;
        public readonly string ETag = $"\"{Convert.ToHexStringLower(SHA256.HashData(content))[..32]}\"";
        public readonly Lazy<byte[]> Brotli = new(() =>
        {
            using var output = new MemoryStream();
            using (var br = new BrotliStream(output, new BrotliCompressionOptions { Quality = 5 })) br.Write(content);
            return output.ToArray();
        });
        public bool Compressible => Mime.StartsWith("text/") || Mime is "application/wasm" or "application/json" or "font/ttf" or "font/otf";
    }

    public const string ContentPolicy =
        "default-src 'none'; script-src 'self' 'wasm-unsafe-eval'; style-src 'self' 'unsafe-inline'; img-src 'self' blob: data:; " +
        "font-src 'self'; connect-src 'self'; manifest-src 'self'; base-uri 'self'; form-action 'none'; frame-ancestors 'none'";

    private readonly FrozenDictionary<string, Lazy<Asset>> _assets;

    public WebUi(Assembly assembly)
    {
        const string prefix = "web/";
        _assets = assembly.GetManifestResourceNames()
            .Where(n => n.StartsWith(prefix))
            .ToFrozenDictionary(n => "/" + n[prefix.Length..].Replace('\\', '/'), n => new Lazy<Asset>(() =>
            {
                using var stream = assembly.GetManifestResourceStream(n)!;
                var bytes = new byte[stream.Length];
                stream.ReadExactly(bytes);
                return new Asset(bytes, MimeOf(n));
            }));
    }

    public bool IsIncluded => _assets.ContainsKey("/index.html");

    internal static string MimeOf(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".html" => "text/html; charset=utf-8",
        ".js" or ".mjs" => "text/javascript; charset=utf-8",
        ".css" => "text/css; charset=utf-8",
        ".json" => "application/json",
        ".wasm" => "application/wasm",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".svg" => "image/svg+xml",
        ".ico" => "image/x-icon",
        ".ttf" => "font/ttf",
        ".otf" => "font/otf",
        ".woff2" => "font/woff2",
        ".txt" => "text/plain; charset=utf-8",
        _ => "application/octet-stream",
    };

    public async Task ServeAsync(HttpContext context)
    {
        string path = context.Request.Path.Value is { } p && p != "/" ? p : "/index.html";
        var response = context.Response;
        if (!_assets.TryGetValue(path, out var lazy))
        {
            response.StatusCode = 404;
            response.ContentType = "text/plain; charset=utf-8";
            await response.WriteAsync(IsIncluded ? "Not found" : "This build does not include the web UI.");
            return;
        }
        var asset = lazy.Value;
        response.Headers.ContentSecurityPolicy = ContentPolicy;
        response.Headers.ETag = asset.ETag;
        // Always ask, never re-download: the names do not change between versions, the ETag does.
        response.Headers.CacheControl = "no-cache";
        response.Headers.Vary = "Accept-Encoding";
        if (context.Request.Headers.IfNoneMatch == asset.ETag)
        {
            response.StatusCode = 304;
            return;
        }
        response.ContentType = asset.Mime;
        byte[] body = asset.Content;
        if (asset.Compressible && context.Request.Headers.AcceptEncoding.ToString().Split(',').Any(e => e.Trim() == "br"))
        {
            body = asset.Brotli.Value;
            response.Headers.ContentEncoding = "br";
        }
        response.ContentLength = body.Length;
        if (!HttpMethods.IsHead(context.Request.Method)) await response.Body.WriteAsync(body, context.RequestAborted);
    }
}
