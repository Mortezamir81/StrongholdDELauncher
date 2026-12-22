namespace StrongholdLauncher.Core.Security;

public static class PathSafety
{
    private static readonly char[] ForbiddenChars = ['\0', ':', '*', '?', '"', '<', '>', '|'];

    /// <summary>
    /// Normalizes and validates a relative path (forward slashes). Rejects absolute paths,
    /// drive prefixes, ADS streams, control chars, and traversal segments ("..").
    /// </summary>
    public static bool TryNormalizeRelative(string rawPath, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(rawPath))
            return false;

        var s = rawPath.Replace('\\', '/').Trim();
        if (s.StartsWith('/') || s.IndexOfAny(ForbiddenChars) >= 0)
            return false;
        if (s.Any(c => c < 32))
            return false;

        var parts = s.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
            return false;

        foreach (var p in parts)
        {
            if (p == "." || p == "..")
                return false;
            if (p.EndsWith('.') || p.EndsWith(' '))
                return false;
        }

        normalized = string.Join('/', parts);
        return true;
    }

    /// <summary>
    /// Resolves a relative path safely under rootDir, verifying the canonical path stays inside rootDir
    /// and does not traverse any directory reparse point / symlink.
    /// </summary>
    public static string ResolveUnderRoot(string rootDir, string relativePath)
    {
        if (!TryNormalizeRelative(relativePath, out var cleanRel))
            throw new InvalidOperationException($"Unsafe relative path rejected: '{relativePath}'");

        var rootFull = Path.GetFullPath(rootDir);
        if (!rootFull.EndsWith(Path.DirectorySeparatorChar))
            rootFull += Path.DirectorySeparatorChar;

        var combined = Path.GetFullPath(Path.Combine(rootFull, cleanRel.Replace('/', Path.DirectorySeparatorChar)));
        if (!combined.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Path escapes target directory: '{relativePath}'");

        // Ensure no existing parent directory inside rootDir is a symlink/reparse point
        var check = Path.GetDirectoryName(combined);
        while (check != null && check.Length >= rootFull.TrimEnd(Path.DirectorySeparatorChar).Length)
        {
            if (Directory.Exists(check))
            {
                var attrs = File.GetAttributes(check);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException($"Refusing to traverse reparse point: '{check}'");
            }
            var parent = Path.GetDirectoryName(check);
            if (parent == check) break;
            check = parent;
        }

        return combined;
    }

    public static bool IsSafeIdentifier(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Length > 64)
            return false;
        foreach (var c in raw)
        {
            bool ok = (c >= 'a' && c <= 'z') ||
                      (c >= 'A' && c <= 'Z') ||
                      (c >= '0' && c <= '9') ||
                      c is '-' or '_' or '.';
            if (!ok) return false;
        }
        return !raw.Contains("..");
    }

    public static bool IsSafeSha256Hex(string hex)
    {
        if (string.IsNullOrEmpty(hex) || hex.Length != 64)
            return false;
        foreach (var c in hex)
        {
            bool ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
            if (!ok) return false;
        }
        return true;
    }
}
