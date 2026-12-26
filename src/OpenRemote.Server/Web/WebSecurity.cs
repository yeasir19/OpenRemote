using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using OpenRemote.Core.Config;
using OpenRemote.Core.Security;

namespace OpenRemote.Server.Web;

internal static class WebSecurity
{
    public const string SessionCookieName = "openremote_session";

    public static bool IsLocalRequest(HttpContext ctx)
    {
        var remote = ctx.Connection.RemoteIpAddress;
        return remote == null || IPAddress.IsLoopback(remote);
    }

    public static bool IsClientAuthorized(HttpContext ctx, AuthService auth, AppConfig config) =>
        auth.ValidateToken(config, ExtractToken(ctx));

    /// <summary>
    /// Checks local system management authorization. Loopback requests only (Web Manager UI removed).
    /// </summary>
    public static (bool Allowed, int StatusCode) CheckManagerAccess(HttpContext ctx, AuthService auth, AppConfig config)
    {
        if (IsLocalRequest(ctx))
            return (true, 200);

        return (false, 403);
    }

    public static bool IsManagerAuthorized(HttpContext ctx, AuthService auth, AppConfig config) =>
        CheckManagerAccess(ctx, auth, config).Allowed;

    public static IResult ManagerDeniedResult(int statusCode) =>
        statusCode == 401 ? UnauthorizedResult() : ManagerForbiddenResult();

    public static bool IsSameOriginOrNonBrowser(HttpContext ctx)
    {
        if (ctx.Request.Headers.TryGetValue("Origin", out var originValues))
        {
            var origin = originValues.ToString().Trim();
            if (string.IsNullOrEmpty(origin)) return false;
            if (!Uri.TryCreate(origin, UriKind.Absolute, out var originUri)) return false;
            var host = ctx.Request.Host.Value;
            if (string.IsNullOrEmpty(host)) return false;
            if (!string.Equals(originUri.Authority, host, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        if (ctx.Request.Headers.TryGetValue("Sec-Fetch-Site", out var sfs) &&
            string.Equals(sfs.ToString().Trim(), "cross-site", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        return true;
    }

    public static string? ExtractToken(HttpContext ctx)
    {
        if (ctx.Request.Headers.TryGetValue("Authorization", out var auth) &&
            auth.ToString().StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return auth.ToString()["Bearer ".Length..].Trim();
        }
        if (ctx.Request.Headers.TryGetValue("X-OpenRemote-Token", out var hdr))
            return hdr.ToString().Trim();
        if (ctx.Request.Cookies.TryGetValue(SessionCookieName, out var cookie) &&
            !string.IsNullOrWhiteSpace(cookie))
        {
            return cookie.Trim();
        }
        if (ctx.Request.Query.TryGetValue("token", out var q))
            return q.ToString().Trim();
        return null;
    }

    public static void SetSessionCookie(HttpContext ctx, string token, DateTimeOffset expiresAt)
    {
        ctx.Response.Cookies.Append(SessionCookieName, token, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            Path = "/",
            Expires = expiresAt
        });
    }

    public static void ClearSessionCookie(HttpContext ctx)
    {
        ctx.Response.Cookies.Delete(SessionCookieName, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            Path = "/"
        });
    }

    public static async Task<T?> ReadJsonBodyAsync<T>(HttpContext ctx)
    {
        try
        {
            return await JsonSerializer.DeserializeAsync<T>(ctx.Request.Body, WebJson.Options).ConfigureAwait(false);
        }
        catch
        {
            return default;
        }
    }

    public static IResult UnauthorizedResult() =>
        Results.Json(new { ok = false, message = "Authentication required." }, WebJson.Options, statusCode: 401);

    public static IResult ManagerForbiddenResult() =>
        Results.Json(new { ok = false, message = "Remote manager access is disabled." }, WebJson.Options, statusCode: 403);

    public static IResult OriginForbiddenResult() =>
        Results.Json(new { ok = false, message = "Cross-origin request rejected." }, WebJson.Options, statusCode: 403);
}
