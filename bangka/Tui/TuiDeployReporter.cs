using bangka.Services;
using Spectre.Console;
using Terminal.Gui.App;
using Terminal.Gui.Views;

namespace bangka.Tui;

/// <summary>Streams deploy progress into the TUI's detail pane. Runs on a background
/// thread; UI work is marshalled via <see cref="IApplication.Invoke(System.Action)"/>.</summary>
internal sealed class TuiDeployReporter(IApplication app, Action<string> log) : IDeployReporter
{
    private static string Plain(string markup)
    {
        try { return Markup.Remove(markup); } catch { return markup; }
    }

    public void Header(string markup) => log("── " + Plain(markup) + " ──");
    public void Title(string markup) => log("\n» " + Plain(markup));
    public void Line(string markup) => log(Plain(markup));
    public void Fail(string text) => log("\n✗ ERROR: " + text);
    public void Block(string title, string text) => log($"\n── {title} ──\n{text.TrimEnd()}");
    public void Success(string markup) => log("\n✓ " + Plain(markup));

    /// <summary>Asks on the UI thread and blocks this (background) thread for the answer.</summary>
    public bool Confirm(string markup, bool defaultValue)
    {
        var answer = defaultValue;
        using var done = new ManualResetEventSlim();
        app.Invoke(() =>
        {
            try { answer = MessageBox.Query(app, "Deploy", Plain(markup), "No", "Yes") is 1; }
            finally { done.Set(); }
        });
        done.Wait();
        log($"{Plain(markup)} → {(answer ? "yes" : "no")}");
        return answer;
    }

    public async Task UploadAsync(string label, long totalBytes, Func<Action<long>, Task> upload)
    {
        var lastPct = -1;
        await upload(done =>
        {
            var pct = totalBytes > 0 ? (int)(done * 100 / totalBytes) : 100;
            if (pct / 10 == lastPct / 10) return; // every 10%
            lastPct = pct;
            log($"    {label}: {pct}%");
        });
        if (lastPct < 100) log($"    {label}: 100%");
    }
}
