using ArgSharp.Args;
using bangka.Objects;
using bangka.Services;
using bangka_lib;
using Spectre.Console;

namespace bangka.Commands;

/// <summary>Uninstalls a service from a remote host (over SSH).</summary>
public static class UninstallCommand
{
    public static void Load(ArgInvoke invoke)
    {
        Arguments.LoadConnectionArgs(invoke);
        invoke.AddArgument<string>(["--service-name"], isRequired: true, helpMsg: "Service name to uninstall");
        invoke.AddArgument<bool>(["--keep-snapshots"], helpMsg: "Keep rollback snapshots after uninstall");
        invoke.AddArgument<bool>(["--keep-data"], helpMsg: "Keep the service data directory after uninstall");
    }

    public static int Run(ArgInvoke invoke)
    {
        var vals = invoke.GetArgStoreValues();
        var snArg = vals.SingleOrDefault(a => a.Parameters.Contains("--service-name")) as ArgStore<string>;
        var keepSnapshots = (vals.SingleOrDefault(a => a.Parameters.Contains("--keep-snapshots")) as ArgStore<bool>)?.TypedValue == true;
        var keepData = (vals.SingleOrDefault(a => a.Parameters.Contains("--keep-data")) as ArgStore<bool>)?.TypedValue == true;

        if (snArg is null || string.IsNullOrWhiteSpace(snArg.TypedValue))
        {
            AnsiConsole.MarkupLine("[red]--service-name is required.[/]");
            return 1;
        }
        var serviceName = snArg.TypedValue;
        try { ShellUtil.ValidateServiceName(serviceName); }
        catch (ArgumentException ex) { AnsiConsole.MarkupLine($"[red]{Markup.Escape(ex.Message)}[/]"); return 1; }
        ConsolePrompt.UseYesFlag(invoke);

        RemoteTarget target;
        try { target = RemoteTarget.Resolve(invoke); }
        catch (Exception ex) { AnsiConsole.MarkupLine($"[red]{Markup.Escape(ex.Message)}[/]"); return 1; }

        using var session = target.Connect();
        var q = ShellUtil.Quote(serviceName);
        var basePath = session.ResolveServicesBase();
        var installPath = $"{basePath}/{serviceName}";
        var rollbackDir = $"{basePath}/.rollback/{serviceName}";
        var serviceFile = $"/etc/systemd/system/{serviceName}.service";

        var (instCode, _, _) = session.Run($"test -d {ShellUtil.Quote(installPath)} && echo yes");
        var (svcCode, _, _) = session.Run($"test -f {ShellUtil.Quote(serviceFile)} && echo yes");
        if (instCode != 0 && svcCode != 0)
        {
            AnsiConsole.MarkupLine($"[yellow]Service [white]{Markup.Escape(serviceName)}[/] does not appear to be installed.[/]");
            return 1;
        }

        if (!ConsolePrompt.Confirm($"[yellow]Uninstall [white]{Markup.Escape(serviceName)}[/] from {Markup.Escape(target.Host)}?[/]", defaultValue: false))
        {
            AnsiConsole.MarkupLine("[grey]Cancelled.[/]");
            return 0;
        }
        AnsiConsole.WriteLine();

        new ServiceActions(session).Uninstall(serviceName, keepData, keepSnapshots,
            msg => AnsiConsole.MarkupLine($"  [grey]{Markup.Escape(msg)}[/]"));

        AnsiConsole.Write(new Panel(
                $"[bold green]✓[/] [white]{Markup.Escape(serviceName)}[/] has been uninstalled.")
            .Header("[bold green] Uninstall Complete [/]").BorderColor(Color.Green));
        return 0;
    }
}
