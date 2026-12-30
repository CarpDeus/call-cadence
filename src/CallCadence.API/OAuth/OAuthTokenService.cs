using System.Collections.Concurrent;
using System.IdentityModel.Tokens.Jwt;
using System.Text.Json;
using CallCadence.Domain.OAuth;
using CallCadence.Infrastructure.ApiCall;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace CallCadence.Infrastructure.OAuth;

public interface IOAuthTokenService
{
    Task<string> GetAccessTokenAsync(Guid configurationId, CancellationToken cancellationToken = default);
}

/// <summary>
/// Obtains access tokens for stored OAuth configurations and caches them in memory until they expire.
/// </summary>
public sealed class OAuthTokenService : IOAuthTokenService
{
    public const string HttpClientName = "OAuthToken";

    // Tokens are renewed slightly early so they don't expire while a request is in flight.
    private static readonly TimeSpan MaximumExpirySkew = TimeSpan.FromSeconds(30);
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> Locks = new();

    private readonly CallCadenceDbContext _dbContext;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IMemoryCache _cache;
    private readonly ISecretProtector _secretProtector;

    public OAuthTokenService(
        CallCadenceDbContext dbContext,
        IHttpClientFactory httpClientFactory,
        IMemoryCache cache,
        ISecretProtector secretProtector)
    {
        _dbContext = dbContext;
        _httpClientFactory = httpClientFactory;
        _cache = cache;
        _secretProtector = secretProtector;
    }

    public async Task<string> GetAccessTokenAsync(Guid configurationId, CancellationToken cancellationToken = default)
    {
        var configuration = await _dbContext.OAuthConfigurations
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == configurationId, cancellationToken)
            ?? throw new InvalidOperationException($"OAuth configuration {configurationId} was not found.");

        var cacheKey = $"oauth-token:{configuration.Id}:{configuration.ModifiedAt.Ticks}";
        if (_cache.TryGetValue(cacheKey, out string? cached))
        {
            return cached!;
        }

        var gate = Locks.GetOrAdd(configuration.Id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (_cache.TryGetValue(cacheKey, out cached))
            {
                return cached!;
            }

            var requestedAt = DateTimeOffset.UtcNow;
            var (token, lifetime) = await RequestTokenAsync(configuration, cancellationToken);
            if (lifetime > TimeSpan.Zero)
            {
                var skew = TimeSpan.FromTicks(Math.Min(MaximumExpirySkew.Ticks, lifetime.Value.Ticks / 10));
                _cache.Set(cacheKey, token, requestedAt + lifetime.Value - skew);
            }

            return token;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<(string Token, TimeSpan? Lifetime)> RequestTokenAsync(
        OAuthConfiguration configuration,
        CancellationToken cancellationToken)
    {
        var client = _httpClientFactory.CreateClient(HttpClientName);
        var tokenEndpoint = configuration.TokenEndpoint
            ?? await DiscoverTokenEndpointAsync(client, configuration.Authority!, cancellationToken);
        var secret = _secretProtector.Unprotect(configuration.EncryptedSecret, configuration.Id);

        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = configuration.ClientId
        };

        if (configuration.AuthenticationType == OAuthAuthenticationType.UsernameAppPassword)
        {
            form["username"] = configuration.Username!;
            form["password"] = secret;
        }
        else
        {
            form["client_secret"] = secret;
        }

        if (!string.IsNullOrWhiteSpace(configuration.Scope))
        {
            form["scope"] = configuration.Scope;
        }

        using var response = await client.PostAsync(tokenEndpoint, new FormUrlEncodedContent(form), cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        var json = TryParseObject(body);

        if (!response.IsSuccessStatusCode)
        {
            var detail = string.Join(" - ", new[] { GetString(json, "error"), GetString(json, "error_description") }
                .Where(value => !string.IsNullOrWhiteSpace(value)));
            if (detail.Length > 500)
            {
                detail = detail[..500];
            }

            throw new InvalidOperationException(
                $"OAuth token request for '{configuration.Name}' failed with HTTP {(int)response.StatusCode}. {detail}".TrimEnd());
        }

        var token = GetString(json, "access_token");
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new InvalidOperationException(
                $"OAuth token response for '{configuration.Name}' did not contain an access_token.");
        }

        return (token, GetLifetime(json!.Value, token));
    }

    private static async Task<string> DiscoverTokenEndpointAsync(
        HttpClient client,
        string authority,
        CancellationToken cancellationToken)
    {
        const string wellKnownPath = "/.well-known/openid-configuration";
        var url = authority.TrimEnd('/');
        if (!url.EndsWith(wellKnownPath, StringComparison.OrdinalIgnoreCase))
        {
            url += wellKnownPath;
        }

        using var response = await client.GetAsync(url, cancellationToken);
        var json = TryParseObject(await response.Content.ReadAsStringAsync(cancellationToken));
        var tokenEndpoint = response.IsSuccessStatusCode ? GetString(json, "token_endpoint") : null;

        return !string.IsNullOrWhiteSpace(tokenEndpoint)
            ? tokenEndpoint
            : throw new InvalidOperationException(
                $"OIDC discovery at {url} did not return a token_endpoint (HTTP {(int)response.StatusCode}).");
    }

    // Uses expires_in, falling back to the JWT's exp claim. Null means "don't cache".
    private static TimeSpan? GetLifetime(JsonElement json, string token)
    {
        if (json.TryGetProperty("expires_in", out var expiresIn))
        {
            // Some providers return expires_in as a string.
            if (double.TryParse(expiresIn.ToString(), System.Globalization.CultureInfo.InvariantCulture, out var seconds))
            {
                return TimeSpan.FromSeconds(seconds);
            }
        }

        var handler = new JwtSecurityTokenHandler();
        if (handler.CanReadToken(token))
        {
            var validTo = handler.ReadJwtToken(token).ValidTo;
            if (validTo != DateTime.MinValue)
            {
                return validTo - DateTime.UtcNow;
            }
        }

        return null;
    }

    private static JsonElement? TryParseObject(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.ValueKind == JsonValueKind.Object ? document.RootElement.Clone() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? GetString(JsonElement? json, string property) =>
        json is { } element && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
