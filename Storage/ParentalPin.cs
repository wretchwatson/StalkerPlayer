using System.Security.Cryptography;

namespace StalkerPlayer.Storage;

/// <summary>
/// Ebeveyn kilidi PIN özeti: PBKDF2-SHA256, format `v1$<iterasyon>$<tuz b64>$<özet b64>`.
/// PIN 4–8 rakam. Bu bir çocuk kilididir, güvenlik sınırı değildir; özet kullanıcı
/// verisinde durur (IPTVnator parental-lock sözleşmesiyle aynı yaklaşım).
/// </summary>
public static class ParentalPin
{
    private const int Iterations = 100_000;
    private const int SaltBytes = 16;
    private const int HashBytes = 32;

    public static bool IsValidPin(string? pin) =>
        pin is { Length: >= 4 and <= 8 } && pin.All(char.IsDigit);

    public static string Hash(string pin)
    {
        if (!IsValidPin(pin))
            throw new ArgumentException("PIN 4–8 rakam olmalı.", nameof(pin));

        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var hash = Rfc2898DeriveBytes.Pbkdf2(pin, salt, Iterations, HashAlgorithmName.SHA256, HashBytes);
        return $"v1${Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    public static bool Verify(string pin, string stored)
    {
        if (string.IsNullOrEmpty(pin) || string.IsNullOrEmpty(stored))
            return false;

        var parts = stored.Split('$');
        if (parts.Length != 4 || parts[0] != "v1" ||
            !int.TryParse(parts[1], out var iterations) || iterations <= 0)
            return false;

        try
        {
            var salt = Convert.FromBase64String(parts[2]);
            var expected = Convert.FromBase64String(parts[3]);
            if (salt.Length == 0 || expected.Length == 0)
                return false;

            var actual = Rfc2898DeriveBytes.Pbkdf2(
                pin, salt, iterations, HashAlgorithmName.SHA256, expected.Length);
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
