using System.Diagnostics;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;
using static bangka.Commands.Arguments;

namespace bangka.Objects;

/// <summary>
/// bangka.yml — the in-repo recipe (Bangka's "Dockerfile"): how to publish the
/// app, how the service runs, and where it deploys. Committed with the code;
/// secrets stay in the local .env (shipped out-of-band, never packaged).
/// </summary>
public sealed class BangkaFile
{
    public const string FileName = "bangka.yml";

    public string Name { get; set; } = "";
    /// <summary>"auto" (git describe → csproj &lt;Version&gt; → timestamp) or a literal.</summary>
    public string Version { get; set; } = "auto";
    public string Description { get; set; } = "";
    public string Author { get; set; } = "";

    public BuildSection Build { get; set; } = new();
    public ServiceSection Service { get; set; } = new();
    public EnvSection Env { get; set; } = new();
    public CloudflareSection? Cloudflare { get; set; }
    public SignSection? Sign { get; set; }
    public Dictionary<string, TargetSection> Targets { get; set; } = new();
    public string? DefaultTarget { get; set; }

    public sealed class BuildSection
    {
        /// <summary>Project to publish, relative to bangka.yml.</summary>
        public string Project { get; set; } = "";
        public string Configuration { get; set; } = "Release";
        /// <summary>Entry DLL override (auto-detected if empty).</summary>
        public string? Dll { get; set; }
        /// <summary>Extra args appended to `dotnet publish` (e.g. ["-p:InvariantGlobalization=true"]).</summary>
        public List<string> PublishArgs { get; set; } = new();
        /// <summary>Where packages are written, relative to bangka.yml.</summary>
        public string Out { get; set; } = ".bangka";
    }

    public sealed class ServiceSection
    {
        public int Port { get; set; } = 5000;
        public string Environment { get; set; } = "Production";
        public string? DataPath { get; set; }
        public string? MemoryMax { get; set; }
        public string? CpuQuota { get; set; }
    }

    public sealed class EnvSection
    {
        /// <summary>Local env file with secrets, relative to bangka.yml. Never committed.</summary>
        public string File { get; set; } = ".env";
    }

    public sealed class CloudflareSection
    {
        public string Hostname { get; set; } = "";
        public string TunnelId { get; set; } = "";
        public string TunnelName { get; set; } = "";
        public string Credentials { get; set; } = "";
    }

    public sealed class SignSection
    {
        /// <summary>Local signing key (default: the one `bangka trust init` created).</summary>
        public string? Key { get; set; }
    }

    public sealed class TargetSection
    {
        public string Host { get; set; } = "";
        public string? User { get; set; }
        public int Port { get; set; } = 22;
        public string? Key { get; set; }
    }

    // ── Loading ─────────────────────────────────────────────────────────────

    /// <summary>Directory containing the loaded bangka.yml; relative paths resolve against it.</summary>
    [YamlIgnore] public string Root { get; private set; } = "";

    /// <summary>Finds bangka.yml in <paramref name="start"/> or a parent directory.</summary>
    public static string? Find(string start)
    {
        for (var dir = new DirectoryInfo(Path.GetFullPath(start)); dir != null; dir = dir.Parent)
        {
            var f = Path.Combine(dir.FullName, FileName);
            if (System.IO.File.Exists(f)) return f;
        }
        return null;
    }

    public static BangkaFile Load(string path)
    {
        var deserializer = new DeserializerBuilder()
            .WithNamingConvention(CamelCaseNamingConvention.Instance)
            .Build(); // unknown keys throw — catches typos like "prot:"
        BangkaFile file;
        try { file = deserializer.Deserialize<BangkaFile>(System.IO.File.ReadAllText(path)) ?? new(); }
        catch (YamlException ex)
        {
            throw new InvalidDataException($"{path}:{ex.Start.Line}: {ex.InnerException?.Message ?? ex.Message}");
        }
        file.Root = Path.GetDirectoryName(Path.GetFullPath(path))!;
        return file;
    }

    public IEnumerable<string> Validate()
    {
        if (!bangka_lib.ShellUtil.IsValidServiceName(Name) || Name.Contains('@'))
            yield return "name: required; letters, digits, '.', '_' or '-'";
        if (string.IsNullOrWhiteSpace(Build.Project)) yield return "build.project: required (path to the .csproj)";
        else if (!System.IO.File.Exists(Resolve(Build.Project))) yield return $"build.project: not found: {Build.Project}";
        if (Cloudflare != null && new[] { Cloudflare.Hostname, Cloudflare.TunnelId, Cloudflare.TunnelName, Cloudflare.Credentials }.Any(string.IsNullOrWhiteSpace))
            yield return "cloudflare: hostname, tunnelId, tunnelName and credentials are all required";
        if (DefaultTarget != null && !Targets.ContainsKey(DefaultTarget))
            yield return $"defaultTarget: '{DefaultTarget}' is not defined under targets";
        foreach (var (n, t) in Targets)
            if (string.IsNullOrWhiteSpace(t.Host)) yield return $"targets.{n}.host: required";
    }

    /// <summary>Resolves a path relative to bangka.yml (supports ~/).</summary>
    public string Resolve(string p)
    {
        if (p.StartsWith("~/"))
            return Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile, System.Environment.SpecialFolderOption.DoNotVerify), p[2..]);
        return Path.GetFullPath(Path.Combine(Root, p));
    }

    // ── Version ─────────────────────────────────────────────────────────────

    private static readonly Regex SafeVersion = new("[^A-Za-z0-9._+-]", RegexOptions.Compiled);

    /// <summary>Literal version, or for "auto": git describe → csproj Version → UTC timestamp.</summary>
    public string ResolveVersion()
    {
        if (!string.Equals(Version, "auto", StringComparison.OrdinalIgnoreCase)) return Version;

        var git = RunQuiet("git", "describe --tags --always --dirty", Root);
        if (!string.IsNullOrWhiteSpace(git)) return Clean(git.TrimStart('v', 'V'));

        var csproj = System.IO.File.ReadAllText(Resolve(Build.Project));
        var m = Regex.Match(csproj, "<Version>([^<]+)</Version>");
        if (m.Success) return Clean(m.Groups[1].Value);

        return DateTime.UtcNow.ToString("yyyy.MM.dd.HHmm");

        static string Clean(string v) => SafeVersion.Replace(v.Trim(), "-");
    }

    private static string? RunQuiet(string exe, string args, string cwd)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(exe, args)
            {
                WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false
            })!;
            var o = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            return p.ExitCode == 0 ? o.Trim() : null;
        }
        catch { return null; }
    }

    // ── Mapping to the existing build/deploy args ───────────────────────────

    public BuildArgs ToBuildArgs(string publishDir, string version, string? signingKey) => new()
    {
        Name = Name,
        Version = version,
        PublishDir = publishDir,
        Port = Service.Port,
        Environment = Service.Environment,
        Author = Author,
        Description = Description,
        DataPath = Service.DataPath,
        MemoryMax = Service.MemoryMax,
        CpuQuota = Service.CpuQuota,
        EntryDll = Build.Dll,
        EnvFile = Resolve(Env.File),
        OutDir = Resolve(Build.Out),
        CfHostname = Cloudflare?.Hostname,
        CfTunnelId = Cloudflare?.TunnelId,
        CfTunnelName = Cloudflare?.TunnelName,
        CfCredentials = Cloudflare?.Credentials,
        Sign = signingKey != null,
        SigningKeyPath = signingKey,
    };

    // ── Template for `bangka init` ──────────────────────────────────────────

    public static string Template(string name, string projectRelPath, int port) => $"""
# bangka.yml — how this app is built and deployed by Bangka.
# Commit this file. Secrets go in .env (shipped at deploy, never packaged/committed).
#   bangka up              build + package + deploy to defaultTarget
#   bangka up --target X   deploy to another target
#   bangka up --no-deploy  only build the .bangka package

name: {name}
version: auto            # git describe → csproj <Version> → timestamp; or e.g. "1.2.0"
description: {name} web service

build:
  project: {projectRelPath}
  configuration: Release
  # dll: {name}.dll      # entry DLL (auto-detected)
  # publishArgs: ["-p:InvariantGlobalization=true"]
  out: .bangka           # package output dir (add to .gitignore)

service:
  port: {port}
  environment: Production
  # dataPath: data       # persistent dir under /var/lib/bangka/<name>, exposed as DATA_PATH
  # memoryMax: 256M      # cap RAM on small servers
  # cpuQuota: 50%

env:
  file: .env

# cloudflare:
#   hostname: app.example.com
#   tunnelId: 00000000-0000-0000-0000-000000000000
#   tunnelName: my-tunnel
#   credentials: /etc/cloudflared/00000000-0000-0000-0000-000000000000.json

# sign:
#   key: ~/.bangka/signing.key   # sign packages (required if the server has `bangka trust` on)

defaultTarget: prod
targets:
  prod:
    host: my-server        # e.g. your Tailscale machine name
    # user: me             # default: your local username
    # key: ~/.ssh/id_ed25519
""";
}
