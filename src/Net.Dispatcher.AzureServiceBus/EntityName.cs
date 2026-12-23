using System.Security.Cryptography;
using System.Text;

namespace Net.Dispatcher;

/// <summary>
/// The name of a subscription or a rule: Azure allows 50 letters, digits, periods, hyphens and underscores, with a letter
/// or digit at both ends. Another name is shortened to its end, and gets a hash to keep it unique.
/// </summary>
internal static class EntityName
{
    private const int MaxLength = 50;
    private const int HashLength = 8;

    public static string Of(string name)
    {
        if (name.Length <= MaxLength && name.All(IsAllowed) && char.IsAsciiLetterOrDigit(name[0]) && char.IsAsciiLetterOrDigit(name[^1])) return name;

        var allowed = new string([.. name.Select(character => IsAllowed(character) ? character : '.')]);
        var end = allowed.Length > MaxLength - HashLength - 1 ? allowed[^(MaxLength - HashLength - 1)..] : allowed;
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(name)))[..HashLength];
        return $"{end.TrimStart('.', '-', '_')}-{hash}".TrimStart('-');
    }

    private static bool IsAllowed(char character) => char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_';
}
