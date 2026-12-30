using CallCadence.Domain.OAuth;

namespace CallCadence.Application.OAuth;

/// <summary>
/// DTO for stored OAuth2/OIDC configurations. Secrets are never returned.
/// </summary>
public sealed class OAuthConfigurationDto
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public OAuthAuthenticationType AuthenticationType { get; set; }
    public string? Authority { get; set; }
    public string? TokenEndpoint { get; set; }
    public string ClientId { get; set; } = string.Empty;
    public string? Username { get; set; }
    public string? Scope { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime ModifiedAt { get; set; }
}
