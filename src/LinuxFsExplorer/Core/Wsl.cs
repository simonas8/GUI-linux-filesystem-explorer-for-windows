using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace LinuxFsExplorer.Core;

public sealed record WslDistro(string Name, int Version, bool IsDefault)
{
    public override string ToString() => IsDefault ? $"{Name} (default)" : Name;
}

public sealed record ShellResult(int ExitCode, byte[] Stdout, string Stderr)
{
    public string Text => Encoding.UTF8.GetString(Stdout);
    public bool Ok => ExitCode == 0;

    public ShellResult ThrowIfFailed(string what)
    {
        if (!Ok)
            throw new LinuxCommandException(what, ExitCode, Stderr.Trim().Length > 0 ? Stderr.Trim() : Text.Trim());
        return this;
    }
}

public sealed class LinuxCommandException(string what, int exitCode, string detail)
    : Exception(Loc.F("{0} failed (exit {1})", Loc.T(what), exitCode) + (string.IsNullOrWhiteSpace(detail) ? "" : ":\n" + detail))
{
    public int ExitCode { get; } = exitCode;
    public string Detail { get; } = detail;
}

/// <summary>Helpers around wsl.exe.</summary>
public static class Wsl
{
    public static string WslExe
    {
        get
        {
            var sys = Path.Combine(Environment.SystemDirectory, "wsl.exe");
            return File.Exists(sys) ? sys : "wsl.exe";
        }
    }

    /// <summary>Lists installed WSL distributions (from the registry, no VM start needed).</summary>
    public static List<WslDistro> GetDistros()
    {
        var list = new List<WslDistro>();
        using var lxss = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Lxss");
        if (lxss == null) return list;
        var defaultId = lxss.GetValue("DefaultDistribution") as string;
        foreach (var id in lxss.GetSubKeyNames())
        {
            using var k = lxss.OpenSubKey(id);
            if (k?.GetValue("DistributionName") is not string name) continue;
            if (name.StartsWith("docker-desktop", StringComparison.OrdinalIgnoreCase)) continue;
            var version = k.GetValue("Version") is int v ? v : 2;
            list.Add(new WslDistro(name, version, string.Equals(id, defaultId, StringComparison.OrdinalIgnoreCase)));
        }
        list.Sort((a, b) => a.IsDefault != b.IsDefault ? (a.IsDefault ? -1 : 1) : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        return list;
    }

    public static ProcessStartInfo StartInfo(string distro, params string[] command)
    {
        var psi = new ProcessStartInfo(WslExe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.Environment["WSL_UTF8"] = "1";
        psi.ArgumentList.Add("-d");
        psi.ArgumentList.Add(distro);
        psi.ArgumentList.Add("-u");
        psi.ArgumentList.Add("root");
        psi.ArgumentList.Add("--cd");
        psi.ArgumentList.Add("/");
        psi.ArgumentList.Add("-e");
        foreach (var c in command) psi.ArgumentList.Add(c);
        return psi;
    }

    /// <summary>
    /// Runs a bash script as root in a fresh process (used for long-running jobs such as big copies,
    /// so the interactive shell stays responsive). Killing it on cancel also kills the job group.
    /// </summary>
    public static async Task<ShellResult> RunJobAsync(string distro, string script, CancellationToken ct,
        Func<int, Task>? killGroup = null)
    {
        // setsid -w puts the job in its own session so a cancel can kill the whole tree.
        var psi = StartInfo(distro, "setsid", "-w", "bash", "-s");
        using var p = new Process { StartInfo = psi };
        p.Start();
        var stdoutTask = ReadAllAsync(p.StandardOutput.BaseStream);
        var pidTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stderrTask = Task.Run(async () =>
        {
            var first = await p.StandardError.ReadLineAsync();
            pidTcs.TrySetResult(int.TryParse(first, out var pid) ? pid : 0);
            return await p.StandardError.ReadToEndAsync();
        });
        var bytes = Encoding.UTF8.GetBytes("echo $$ >&2\n" + script.Replace("\r\n", "\n") + "\n");
        await p.StandardInput.BaseStream.WriteAsync(bytes);
        p.StandardInput.Close();
        try
        {
            await p.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            if (killGroup != null && pidTcs.Task.IsCompletedSuccessfully && pidTcs.Task.Result > 0)
            {
                try { await killGroup(pidTcs.Task.Result); } catch { }
            }
            try { p.Kill(true); } catch { }
            throw;
        }
        var stderr = await stderrTask;
        return new ShellResult(p.ExitCode, await stdoutTask, stderr);
    }

    private static async Task<byte[]> ReadAllAsync(Stream s)
    {
        using var ms = new MemoryStream();
        await s.CopyToAsync(ms);
        return ms.ToArray();
    }

    /// <summary>Single-quotes a string for bash.</summary>
    public static string Q(string s) => "'" + s.Replace("'", "'\\''") + "'";
}
