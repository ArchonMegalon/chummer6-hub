using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Chummer.Run.Api.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Chummer.Tests;

public sealed class ProductLiftMemberSignInTests
{
    private readonly IConfiguration _settings = new ConfigurationBuilder().AddInMemoryCollection().Build();

    [Fact]
    public void MemberBoardIsAnExplicitOptInForOneDirectPortal()
    {
        Assert.False(ProductLiftMemberSignIn.IsConfigured(_settings));
        _settings["CHUMMER_PRODUCTLIFT_MEMBER_SSO_ENABLED"] = "true";
        foreach (var url in new[] { "https://other.productlift.dev/", "http://chummer6.productlift.dev/",
                     "https://chummer6.productlift.dev/?sso=other", "https://chummer6.productlift.dev@other.test/" })
        {
            _settings["CHUMMER_PRODUCTLIFT_EMBED_URL"] = url;
            Assert.False(ProductLiftMemberSignIn.IsConfigured(_settings));
        }
        _settings["CHUMMER_PRODUCTLIFT_EMBED_URL"] = "https://chummer6.productlift.dev/";
        Assert.True(ProductLiftMemberSignIn.IsConfigured(_settings));
        _settings["CHUMMER_PRODUCTLIFT_FEEDBACK_URL"] = "https://chummer6.productlift.dev/";
        Assert.False(ProductLiftMemberSignIn.IsConfigured(_settings));
    }

    [Fact]
    public void BrowserConsentCannotTransferToAnotherSessionOrOrigin()
    {
        HttpRequest request = new DefaultHttpContext().Request;
        request.Host = new HostString("chummer.run");
        request.Headers.Origin = "https://chummer.run";
        request.Headers["X-Chummer-Board"] = "member";
        Assert.Null(ProductLiftMemberSignIn.SessionBinding(request, _settings));
        Assert.False(ProductLiftMemberSignIn.MatchesRequest(request, _settings, null));
        request.Headers.Cookie = HubBrowserAuthConstants.AccessTokenCookieName + "=first-session";
        string binding = Assert.IsType<string>(ProductLiftMemberSignIn.SessionBinding(request, _settings));
        Assert.DoesNotContain("first-session", binding);
        Assert.True(ProductLiftMemberSignIn.MatchesRequest(request, _settings, binding));
        request.Headers.Origin = "https://other.test";
        Assert.False(ProductLiftMemberSignIn.MatchesRequest(request, _settings, binding));
        request.Headers.Origin = "https://chummer.run";
        request.Headers.Authorization = "Bearer conflicting";
        Assert.False(ProductLiftMemberSignIn.MatchesRequest(request, _settings, binding));
        request.Headers.Remove("Authorization");
        _settings["CHUMMER_LOCAL_E2E_ACCESS_TOKEN"] = "first-session";
        Assert.False(ProductLiftMemberSignIn.MatchesRequest(request, _settings, binding));
        request.Headers.Cookie = HubBrowserAuthConstants.AccessTokenCookieName + "=second-session";
        Assert.False(ProductLiftMemberSignIn.MatchesRequest(request, _settings, binding));
    }

    [Fact]
    public void SignatureAndClaimsAreBoundedAndDoNotOverwriteTheForumProfile()
    {
        string secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        string[] jwt = ProductLiftMemberSignIn.Sign(("id-one", "verified@example.test", "Member"),
            secret, DateTimeOffset.FromUnixTimeSeconds(100)).Split('.');
        Assert.Equal(3, jwt.Length);
        using var mac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        Assert.Equal(mac.ComputeHash(Encoding.ASCII.GetBytes(jwt[0] + "." + jwt[1])), WebEncoders.Base64UrlDecode(jwt[2]));
        using var header = JsonDocument.Parse(WebEncoders.Base64UrlDecode(jwt[0]));
        Assert.Equal("HS256", header.RootElement.GetProperty("alg").GetString());
        using var doc = JsonDocument.Parse(WebEncoders.Base64UrlDecode(jwt[1]));
        JsonElement claims = doc.RootElement;
        Assert.Equal(5, claims.EnumerateObject().Count());
        Assert.Equal("verified@example.test", claims.GetProperty("email").GetString());
        Assert.Equal("Member", claims.GetProperty("name").GetString());
        Assert.Equal(100, claims.GetProperty("iat").GetInt64());
        Assert.Equal(220, claims.GetProperty("exp").GetInt64());
        string? uid = claims.GetProperty("uid").GetString();
        Assert.False(string.IsNullOrEmpty(uid));
        Assert.NotEqual("id-one", uid);
        Assert.Throws<InvalidOperationException>(() => ProductLiftMemberSignIn.Sign(
            ("id-one", "verified@example.test", "Member"), "", DateTimeOffset.UtcNow));
    }
}
