using CallCadence.Domain.OAuth;

namespace CallCadence.Application.OAuth;

/// <summary>
/// Request to create or update an OAuth2/OIDC configuration.
/// </summary>
public sealed class UpsertOAuthConfigurationRequest
{
    public string Name { get; set; } = string.Empty;
    public OAuthAuthenticationType AuthenticationType { get; set; } = OAuthAuthenticationType.ClientSecret;

    /// <summary>OIDC issuer URL, used for discovery when <see cref="TokenEndpoint"/> is blank.</summary>
    public string? Authority { get; set; }

    public string? TokenEndpoint { get; set; }
    public string ClientId { get; set; } = string.Empty;
    public string? Username { get; set; }

    /// <summary>
    /// Application password, encoded secret or client secret, depending on the type.
    /// Leave null on update to keep the stored value.
    /// </summary>
    public string? Secret { get; set; }

    public string? Scope { get; set; }
}
