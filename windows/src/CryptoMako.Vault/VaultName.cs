namespace CryptoMako.Vault;

/// <summary>Thrown for cleartext names that break the shared vault name rules.</summary>
public sealed class InvalidVaultNameException : IOException
{
    public InvalidVaultNameException(string reason) : base("invalid vault name: " + reason) { }
}

/// <summary>
/// Cleartext name rules shared with the macOS, Linux and iOS clients. A decrypted
/// name is authentic, not safe: anyone holding the vault key can encrypt "..", a
/// slash or control characters. Such names are never listed and never written
/// (fail closed). On Windows, characters that are path separators or reserved in
/// file names (\ : * ? " &lt; &gt; |) are rejected too; ':' would otherwise open an
/// alternate data stream and '\' would escape the folder.
/// </summary>
public static class VaultName
{
    private const string WindowsReserved = "\\:*?\"<>|";

    /// <summary>Why <paramref name="name"/> is not allowed, or null when it is fine.</summary>
    public static string? Problem(string? name, bool windowsRules)
    {
        if (string.IsNullOrEmpty(name)) return "name is empty";
        if (name is "." or "..") return "name is \".\" or \"..\"";
        foreach (var ch in name)
        {
            if (ch == '/') return "name contains \"/\"";
            // C0 (incl. NUL), DEL, C1.
            if (ch < 0x20 || (ch >= 0x7F && ch <= 0x9F)) return "name contains NUL or a control character";
            if (windowsRules && WindowsReserved.IndexOf(ch) >= 0)
                return $"name contains \"{ch}\", which Windows does not allow in file names";
        }
        return null;
    }

    /// <summary>Windows rules apply when running on Windows.</summary>
    public static string? Problem(string? name) => Problem(name, OperatingSystem.IsWindows());

    public static bool IsValid(string? name, bool windowsRules) => Problem(name, windowsRules) is null;

    public static void Validate(string? name, bool windowsRules)
    {
        var problem = Problem(name, windowsRules);
        if (problem is not null) throw new InvalidVaultNameException(problem);
    }

    public static void Validate(string? name) => Validate(name, OperatingSystem.IsWindows());
}
