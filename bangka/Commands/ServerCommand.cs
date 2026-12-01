using ArgSharp;
using ArgSharp.Args;
using bangka.Objects;
using bangka_lib;
using Spectre.Console;

namespace bangka.Commands;

/// <summary>
/// Provisions a remote host for Bangka using the SSH user you already have — no
/// dedicated deploy account. `server init` installs the root-owned bangka-helper,
/// grants that user passwordless sudo for the helper ONLY (not a shell, not
/// cp/tee/sed), and hands it ownership of /srv/bangka so file work needs no root.
/// A stolen key can therefore manage Bangka services but cannot become root via sudo.
/// </summary>
public static class ServerCommand
{
    private const string SudoersFile = "/etc/sudoers.d/bangka";
    private const string LegacyUser = "bangka-deploy";
    private const string LegacySudoers = "/etc/sudoers.d/bangka-deploy";
    private const string LegacyMarker = "/etc/bangka/deploy-user";

    public static void Load(ArgInvoke serverInvoke)
    {
        ArgInvoke? initInvoke = null, statusInvoke = null, removeInvoke = null;

        initInvoke = serverInvoke.AddArgumentAction(["init"],
            () => Environment.Exit(Program.Guard(() => Init(initInvoke!))),
            "Install bangka-helper and grant your SSH user sudo for it only");
        LoadAdminArgs(initInvoke);

        statusInvoke = serverInvoke.AddArgumentAction(["status"],
            () => Environment.Exit(Program.Guard(() => ShowStatus(statusInvoke!))),
            "Show helper / sudoers / /srv/bangka state on the server");
        LoadAdminArgs(statusInvoke);

        removeInvoke = serverInvoke.AddArgumentAction(["remove"],
            () => Environment.Exit(Program.Guard(() => Remove(removeInvoke!))),
            "Remove bangka-helper and its sudoers rule (deployed services are kept)");
        LoadAdminArgs(removeInvoke);
    }

    private static void LoadAdminArgs(ArgInvoke invoke)
    {
        invoke.AddArgument<string>(["--ssh-host"], helpMsg: "Target server hostname or IP (e.g. its Tailscale name)");
        invoke.AddArgument(["--ssh-port"], helpMsg: "SSH port (default: 22)", defaultValue: 22);
        invoke.AddArgument<string>(["--ssh-user"], helpMsg: "Your SSH user on the server; must be able to sudo (default: local username)");
        invoke.AddArgument<string>(["--ssh-key"], helpMsg: "SSH private key (default: ~/.ssh/id_ed25519 etc.; password auth if none found)");
        invoke.AddArgument<string>(["--ssh-password"], helpMsg: "Login password (optional; prompted securely if needed)");
        invoke.AddArgument<bool>(["--force"], helpMsg: "Skip the host-fingerprint trust prompt");
        invoke.AddArgument<bool>(["--yes", "-y"], helpMsg: "Auto-confirm prompts (for non-interactive/scripted use)");
        invoke.ArgumentZeroAction = ArgSharpClass.ArgZeroAction.TreatAsSuccess;
    }

    // ── Admin connection ────────────────────────────────────────────────────

    private sealed class Admin : IDisposable
    {
        public required SshSession Session { get; init; }
        public required string User { get; init; }
        public required bool IsRoot { get; init; }
        public required string? Password { get; init; }
        public string Host => Session.Host;

        /// <summary>Runs a command as root: directly if root, via `sudo -n` if the user
        /// has passwordless sudo, else `sudo -S` with the password fed on stdin (never
        /// on the command line, so it can't be read from the remote process list).</summary>
        public (int, string, string) Sudo(string command)
        {
            if (IsRoot) return Session.Run(command);
            if (Password == null) return Session.Run($"sudo -n {command}");
            return Session.RunWithInput($"sudo -S -p '' {command}", Password + "\n");
        }

        public string SudoOrThrow(string command)
        {
            var (code, outp, err) = Sudo(command);
            if (code != 0)
                throw new InvalidOperationException($"Privileged command failed (exit {code}): {command}\n{err}");
            return outp;
        }

        public void Dispose() => Session.Dispose();
    }

    private static Admin ConnectAdmin(ArgInvoke invoke, out string? keyUsed)
    {
        var vals = invoke.GetArgStoreValues();
        string? Get(string p) => (vals.SingleOrDefault(a => a.Parameters.Contains(p)) as ArgStore<string>)?.Value;
        var host = Get("--ssh-host");
        var user = Get("--ssh-user");
        var key = Get("--ssh-key");
        var password = Get("--ssh-password");
        var port = (vals.SingleOrDefault(a => a.Parameters.Contains("--ssh-port")) as ArgStore<int>)?.TypedValue ?? 22;
        var force = (vals.SingleOrDefault(a => a.Parameters.Contains("--force")) as ArgStore<bool>)?.TypedValue == true;

        if (string.IsNullOrWhiteSpace(host)) throw new ArgumentException("--ssh-host is required.");
        if (string.IsNullOrWhiteSpace(user)) user = RemoteTarget.DefaultUser;
        if (!ShellUtil.IsValidUserName(user)) throw new ArgumentException($"Invalid SSH user '{user}'.");
        if (string.IsNullOrWhiteSpace(key) && File.Exists(RemoteTarget.DefaultKeyPath)) key = RemoteTarget.DefaultKeyPath;

        var knownHosts = new KnownHostsStore();
        SshSession session;
        keyUsed = null;
        if (!string.IsNullOrWhiteSpace(key) && File.Exists(key))
        {
            try
            {
                session = SshSession.Connect(host, port, user, key, knownHosts, force);
                keyUsed = key;
            }
            catch (Renci.SshNet.Common.SshAuthenticationException)
            {
                AnsiConsole.MarkupLine($"[yellow]Key {Markup.Escape(key)} was not accepted — falling back to password.[/]");
                session = PasswordConnect();
            }
        }
        else session = PasswordConnect();

        SshSession PasswordConnect()
        {
            if (string.IsNullOrEmpty(password))
                password = AnsiConsole.Prompt(new TextPrompt<string>($"[grey]Password for {user}@{host}:[/]").Secret());
            return SshSession.ConnectPassword(host, port, user, password, knownHosts, force);
        }

        var (code, uid, _) = session.Run("id -u");
        var isRoot = code == 0 && uid.Trim() == "0";
        string? sudoPw = null;
        if (!isRoot)
        {
            var (nopw, _, _) = session.Run("sudo -n true");
            if (nopw != 0)
            {
                sudoPw = !string.IsNullOrEmpty(password)
                    ? password
                    : AnsiConsole.Prompt(new TextPrompt<string>($"[grey]sudo password for {user}:[/]").Secret());
                var (ok, _, _) = session.RunWithInput("sudo -S -p '' true", sudoPw + "\n");
                if (ok != 0) { session.Dispose(); throw new InvalidOperationException($"'{user}' cannot sudo on {host} (wrong password or not a sudoer)."); }
            }
        }

        return new Admin { Session = session, User = user, IsRoot = isRoot, Password = sudoPw };
    }

    // ── init ────────────────────────────────────────────────────────────────

    private static int Init(ArgInvoke invoke)
    {
        ConsolePrompt.UseYesFlag(invoke);
        Admin admin;
        string? keyUsed;
        try { admin = ConnectAdmin(invoke, out keyUsed); }
        catch (Exception ex) { AnsiConsole.MarkupLine($"[red]{Markup.Escape(ex.Message)}[/]"); return 1; }

        using (admin)
        {
            try
            {
                AnsiConsole.MarkupLine($"[bold cyan]Provisioning {Markup.Escape(admin.Host)} for {Markup.Escape(admin.User)}[/]\n");

                // ── 1. Install the root-owned helper ──
                var (_, home, _) = admin.Session.Run("printf %s \"$HOME\"");
                var tmpHelper = $"{home.Trim()}/.bangka-helper.{Guid.NewGuid():N}";
                admin.Session.UploadText(RemoteHelper.Script.Replace("\r\n", "\n") + "\n", tmpHelper);
                var helperDir = RemoteHelper.Path[..RemoteHelper.Path.LastIndexOf('/')];
                admin.SudoOrThrow($"install -d -m 755 -o root -g root {helperDir}");
                admin.SudoOrThrow($"install -m 755 -o root -g root {ShellUtil.Quote(tmpHelper)} {RemoteHelper.Path}");
                admin.Session.Run($"rm -f {ShellUtil.Quote(tmpHelper)}");
                AnsiConsole.MarkupLine($"[green]bangka-helper installed:[/] {RemoteHelper.Path}");

                // ── 2. Sudoers: the helper and nothing else ──
                WriteSudoers(admin);

                // ── 3. /srv/bangka owned by the user (file work needs no root) ──
                admin.SudoOrThrow($"install -d -m 755 {Constants.ServicesBase}");
                admin.SudoOrThrow($"chown -R {ShellUtil.Quote(admin.User)}: {Constants.ServicesBase}");
                AnsiConsole.MarkupLine($"[green]{Constants.ServicesBase}[/] is owned by {Markup.Escape(admin.User)}.");

                // Read service journals (for `bangka logs`) without sudo.
                admin.Sudo($"usermod -aG systemd-journal {ShellUtil.Quote(admin.User)}");

                // ── 4. Adopt units deployed before the helper existed ──
                admin.Sudo("bash -c " + ShellUtil.Quote(
                    "for f in /etc/systemd/system/*.service; do " +
                    "grep -q '^WorkingDirectory=/srv/bangka/' \"$f\" 2>/dev/null || continue; " +
                    "head -n1 \"$f\" | grep -qxF '# managed-by: bangka' && continue; " +
                    "sed -i '1i # managed-by: bangka' \"$f\"; done"));

                // ── 5. Password login? authorise the local key for next time ──
                if (keyUsed == null && File.Exists(RemoteTarget.DefaultKeyPath + ".pub"))
                {
                    var pub = File.ReadAllText(RemoteTarget.DefaultKeyPath + ".pub").Trim();
                    admin.Session.Run("mkdir -p ~/.ssh && chmod 700 ~/.ssh && touch ~/.ssh/authorized_keys && chmod 600 ~/.ssh/authorized_keys");
                    admin.Session.Run($"grep -qxF {ShellUtil.Quote(pub)} ~/.ssh/authorized_keys || printf '%s\\n' {ShellUtil.Quote(pub)} >> ~/.ssh/authorized_keys");
                    AnsiConsole.MarkupLine($"[green]Authorised[/] {RemoteTarget.DefaultKeyPath}.pub for key login.");
                }

                // ── 6. Retire the old bangka-deploy account if present ──
                var (legacy, _, _) = admin.Session.Run($"id {LegacyUser} 2>/dev/null");
                if (legacy == 0 && ConsolePrompt.Confirm(
                        $"[yellow]Legacy user '{LegacyUser}' (root-equivalent sudo) found. Remove it?[/]", defaultValue: true))
                {
                    admin.Sudo($"rm -f {LegacySudoers} {LegacyMarker}");
                    admin.Sudo($"userdel -r {LegacyUser} 2>&1");
                    AnsiConsole.MarkupLine($"[green]Removed {LegacyUser} and its sudoers rule.[/]");
                }

                AnsiConsole.Write(new Panel(
                        $"[bold green]✓[/] [white]{Markup.Escape(admin.Host)}[/] is ready for [white]{Markup.Escape(admin.User)}[/].\n\n" +
                        $"[grey]Sudo:[/] only [white]{RemoteHelper.Path}[/]\n" +
                        $"[grey]Installs:[/] [white]{Constants.ServicesBase}[/] (owned by you)\n\n" +
                        $"Deploy with:\n  [grey]bangka deploy --ssh-host {Markup.Escape(admin.Host)} --ssh-user {Markup.Escape(admin.User)} --package <pkg>[/]\n" +
                        "[grey](log out/in once so the systemd-journal group applies to `bangka logs`)[/]")
                    .Header("[bold green] Server Ready [/]").BorderColor(Color.Green));
                return 0;
            }
            catch (Exception ex)
            {
                AnsiConsole.MarkupLine($"[red]Server init failed:[/] {Markup.Escape(ex.Message)}");
                return 1;
            }
        }
    }

    private static void WriteSudoers(Admin admin)
    {
        if (admin.IsRoot)
        {
            AnsiConsole.MarkupLine("[grey]Connected as root — no sudoers rule needed.[/]");
            return;
        }
        var content =
            "# bangka — managed by 'bangka server'. DO NOT EDIT.\n" +
            $"# {admin.User} may run ONLY the validating bangka-helper as root.\n" +
            $"{admin.User} ALL=(root) NOPASSWD: {RemoteHelper.Path}\n";

        var (_, home, _) = admin.Session.Run("printf %s \"$HOME\"");
        var tmp = $"{home.Trim()}/.bangka-sudoers.{Guid.NewGuid():N}";
        admin.Session.UploadText(content, tmp);
        try
        {
            var (vc, _, verr) = admin.Sudo($"visudo -c -f {ShellUtil.Quote(tmp)}");
            if (vc != 0) throw new InvalidOperationException($"sudoers validation failed: {verr}");
            admin.SudoOrThrow($"install -m 440 -o root -g root {ShellUtil.Quote(tmp)} {SudoersFile}");
        }
        finally { admin.Session.Run($"rm -f {ShellUtil.Quote(tmp)}"); }
        AnsiConsole.MarkupLine($"[green]Sudoers rule validated:[/] {SudoersFile}");
    }

    // ── status ──────────────────────────────────────────────────────────────

    private static int ShowStatus(ArgInvoke invoke)
    {
        Admin admin;
        try { admin = ConnectAdmin(invoke, out _); }
        catch (Exception ex) { AnsiConsole.MarkupLine($"[red]{Markup.Escape(ex.Message)}[/]"); return 1; }

        using (admin)
        {
            var table = new Table().Border(TableBorder.Rounded).BorderColor(Color.Grey)
                .AddColumn("[grey]Item[/]").AddColumn("[grey]Status[/]");

            var (hv, hvOut, _) = admin.Session.Run($"{RemoteHelper.Path} version 2>/dev/null");
            table.AddRow("bangka-helper", hv != 0 ? "[red]missing[/]"
                : hvOut.Trim() == RemoteHelper.Version ? $"[green]v{hvOut.Trim()}[/]"
                : $"[yellow]v{Markup.Escape(hvOut.Trim())} (outdated — rerun server init)[/]");

            var (sd, _, _) = admin.Sudo($"test -f {SudoersFile}");
            table.AddRow("sudoers rule", sd == 0 ? "[green]present[/]" : "[yellow]missing[/]");

            var (_, owner, _) = admin.Session.Run($"stat -c %U {Constants.ServicesBase} 2>/dev/null");
            table.AddRow(Constants.ServicesBase, owner.Trim() == admin.User ? $"[green]owned by {Markup.Escape(admin.User)}[/]"
                : string.IsNullOrWhiteSpace(owner) ? "[yellow]missing[/]" : $"[yellow]owned by {Markup.Escape(owner.Trim())}[/]");

            var (legacy, _, _) = admin.Session.Run($"id {LegacyUser} 2>/dev/null");
            table.AddRow($"legacy {LegacyUser}", legacy == 0 ? "[red]present — run server init to remove[/]" : "[green]absent[/]");

            AnsiConsole.Write(table);
            return 0;
        }
    }

    // ── remove ──────────────────────────────────────────────────────────────

    private static int Remove(ArgInvoke invoke)
    {
        ConsolePrompt.UseYesFlag(invoke);
        Admin admin;
        try { admin = ConnectAdmin(invoke, out _); }
        catch (Exception ex) { AnsiConsole.MarkupLine($"[red]{Markup.Escape(ex.Message)}[/]"); return 1; }

        using (admin)
        {
            AnsiConsole.MarkupLine($"[yellow]This removes bangka-helper and {SudoersFile} from {Markup.Escape(admin.Host)}. Deployed services keep running.[/]");
            if (!ConsolePrompt.Confirm("Continue?", defaultValue: false))
            {
                AnsiConsole.MarkupLine("[grey]Cancelled.[/]");
                return 0;
            }
            admin.Sudo($"rm -f {SudoersFile} {RemoteHelper.Path}");
            AnsiConsole.MarkupLine("[green]bangka-helper and sudoers rule removed.[/]");
            return 0;
        }
    }
}
