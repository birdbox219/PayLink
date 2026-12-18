using PayLink.Api.Controllers;

namespace PayLink.Api.Auth;

internal static class BrowserSession
{
    // This non-simple header requires a preflight across origins. The API does not
    // enable cross-origin credentials. Never authenticate ambient cookies alone.
    public static bool Requested(HttpRequest request) =>
        request.Headers["X-PayLink-Web"] == "1" &&
        (!request.Headers.ContainsKey("Sec-Fetch-Site") || request.Headers["Sec-Fetch-Site"] == "same-origin");

    private static CookieOptions Options(HttpRequest request, string path, DateTimeOffset expires) => new()
    {
        HttpOnly = true,
        SameSite = SameSiteMode.Strict,
        Secure = request.IsHttps || request.Host.Host is not ("localhost" or "127.0.0.1" or "[::1]"),
        Path = path,
        Expires = expires
    };

    public static void Write(HttpContext context, AuthTokenResponse? session)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Cookies.Append("paylink_access", session?.AccessToken ?? "",
            Options(context.Request, "/api", session?.AccessTokenExpiresAt ?? DateTimeOffset.UnixEpoch));
        context.Response.Cookies.Append("paylink_refresh", session?.RefreshToken ?? "",
            Options(context.Request, "/api/auth", session?.RefreshTokenExpiresAt ?? DateTimeOffset.UnixEpoch));
    }
}
