namespace CallCadence.Domain.OAuth;

/// <summary>
/// How CallCadence authenticates against the token endpoint. All types use the
/// <c>client_credentials</c> grant.
/// </summary>
public enum OAuthAuthenticationType
{
    /// <summary>Sends client_id, username and password (application password).</summary>
    UsernameAppPassword = 1,

    /// <summary>Sends client_id and a client_secret of base64("username:app-password").</summary>
    EncodedSecret = 2,

    /// <summary>Sends client_id and the provider-issued client_secret.</summary>
    ClientSecret = 3
}
