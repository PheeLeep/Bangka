using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace bangka_lib;

/// <summary>
/// Helpers for building shell commands safely. Every value that is interpolated
/// into a /bin/bash -c "..." string or an SSH command must go through Quote to
/// prevent command injection and word-splitting.
/// </summary>
public static class ShellUtil
{
    /// <summary>
    /// Wraps <paramref name="value"/> in POSIX single quotes so the shell treats
    /// it as a single literal argument. Embedded single quotes are escaped using
    /// the standard '\'' idiom. A null/empty value becomes an empty quoted string.
    /// </summary>
    public static string Quote(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return "''";
        return "'" + value.Replace("'", "'\\''") + "'";
    }

    // systemd unit names: letters, digits, and a small set of separators.
    // Must start with an alphanumeric so we never accept a leading '-' (which
    // would be parsed as a flag) or a path separator.
    private static readonly Regex ServiceNameRegex =
        new("^[A-Za-z0-9][A-Za-z0-9_.@-]*$", RegexOptions.Compiled);

    /// <summary>
    /// Returns true if <paramref name="name"/> is a safe systemd service name.
    /// </summary>
    public static bool IsValidServiceName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && ServiceNameRegex.IsMatch(name);

    /// <summary>
    /// Throws <see cref="ArgumentException"/> if the service name is unsafe.
    /// </summary>
    public static void ValidateServiceName(string? name)
    {
        if (!IsValidServiceName(name))
            throw new ArgumentException(
                $"Invalid service name '{name}'. Allowed: letters, digits, and _ . @ - (must start with a letter or digit).");
    }

    // ── Package-metadata validators ────────────────────────────────────────────
    // Every field below originates from an attacker-controllable .bangka archive
    // and is interpolated into remote shell commands or the systemd unit file, so
    // each must be constrained to a safe character set before use.

    // Version strings: name a package artifact and a remote temp file. No shell
    // metacharacters, no path separators.
    private static readonly Regex VersionRegex =
        new("^[A-Za-z0-9][A-Za-z0-9._+-]*$", RegexOptions.Compiled);

    // A bare filename (the entry DLL). No directory separators, no traversal.
    private static readonly Regex FileNameRegex =
        new("^[A-Za-z0-9][A-Za-z0-9._-]*$", RegexOptions.Compiled);

    // POSIX-ish username the service runs as (also chowned recursively on the
    // remote). Matches useradd's NAME_REGEX; length capped like useradd.
    private static readonly Regex UserNameRegex =
        new("^[a-z_][a-z0-9_-]*[$]?$", RegexOptions.Compiled);

    public static bool IsValidVersion(string? v) =>
        !string.IsNullOrWhiteSpace(v) && VersionRegex.IsMatch(v);

    public static bool IsValidFileName(string? f) =>
        !string.IsNullOrWhiteSpace(f) && FileNameRegex.IsMatch(f) && !f.Contains("..");

    public static bool IsValidUserName(string? u) =>
        !string.IsNullOrWhiteSpace(u) && u.Length <= 32 && UserNameRegex.IsMatch(u);

    /// <summary>
    /// A data directory from package metadata is created, recursively chowned, and
    /// (on uninstall) recursively removed on the remote — so a malicious value like
    /// "/" or "/etc" is catastrophic even when properly shell-quoted. Accepts an
    /// empty value (deploy substitutes a safe default), a relative path with no
    /// traversal, or an absolute path under an allowlisted parent with at least two
    /// path segments. Rejects anything containing shell/newline metacharacters.
    /// </summary>
    public static bool IsSafeDataPath(string? p)
    {
        if (string.IsNullOrWhiteSpace(p)) return true; // deploy uses its own default
        if (p.IndexOfAny(new[] { '\n', '\r', '\0' }) >= 0) return false;

        var segments = p.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(s => s == "..")) return false;
        if (segments.Length == 0) return false; // was "/" or all slashes

        if (p.StartsWith('/'))
        {
            // Absolute: require an allowlisted top-level dir and a sub-directory
            // beneath it, so we can never target a system root.
            string[] allowedRoots = { "home", "srv", "opt", "var", "data", "mnt", "media" };
            if (!allowedRoots.Contains(segments[0]) || segments.Length < 2)
                return false;
        }
        return true;
    }
}
