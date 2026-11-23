using System.Diagnostics;
using System.Text.RegularExpressions;
using ArgSharp;
using ArgSharp.Args;
using bangka.Objects;
using bangka.Services;
using Spectre.Console;

namespace bangka.Commands;

/// <summary>
/// Repo-driven workflow (Bangka's take on Dockerfile + `docker compose up`):
///   bangka init  — write a bangka.yml for the .NET project in this repo
///   bangka up    — dotnet publish → .bangka → sign → deploy, all from bangka.yml
/// Builds run locally; the server only ever receives the finished package.
/// </summary>
public static class RepoCommands
{
    // ── init ────────────────────────────────────────────────────────────────

    public static void LoadInit(ArgInvoke invoke)
    {
        invoke.AddArgument<string>(["--project"], helpMsg: "Project to deploy (.csproj). Auto-detected if omitted.");
        invoke.AddArgument<string>(["--name"], helpMsg: "Service name (default: derived from the project name)");
        invoke.AddArgument(["--port"], helpMsg: "Port the app listens on (default: 5000)", defaultValue: 5000);
        invoke.AddArgument<bool>(["--force"], helpMsg: "Overwrite an existing bangka.yml");
        invoke.ArgumentZeroAction = ArgSharpClass.ArgZeroAction.TreatAsSuccess;
    }

    public static int Init(ArgInvoke invoke)
    {
        var vals = invoke.GetArgStoreValues();
        string? Str(string p) => (vals.SingleOrDefault(a => a.Parameters.Contains(p)) as ArgStore<string>)?.Value;
        var port = (vals.SingleOrDefault(a => a.Parameters.Contains("--port")) as ArgStore<int>)?.TypedValue ?? 5000;
        var force = (vals.SingleOrDefault(a => a.Parameters.Contains("--force")) as ArgStore<bool>)?.TypedValue == true;

        var root = Directory.GetCurrentDirectory();
        var target = Path.Combine(root, BangkaFile.FileName);
        if (File.Exists(target) && !force)
        {
            AnsiConsole.MarkupLine($"[yellow]{BangkaFile.FileName} already exists.[/] Use [white]--force[/] to overwrite.");
            return 1;
        }

        var project = Str("--project");
        if (string.IsNullOrWhiteSpace(project))
        {
            var found = FindProjects(root);
            if (found.Count == 0)
            {
                AnsiConsole.MarkupLine("[red]No .csproj found here.[/] Pass [white]--project <path>[/].");
                return 1;
            }
            project = found.Count == 1 || Console.IsInputRedirected
                ? found[0]
                : AnsiConsole.Prompt(new SelectionPrompt<string>().Title("[cyan]Which project should be deployed?[/]").AddChoices(found));
        }
        else if (!File.Exists(project))
        {
            AnsiConsole.MarkupLine($"[red]Project not found:[/] {Markup.Escape(project)}");
            return 1;
        }
        var rel = Path.GetRelativePath(root, Path.GetFullPath(project)).Replace('\\', '/');

        var name = Str("--name");
        if (string.IsNullOrWhiteSpace(name))
            name = Regex.Replace(Path.GetFileNameWithoutExtension(project).ToLowerInvariant(), "[^a-z0-9._-]+", "-").Trim('-', '.');
        if (!bangka_lib.ShellUtil.IsValidServiceName(name) || name.Contains('@'))
        {
            AnsiConsole.MarkupLine($"[red]'{Markup.Escape(name)}' is not a valid service name.[/] Pass [white]--name[/].");
            return 1;
        }

        File.WriteAllText(target, BangkaFile.Template(name, rel, port));
        AnsiConsole.MarkupLine($"[green]Created[/] {BangkaFile.FileName} for [white]{Markup.Escape(rel)}[/] (service [white]{Markup.Escape(name)}[/]).");

        // Keep packages and secrets out of git.
        if (Directory.Exists(Path.Combine(root, ".git")))
        {
            var gi = Path.Combine(root, ".gitignore");
            var existing = File.Exists(gi) ? File.ReadAllLines(gi).Select(l => l.Trim()).ToHashSet() : [];
            var add = new[] { ".bangka/", ".env" }.Where(e => !existing.Contains(e) && !existing.Contains(e.TrimEnd('/'))).ToList();
            if (add.Count > 0)
            {
                File.AppendAllText(gi, (File.Exists(gi) && !File.ReadAllText(gi).EndsWith('\n') ? "\n" : "") +
                                       "# bangka\n" + string.Join('\n', add) + "\n");
                AnsiConsole.MarkupLine($"[grey]Added {string.Join(", ", add)} to .gitignore.[/]");
            }
        }
        AnsiConsole.MarkupLine("\nNext: set [white]targets.prod.host[/] in bangka.yml, then run [cyan]bangka up[/].");
        return 0;
    }

    private static List<string> FindProjects(string root)
    {
        var skip = new[] { "bin", "obj", "node_modules", ".git" };
        var all = Directory.EnumerateFiles(root, "*.csproj", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 4 })
            .Where(p => !Path.GetRelativePath(root, p).Split(Path.DirectorySeparatorChar).Any(skip.Contains))
            .Where(p => !Regex.IsMatch(Path.GetFileName(p), "test", RegexOptions.IgnoreCase))
            .ToList();
        // Web projects first — those are what Bangka deploys.
        return all.OrderByDescending(p => File.ReadAllText(p).Contains("Microsoft.NET.Sdk.Web"))
                  .ThenBy(p => p.Length)
                  .Select(p => Path.GetRelativePath(root, p))
                  .ToList();
    }

    // ── up ──────────────────────────────────────────────────────────────────

    public static void LoadUp(ArgInvoke invoke)
    {
        invoke.AddArgument<string>(["--file"], helpMsg: "Path to bangka.yml (default: search current and parent dirs)");
        invoke.AddArgument<string>(["--target"], helpMsg: "Target name from bangka.yml (default: defaultTarget)");
        invoke.AddArgument<bool>(["--no-deploy"], helpMsg: "Only build the .bangka package");
        invoke.AddArgument<string>(["--ssh-host"], helpMsg: "Override the target host");
        invoke.AddArgument<string>(["--ssh-user"], helpMsg: "Override the target SSH user");
        invoke.AddArgument<string>(["--ssh-key"], helpMsg: "Override the target SSH key");
        invoke.AddArgument(["--ssh-port"], helpMsg: "Override the target SSH port (default: from target, else 22)", defaultValue: 0);
        invoke.AddArgument<bool>(["--force"], helpMsg: "Skip the host-fingerprint trust prompt");
        invoke.AddArgument<bool>(["--yes", "-y"], helpMsg: "Auto-confirm prompts (for non-interactive/scripted use)");
        invoke.ArgumentZeroAction = ArgSharpClass.ArgZeroAction.TreatAsSuccess;
    }

    public static int Up(ArgInvoke invoke) => UpAsync(invoke).GetAwaiter().GetResult();

    private static async Task<int> UpAsync(ArgInvoke invoke)
    {
        var vals = invoke.GetArgStoreValues();
        string? Str(string p) => (vals.SingleOrDefault(a => a.Parameters.Contains(p)) as ArgStore<string>)?.Value is { Length: > 0 } v ? v : null;
        bool Flag(string p) => (vals.SingleOrDefault(a => a.Parameters.Contains(p)) as ArgStore<bool>)?.TypedValue == true;
        ConsolePrompt.UseYesFlag(invoke);

        // ── Load bangka.yml ──
        var path = Str("--file") ?? BangkaFile.Find(Directory.GetCurrentDirectory());
        if (path == null || !File.Exists(path))
        {
            AnsiConsole.MarkupLine($"[red]No {BangkaFile.FileName} found.[/] Create one with [cyan]bangka init[/].");
            return 1;
        }
        BangkaFile bf;
        try { bf = BangkaFile.Load(path); }
        catch (Exception ex) { AnsiConsole.MarkupLine($"[red]Invalid {BangkaFile.FileName}:[/] {Markup.Escape(ex.Message)}"); return 1; }
        var errors = bf.Validate().ToList();
        if (errors.Count > 0)
        {
            AnsiConsole.MarkupLine($"[red]{Markup.Escape(path)} has problems:[/]");
            foreach (var e in errors) AnsiConsole.MarkupLine($"[red]•[/] {Markup.Escape(e)}");
            return 1;
        }

        // ── Resolve target before the (slow) build, so mistakes fail fast ──
        var noDeploy = Flag("--no-deploy");
        Arguments.DeployArgs? deploy = null;
        if (!noDeploy)
        {
            var targetName = Str("--target") ?? bf.DefaultTarget ?? (bf.Targets.Count == 1 ? bf.Targets.Keys.First() : null);
            BangkaFile.TargetSection? t = null;
            if (targetName != null && !bf.Targets.TryGetValue(targetName, out t))
            {
                AnsiConsole.MarkupLine($"[red]Unknown target '{Markup.Escape(targetName)}'.[/] Defined: {Markup.Escape(string.Join(", ", bf.Targets.Keys))}");
                return 1;
            }
            var host = Str("--ssh-host") ?? t?.Host;
            if (string.IsNullOrWhiteSpace(host))
            {
                AnsiConsole.MarkupLine("[red]No target host.[/] Add one under [white]targets:[/] in bangka.yml or pass [white]--ssh-host[/].");
                return 1;
            }
            var portOverride = (vals.SingleOrDefault(a => a.Parameters.Contains("--ssh-port")) as ArgStore<int>)?.TypedValue ?? 0;
            deploy = new Arguments.DeployArgs
            {
                Host = host,
                SshPort = portOverride > 0 ? portOverride : t?.Port ?? 22,
                SshUser = Str("--ssh-user") ?? t?.User ?? RemoteTarget.DefaultUser,
                KeyPath = Str("--ssh-key") ?? (t?.Key is { Length: > 0 } k ? bf.Resolve(k) : RemoteTarget.DefaultKeyPath),
                Force = Flag("--force"),
            };
            AnsiConsole.MarkupLine($"Target: [white]{Markup.Escape(targetName ?? "(cli)")}[/] → [white]{Markup.Escape(deploy.SshUser)}@{Markup.Escape(host)}[/]");
        }

        string? signingKey = null;
        if (bf.Sign != null)
        {
            signingKey = bf.Sign.Key is { Length: > 0 } sk ? bf.Resolve(sk) : PackageSigner.PrivateKeyPath;
            if (!File.Exists(signingKey))
            {
                AnsiConsole.MarkupLine($"[red]Signing key not found:[/] {Markup.Escape(signingKey)} — run [cyan]bangka trust init[/] or fix sign.key.");
                return 1;
            }
        }

        var version = bf.ResolveVersion();
        AnsiConsole.Write(new Rule($"[bold cyan]{Markup.Escape(bf.Name)}[/] v[white]{Markup.Escape(version)}[/]").RuleStyle("cyan"));

        // ── 1. dotnet publish ──
        var publishDir = Path.Combine(Path.GetTempPath(), $"bangka-publish-{Guid.NewGuid():N}");
        string package;
        try
        {
            AnsiConsole.MarkupLine($"\n[bold white]Publishing[/] [grey]{Markup.Escape(bf.Build.Project)} ({Markup.Escape(bf.Build.Configuration)})[/]");
            var rc = RunStreaming("dotnet",
                ["publish", bf.Resolve(bf.Build.Project), "-c", bf.Build.Configuration, "-o", publishDir, "--nologo",
                 $"-p:Version={(Regex.IsMatch(version, @"^\d+(\.\d+){0,3}") ? Regex.Match(version, @"^\d+(\.\d+){0,3}").Value : "1.0.0")}",
                 .. bf.Build.PublishArgs],
                bf.Root);
            if (rc != 0)
            {
                AnsiConsole.MarkupLine($"[red]dotnet publish failed (exit {rc}).[/]");
                return 1;
            }

            // ── 2. Package ──
            AnsiConsole.MarkupLine("\n[bold white]Packaging[/]");
            var buildArgs = bf.ToBuildArgs(publishDir, version, signingKey);
            var buildErrors = buildArgs.Validate().ToList();
            if (buildErrors.Count > 0)
            {
                foreach (var e in buildErrors) AnsiConsole.MarkupLine($"[red]•[/] {Markup.Escape(e)}");
                return 1;
            }
            var entry = PackageBuilder.ResolveEntryDll(buildArgs);
            if (entry == null)
            {
                AnsiConsole.MarkupLine($"[red]Several entry DLLs found[/] ({Markup.Escape(string.Join(", ", PackageBuilder.EntryDllCandidates(publishDir)))}). Set [white]build.dll[/] in bangka.yml.");
                return 1;
            }
            package = await PackageBuilder.BuildAsync(buildArgs, entry, msg => AnsiConsole.MarkupLine($"  [grey]•[/] {Markup.Escape(msg)}"));
            AnsiConsole.MarkupLine($"  [green]✓[/] {Markup.Escape(Path.GetRelativePath(Directory.GetCurrentDirectory(), package))} " +
                                   $"[grey]({new FileInfo(package).Length / 1024.0 / 1024.0:F1} MB{(signingKey != null ? ", signed" : "")})[/]");
        }
        catch (Exception ex)
        {
            AnsiConsole.MarkupLine($"[red]Build failed:[/] {Markup.Escape(ex.Message)}");
            return 1;
        }
        finally
        {
            if (Directory.Exists(publishDir)) Directory.Delete(publishDir, recursive: true);
        }

        if (deploy == null) return 0;

        // ── 3. Deploy ──
        AnsiConsole.WriteLine();
        deploy.PackagePath = package;
        var envFile = bf.Resolve(bf.Env.File);
        return await new DeployService(new ConsoleDeployReporter())
            .DeployAsync(deploy, profile: null, File.Exists(envFile) ? envFile : null);
    }

    /// <summary>Runs a process (no shell), echoing its output dimmed. Returns the exit code.</summary>
    private static int RunStreaming(string exe, IEnumerable<string> args, string cwd)
    {
        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = new Process { StartInfo = psi };
        p.OutputDataReceived += (_, e) => { if (e.Data != null) AnsiConsole.MarkupLine($"  [grey]{Markup.Escape(e.Data)}[/]"); };
        p.ErrorDataReceived += (_, e) => { if (e.Data != null) AnsiConsole.MarkupLine($"  [red]{Markup.Escape(e.Data)}[/]"); };
        p.Start();
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        p.WaitForExit();
        return p.ExitCode;
    }
}
