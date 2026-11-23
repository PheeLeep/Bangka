using bangka.Objects;
using bangka_lib;

namespace bangka.Services;

/// <summary>State of one Bangka-managed service, gathered in a single batched SSH call.</summary>
public sealed record ServiceInfo(
    string Name,
    string Active,          // active / inactive / failed / activating ...
    string Enabled,         // enabled / disabled / "" (no unit)
    string Version,
    int MainPid,
    ulong? MemoryBytes,
    int Restarts,
    string ActiveSince,
    IReadOnlyList<string> Snapshots); // newest first

/// <summary>Basic host health for the header/host pane.</summary>
public sealed record HostInfo(string Hostname, ulong MemTotal, ulong MemAvailable, string Load, ulong DiskTotal, ulong DiskFree);

/// <summary>
/// Read-only queries against a Bangka host. No console output and no prompts — the
/// CLI commands and the TUI both render what this returns. Every call is one SSH
/// round-trip (important on low-spec hosts and when polling from the TUI).
/// </summary>
public sealed class RemoteInspector(SshSession session)
{
    private static readonly string Base = Constants.ServicesBase;

    private const string ServicesScript = """
cd /srv/bangka 2>/dev/null || exit 0
for d in */; do
  n=${d%/}; [ -d "$n" ] || continue
  echo "@@SVC $n"
  systemctl show "$n" -p ActiveState -p UnitFileState -p MainPID -p MemoryCurrent -p NRestarts -p ActiveEnterTimestamp --no-pager 2>/dev/null
  echo "Version=$(sed -n 's:.*<version>\(.*\)</version>.*:\1:p' "$n/.bangka-meta.xml" 2>/dev/null | head -n1)"
  echo "Snapshots=$(ls -1 ".rollback/$n" 2>/dev/null | sort -r | tr '\n' ' ')"
done
""";

    private const string HostScript = """
echo "Host=$(hostname)"
awk '/^MemTotal:/{print "MemTotal="$2*1024} /^MemAvailable:/{print "MemAvailable="$2*1024}' /proc/meminfo
echo "Load=$(cut -d' ' -f1-3 /proc/loadavg)"
df -PB1 /srv/bangka 2>/dev/null | awk 'NR==2{print "DiskTotal="$2; print "DiskFree="$4}'
""";

    public IReadOnlyList<ServiceInfo> ListServices()
    {
        var (_, output, _) = session.Run(ServicesScript);
        var result = new List<ServiceInfo>();
        Dictionary<string, string>? cur = null;
        string? name = null;

        void Flush()
        {
            if (name == null || cur == null) return;
            string P(string k) => cur.TryGetValue(k, out var v) ? v.Trim() : "";
            result.Add(new ServiceInfo(
                name,
                P("ActiveState") is { Length: > 0 } a ? a : "unknown",
                P("UnitFileState"),
                P("Version") is { Length: > 0 } v ? v : "—",
                int.TryParse(P("MainPID"), out var pid) ? pid : 0,
                ulong.TryParse(P("MemoryCurrent"), out var mem) && mem != ulong.MaxValue ? mem : null,
                int.TryParse(P("NRestarts"), out var r) ? r : 0,
                P("ActiveEnterTimestamp"),
                P("Snapshots").Split(' ', StringSplitOptions.RemoveEmptyEntries)));
        }

        foreach (var line in output.Split('\n'))
        {
            if (line.StartsWith("@@SVC "))
            {
                Flush();
                name = line[6..].Trim();
                cur = new Dictionary<string, string>();
                continue;
            }
            var eq = line.IndexOf('=');
            if (cur != null && eq > 0) cur[line[..eq]] = line[(eq + 1)..];
        }
        Flush();
        return result.OrderBy(s => s.Name, StringComparer.Ordinal).ToList();
    }

    public HostInfo GetHost()
    {
        var (_, output, _) = session.Run(HostScript);
        var kv = output.Split('\n').Select(l => l.Split('=', 2)).Where(p => p.Length == 2)
                       .ToDictionary(p => p[0], p => p[1].Trim());
        ulong U(string k) => kv.TryGetValue(k, out var v) && ulong.TryParse(v, out var n) ? n : 0;
        return new HostInfo(kv.GetValueOrDefault("Host", session.Host), U("MemTotal"), U("MemAvailable"),
            kv.GetValueOrDefault("Load", "—"), U("DiskTotal"), U("DiskFree"));
    }

    public string GetLogs(string service, int lines)
    {
        ShellUtil.ValidateServiceName(service);
        var (_, output, _) = session.Run(
            $"journalctl -u {ShellUtil.Quote(service)} -n {lines} --no-pager --output short-precise 2>&1");
        return output;
    }

    /// <summary>Streams journal lines until cancelled. Blocks; run on a background thread.</summary>
    public void FollowLogs(string service, int lines, Action<string> onLine, CancellationToken token)
    {
        ShellUtil.ValidateServiceName(service);
        session.StreamCommand(
            $"journalctl -u {ShellUtil.Quote(service)} -f -n {lines} --no-pager --output short-precise",
            onLine, token);
    }

    public string GetStatusText(string service)
    {
        ShellUtil.ValidateServiceName(service);
        var (_, output, _) = session.Run($"systemctl status {ShellUtil.Quote(service)} --no-pager -l 2>&1");
        return output;
    }

    public string GetUnitFile(string service)
    {
        ShellUtil.ValidateServiceName(service);
        var (_, output, _) = session.Run($"systemctl cat {ShellUtil.Quote(service)} --no-pager 2>&1");
        return output;
    }

    /// <summary>Env file with values masked — keys are useful, secrets stay off-screen.</summary>
    public string GetMaskedEnv(string service)
    {
        ShellUtil.ValidateServiceName(service);
        var (code, output, _) = session.Run($"cat {ShellUtil.Quote($"{Base}/.env/{service}.env")} 2>/dev/null");
        if (code != 0) return "(no environment file)";
        return string.Join('\n', output.Split('\n').Select(l =>
        {
            var t = l.TrimStart();
            if (t.Length == 0 || t.StartsWith('#')) return l;
            var eq = l.IndexOf('=');
            return eq < 0 ? l : $"{l[..eq]}=••••••";
        }));
    }

    public static string FormatBytes(ulong? bytes) => bytes switch
    {
        null => "—",
        >= 1UL << 30 => $"{bytes / (double)(1UL << 30):F1} GB",
        >= 1UL << 20 => $"{bytes / (double)(1UL << 20):F1} MB",
        >= 1UL << 10 => $"{bytes / 1024.0:F1} KB",
        _ => $"{bytes} B",
    };
}
