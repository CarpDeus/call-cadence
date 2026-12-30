using System.Security.Cryptography;
using System.Text;

namespace CallCadence.Infrastructure.OAuth;

public interface ISecretProtector
{
    string Protect(string plainText, Guid ownerId);
    string Unprotect(string protectedText, Guid ownerId);
}

/// <summary>
/// AES-256-GCM encryption using a key derived from the <c>OAuth:EncryptionKey</c> setting.
/// The owner ID is authenticated, so a ciphertext cannot be moved to another record.
/// </summary>
public sealed class SecretProtector : ISecretProtector
{
    public const string KeySetting = "OAuth:EncryptionKey";
    private const int MinimumKeyLength = 32;
    private const int NonceSize = 12;
    private const int TagSize = 16;

    private readonly IConfiguration _configuration;

    public SecretProtector(IConfiguration configuration)
    {
        _configuration = configuration;
    }

    public string Protect(string plainText, Guid ownerId)
    {
        var plain = Encoding.UTF8.GetBytes(plainText);
        var output = new byte[NonceSize + TagSize + plain.Length];
        var nonce = output.AsSpan(0, NonceSize);
        RandomNumberGenerator.Fill(nonce);

        using var aes = new AesGcm(GetKey(), TagSize);
        aes.Encrypt(nonce, plain, output.AsSpan(NonceSize + TagSize), output.AsSpan(NonceSize, TagSize), ownerId.ToByteArray());
        return Convert.ToBase64String(output);
    }

    public string Unprotect(string protectedText, Guid ownerId)
    {
        using var aes = new AesGcm(GetKey(), TagSize);
        try
        {
            var data = Convert.FromBase64String(protectedText);
            var plain = new byte[data.Length - NonceSize - TagSize];
            aes.Decrypt(
                data.AsSpan(0, NonceSize),
                data.AsSpan(NonceSize + TagSize),
                data.AsSpan(NonceSize, TagSize),
                plain,
                ownerId.ToByteArray());
            return Encoding.UTF8.GetString(plain);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or OverflowException)
        {
            throw new InvalidOperationException(
                $"The stored OAuth secret could not be decrypted. Check that {KeySetting} has not changed, or re-enter the secret.",
                ex);
        }
    }

    private byte[] GetKey()
    {
        var key = _configuration[KeySetting];
        if (string.IsNullOrWhiteSpace(key) || key.Length < MinimumKeyLength)
        {
            throw new InvalidOperationException(
                $"{KeySetting} must be configured with at least {MinimumKeyLength} characters to use OAuth configurations.");
        }

        return SHA256.HashData(Encoding.UTF8.GetBytes(key));
    }
}
