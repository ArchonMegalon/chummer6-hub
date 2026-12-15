using System.Net;
using System.Net.Http.Json;
using Chummer.Run.Contracts.Identity;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using System.Collections.Concurrent;

namespace Chummer.Run.Api.Services;

public sealed record AuthenticatedHubSubject(
    string SubjectId,
    string? DisplayName,
    string? Email,
    IReadOnlyList<string> Roles,
    string AccessToken);

public sealed class HubRequestAuthException : Exception
{
    public HubRequestAuthException(int statusCode, string message)
        : base(message)
    {
        StatusCode = statusCode;
    }

    public int StatusCode { get; }
}

public sealed class HubIdentitySubjectCache
{
    private sealed record CachedAuthenticatedHubSubject(
        AuthenticatedHubSubject Subject,
        DateTimeOffset ExpiresAtUtc);

    private readonly ConcurrentDictionary<string, CachedAuthenticatedHubSubject> _entries = new(StringComparer.Ordinal);

    public bool TryGet(string cacheScope, string accessToken, out AuthenticatedHubSubject? subject)
    {
        string cacheKey = BuildCacheKey(cacheScope, accessToken);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (_entries.TryGetValue(cacheKey, out CachedAuthenticatedHubSubject? cached)
            && cached.ExpiresAtUtc >= now)
        {
            subject = cached.Subject;
            return true;
        }

        if (cached is not null)
        {
            _entries.TryRemove(cacheKey, out _);
        }

        subject = null;
        return false;
    }

    public void Set(string cacheScope, string accessToken, AuthenticatedHubSubject subject, TimeSpan ttl)
    {
        if (ttl <= TimeSpan.Zero)
        {
            return;
        }

        _entries[BuildCacheKey(cacheScope, accessToken)] = new CachedAuthenticatedHubSubject(subject, DateTimeOffset.UtcNow.Add(ttl));
    }

    public void Remove(string cacheScope, string accessToken)
        => _entries.TryRemove(BuildCacheKey(cacheScope, accessToken), out _);

    public void RemoveSubject(string cacheScope, string subjectId)
    {
        foreach ((string key, CachedAuthenticatedHubSubject value) in _entries.ToArray())
        {
            if (key.StartsWith($"{cacheScope}|", StringComparison.Ordinal)
                && string.Equals(value.Subject.SubjectId, subjectId, StringComparison.OrdinalIgnoreCase))
            {
                _entries.TryRemove(key, out _);
            }
        }
    }

    private static string BuildCacheKey(string cacheScope, string accessToken)
        => string.Concat(cacheScope, "|", accessToken);
}

public sealed class HubIdentityClient
{
    private readonly HttpClient _httpClient;
    private readonly IConfiguration _configuration;
    private readonly ILogger<HubIdentityClient> _logger;
    private readonly HubIdentitySubjectCache _subjectCache;
    private readonly HubIdentityHintCookieService? _identityHintCookie;
    private const string IdentityUnavailableMessage = "Identity is unavailable right now. Try again later.";

    public HubIdentityClient(
        HttpClient httpClient,
        IConfiguration configuration,
        ILogger<HubIdentityClient>? logger = null,
        HubIdentitySubjectCache? subjectCache = null,
        HubIdentityHintCookieService? identityHintCookie = null)
    {
        _httpClient = httpClient;
        _configuration = configuration;
        _logger = logger ?? NullLogger<HubIdentityClient>.Instance;
        _subjectCache = subjectCache ?? new HubIdentitySubjectCache();
        _identityHintCookie = identityHintCookie;
    }

    private string BaseUrl =>
        (_configuration["IDENTITY_SERVICE_BASE_URL"] ?? "http://chummer-run-identity:8080").TrimEnd('/');

    private string? AdminKey =>
        string.IsNullOrWhiteSpace(_configuration["IDENTITY_ADMIN_KEY"])
            ? null
            : _configuration["IDENTITY_ADMIN_KEY"]!.Trim();

    private TimeSpan SubjectCacheTtl
    {
        get
        {
            if (int.TryParse(_configuration["CHUMMER_IDENTITY_SUBJECT_CACHE_SECONDS"], out int seconds))
            {
                seconds = Math.Clamp(seconds, 0, 300);
                return TimeSpan.FromSeconds(seconds);
            }

            return TimeSpan.FromSeconds(30);
        }
    }

    public Task<AuthenticatedHubSubject> RequireSubjectAsync(
        HttpRequest request,
        CancellationToken cancellationToken)
        => ResolveSubjectAsync(request, allowCachedSubject: true, cancellationToken);

    public Task<AuthenticatedHubSubject> RequireFreshSubjectAsync(
        HttpRequest request,
        CancellationToken cancellationToken)
        => ResolveSubjectAsync(request, allowCachedSubject: false, cancellationToken);

    public async Task<bool> SendContactAsync(ContactMessage message, CancellationToken cancellationToken)
    {
        if (AdminKey is null || message.ValidationError() is not null)
            return false;

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{BaseUrl}/api/v1/identity/email/contact")
        {
            Content = JsonContent.Create(message)
        };
        request.Headers.Add("X-Identity-Admin-Key", AdminKey);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            using var response = await _httpClient.SendAsync(request, deadline.Token);
            return response.StatusCode == HttpStatusCode.NoContent;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            _logger.LogWarning("Could not confirm contact message delivery.");
            return false;
        }
    }

    public async Task<IdentitySubjectErasureResponse> EraseSubjectAsync(
        string subjectId,
        CancellationToken cancellationToken)
    {
        string normalizedSubject = string.IsNullOrWhiteSpace(subjectId)
            ? throw new ArgumentException("subjectId is required.", nameof(subjectId))
            : subjectId.Trim();
        if (AdminKey is null)
        {
            _logger.LogError("Hub cannot complete account erasure because IDENTITY_ADMIN_KEY is missing.");
            throw new HubRequestAuthException(
                StatusCodes.Status503ServiceUnavailable,
                "Account erasure is unavailable right now. Try again later.");
        }

        HttpResponseMessage response;
        try
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Delete,
                $"{BaseUrl}/api/v1/identity/subjects/{Uri.EscapeDataString(normalizedSubject)}");
            request.Headers.Add("X-Identity-Admin-Key", AdminKey);
            response = await _httpClient.SendAsync(request, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Identity erasure request failed for the authenticated subject.");
            throw new HubRequestAuthException(
                StatusCodes.Status503ServiceUnavailable,
                "Account erasure is unavailable right now. Try again later.");
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Identity erasure request timed out for the authenticated subject.");
            throw new HubRequestAuthException(
                StatusCodes.Status503ServiceUnavailable,
                "Account erasure is unavailable right now. Try again later.");
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                string detail = await SafeReadBodyAsync(response, cancellationToken);
                _logger.LogError(
                    "Identity erasure returned status {StatusCode}. Detail: {Detail}",
                    (int)response.StatusCode,
                    string.IsNullOrWhiteSpace(detail) ? "<empty>" : detail);
                throw new HubRequestAuthException(
                    StatusCodes.Status503ServiceUnavailable,
                    "Account erasure is unavailable right now. Try again later.");
            }

            try
            {
                IdentitySubjectErasureResponse? result =
                    await response.Content.ReadFromJsonAsync<IdentitySubjectErasureResponse>(cancellationToken: cancellationToken);
                if (result is null)
                {
                    throw new System.Text.Json.JsonException("Identity erasure returned an empty payload.");
                }

                _subjectCache.RemoveSubject(BaseUrl, normalizedSubject);
                return result;
            }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or NotSupportedException)
            {
                _logger.LogError(ex, "Identity erasure returned an unreadable payload.");
                throw new HubRequestAuthException(
                    StatusCodes.Status503ServiceUnavailable,
                    "Account erasure is unavailable right now. Try again later.");
            }
        }
    }

    private async Task<AuthenticatedHubSubject> ResolveSubjectAsync(
        HttpRequest request,
        bool allowCachedSubject,
        CancellationToken cancellationToken)
    {
        var accessToken = ExtractBearerToken(request);
        if (TryResolveLocalSeededSubject(request, accessToken, out AuthenticatedHubSubject? localSubject))
        {
            return localSubject!;
        }

        if (allowCachedSubject
            && _subjectCache.TryGet(BaseUrl, accessToken, out AuthenticatedHubSubject? cachedSubject))
        {
            return cachedSubject!;
        }

        IdentityIntrospectionResponse introspection;
        try
        {
            introspection = await IntrospectAsync(accessToken, cancellationToken);
        }
        catch (HubRequestAuthException ex) when (!allowCachedSubject
            && ex.StatusCode == StatusCodes.Status401Unauthorized)
        {
            _subjectCache.Remove(BaseUrl, accessToken);
            throw;
        }

        if (!introspection.Active || string.IsNullOrWhiteSpace(introspection.SubjectId))
        {
            if (!allowCachedSubject)
            {
                _subjectCache.Remove(BaseUrl, accessToken);
            }

            throw new HubRequestAuthException(StatusCodes.Status401Unauthorized, "active identity session required.");
        }

        var profile = await TryGetSubjectAsync(introspection.SubjectId!, cancellationToken);
        AuthenticatedHubSubject subject = new(
            introspection.SubjectId!,
            profile?.DisplayName,
            profile?.Email,
            introspection.Roles ?? Array.Empty<string>(),
            accessToken);
        _subjectCache.Set(BaseUrl, accessToken, subject, SubjectCacheTtl);
        return subject;
    }

    public async Task<AuthenticatedHubSubject> RequireMatchingSubjectAsync(
        HttpRequest request,
        string? claimedSubjectId,
        CancellationToken cancellationToken)
    {
        var subject = await RequireSubjectAsync(request, cancellationToken);
        var claimed = string.IsNullOrWhiteSpace(claimedSubjectId) ? null : claimedSubjectId.Trim();
        if (claimed is not null && !string.Equals(claimed, subject.SubjectId, StringComparison.OrdinalIgnoreCase))
        {
            throw new HubRequestAuthException(StatusCodes.Status403Forbidden, "subject mismatch for authenticated session.");
        }

        return subject;
    }

    public bool TryGetFallbackSubject(HttpRequest request, out AuthenticatedHubSubject? subject)
    {
        subject = null;
        if (!TryExtractBearerToken(request, out string? accessToken) || string.IsNullOrWhiteSpace(accessToken))
        {
            return false;
        }

        if (TryResolveLocalSeededSubject(request, accessToken, out subject))
        {
            return true;
        }

        if (_subjectCache.TryGet(BaseUrl, accessToken, out subject))
        {
            return true;
        }

        if (_identityHintCookie?.TryRead(request, out subject) == true)
        {
            return true;
        }

        subject = null;
        return false;
    }

    private async Task<IdentityIntrospectionResponse> IntrospectAsync(string accessToken, CancellationToken cancellationToken)
    {
        HttpResponseMessage response;
        try
        {
            response = await _httpClient.PostAsJsonAsync(
                $"{BaseUrl}/api/v1/identity/introspect",
                new IdentityIntrospectionRequest(accessToken),
                cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Identity introspection request failed.");
            throw new HubRequestAuthException(StatusCodes.Status503ServiceUnavailable, IdentityUnavailableMessage);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Identity introspection request timed out.");
            throw new HubRequestAuthException(StatusCodes.Status503ServiceUnavailable, IdentityUnavailableMessage);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.BadRequest)
                {
                    throw new HubRequestAuthException(StatusCodes.Status401Unauthorized, "active identity session required.");
                }

                if (response.StatusCode is HttpStatusCode.TooManyRequests
                    or HttpStatusCode.BadGateway
                    or HttpStatusCode.ServiceUnavailable
                    or HttpStatusCode.GatewayTimeout
                    || (int)response.StatusCode >= 500)
                {
                    var detail = await SafeReadBodyAsync(response, cancellationToken);
                    _logger.LogWarning(
                        "Identity introspection returned status {StatusCode}. Detail: {Detail}",
                        (int)response.StatusCode,
                        string.IsNullOrWhiteSpace(detail) ? "<empty>" : detail);
                    throw new HubRequestAuthException(StatusCodes.Status503ServiceUnavailable, IdentityUnavailableMessage);
                }

                throw new HubRequestAuthException(StatusCodes.Status401Unauthorized, "identity introspection failed.");
            }

            try
            {
                var payload = await response.Content.ReadFromJsonAsync<IdentityIntrospectionResponse>(cancellationToken: cancellationToken);
                return payload ?? new IdentityIntrospectionResponse(false, null, null, null, null);
            }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or NotSupportedException)
            {
                _logger.LogWarning(ex, "Identity introspection returned an unreadable payload.");
                throw new HubRequestAuthException(StatusCodes.Status503ServiceUnavailable, IdentityUnavailableMessage);
            }
        }
    }

    private async Task<IdentitySubjectResponse?> TryGetSubjectAsync(string subjectId, CancellationToken cancellationToken)
    {
        HttpResponseMessage response;
        try
        {
            response = await _httpClient.GetAsync(
                $"{BaseUrl}/api/v1/identity/subjects/{Uri.EscapeDataString(subjectId)}",
                cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Identity subject lookup failed for {SubjectId}.", subjectId);
            return null;
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Identity subject lookup timed out for {SubjectId}.", subjectId);
            return null;
        }

        using (response)
        {
            if (response.StatusCode == HttpStatusCode.NotFound || !response.IsSuccessStatusCode)
            {
                if ((int)response.StatusCode >= 500)
                {
                    var detail = await SafeReadBodyAsync(response, cancellationToken);
                    _logger.LogWarning(
                        "Identity subject lookup for {SubjectId} returned status {StatusCode}. Detail: {Detail}",
                        subjectId,
                        (int)response.StatusCode,
                        string.IsNullOrWhiteSpace(detail) ? "<empty>" : detail);
                }

                return null;
            }

            try
            {
                return await response.Content.ReadFromJsonAsync<IdentitySubjectResponse>(cancellationToken: cancellationToken);
            }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or NotSupportedException)
            {
                _logger.LogWarning(ex, "Identity subject lookup for {SubjectId} returned an unreadable payload.", subjectId);
                return null;
            }
        }
    }

    private static string ExtractBearerToken(HttpRequest request)
    {
        if (!TryExtractBearerToken(request, out string? accessToken) || string.IsNullOrWhiteSpace(accessToken))
        {
            throw new HubRequestAuthException(StatusCodes.Status401Unauthorized, "bearer access token required.");
        }

        return accessToken;
    }

    private static bool TryExtractBearerToken(HttpRequest? request, out string? accessToken)
    {
        accessToken = null;
        if (request is null)
        {
            return false;
        }

        var header = request.Headers.Authorization.ToString();
        if (!string.IsNullOrWhiteSpace(header)
            && header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            var token = header["Bearer ".Length..].Trim();
            if (!string.IsNullOrWhiteSpace(token))
            {
                accessToken = token;
                return true;
            }
        }

        if (request.Cookies.TryGetValue(HubBrowserAuthConstants.AccessTokenCookieName, out var cookieToken)
            && !string.IsNullOrWhiteSpace(cookieToken))
        {
            accessToken = cookieToken.Trim();
            return true;
        }

        return false;
    }

    private bool TryResolveLocalSeededSubject(HttpRequest request, string accessToken, out AuthenticatedHubSubject? subject)
    {
        subject = null;
        if (!IsLoopbackRequest(request))
        {
            return false;
        }

        string configuredToken = (_configuration["CHUMMER_LOCAL_E2E_ACCESS_TOKEN"] ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(configuredToken)
            || !string.Equals(configuredToken, accessToken, StringComparison.Ordinal))
        {
            return false;
        }

        string subjectId = (_configuration["CHUMMER_LOCAL_E2E_SUBJECT_ID"] ?? "subject.demo").Trim();
        if (string.IsNullOrWhiteSpace(subjectId))
        {
            subjectId = "subject.demo";
        }

        string? displayName = TrimToNull(_configuration["CHUMMER_LOCAL_E2E_DISPLAY_NAME"]) ?? "Runner Demo";
        string? email = TrimToNull(_configuration["CHUMMER_LOCAL_E2E_EMAIL"]) ?? "runner@example.invalid";
        IReadOnlyList<string> roles = ParseRoles(_configuration["CHUMMER_LOCAL_E2E_ROLES"]);

        subject = new AuthenticatedHubSubject(
            subjectId,
            displayName,
            email,
            roles,
            accessToken);
        return true;
    }

    private static bool IsLoopbackRequest(HttpRequest request)
    {
        if (request.HttpContext.Connection.RemoteIpAddress is { } remoteIp && IPAddress.IsLoopback(remoteIp))
        {
            return true;
        }

        string host = request.Host.Host?.Trim() ?? string.Empty;
        return string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
            || string.Equals(host, "127.0.0.1", StringComparison.OrdinalIgnoreCase)
            || string.Equals(host, "::1", StringComparison.OrdinalIgnoreCase);
    }

    private static IReadOnlyList<string> ParseRoles(string? configured)
    {
        if (string.IsNullOrWhiteSpace(configured))
        {
            return ["player"];
        }

        string[] roles = configured
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(static role => !string.IsNullOrWhiteSpace(role))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return roles.Length == 0 ? ["player"] : roles;
    }

    private static string? TrimToNull(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static async Task<string> SafeReadBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            return await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch
        {
            return string.Empty;
        }
    }
}
