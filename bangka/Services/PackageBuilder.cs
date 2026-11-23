using System.IO.Compression;
using bangka.Objects;
using bangka_lib;
using bangka_lib.Objects;
using static bangka.Commands.Arguments;

namespace bangka.Services;

/// <summary>
/// Turns a publish directory into a .bangka package (data/ + metadata.xml +
/// systemdservice.xml [+ cloudflared.xml]) and optionally signs it. No console
/// output or prompts — callers report progress via <c>log</c>.
/// </summary>
public static class PackageBuilder
{
    /// <summary>Candidate entry DLLs from *.runtimeconfig.json in the publish dir.</summary>
    public static IReadOnlyList<string> EntryDllCandidates(string publishDir) =>
        Directory.GetFiles(publishDir, "*.runtimeconfig.json", SearchOption.TopDirectoryOnly)
                 .Select(r => Path.GetFileName(r).Replace(".runtimeconfig.json", ".dll"))
                 .OrderBy(x => x).ToList();

    /// <summary>Picks the entry DLL without prompting: explicit, single candidate, or
    /// name match. Returns null when ambiguous (caller decides).</summary>
    public static string? ResolveEntryDll(BuildArgs opts)
    {
        if (!string.IsNullOrWhiteSpace(opts.EntryDll))
            return File.Exists(Path.Combine(opts.PublishDir, opts.EntryDll)) ? opts.EntryDll
                : throw new FileNotFoundException($"Entry DLL '{opts.EntryDll}' not found in {opts.PublishDir}");
        var c = EntryDllCandidates(opts.PublishDir);
        if (c.Count == 1) return c[0];
        if (c.Count == 0) return $"{opts.Name}.dll";
        return c.FirstOrDefault(d => d.StartsWith(opts.Name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Builds the package and returns its full path (and signs it when opts.Sign).</summary>
    public static async Task<string> BuildAsync(BuildArgs opts, string entryDll, Action<string>? log = null)
    {
        var staging = Path.Combine(Path.GetTempPath(), $"bangka-build-{Guid.NewGuid():N}");
        var dataDir = Path.Combine(staging, "data");
        Directory.CreateDirectory(dataDir);
        try
        {
            log?.Invoke("Copying publish output…");
            foreach (var file in Directory.GetFiles(opts.PublishDir, "*", SearchOption.AllDirectories))
            {
                var target = Path.Combine(dataDir, Path.GetRelativePath(opts.PublishDir, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target, overwrite: true);
            }

            // Record env KEY NAMES (never values) so deploy can warn about missing keys.
            var requiredEnvKeys = new List<string>();
            var localEnv = !string.IsNullOrWhiteSpace(opts.EnvFile) && File.Exists(opts.EnvFile)
                ? opts.EnvFile : (File.Exists(".env") ? ".env" : null);
            if (localEnv != null)
            {
                requiredEnvKeys = File.ReadAllLines(localEnv)
                    .Where(l => !string.IsNullOrWhiteSpace(l) && !l.TrimStart().StartsWith('#') && l.Contains('='))
                    .Select(l => l.Split('=')[0].Trim()).Where(k => k.Length > 0).ToList();
                log?.Invoke($"Recorded {requiredEnvKeys.Count} env key name(s) from {localEnv} (values not packaged).");
            }

            log?.Invoke("Writing metadata…");
            var meta = new PackageMetadata
            {
                Name = opts.Name,
                Version = opts.Version,
                Description = opts.Description,
                Author = opts.Author,
                AspPort = opts.Port,
                AspEnvironment = opts.Environment,
                HasCloudflare = opts.HasCloudflare,
                EntryDll = entryDll,
                BuiltAt = DateTime.UtcNow.ToString("O"),
                RequiredEnvKeys = requiredEnvKeys,
                DataPath = opts.DataPath ?? string.Empty
            };

            new SystemdServiceConfig
            {
                ServiceName = opts.Name,
                Description = opts.Description.Length > 0 ? opts.Description : $"{opts.Name} ASP.NET service",
                User = opts.User,
                Environment = opts.Environment,
                AspNetPort = opts.Port,
                MemoryMax = opts.MemoryMax ?? string.Empty,
                CpuQuota = opts.CpuQuota ?? string.Empty,
            }.Serialize(Path.Combine(staging, "systemdservice.xml"));

            if (opts.HasCloudflare)
                new CloudflaredConfig
                {
                    TunnelId = opts.CfTunnelId!,
                    TunnelName = opts.CfTunnelName!,
                    Hostname = opts.CfHostname!,
                    ServiceUrl = $"http://localhost:{opts.Port}",
                    CredentialsFile = opts.CfCredentials!
                }.Serialize(Path.Combine(staging, "cloudflared.xml"));

            log?.Invoke("Computing SHA-512 checksum…");
            var dataZip = Path.Combine(Path.GetTempPath(), $"data-{Guid.NewGuid():N}.zip");
            ZipFile.CreateFromDirectory(dataDir, dataZip);
            meta.Checksum = await ChecksumHelper.ComputeSha512Async(dataZip);
            File.Delete(dataZip);
            meta.Serialize(Path.Combine(staging, "metadata.xml"));

            log?.Invoke("Creating .bangka archive…");
            Directory.CreateDirectory(opts.OutDir);
            var outFile = Path.GetFullPath(Path.Combine(opts.OutDir, $"{opts.Name}-{opts.Version}.bangka"));
            if (File.Exists(outFile)) File.Delete(outFile);
            if (File.Exists(outFile + ".sig")) File.Delete(outFile + ".sig"); // never leave a stale signature
            ZipFile.CreateFromDirectory(staging, outFile);

            if (opts.Sign)
            {
                PackageSigner.SignPackage(outFile, opts.SigningKeyPath);
                log?.Invoke($"Signed → {Path.GetFileName(outFile)}.sig");
            }
            return outFile;
        }
        finally
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        }
    }
}
