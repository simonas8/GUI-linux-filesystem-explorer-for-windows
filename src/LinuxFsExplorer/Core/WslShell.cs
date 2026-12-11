using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace LinuxFsExplorer.Core;

/// <summary>
/// A persistent root bash session inside a WSL2 distro. Commands are sent base64-encoded and
/// run in a subshell; their stdout is captured byte-exact up to a unique end marker, followed by
/// the exit code and base64-encoded stderr. One command at a time.
/// </summary>
public sealed class WslShell : IDisposable
{
    private readonly Process _proc;
    private readonly Stream _stdin;
    private readonly Stream _stdout;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly byte[] _buf = new byte[1 << 16];
    private MemoryStream _carry = new();
    private long _seq;
    private readonly StringBuilder _shellErr = new();

    public string Distro { get; }
    public bool HasExited => _proc.HasExited;
    public event EventHandler? Exited;

    private WslShell(string distro, Process proc)
    {
        Distro = distro;
        _proc = proc;
        _stdin = proc.StandardInput.BaseStream;
        _stdout = proc.StandardOutput.BaseStream;
        proc.EnableRaisingEvents = true;
        proc.Exited += (_, _) => Exited?.Invoke(this, EventArgs.Empty);
        proc.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (_shellErr) _shellErr.AppendLine(e.Data); };
        proc.BeginErrorReadLine();
    }

    public static async Task<WslShell> StartAsync(string distro)
    {
        var psi = Wsl.StartInfo(distro, "bash", "--noprofile", "--norc");
        var p = Process.Start(psi) ?? throw new InvalidOperationException("Could not start wsl.exe");
        var shell = new WslShell(distro, p);
        var r = await shell.RunAsync("echo LFX_OK; id -u").WaitAsync(TimeSpan.FromSeconds(90));
        if (!r.Text.Contains("LFX_OK") || r.Text.Trim().Split('\n')[^1].Trim() != "0")
        {
            string err;
            lock (shell._shellErr) err = shell._shellErr.ToString();
            shell.Dispose();
            throw new InvalidOperationException($"Could not start a root shell in WSL distro '{distro}'.\n{err}{r.Stderr}");
        }
        return shell;
    }

    public async Task<ShellResult> RunAsync(string script, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_proc.HasExited)
            {
                string err;
                lock (_shellErr) err = _shellErr.ToString();
                throw new InvalidOperationException("The WSL session has ended." + (err.Length > 0 ? "\n" + err : ""));
            }

            var token = $"{Interlocked.Increment(ref _seq):x}{Random.Shared.Next():x8}";
            var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(script.Replace("\r\n", "\n")));
            var line =
                $"( eval \"$(printf %s '{b64}' | base64 -d)\" ) </dev/null 2>/tmp/.lfx_err; " +
                $"__rc=$?; printf '\\n\\036LFX{token} %d ' $__rc; base64 -w0 /tmp/.lfx_err; printf '\\036\\n'\n";
            await _stdin.WriteAsync(Encoding.UTF8.GetBytes(line), CancellationToken.None); // never abandon mid-command: output would desync
            await _stdin.FlushAsync(CancellationToken.None);

            var start = Encoding.ASCII.GetBytes($"\n\x1eLFX{token} ");
            var acc = _carry;
            _carry = new MemoryStream();
            int searchFrom = 0;
            while (true)
            {
                var data = acc.GetBuffer().AsSpan(0, (int)acc.Length);
                var s = data[searchFrom..].IndexOf(start);
                if (s >= 0)
                {
                    s += searchFrom;
                    var tailStart = s + start.Length;
                    var e = data[tailStart..].IndexOf("\x1e\n"u8);
                    if (e >= 0)
                    {
                        e += tailStart;
                        var tail = Encoding.ASCII.GetString(data[tailStart..e]);
                        var sp = tail.IndexOf(' ');
                        var rc = int.Parse(sp < 0 ? tail : tail[..sp]);
                        var errB64 = sp < 0 ? "" : tail[(sp + 1)..].Trim();
                        var stderr = errB64.Length == 0 ? "" : Encoding.UTF8.GetString(Convert.FromBase64String(errB64));
                        var stdout = data[..s].ToArray();
                        var rest = data[(e + 2)..];
                        if (rest.Length > 0) _carry.Write(rest);
                        return new ShellResult(rc, stdout, stderr);
                    }
                }
                else
                {
                    searchFrom = Math.Max(0, data.Length - start.Length);
                }

                var n = await _stdout.ReadAsync(_buf, CancellationToken.None);
                if (n == 0)
                {
                    string err;
                    lock (_shellErr) err = _shellErr.ToString();
                    throw new InvalidOperationException("The WSL session ended unexpectedly." + (err.Length > 0 ? "\n" + err : ""));
                }
                acc.Write(_buf, 0, n);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<ShellResult> RunCheckedAsync(string what, string script, CancellationToken ct = default)
        => (await RunAsync(script, ct)).ThrowIfFailed(what);

    public void Dispose()
    {
        try { _stdin.Close(); } catch { }
        try { if (!_proc.WaitForExit(1500)) _proc.Kill(true); } catch { }
        _proc.Dispose();
    }
}
