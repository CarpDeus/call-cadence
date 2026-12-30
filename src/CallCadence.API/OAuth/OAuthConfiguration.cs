namespace CallCadence.Domain.OAuth;

/// <summary>
/// A reusable OAuth2/OIDC client configuration that can be shared by several API calls.
/// </summary>
public sealed class OAuthConfiguration
{
    public long PkId { get; set; }
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public OAuthAuthenticationType AuthenticationType { get; set; }
    public string? Authority { get; set; }
    public string? TokenEndpoint { get; set; }
    public string ClientId { get; set; } = string.Empty;
    public string? Username { get; set; }
    public string EncryptedSecret { get; set; } = string.Empty;
    public string? Scope { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime ModifiedAt { get; set; }
}
