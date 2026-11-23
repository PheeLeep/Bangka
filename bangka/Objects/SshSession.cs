using System;
using Renci.SshNet;
using Spectre.Console;

namespace bangka.Objects;

public sealed class SshSession : IDisposable
{
    private readonly SshClient _ssh;
    private readonly ScpClient _scp;
    private bool _disposed;

    public string Host { get; }
    public int Port { get; }

    private SshSession(SshClient ssh, ScpClient scp, string host, int port)
    {
        _ssh = ssh;
        _scp = scp;
        Host = host;
        Port = port;
    }

    // ── Factory ───────────────────────────────────────────────────────────────

    /// <summary>Connect using private-key authentication (the default for deploy and all
    /// post-bootstrap commands, which authenticate as the configured SSH user).</summary>
    public static SshSession Connect(
        string host, int port, string user, string privateKeyPath,
        KnownHostsStore knownHosts, bool force = false)
    {
        var keyFile = new PrivateKeyFile(privateKeyPath);
        return Connect(host, port, user, knownHosts, force,
            () => new PrivateKeyAuthenticationMethod(user, keyFile));
    }

    /// <summary>Connect using password authentication. Used only by 'bangka server init'
    /// to bootstrap a fresh host as an admin/sudo user before the deploy key exists.
    /// Answers both the 'password' and 'keyboard-interactive' methods OpenSSH may negotiate.</summary>
    public static SshSession ConnectPassword(
        string host, int port, string user, string password,
        KnownHostsStore knownHosts, bool force = false)
    {
        return Connect(host, port, user, knownHosts, force, () =>
        {
            var kbd = new KeyboardInteractiveAuthenticationMethod(user);
            kbd.AuthenticationPrompt += (_, e) =>
            {
                foreach (var prompt in e.Prompts)
                    prompt.Response = password;
            };
            return kbd;
        }, () => new PasswordAuthenticationMethod(user, password));
    }

    private static SshSession Connect(
        string host, int port, string user,
        KnownHostsStore knownHosts, bool force,
        params Func<AuthenticationMethod>[] authFactories)
    {
        // Each ConnectionInfo consumes its own auth-method instances.
        var connSsh = new ConnectionInfo(host, port, user,
            authFactories.Select(f => f()).ToArray());
        var connScp = new ConnectionInfo(host, port, user,
            authFactories.Select(f => f()).ToArray());

        var ssh = new SshClient(connSsh);
        var scp = new ScpClient(connScp, Renci.SshNet.RemotePathTransformation.ShellQuote);

        // ── Fingerprint trust check ───────────────────────────────────────────
        string? capturedFingerprint = null;

        ssh.HostKeyReceived += (_, e) =>
        {
            capturedFingerprint = BitConverter.ToString(e.FingerPrint)
                                              .Replace("-", ":").ToLowerInvariant();

            if (knownHosts.TryGet(host, port, out var trusted))
            {
                if (trusted == capturedFingerprint)
                {
                    e.CanTrust = true;
                    return;
                }

                // Fingerprint changed — very suspicious
                AnsiConsole.MarkupLine($"\n[bold red]⚠  WARNING: Host fingerprint has changed![/]");
                AnsiConsole.MarkupLine($"   [grey]Expected:[/] [red]{trusted}[/]");
                AnsiConsole.MarkupLine($"   [grey]Received:[/] [yellow]{capturedFingerprint}[/]");
                AnsiConsole.MarkupLine("[red]This could indicate a man-in-the-middle attack.[/]");

                // A changed fingerprint is never auto-accepted: --force does not apply,
                // and with no TTY we reject rather than block on input.
                if (!force && !Console.IsInputRedirected)
                {
                    var accept = AnsiConsole.Confirm("[yellow]Accept new fingerprint anyway?[/]", defaultValue: false);
                    e.CanTrust = accept;
                    if (accept)
                        knownHosts.Trust(host, port, capturedFingerprint);
                }
                else
                {
                    e.CanTrust = false;
                }
                return;
            }

            // New / untrusted host
            AnsiConsole.MarkupLine($"\n[yellow]The authenticity of host [white]{host}:{port}[/] cannot be established.[/]");
            AnsiConsole.MarkupLine($"   [grey]Host key fingerprint:[/] [white]{capturedFingerprint}[/]");

            // First-use trust: --force accepts non-interactively; otherwise prompt,
            // but fail closed (reject) when there is no interactive terminal.
            var trust = force
                ? true
                : !Console.IsInputRedirected
                    && AnsiConsole.Confirm("[yellow]Do you want to trust this host and continue?[/]", defaultValue: false);
            if (!force && Console.IsInputRedirected)
                AnsiConsole.MarkupLine("[red]No interactive terminal to confirm host trust.[/] Pass [white]--force[/] to accept.");

            e.CanTrust = trust;
            if (trust)
                knownHosts.Trust(host, port, capturedFingerprint);
        };

        scp.HostKeyReceived += (_, e) =>
        {
            var scpFingerprint = BitConverter.ToString(e.FingerPrint)
                                            .Replace("-", ":").ToLowerInvariant();
            // If SSH already verified this exact fingerprint, trust it
            if (capturedFingerprint == scpFingerprint)
            {
                e.CanTrust = true;
                return;
            }
            // Fingerprint mismatch between the SSH and SCP channels is a hallmark of
            // a man-in-the-middle. This is an integrity failure, not a first-use trust
            // decision, so --force (which only suppresses the interactive trust prompt)
            // must NOT override it — always reject, and never persist the odd key.
            AnsiConsole.MarkupLine($"\n[bold red]⚠  WARNING: SCP host fingerprint does not match SSH fingerprint![/]");
            AnsiConsole.MarkupLine($"   [grey]SSH expected:[/] [red]{capturedFingerprint}[/]");
            AnsiConsole.MarkupLine($"   [grey]SCP received:[/] [yellow]{scpFingerprint}[/]");
            AnsiConsole.MarkupLine("[red]Refusing the connection (a mismatch here cannot be forced past).[/]");
            e.CanTrust = false;
        };
        
        ssh.Connect();
        scp.Connect();

        return new SshSession(ssh, scp, host, port);
    }

    // ── Remote execution ──────────────────────────────────────────────────────

    /// <summary>Runs a command and returns (exit code, stdout, stderr).</summary>
    public (int ExitCode, string Stdout, string Stderr) Run(string command)
    {
        using var cmd = _ssh.CreateCommand(command);
        cmd.CommandTimeout = TimeSpan.FromMinutes(5);
        var stdout = cmd.Execute();
        return (cmd.ExitStatus ?? -1, stdout.TrimEnd(), cmd.Error.TrimEnd());
    }

    /// <summary>Runs a command and throws if exit code is non-zero.</summary>
    public string RunOrThrow(string command)
    {
        var (code, out_, err) = Run(command);
        if (code != 0)
            throw new InvalidOperationException(
                $"Remote command failed (exit {code}): {command}\nStderr: {err}");
        return out_;
    }

    // ── Privilege escalation ──────────────────────────────────────────────────

    /// <summary>
    /// True if the connected SSH user is root (uid=0).
    /// Set by DetectPrivileges() during deploy Step 2.
    /// </summary>
    public bool IsRoot { get; private set; } = false;

    public void SetIsRoot(bool value) => IsRoot = value;

    /// <summary>
    /// Runs the root-owned bangka-helper (the only thing the deploy user may sudo).
    /// Every argument is shell-quoted; the helper re-validates them server-side.
    /// </summary>
    public (int ExitCode, string Stdout, string Stderr) Helper(params string[] args)
        => Run((IsRoot ? "" : "sudo -n ") + RemoteHelper.Path + " " +
               string.Join(" ", args.Select(bangka_lib.ShellUtil.Quote)));

    /// <summary>Helper variant that throws on non-zero exit.</summary>
    public string HelperOrThrow(params string[] args)
    {
        var (code, out_, err) = Helper(args);
        if (code != 0)
            throw new InvalidOperationException(
                $"bangka-helper {string.Join(' ', args)} failed (exit {code}): {err}");
        return out_;
    }

    /// <summary>Uploads text into the deploy-owned staging dir for the helper to pick up.</summary>
    public void Stage(string text, string fileName)
    {
        RunOrThrow($"mkdir -p {RemoteHelper.StagingDir} && chmod 700 {RemoteHelper.StagingDir}");
        UploadText(text, $"{RemoteHelper.StagingDir}/{fileName}");
    }

    /// <summary>Runs a command feeding <paramref name="stdin"/> on its standard input, so
    /// secrets (e.g. a sudo password) never appear in the remote process list.</summary>
    public (int ExitCode, string Stdout, string Stderr) RunWithInput(string command, string stdin)
    {
        using var cmd = _ssh.CreateCommand(command);
        cmd.CommandTimeout = TimeSpan.FromMinutes(5);
        var ar = cmd.BeginExecute();
        using (var input = cmd.CreateInputStream())
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(stdin);
            input.Write(bytes, 0, bytes.Length);
        }
        var stdout = cmd.EndExecute(ar);
        return (cmd.ExitStatus ?? -1, stdout.TrimEnd(), cmd.Error.TrimEnd());
    }

    // ── SCP file transfer ─────────────────────────────────────────────────────

    public void Upload(string localPath, string remoteDir, Action<long, long>? progress = null)
    {
        if (progress != null)
            _scp.Uploading += (_, e) => progress(e.Uploaded, e.Size);

        _scp.Upload(new FileInfo(localPath), remoteDir);
    }

    /// <summary>Writes bytes to a local temp file and uploads them to <paramref name="remotePath"/>.</summary>
    public void UploadBytes(byte[] data, string remotePath)
    {
        var tmp = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(tmp, data);
            _scp.Upload(new FileInfo(tmp), remotePath);
        }
        finally { File.Delete(tmp); }
    }

    /// <summary>Writes UTF-8 text to a local temp file and uploads it to <paramref name="remotePath"/>.</summary>
    public void UploadText(string text, string remotePath) =>
        UploadBytes(System.Text.Encoding.UTF8.GetBytes(text), remotePath);

    // ── Streaming execution (for `logs --follow`) ──────────────────────────────

    /// <summary>Runs a long-lived command, invoking <paramref name="onData"/> as output
    /// arrives, until the token is cancelled or the command exits.
    /// ReadLine() blocks on the SSH channel, so cancellation can't be observed by
    /// polling the token — instead we register a callback that cancels the remote
    /// command and closes the stream, which unblocks the blocked read.</summary>
    public void StreamCommand(string command, Action<string> onData, CancellationToken token)
    {
        using var cmd = _ssh.CreateCommand(command);
        var async = cmd.BeginExecute();
        var outputStream = cmd.OutputStream;   // available once execution has begun
        using var reg = token.Register(() =>
        {
            try { cmd.CancelAsync(); } catch { }
            try { outputStream?.Close(); } catch { }
        });

        using var reader = new StreamReader(outputStream);
        try
        {
            string? line;
            while (!token.IsCancellationRequested && (line = reader.ReadLine()) != null)
                onData(line);
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            // Expected: the stream was closed by the cancellation callback.
        }
        finally
        {
            try { if (!async.IsCompleted) cmd.CancelAsync(); } catch { }
        }
    }

    // ── Privilege detection ────────────────────────────────────────────────────

    /// <summary>Detects whether the connected user is root and sets <see cref="IsRoot"/>.
    /// When not root, verifies passwordless sudo for the bangka-helper is available.
    /// Returns (isRoot, sudoOk). sudoOk is always true when root.</summary>
    public (bool IsRoot, bool SudoOk) DetectPrivileges()
    {
        var (code, uid, _) = Run("id -u");
        var root = code == 0 && uid.Trim() == "0";
        SetIsRoot(root);
        var (helperCode, _, _) = Helper("version");
        return (root, helperCode == 0);
    }

    /// <summary>Returns the Bangka-managed services base directory on the remote
    /// (<see cref="bangka_lib.Constants.ServicesBase"/>, a system path — not the
    /// deploy user's home — so services can run under a systemd DynamicUser).</summary>
    public string ResolveServicesBase() => bangka_lib.Constants.ServicesBase;

    // ── Public key retrieval ──────────────────────────────────────────────────

    /// <summary>
    /// Reads the public key corresponding to the given private key path.
    /// Tries <keyPath>.pub first; falls back to ssh-keygen -y.
    /// </summary>
    public static string GetPublicKey(string privateKeyPath)
    {
        var pubPath = privateKeyPath + ".pub";
        if (File.Exists(pubPath))
            return File.ReadAllText(pubPath).Trim();

        // Fallback: derive public key via ssh-keygen (master OS must have it)
        var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = "ssh-keygen",
            Arguments = $"-y -f \"{privateKeyPath}\"",
            RedirectStandardOutput = true,
            UseShellExecute = false
        })!;
        var pub = proc.StandardOutput.ReadToEnd().Trim();
        proc.WaitForExit();
        return pub;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _scp.Disconnect(); } catch { }
        try { _ssh.Disconnect(); } catch { }
        _scp.Dispose();
        _ssh.Dispose();
    }
}
