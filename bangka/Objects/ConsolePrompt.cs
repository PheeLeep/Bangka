using System;
using System.Linq;
using ArgSharp.Args;
using Spectre.Console;

namespace bangka.Objects;

/// <summary>
/// Confirmation prompts that are safe to call from non-interactive contexts (CI,
/// piped stdin). A plain <see cref="AnsiConsole.Confirm(string, bool)"/> blocks
/// forever waiting on input that will never arrive; these helpers fail safe
/// instead, and honour a <c>--yes</c> flag for scripted approval.
/// </summary>
public static class ConsolePrompt
{
    /// <summary>Set from a command's <c>--yes</c>/<c>-y</c> flag to auto-approve prompts.</summary>
    public static bool AssumeYes { get; set; }

    /// <summary>Reads the <c>--yes</c>/<c>-y</c> flag from a parsed invocation.</summary>
    public static bool YesFlag(ArgInvoke invoke) =>
        (invoke.GetArgStoreValues()
            .SingleOrDefault(a => a.Parameters.Contains("--yes") || a.Parameters.Contains("-y"))
            as ArgStore<bool>)?.TypedValue == true;

    /// <summary>Reads the <c>--yes</c> flag AND stores it in <see cref="AssumeYes"/> for the process.</summary>
    public static bool UseYesFlag(ArgInvoke invoke) => AssumeYes = YesFlag(invoke);

    /// <summary>
    /// Confirm prompt. Returns true immediately when <c>--yes</c> was passed. When
    /// stdin is not an interactive terminal and <c>--yes</c> was not passed, returns
    /// <paramref name="defaultValue"/> (callers pass false for destructive actions)
    /// with a hint, rather than blocking on input.
    /// </summary>
    public static bool Confirm(string message, bool defaultValue = false)
    {
        if (AssumeYes) return true;
        if (Console.IsInputRedirected)
        {
            AnsiConsole.MarkupLine(
                $"{message} [grey]— no interactive terminal; assuming '{(defaultValue ? "yes" : "no")}'. " +
                $"Pass [white]--yes[/] to auto-confirm.[/]");
            return defaultValue;
        }
        return AnsiConsole.Confirm(message, defaultValue);
    }
}
