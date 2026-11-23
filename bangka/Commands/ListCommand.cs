using ArgSharp.Args;
using bangka.Objects;
using bangka_lib;
using bangka.Services;
using Spectre.Console;

namespace bangka.Commands;

/// <summary>Lists services managed by Bangka on a remote host (over SSH).</summary>
public static class ListCommand
{
    public static void Load(ArgInvoke invoke) => Arguments.LoadConnectionArgs(invoke);

    public static int Run(ArgInvoke invoke)
    {
        RemoteTarget target;
        try { target = RemoteTarget.Resolve(invoke); }
        catch (Exception ex) { AnsiConsole.MarkupLine($"[red]{Markup.Escape(ex.Message)}[/]"); return 1; }

        using var session = target.Connect();
        var basePath = session.ResolveServicesBase();

        AnsiConsole.MarkupLine($"[bold]Managed Web Services[/] [grey]on {Markup.Escape(target.Host)}[/]\n");

        var services = new RemoteInspector(session).ListServices();
        if (services.Count == 0)
        {
            AnsiConsole.MarkupLine("[yellow]No services installed yet.[/]");
            AnsiConsole.MarkupLine("[grey]Deploy a package first with [white]bangka deploy[/].[/]");
            return 0;
        }

        var table = new Table()
            .Border(TableBorder.Rounded)
            .BorderColor(Color.Grey)
            .AddColumn("[grey]Service[/]")
            .AddColumn("[grey]Active[/]")
            .AddColumn("[grey]Enabled[/]")
            .AddColumn("[grey]Version[/]")
            .AddColumn("[grey]Memory[/]")
            .AddColumn("[grey]Snapshots[/]");

        foreach (var svc in services)
        {
            var activeColor = svc.Active == "active" ? "green" : svc.Active == "inactive" ? "yellow" : "red";
            var enabledColor = svc.Enabled == "enabled" ? "green" : "grey";
            table.AddRow(
                $"[bold white]{Markup.Escape(svc.Name)}[/]",
                $"[{activeColor}]{Markup.Escape(svc.Active)}[/]",
                $"[{enabledColor}]{Markup.Escape(svc.Enabled is { Length: > 0 } e ? e : "—")}[/]",
                Markup.Escape(svc.Version),
                RemoteInspector.FormatBytes(svc.MemoryBytes),
                svc.Snapshots.Count > 0 ? $"[grey]{svc.Snapshots.Count}[/]" : "[dim]0[/]");
        }

        AnsiConsole.Write(table);
        AnsiConsole.MarkupLine($"\n[grey]{services.Count} service(s) in {Markup.Escape(basePath)}[/]");
        return 0;
    }
}
