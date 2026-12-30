using CallCadence.Domain.OAuth;
using CallCadence.Infrastructure.ApiCall;
using CallCadence.Infrastructure.OAuth;
using Microsoft.EntityFrameworkCore;

namespace CallCadence.Application.OAuth;

public interface IOAuthConfigurationService
{
    Task<IReadOnlyList<OAuthConfigurationDto>> GetAllAsync();
    Task<OAuthConfigurationDto?> GetByIdAsync(Guid id);
    Task<bool> ExistsAsync(Guid id);
    Task<OAuthConfigurationDto> CreateAsync(UpsertOAuthConfigurationRequest request);
    Task<OAuthConfigurationDto?> UpdateAsync(Guid id, UpsertOAuthConfigurationRequest request);
    Task<OAuthDeleteResult> DeleteAsync(Guid id);
}

public enum OAuthDeleteResult
{
    Deleted,
    NotFound,
    InUse
}

/// <summary>
/// Manages stored OAuth2/OIDC configurations.
/// </summary>
public sealed class OAuthConfigurationService : IOAuthConfigurationService
{
    private readonly CallCadenceDbContext _dbContext;
    private readonly ISecretProtector _secretProtector;

    public OAuthConfigurationService(CallCadenceDbContext dbContext, ISecretProtector secretProtector)
    {
        _dbContext = dbContext;
        _secretProtector = secretProtector;
    }

    public async Task<IReadOnlyList<OAuthConfigurationDto>> GetAllAsync()
    {
        var configurations = await _dbContext.OAuthConfigurations.AsNoTracking().OrderBy(c => c.Name).ToListAsync();
        return configurations.Select(Map).ToList();
    }

    public async Task<OAuthConfigurationDto?> GetByIdAsync(Guid id)
    {
        var configuration = await _dbContext.OAuthConfigurations.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id);
        return configuration is null ? null : Map(configuration);
    }

    public Task<bool> ExistsAsync(Guid id) => _dbContext.OAuthConfigurations.AnyAsync(c => c.Id == id);

    public async Task<OAuthConfigurationDto> CreateAsync(UpsertOAuthConfigurationRequest request)
    {
        var configuration = new OAuthConfiguration { Id = Guid.NewGuid(), CreatedAt = DateTime.UtcNow };
        await ApplyAsync(configuration, request, isNew: true);
        _dbContext.OAuthConfigurations.Add(configuration);
        await _dbContext.SaveChangesAsync();
        return Map(configuration);
    }

    public async Task<OAuthConfigurationDto?> UpdateAsync(Guid id, UpsertOAuthConfigurationRequest request)
    {
        var configuration = await _dbContext.OAuthConfigurations.FirstOrDefaultAsync(c => c.Id == id);
        if (configuration is null)
        {
            return null;
        }

        await ApplyAsync(configuration, request, isNew: false);
        await _dbContext.SaveChangesAsync();
        return Map(configuration);
    }

    public async Task<OAuthDeleteResult> DeleteAsync(Guid id)
    {
        var configuration = await _dbContext.OAuthConfigurations.FirstOrDefaultAsync(c => c.Id == id);
        if (configuration is null)
        {
            return OAuthDeleteResult.NotFound;
        }

        if (await _dbContext.ApiCalls.AnyAsync(a => a.OAuthConfigurationId == id))
        {
            return OAuthDeleteResult.InUse;
        }

        _dbContext.OAuthConfigurations.Remove(configuration);
        await _dbContext.SaveChangesAsync();
        return OAuthDeleteResult.Deleted;
    }

    private async Task ApplyAsync(OAuthConfiguration configuration, UpsertOAuthConfigurationRequest request, bool isNew)
    {
        var type = request.AuthenticationType;
        if (!Enum.IsDefined(type))
        {
            throw new ArgumentException("Unknown authentication type.");
        }

        var name = Required(request.Name, "Name", 100);
        var clientId = Required(request.ClientId, "Client ID", 200);
        var authority = OptionalUrl(request.Authority, "Authority");
        var tokenEndpoint = OptionalUrl(request.TokenEndpoint, "Token endpoint");
        if (authority is null && tokenEndpoint is null)
        {
            throw new ArgumentException("Provide either an Authority or a Token endpoint.");
        }

        var username = type == OAuthAuthenticationType.UsernameAppPassword
            ? Required(request.Username, "Username", 200)
            : null;
        var scope = string.IsNullOrWhiteSpace(request.Scope) ? null : request.Scope.Trim();
        if (scope?.Length > 1000)
        {
            throw new ArgumentException("Scope cannot exceed 1000 characters.");
        }

        if (await _dbContext.OAuthConfigurations.AnyAsync(c => c.Name == name && c.Id != configuration.Id))
        {
            throw new ArgumentException($"An OAuth configuration named '{name}' already exists.");
        }

        if (!string.IsNullOrWhiteSpace(request.Secret))
        {
            if (request.Secret.Length > 2000)
            {
                throw new ArgumentException("Secret cannot exceed 2000 characters.");
            }

            configuration.EncryptedSecret = _secretProtector.Protect(request.Secret, configuration.Id);
        }
        else if (isNew
                 || type != configuration.AuthenticationType
                 || authority != configuration.Authority
                 || tokenEndpoint != configuration.TokenEndpoint)
        {
            // Never send a stored secret to a new destination without it being re-entered.
            throw new ArgumentException(
                "A secret is required for new configurations and when the type, authority or token endpoint changes.");
        }

        configuration.Name = name;
        configuration.AuthenticationType = type;
        configuration.Authority = authority;
        configuration.TokenEndpoint = tokenEndpoint;
        configuration.ClientId = clientId;
        configuration.Username = username;
        configuration.Scope = scope;
        // Also invalidates cached tokens, whose cache key includes this value.
        configuration.ModifiedAt = DateTime.UtcNow;
    }

    private static string Required(string? value, string field, int maxLength)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            throw new ArgumentException($"{field} is required.");
        }

        if (trimmed.Length > maxLength)
        {
            throw new ArgumentException($"{field} cannot exceed {maxLength} characters.");
        }

        return trimmed;
    }

    private static string? OptionalUrl(string? value, string field)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        if (trimmed.Length > 2000
            || !Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException($"{field} must be an absolute http(s) URL.");
        }

        return trimmed;
    }

    private static OAuthConfigurationDto Map(OAuthConfiguration configuration) => new()
    {
        Id = configuration.Id,
        Name = configuration.Name,
        AuthenticationType = configuration.AuthenticationType,
        Authority = configuration.Authority,
        TokenEndpoint = configuration.TokenEndpoint,
        ClientId = configuration.ClientId,
        Username = configuration.Username,
        Scope = configuration.Scope,
        CreatedAt = configuration.CreatedAt,
        ModifiedAt = configuration.ModifiedAt
    };
}
