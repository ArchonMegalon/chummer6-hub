using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;

namespace Chummer.Run.Api.Services;

internal static class ProductLiftMemberSignIn
{
    internal const string Portal = "https://chummer6.productlift.dev/";

    internal static bool IsConfigured(IConfiguration config) =>
        bool.TryParse(config["CHUMMER_PRODUCTLIFT_MEMBER_SSO_ENABLED"], out bool enabled) && enabled
        && config["CHUMMER_PRODUCTLIFT_EMBED_URL"] == Portal
        && string.IsNullOrWhiteSpace(config["CHUMMER_PRODUCTLIFT_FEEDBACK_URL"])
        && string.IsNullOrWhiteSpace(config["CHUMMER_PRODUCTLIFT_ROADMAP_URL"])
        && string.IsNullOrWhiteSpace(config["CHUMMER_PRODUCTLIFT_CHANGELOG_URL"]);

    // Bind consent to the same browser session even if another tab changes accounts.
    internal static string? SessionBinding(HttpRequest request, IConfiguration config)
    {
        var cookie = request.Cookies[HubBrowserAuthConstants.AccessTokenCookieName];
        if (request.Headers.ContainsKey("Authorization") || string.IsNullOrWhiteSpace(cookie)
            || cookie != cookie.Trim() || cookie == config["CHUMMER_LOCAL_E2E_ACCESS_TOKEN"]?.Trim())
            return null;
        return Digest("productlift-session", cookie);
    }

    internal static bool MatchesRequest(HttpRequest request, IConfiguration config, string? binding) =>
        request.Headers.Origin.ToString() == "https://chummer.run"
        && request.Host.Value == "chummer.run"
        && request.Headers["X-Chummer-Board"].ToString() == "member"
        && (!request.Headers.ContainsKey("Sec-Fetch-Site") || request.Headers["Sec-Fetch-Site"].ToString() == "same-origin")
        && binding is not null && SessionBinding(request, config) == binding;

    private static string Digest(string purpose, string value) =>
        WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.UTF8.GetBytes(purpose + "\0" + value)));

    // ProductLift's server-signed iframe contract. Never add roles, sync_profile or session data.
    internal static string Sign((string UserId, string Email, string Name) member, string secret, DateTimeOffset now)
    {
        if (secret.Length < 32 || secret.Any(char.IsWhiteSpace))
            throw new InvalidOperationException("Board sign-in is unavailable.");
        long iat = now.ToUnixTimeSeconds();
        var header = WebEncoders.Base64UrlEncode("""{"alg":"HS256","typ":"JWT"}"""u8.ToArray());
        var claims = WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(new
        {
            uid = Digest("chummer6.productlift.dev", member.UserId),
            email = member.Email,
            name = member.Name,
            iat,
            exp = iat + 120
        }));
        var message = header + "." + claims;
        var signature = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.ASCII.GetBytes(message));
        return message + "." + WebEncoders.Base64UrlEncode(signature);
    }
}
