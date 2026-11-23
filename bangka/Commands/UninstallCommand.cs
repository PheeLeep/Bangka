using ArgSharp.Args;
using bangka.Objects;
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

        var (_, activeOut, _) = session.Run($"systemctl is-active {q} 2>/dev/null");
        if (activeOut.Trim() == "active")
        {
            AnsiConsole.MarkupLine("  [grey]Stopping service...[/]");
            session.Helper("svc", "stop", serviceName);
        }

        AnsiConsole.MarkupLine("  [grey]Disabling service...[/]");
        session.Helper("svc", "disable", serviceName);

        // Remove the DynamicUser StateDirectory while the unit is still loaded (and
        // now stopped). systemd stores the data at /var/lib/private/bangka/<name>
        // with a /var/lib/bangka/<name> symlink, so `systemctl clean` is required —
        // rm on the symlink alone would orphan the private target. A direct rm of
        // both paths follows as a safety net (and covers non-DynamicUser leftovers).
        if (!keepData)
        {
            AnsiConsole.MarkupLine("  [grey]Removing data directory (systemctl clean)...[/]");
            session.Helper("clean-state", serviceName);
        }
        else
        {
            AnsiConsole.MarkupLine("  [grey]Keeping data directory as requested (--keep-data).[/]");
        }

        if (svcCode == 0)
        {
            AnsiConsole.MarkupLine("  [grey]Removing systemd unit file...[/]");
            var (urc, _, uerr) = session.Helper("unit-remove", serviceName);
            if (urc != 0) AnsiConsole.MarkupLine($"  [yellow]Unit not removed:[/] {Markup.Escape(uerr)}");
        }

        if (instCode == 0)
        {
            AnsiConsole.MarkupLine("  [grey]Removing install directory...[/]");
            session.Run($"rm -rf {ShellUtil.Quote(installPath)}");
        }

        if (!keepSnapshots)
        {
            var (rbCode, _, _) = session.Run($"test -d {ShellUtil.Quote(rollbackDir)} && echo yes");
            if (rbCode == 0)
            {
                AnsiConsole.MarkupLine("  [grey]Removing rollback snapshots...[/]");
                session.Run($"rm -rf {ShellUtil.Quote(rollbackDir)}");
            }
        }
        else
        {
            AnsiConsole.MarkupLine("  [grey]Keeping rollback snapshots as requested.[/]");
        }

        // Drop this service's cloudflared route (per-service file and/or the
        // ingress entry in the main config), using the hostname recorded at deploy.
        var cfHost = ReadCloudflareHostname(session, basePath, serviceName);
        var (cfCode, _, _) = session.Run($"test -f /etc/cloudflared/{serviceName}.yml && echo yes");
        if (cfCode == 0 || cfHost != null)
        {
            AnsiConsole.MarkupLine("  [grey]Removing Cloudflare route...[/]");
            session.Helper("cf-remove", serviceName, cfHost ?? "");
            session.Run($"rm -f {ShellUtil.Quote($"{basePath}/.cloudflare/{serviceName}.host")}");
        }

        AnsiConsole.Write(new Panel(
                $"[bold green]✓[/] [white]{Markup.Escape(serviceName)}[/] has been uninstalled.")
            .Header("[bold green] Uninstall Complete [/]").BorderColor(Color.Green));
        return 0;
    }

    private static string? ReadCloudflareHostname(SshSession session, string basePath, string serviceName)
    {
        var (code, host, _) = session.Run($"cat {ShellUtil.Quote($"{basePath}/.cloudflare/{serviceName}.host")} 2>/dev/null");
        host = host.Trim();
        return code == 0 && System.Text.RegularExpressions.Regex.IsMatch(host, "^[A-Za-z0-9]([A-Za-z0-9.-]*[A-Za-z0-9])?$") ? host : null;
    }
}
