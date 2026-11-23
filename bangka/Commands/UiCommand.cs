using ArgSharp.Args;
using bangka.Objects;
using bangka.Tui;
using Spectre.Console;

namespace bangka.Commands;

/// <summary>`bangka ui` — opens the interactive dashboard for a host.</summary>
public static class UiCommand
{
    public static int Run(ArgInvoke invoke)
    {
        RemoteTarget target;
        try { target = RemoteTarget.Resolve(invoke); }
        catch (Exception ex) { AnsiConsole.MarkupLine($"[red]{Markup.Escape(ex.Message)}[/]"); return 1; }

        // Connect in the normal console first so the host-trust prompt and any
        // auth errors are shown plainly before the full-screen UI takes over.
        AnsiConsole.MarkupLine($"[grey]Connecting to {Markup.Escape(target.User)}@{Markup.Escape(target.Host)}…[/]");
        using var session = target.Connect();
        using var tui = new BangkaTui(session, target.Host);
        return tui.Run();
    }
}
