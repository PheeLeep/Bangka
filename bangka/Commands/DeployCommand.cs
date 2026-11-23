using System;
using System.IO.Compression;
using ArgSharp.Args;
using bangka.Objects;
using bangka.Services;
using bangka.Properties;
using bangka_lib;
using bangka_lib.Objects;
using Spectre.Console;
using static bangka.Commands.Arguments;

namespace bangka.Commands;

public static class DeployCommand
{
    public static void Load(ArgInvoke invoke)
    {
        LoadDeployArgs(invoke);
        // Also accept build inputs so `deploy` can build the package inline when
        // --package is omitted (ArgSharp.IgnoreConflictArgument tolerates the
        // --profile/--out flags shared with the deploy arg set).
        LoadBuildArgs(invoke);
        invoke.AddArgument<bool>(["--rebuild"], helpMsg: "Rebuild the package before deploying even if it already exists");
    }
    public static int Run(ArgInvoke invoke)
    {
        return RunAsync(invoke).GetAwaiter().GetResult();
    }

    private static async Task<int> RunAsync(ArgInvoke invoke)
    {
        DeployArgs opts;
        try { opts = DeployArgs.Parse(invoke); }
        catch (ArgumentException ex)
        {
            AnsiConsole.MarkupLine($"[red]Argument error:[/] {ex.Message}");
            return 1;
        }
        ConsolePrompt.UseYesFlag(invoke);

        // ── Load profile if supplied, CLI flags override profile values ─────
        DeploymentProfile? profile = null;
        if (!string.IsNullOrWhiteSpace(opts.Profile))
        {
            try
            {
                profile = DeploymentProfile.Load(opts.Profile);
                opts = profile.ApplyToDeployArgs(opts);
                AnsiConsole.MarkupLine($"Profile loaded: [bold]{opts.Profile}[/]");

                // Auto-resolve package path from profile outDir + name if not supplied
                if (string.IsNullOrWhiteSpace(opts.PackagePath) && profile != null)
                {
                    var pkgDir = string.IsNullOrWhiteSpace(profile.OutDir) ? "." : profile.OutDir;
                    var pkgName = $"{profile.Name}-{profile.Version}.bangka";
                    var pkgPath = Path.Combine(pkgDir, pkgName);
                    if (File.Exists(pkgPath))
                    {
                        opts.PackagePath = pkgPath;
                        AnsiConsole.MarkupLine($"Package resolved from profile: [bold]{pkgPath}[/]");
                    }
                }
            }
            catch (FileNotFoundException ex)
            {
                AnsiConsole.MarkupLine($"[red]Profile error:[/] {ex.Message}");
                return 1;
            }
        }

        // ── Build the package inline when one wasn't supplied (or --rebuild) ──
        var rebuild = (invoke.GetArgStoreValues()
            .SingleOrDefault(a => a.Parameters.Contains("--rebuild")) as ArgStore<bool>)?.TypedValue == true;
        var signRequested = (invoke.GetArgStoreValues()
            .SingleOrDefault(a => a.Parameters.Contains("--sign")) as ArgStore<bool>)?.TypedValue == true;
        var signingKey = (invoke.GetArgStoreValues()
            .SingleOrDefault(a => a.Parameters.Contains("--signing-key")) as ArgStore<string>)?.Value;
        bool builtInline = false;
        if (string.IsNullOrWhiteSpace(opts.PackagePath) || rebuild)
        {
            BuildArgs? bopts = null;
            try
            {
                bopts = BuildArgs.Parse(invoke);
                if (profile != null) bopts = profile.ApplyToBuildArgs(bopts);
            }
            catch (ArgumentException) { /* e.g. --sign without key; BuildCommand.Run will report */ }

            bool canBuild = bopts != null
                && !string.IsNullOrWhiteSpace(bopts.Name)
                && !string.IsNullOrWhiteSpace(bopts.Version)
                && !string.IsNullOrWhiteSpace(bopts.PublishDir);

            if (rebuild && !canBuild)
            {
                AnsiConsole.MarkupLine("[red]--rebuild requires build inputs (--publish/--name/--version, or a profile).[/]");
                return 1;
            }

            if (canBuild)
            {
                var outDir = string.IsNullOrWhiteSpace(bopts!.OutDir) ? "." : bopts.OutDir;
                var expectedPkg = Path.Combine(outDir, $"{bopts.Name}-{bopts.Version}.bangka");
                if (rebuild || !File.Exists(expectedPkg))
                {
                    AnsiConsole.MarkupLine("[grey]No package supplied — building inline...[/]\n");
                    var rc = BuildCommand.Run(invoke);
                    if (rc != 0) return rc;
                    builtInline = true;   // BuildCommand already signed it if --sign was set
                    AnsiConsole.WriteLine();
                }
                else
                {
                    AnsiConsole.MarkupLine($"[grey]Reusing existing package: [white]{expectedPkg}[/] (use --rebuild to force).[/]");
                }
                opts.PackagePath = expectedPkg;
            }
        }

        // ── Sign the resolved package if --sign was requested but the package
        //    wasn't just built-and-signed inline (e.g. a profile-resolved or
        //    explicitly-passed --package). Without this, --sign was silently ignored.
        if (signRequested && !builtInline && !string.IsNullOrWhiteSpace(opts.PackagePath) && File.Exists(opts.PackagePath))
        {
            if (string.IsNullOrWhiteSpace(signingKey))
            {
                AnsiConsole.MarkupLine("[red]--sign requires --signing-key <path>.[/]");
                return 1;
            }
            if (!File.Exists(signingKey))
            {
                AnsiConsole.MarkupLine($"[red]Signing key not found:[/] {Markup.Escape(signingKey)}");
                return 1;
            }
            try
            {
                PackageSigner.SignPackage(opts.PackagePath, signingKey);
                AnsiConsole.MarkupLine($"[green]✓[/] Package signed → {Path.GetFileName(opts.PackagePath)}.sig");
            }
            catch (Exception ex)
            {
                AnsiConsole.MarkupLine($"[red]Signing failed:[/] {Markup.Escape(ex.Message)}");
                return 1;
            }
        }

        var errors = opts.Validate().ToList();
        if (errors.Count > 0)
        {
            AnsiConsole.MarkupLine("[red]Validation failed:[/]");
            foreach (var e in errors)
                AnsiConsole.MarkupLine($"[red]•[/] {e}");
            return 1;
        }

        // Resolve the local .env (secrets) to ship out-of-band, if any.
        var localEnvPath = ResolveLocalEnvFile(invoke);
        if (localEnvPath != null)
            AnsiConsole.MarkupLine($"Environment file: [bold]{localEnvPath}[/] [grey](shipped out-of-band, not packaged)[/]");

        var reporter = new ConsoleDeployReporter();
        return await new DeployService(reporter).DeployAsync(opts, profile, localEnvPath);
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Resolves the local .env file to ship out-of-band: an explicit --env-file
    /// (now a LOCAL path) if given, otherwise ./.env by convention. Returns null
    /// when there's no env file to ship.
    /// </summary>
    private static string? ResolveLocalEnvFile(ArgInvoke invoke)
    {
        var explicitVal = (invoke.GetArgStoreValues()
            .SingleOrDefault(a => a.Parameters.Contains("--env-file")) as ArgStore<string>)?.Value;
        if (!string.IsNullOrWhiteSpace(explicitVal))
        {
            if (File.Exists(explicitVal)) return Path.GetFullPath(explicitVal);
            AnsiConsole.MarkupLine($"[yellow]--env-file '{Markup.Escape(explicitVal)}' not found — skipping.[/]");
            return null;
        }
        return File.Exists(".env") ? Path.GetFullPath(".env") : null;
    }

}
