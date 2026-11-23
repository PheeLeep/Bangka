using bangka.Objects;
using bangka.Services;
using Spectre.Console;

namespace bangka.Commands;

/// <summary>Renders deploy progress to the terminal (the classic `bangka deploy` look).</summary>
public sealed class ConsoleDeployReporter : IDeployReporter
{
    public void Header(string markup)
    {
        AnsiConsole.Write(new Rule($"[bold cyan]{markup}[/]").RuleStyle("cyan"));
        AnsiConsole.WriteLine();
    }

    public void Title(string markup) => AnsiConsole.MarkupLine($"\n[bold white]{markup}[/]");
    public void Line(string markup) => AnsiConsole.MarkupLine(markup);

    public void Fail(string text)
    {
        AnsiConsole.WriteLine();
        AnsiConsole.Write(new Panel(Markup.Escape(text)).BorderColor(Color.Red).Header("[bold red][[X]] ERROR [/]"));
    }

    public void Block(string title, string text)
    {
        AnsiConsole.Write(new Rule($"[red]{Markup.Escape(title)}[/]").RuleStyle("red"));
        AnsiConsole.WriteLine(text);
    }

    public void Success(string markup)
    {
        AnsiConsole.WriteLine();
        AnsiConsole.Write(new Panel(markup).Header("[bold green] Deployment Complete [/]").BorderColor(Color.Green));
    }

    public bool Confirm(string markup, bool defaultValue) => ConsolePrompt.Confirm("  " + markup, defaultValue);

    public Task UploadAsync(string label, long totalBytes, Func<Action<long>, Task> upload) =>
        AnsiConsole.Progress()
            .AutoRefresh(true)
            .Columns(new TaskDescriptionColumn(), new ProgressBarColumn(), new TransferSpeedColumn(), new SpinnerColumn())
            .StartAsync(async ctx =>
            {
                var task = ctx.AddTask($"       {label}", maxValue: totalBytes);
                await upload(done => task.Value = done);
                task.Value = totalBytes;
                task.StopTask();
            });
}
