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

public static class BuildCommand
{

    public static void Load(ArgInvoke invoke)
    {
        LoadBuildArgs(invoke);
    }


    public static int Run(ArgInvoke invoke)
    {
        return RunAsync(invoke).GetAwaiter().GetResult();
    }

    private static async Task<int> RunAsync(ArgInvoke invoke)
    {
        BuildArgs opts;
        try
        {
            opts = BuildArgs.Parse(invoke);
        }
        catch (ArgumentException ex)
        {
            AnsiConsole.MarkupLine($"[red]Argument error:[/] {ex.Message}");
            return 1;
        }
        // ── Load profile if supplied, CLI flags override profile values ─────
        if (!string.IsNullOrWhiteSpace(opts.Profile))
        {
            try
            {
                var profile = DeploymentProfile.Load(opts.Profile);
                opts = profile.ApplyToBuildArgs(opts);
                AnsiConsole.MarkupLine($"Profile loaded: [bold]{opts.Profile}[/]");
            }
            catch (FileNotFoundException ex)
            {
                AnsiConsole.MarkupLine($"[red]Profile error:[/] {ex.Message}");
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

        AnsiConsole.MarkupLine($"[bold cyan]Building package[/] [white]{opts.Name}[/] v[white]{opts.Version}[/]\n");

        // ── Resolve entry DLL (prompt only when ambiguous) ──
        string entryDll;
        try
        {
            entryDll = PackageBuilder.ResolveEntryDll(opts) ?? AnsiConsole.Prompt(
                new SelectionPrompt<string>()
                    .Title("[yellow]Multiple entry points found.[/] [cyan]Which is the entry DLL?[/]")
                    .AddChoices(PackageBuilder.EntryDllCandidates(opts.PublishDir)));
        }
        catch (FileNotFoundException ex)
        {
            AnsiConsole.MarkupLine($"[red]{Markup.Escape(ex.Message)}[/]");
            return 1;
        }
        AnsiConsole.MarkupLine($"Entry DLL: [bold]{Markup.Escape(entryDll)}[/]");

        string finalPath;
        string signedNote = "[grey]unsigned[/]";
        try
        {
            finalPath = await AnsiConsole.Status().StartAsync("Building package…", ctx =>
                PackageBuilder.BuildAsync(opts, entryDll, msg =>
                {
                    ctx.Status(Markup.Escape(msg));
                    AnsiConsole.MarkupLine($"[grey]•[/] {Markup.Escape(msg)}");
                }));
            if (opts.Sign) signedNote = $"[green]signed[/] → {Path.GetFileName(finalPath)}.sig";
        }
        catch (Exception ex)
        {
            AnsiConsole.MarkupLine($"[red]Build failed:[/] {Markup.Escape(ex.Message)}");
            return 1;
        }
        {
            var size = new FileInfo(finalPath).Length;

            AnsiConsole.WriteLine();
            var dataPathNote = string.IsNullOrWhiteSpace(opts.DataPath)
                ? "[grey]none[/]"
                : $"[white]{opts.DataPath}[/]";
            var panel = new Panel(
                    $"[bold white]{opts.Name}[/] v[white]{opts.Version}[/]\n" +
                    $"[grey]Path:[/]  [white]{Path.GetFullPath(finalPath)}[/]\n" +
                    $"[grey]Size:[/]  [white]{size / 1024.0:F1} KB[/]\n" +
                    $"[grey]CF  :[/]  [white]{(opts.HasCloudflare ? "yes" : "no")}[/]\n" +
                    $"[grey]Data:[/]  {dataPathNote}\n" +
                    $"[grey]Sign:[/]  {signedNote}")
                .Header("[bold green] Package Ready [/]")
                .BorderColor(Color.Green);

            AnsiConsole.Write(panel);
            return 0;
        }
    }
}
