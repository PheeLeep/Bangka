using bangka.Objects;
using bangka_lib;

namespace bangka.Services;

/// <summary>
/// Mutating operations on a Bangka host (start/stop/restart, rollback, uninstall).
/// No console output and no prompts: callers confirm first, then pass a progress
/// callback. Used by both the CLI commands and the TUI. Root-only steps go through
/// the validating bangka-helper; file work under /srv/bangka runs as the SSH user.
/// </summary>
public sealed class ServiceActions(SshSession session)
{
    private static readonly string Base = Constants.ServicesBase;

    public static string InstallPath(string name) => $"{Base}/{name}";

    /// <summary>Copy of the service's systemd unit kept inside the install dir, so
    /// every snapshot carries the unit that matches its files (entry DLL, port…).</summary>
    public const string UnitCopyName = ".bangka-unit.service";

    /// <summary>Reinstalls the unit saved in the (just-restored) install dir via the
    /// helper. Returns null on success or when the snapshot predates unit copies.</summary>
    public static string? RestoreUnit(SshSession session, string name)
    {
        var (code, unit, _) = session.Run($"cat {ShellUtil.Quote($"{InstallPath(name)}/{UnitCopyName}")} 2>/dev/null");
        if (code != 0 || string.IsNullOrWhiteSpace(unit)) return null; // older snapshot: keep current unit
        session.Stage(unit + "\n", $"{name}.service");
        var (rc, _, err) = session.Helper("unit-install", name);
        return rc == 0 ? null : $"unit restore failed: {err}";
    }
    public static string RollbackDir(string name) => $"{Base}/.rollback/{name}";

    public void Start(string name) => Svc("start", name);
    public void Stop(string name) => Svc("stop", name);
    public void Restart(string name) => Svc("restart", name);

    private void Svc(string action, string name)
    {
        ShellUtil.ValidateServiceName(name);
        session.HelperOrThrow("svc", action, name);
    }

    /// <summary>Snapshot names for a service, newest first.</summary>
    public IReadOnlyList<string> ListSnapshots(string name)
    {
        ShellUtil.ValidateServiceName(name);
        var (_, ls, _) = session.Run($"ls -1 {ShellUtil.Quote(RollbackDir(name))} 2>/dev/null");
        return ls.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                 .Select(s => s.Trim()).Where(s => s.Length > 0)
                 .OrderByDescending(s => s, StringComparer.Ordinal).ToList();
    }

    public bool IsInstalled(string name)
    {
        ShellUtil.ValidateServiceName(name);
        var (code, _, _) = session.Run($"test -d {ShellUtil.Quote(InstallPath(name))}");
        return code == 0;
    }

    /// <summary>
    /// Replaces the install with <paramref name="snapshot"/> and restarts. Sequential,
    /// restores the previous install if the copy fails. Returns whether the service
    /// came back active. Throws on hard failure (install left as it was).
    /// </summary>
    public bool Rollback(string name, string snapshot, Action<string>? progress = null)
    {
        ShellUtil.ValidateServiceName(name);
        if (!ListSnapshots(name).Contains(snapshot))
            throw new ArgumentException($"Snapshot not found: {snapshot}");

        var install = ShellUtil.Quote(InstallPath(name));
        var prev = ShellUtil.Quote(InstallPath(name) + ".prev");
        var snap = ShellUtil.Quote($"{RollbackDir(name)}/{snapshot}");

        progress?.Invoke("Stopping service…");
        session.Helper("svc", "stop", name);

        progress?.Invoke("Replacing install directory…");
        session.Run($"rm -rf {prev}");
        session.RunOrThrow($"mv {install} {prev}");
        var (cp, _, cpErr) = session.Run($"cp -a {snap} {install}");
        if (cp != 0)
        {
            session.Run($"rm -rf {install}");
            session.Run($"mv {prev} {install}");
            session.Helper("svc", "start", name);
            throw new InvalidOperationException($"Snapshot copy failed: {cpErr}");
        }
        session.Run($"rm -rf {prev}");

        progress?.Invoke("Restoring the snapshot's systemd unit…");
        if (RestoreUnit(session, name) is { } unitErr) progress?.Invoke(unitErr);

        progress?.Invoke("Starting service…");
        session.Helper("svc", "start", name);
        progress?.Invoke("Waiting for the service to answer and stay up…");
        var health = WaitHealthy(session, name, progress);
        var healthy = health.Healthy;
        if (!healthy) progress?.Invoke($"Unhealthy: {health.Reason}");

        AuditLog.Record(new AuditRecord
        {
            Action = "rollback", PackageName = name, Host = session.Host,
            Result = healthy ? "success" : "failed", Note = $"snapshot {snapshot}"
        });
        return healthy;
    }

    /// <summary>Stops and removes a service: unit, install dir, optionally data and snapshots, cloudflared route.</summary>
    public void Uninstall(string name, bool keepData, bool keepSnapshots, Action<string>? progress = null)
    {
        ShellUtil.ValidateServiceName(name);

        progress?.Invoke("Stopping and disabling service…");
        session.Helper("svc", "stop", name);
        session.Helper("svc", "disable", name);

        if (!keepData)
        {
            progress?.Invoke("Removing data directory…");
            session.Helper("clean-state", name); // needs the unit still present
        }

        progress?.Invoke("Removing systemd unit…");
        var (urc, _, uerr) = session.Helper("unit-remove", name);
        if (urc != 0) progress?.Invoke($"Unit not removed: {uerr}");

        progress?.Invoke("Removing install directory…");
        session.Run($"rm -rf {ShellUtil.Quote(InstallPath(name))} {ShellUtil.Quote(InstallPath(name) + ".prev")}");

        if (!keepSnapshots)
        {
            progress?.Invoke("Removing rollback snapshots…");
            session.Run($"rm -rf {ShellUtil.Quote(RollbackDir(name))}");
        }

        session.Run($"rm -f {ShellUtil.Quote($"{Base}/.env/{name}.env")}");

        var hostFile = $"{Base}/.cloudflare/{name}.host";
        var (_, cfHost, _) = session.Run($"cat {ShellUtil.Quote(hostFile)} 2>/dev/null");
        cfHost = cfHost.Trim();
        var (perSvc, _, _) = session.Run($"test -f /etc/cloudflared/{name}.yml");
        if (perSvc == 0 || cfHost.Length > 0)
        {
            progress?.Invoke("Removing Cloudflare route…");
            session.Helper("cf-remove", name,
                System.Text.RegularExpressions.Regex.IsMatch(cfHost, "^[A-Za-z0-9]([A-Za-z0-9.-]*[A-Za-z0-9])?$") ? cfHost : "");
            session.Run($"rm -f {ShellUtil.Quote(hostFile)}");
        }

        AuditLog.Record(new AuditRecord { Action = "uninstall", PackageName = name, Host = session.Host, Result = "success" });
    }

    public sealed record HealthResult(bool Healthy, string Reason);

    /// <summary>
    /// Waits until the service is genuinely up: systemd reports active/running, the
    /// app accepts connections on its ASPNETCORE_URLS port (HTTP via curl when the
    /// server has it, else a TCP connect), and it then stays up for a short stability
    /// window with no automatic restarts. `is-active` alone is not enough: a
    /// crash-looping service with Restart=on-failure is briefly "active" between crashes.
    /// </summary>
    public static HealthResult WaitHealthy(SshSession session, string name, Action<string>? progress = null,
                                           int timeoutSec = 60, int stableSec = 6)
    {
        ShellUtil.ValidateServiceName(name);
        var script =
            $"s=$(systemctl show {name} -p ActiveState -p SubState -p NRestarts -p Environment --no-pager); echo \"$s\"; " +
            "p=$(echo \"$s\" | grep -o 'ASPNETCORE_URLS=[^ ]*' | grep -o '[0-9]*$' | head -n1); " +
            "if [ -z \"$p\" ]; then echo Probe=none; " +
            "elif command -v curl >/dev/null 2>&1; then echo \"Probe=$(curl -s -o /dev/null -w '%{http_code}' --max-time 3 http://127.0.0.1:$p/)\"; " +
            "elif (exec 3<>/dev/tcp/127.0.0.1/$p) 2>/dev/null; then echo Probe=tcp; else echo Probe=000; fi";
        var cmd = "bash -c " + ShellUtil.Quote(script);

        var deadline = DateTime.UtcNow.AddSeconds(timeoutSec);
        int? baseRestarts = null;
        DateTime? upSince = null;
        string last = "";
        while (DateTime.UtcNow < deadline)
        {
            var (_, outp, _) = session.Run(cmd);
            var kv = outp.Split('\n').Select(l => l.Split('=', 2)).Where(x => x.Length == 2)
                         .GroupBy(x => x[0]).ToDictionary(g => g.Key, g => g.First()[1].Trim());
            var active = kv.GetValueOrDefault("ActiveState", "");
            var sub = kv.GetValueOrDefault("SubState", "");
            var restarts = int.TryParse(kv.GetValueOrDefault("NRestarts"), out var r) ? r : 0;
            var probe = kv.GetValueOrDefault("Probe", "000");
            baseRestarts ??= restarts;

            if (active == "failed" || sub == "auto-restart" || restarts > baseRestarts)
                return new(false, $"service crashed (state {active}/{sub}, restarts {restarts})");

            var reachable = probe == "none" || probe == "tcp" || (probe != "000" && probe.Length == 3);
            var state = $"{active}/{sub}, {(probe == "none" ? "no port" : reachable ? $"port answers ({probe})" : "port not answering yet")}";
            if (state != last) { progress?.Invoke(state); last = state; }

            if (active == "active" && sub == "running" && reachable)
            {
                upSince ??= DateTime.UtcNow;
                if (DateTime.UtcNow - upSince >= TimeSpan.FromSeconds(stableSec))
                    return new(true, "up and stable");
            }
            else upSince = null;

            Thread.Sleep(1500);
        }
        return new(false, $"not healthy within {timeoutSec}s (last: {last})");
    }
}
