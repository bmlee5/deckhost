using Microsoft.AspNetCore.Http;

namespace DeckHost.Core.Server;

/// <summary>
/// First middleware (SPEC §2): loopback-only Host/Origin, canonical-origin redirect,
/// tokens never accepted in headers or query strings, and hardened response headers.
/// </summary>
internal sealed class HostGuard(RequestDelegate next, PortHolder port)
{
    private static readonly string[] TokenHeaders = ["Authorization", "X-DeckHost-Token", "X-Device-Token", "X-Auth-Token"];

    public async Task InvokeAsync(HttpContext ctx)
    {
        var p = port.Port;
        var canonicalHost = $"127.0.0.1:{p}";
        var canonicalOrigin = $"http://{canonicalHost}";
        var host = ctx.Request.Host.Value ?? "";
        var isCanonical = string.Equals(host, canonicalHost, StringComparison.OrdinalIgnoreCase);
        var isAlias = string.Equals(host, $"localhost:{p}", StringComparison.OrdinalIgnoreCase)
                      || string.Equals(host, $"[::1]:{p}", StringComparison.OrdinalIgnoreCase);

        if (!isCanonical && !isAlias)
        {
            await Reject(ctx, StatusCodes.Status400BadRequest, "Bad Host");
            return;
        }

        if (TokenHeaders.Any(h => ctx.Request.Headers.ContainsKey(h))
            || ctx.Request.Query.Keys.Any(k => k.Contains("token", StringComparison.OrdinalIgnoreCase)))
        {
            await Reject(ctx, StatusCodes.Status400BadRequest, "Tokens are accepted only in the WebSocket auth frame");
            return;
        }

        var origin = ctx.Request.Headers.Origin.ToString();
        if (origin.Length > 0 && !string.Equals(origin, canonicalOrigin, StringComparison.OrdinalIgnoreCase))
        {
            await Reject(ctx, StatusCodes.Status403Forbidden, "Bad Origin");
            return;
        }

        var isWs = ctx.WebSockets.IsWebSocketRequest;
        if (isWs && (!isCanonical || origin.Length == 0))
        {
            // Browsers always send Origin on WebSocket upgrades; the client only ever uses the canonical origin.
            await Reject(ctx, StatusCodes.Status403Forbidden, "WebSocket requires the canonical Host and Origin");
            return;
        }

        if (!isCanonical)
        {
            if (!HttpMethods.IsGet(ctx.Request.Method) && !HttpMethods.IsHead(ctx.Request.Method))
            {
                await Reject(ctx, StatusCodes.Status400BadRequest, "Use http://127.0.0.1");
                return;
            }
            ctx.Response.Redirect(canonicalOrigin + ctx.Request.Path + ctx.Request.QueryString, permanent: false);
            return;
        }

        if (!HttpMethods.IsGet(ctx.Request.Method) && !HttpMethods.IsHead(ctx.Request.Method))
        {
            await Reject(ctx, StatusCodes.Status405MethodNotAllowed, "Method not allowed");
            return;
        }

        var h = ctx.Response.Headers;
        h.CacheControl = "no-store";
        h.XContentTypeOptions = "nosniff";
        h.XFrameOptions = "DENY";
        h["Referrer-Policy"] = "no-referrer";
        h.ContentSecurityPolicy =
            $"default-src 'self'; connect-src 'self' ws://{canonicalHost}; img-src 'self' data:; " +
            "style-src 'self'; script-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";

        await next(ctx);
    }

    private static Task Reject(HttpContext ctx, int status, string message)
    {
        ctx.Response.StatusCode = status;
        ctx.Response.Headers.CacheControl = "no-store";
        ctx.Response.ContentType = "text/plain; charset=utf-8";
        return ctx.Response.WriteAsync(message);
    }
}

/// <summary>The bound port (known only after Kestrel starts when tests bind port 0).</summary>
internal sealed class PortHolder
{
    public volatile int Port;
}
