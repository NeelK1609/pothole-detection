using System.Security.Cryptography;
using System.Text;

namespace Pothole.Api.Auth;

/// <summary>
/// Device API keys look like <c>pk_{8-char prefix}.{secret}</c>. The prefix is stored in plain
/// text for lookup; only a SHA-256 hash of the whole key is stored. SHA-256 (not a slow KDF)
/// is appropriate because the secret is 256 bits of random data, not a human password.
/// </summary>
public static class ApiKeys
{
    public const string Scheme = "pk_";
    public const int PrefixLength = 8;

    public static (string Key, string Prefix, string Hash) Generate()
    {
        var prefix = Base64Url(RandomNumberGenerator.GetBytes(6))[..PrefixLength].ToLowerInvariant();
        var secret = Base64Url(RandomNumberGenerator.GetBytes(32));
        var key = $"{Scheme}{prefix}.{secret}";
        return (key, prefix, Hash(key));
    }

    public static bool TryGetPrefix(string? key, out string prefix)
    {
        prefix = string.Empty;
        if (string.IsNullOrEmpty(key) || !key.StartsWith(Scheme, StringComparison.Ordinal))
            return false;
        var dot = key.IndexOf('.');
        if (dot != Scheme.Length + PrefixLength || dot == key.Length - 1)
            return false;
        prefix = key.Substring(Scheme.Length, PrefixLength);
        return true;
    }

    public static string Hash(string key) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();

    public static bool Matches(string key, string expectedHash)
    {
        var actual = Encoding.ASCII.GetBytes(Hash(key));
        var expected = Encoding.ASCII.GetBytes(expectedHash);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
