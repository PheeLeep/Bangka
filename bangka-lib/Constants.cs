using System;

namespace bangka_lib;

public sealed class Constants
{
    /// <summary>
    /// Root of Bangka-managed service installs on the remote. A system location
    /// (not the deploy user's home) so services can run under a systemd
    /// DynamicUser — a transient UID cannot traverse a user's home directory,
    /// and DynamicUser sandboxes /home anyway. Holds &lt;name&gt;, .rollback/, .env/.
    /// </summary>
    public const string ServicesBase = "/srv/bangka";

    /// <summary>
    /// Parent of per-service systemd StateDirectory data dirs (/var/lib/bangka/&lt;name&gt;).
    /// systemd creates these and re-chowns them to the service's transient UID on
    /// each start, giving DynamicUser services persistent, isolated storage.
    /// </summary>
    public const string StateBase = "/var/lib/bangka";

    /// <summary>
    /// Timestamp format used to name rollback snapshot directories.
    /// Chosen so lexicographic ordering == chronological ordering
    /// (do NOT sort snapshots by mtime — cp -a preserves source mtimes).
    /// </summary>
    public const string SnapshotStampFormat = "yyyyMMdd-HHmmss";

    /// <summary>Default number of rollback snapshots retained per service.</summary>
    public const int DefaultMaxSnapshots = 5;

    public static string SSHStorage { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile, Environment.SpecialFolderOption.DoNotVerify), ".ssh");
}
