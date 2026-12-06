using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace OmlTerminal.Core.Services;

/// <summary>The one folder the built-in file servers hand out. Every name a client sends goes through here.</summary>
public static class SharedFolder
{
    private static StringComparison Comparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static readonly string[] Devices = ["CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"];

    /// <summary>The real path for a client's name ('/' separated, taken from the folder's top), or null when it leaves
    /// the folder, passes through a link, or on Windows names a device or a hidden data stream.</summary>
    public static string? Resolve(string root, string relative)
    {
        if (relative.Contains('\0')) return null;
        var top = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var name = relative.Replace('\\', '/').TrimStart('/');
        if (OperatingSystem.IsWindows() && name.Split('/', StringSplitOptions.RemoveEmptyEntries).Any(part =>
                part.Contains(':') || Devices.Contains(part.Split('.')[0].TrimEnd(), StringComparer.OrdinalIgnoreCase))) return null;
        string full;
        try { full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(top, name.Replace('/', Path.DirectorySeparatorChar)))); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
        if (!full.Equals(top, Comparison) && !full.StartsWith(top + Path.DirectorySeparatorChar, Comparison)) return null;
        // A link inside the folder could point anywhere, so none is followed.
        for (var current = full; current.Length > top.Length; current = Path.GetDirectoryName(current)!)
            if (new FileInfo(current).LinkTarget is not null) return null;
        return full;
    }

    /// <summary>The client's view of a real path: "/" for the folder itself.</summary>
    public static string Virtual(string root, string real)
    {
        var relative = Path.GetRelativePath(Path.GetFullPath(root), real).Replace('\\', '/');
        return relative == "." ? "/" : "/" + relative;
    }
}

/// <summary>Sign-in checks for the file servers: constant-time comparison, and an address that keeps guessing waits.</summary>
public sealed class SignInGuard(int allowed = 5, TimeSpan? window = null)
{
    private readonly TimeSpan _window = window ?? TimeSpan.FromMinutes(5);
    private readonly ConcurrentDictionary<IPAddress, (int Failures, DateTime First)> _failures = new();

    public bool IsBlocked(IPAddress from) =>
        _failures.TryGetValue(from, out var f) && f.Failures >= allowed && DateTime.UtcNow - f.First < _window;

    public bool Check(IPAddress from, string? user, string? password, string expectedUser, string expectedPassword)
    {
        if (IsBlocked(from)) return false;
        // Both are always compared, so the answer takes as long for a wrong name as for a wrong password.
        var right = Same(user, expectedUser) & Same(password, expectedPassword);
        if (right) _failures.TryRemove(from, out _);
        else _failures.AddOrUpdate(from, _ => (1, DateTime.UtcNow),
            (_, f) => DateTime.UtcNow - f.First >= _window ? (1, DateTime.UtcNow) : (f.Failures + 1, f.First));
        return right;
    }

    private static bool Same(string? given, string expected) => CryptographicOperations.FixedTimeEquals(
        SHA256.HashData(Encoding.UTF8.GetBytes(given ?? "")), SHA256.HashData(Encoding.UTF8.GetBytes(expected)));
}
