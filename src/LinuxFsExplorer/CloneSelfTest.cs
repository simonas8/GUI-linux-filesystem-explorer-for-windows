using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LinuxFsExplorer.Core;
using LinuxFsExplorer.Core.Clone;
using LinuxFsExplorer.Dialogs;

namespace LinuxFsExplorer;

/// <summary>
/// Headless clone: LinuxFsExplorer.exe --selftest-clone source target [--size MB] [--log file] [--cancel-after MB] [--force] [N=MB | N=max ...]
/// source: image file or disk:N. target: image file, or disk:N when that is a mounted VHD.
/// A target name ending in .zst, .gz or .xz makes a compressed image. "N=MB" asks for a new size for volume N. The log goes to target.clonetest.log; exit code 0 = success.
/// It never writes to a real drive: there is no confirmation here, so only virtual disks are accepted, or any disk inside a Hyper-V virtual machine.
/// </summary>
internal static class CloneSelfTest
{
    public static async Task<int> RunAsync(string sourceArg, string targetArg, string[] options)
    {
        var log = new StringWriter();
        void L(string s) => log.WriteLine($"{DateTime.Now:HH:mm:ss.fff} {s}");
        string? Option(string name) => Array.IndexOf(options, name) is >= 0 and var i && i + 1 < options.Length ? options[i + 1] : null;
        var logPath = Option("--log") ?? targetArg + ".clonetest.log";
        var ok = false;
        long memory = 0;
        DeviceManager? dm = null;
        try
        {
            WinDisk? Disk(string arg) => !arg.StartsWith("disk:", StringComparison.Ordinal) ? null
                : DiskEnumerator.GetDisks().FirstOrDefault(d => d.Number == int.Parse(arg[5..])) ?? throw new Exception(arg + " not found");
            var sourceDisk = Disk(sourceArg);
            var targetDisk = Disk(targetArg);
            if (targetDisk != null && targetDisk.BusType != "File-backed virtual" && !InVirtualMachine())
                throw new Exception($"{targetDisk.Title} ({targetDisk.BusType}) is not a virtual disk; refusing to overwrite it");

            if (InVirtualMachine()) L("in a virtual machine, without WSL");
            else dm = await DeviceManager.StartAsync(Wsl.GetDistros().FirstOrDefault()?.Name ?? throw new Exception("no WSL distro"));
            var tools = dm != null ? await dm.GetGrowToolsAsync() : GrowTools.Nothing;
            L($"tools: {tools}");

            CloneSource layout;
            using (var dev = CloneEngine.OpenForLayout(sourceDisk, sourceArg, dm?.Distro))
                layout = CloneSource.Read(dev, tools);
            var size = targetDisk?.Size ?? (Option("--size") is { } mb ? long.Parse(mb) * ClonePlan.MiB : layout.Length);
            var plan = new ClonePlan(layout, size) { ToDisk = targetDisk != null };
            if (CloneWindow.LiveNotes(sourceDisk, plan) is { Length: > 0 } notes) L("notes: " + notes);
            var compression = targetDisk == null ? ImageCompressionInfo.FromName(targetArg) : ImageCompression.None;
            L($"layout: {layout.Kind}, sector {layout.SectorSize}, length {layout.Length}, required {plan.RequiredLength}, target {size}, fits {plan.Fits}, spare {plan.Spare}");
            foreach (var v in plan.Volumes)
                L($"  #{v.Number} {v.TypeName} fs={v.Fs} label={v.Label} offset={v.SourceOffset} length={v.Length} max={plan.MaxLength(v)} {v.FixedReason}");

            if (plan.Fits) CheckLimits(plan);
            foreach (var o in options.Where(o => o.Contains('=')))
            {
                var kv = o.Split('=');
                var v = plan.Volumes.First(x => x.Number == int.Parse(kv[0]));
                var asked = kv[1] == "max" ? long.MaxValue : long.Parse(kv[1]) * ClonePlan.MiB;
                L($"  volume {v.Number}: asked {asked}, set {plan.SetLength(v, asked)}, spare {plan.Spare}");
            }

            if (compression != ImageCompression.None)
            {
                plan.KeepLayout();
                size = plan.TargetLength;
                L($"compressing with {compression}, image length {size}");
            }

            using var cts = new CancellationTokenSource();
            var last = "";
            var cancelAfter = Option("--cancel-after") is { } c ? long.Parse(c) * ClonePlan.MiB / (double)size : double.MaxValue;
            var progress = new SyncProgress(p =>
            {
                var stage = p.Text.Split(':')[0];
                if (stage != last) L(last = stage);
                if (p.Fraction == 1) L("  " + p.Text);
                if (p.Fraction >= cancelAfter) cts.Cancel();
            });
            memory = PrivateMemory();
            var result = await CloneEngine.RunAsync(new CloneRequest(sourceDisk, sourceDisk == null ? sourceArg : null,
                targetDisk, targetDisk == null ? targetArg : null, plan) { Force = options.Contains("--force"), Compression = compression }, dm, progress, cts.Token);
            if (CloneEngine.LiveDetails is { } details) L("live: " + details);
            foreach (var v in plan.Volumes) L($"  #{v.Number} -> offset={v.NewOffset} length={v.NewLength}");
            if (result.CompressedSize is { } z) L($"compressed to {z} ({100.0 * z / size:0.0}%)");
            foreach (var w in result.Warnings) L("WARNING: " + w);
            // The app stays open after a clone, so the large buffers must be given back to Windows.
            var kept = PrivateMemory() - memory;
            L($"memory kept after the clone: {kept >> 20} MB");
            if (kept > 64 << 20) throw new Exception("the clone did not return its memory");
            ok = result.Warnings.Count == 0;
        }
        catch (Exception ex)
        {
            L("FAILED: " + ex);
            var kept = memory != 0 ? PrivateMemory() - memory : 0;
            L($"memory kept after the failure: {kept >> 20} MB" + (kept > 64 << 20 ? " MEMORY NOT RETURNED" : ""));
        }
        finally
        {
            dm?.Dispose();
            L(ok ? "CLONE PASSED" : "CLONE FAILED");
            await File.WriteAllTextAsync(logPath, log.ToString());
        }
        return ok ? 0 : 1;
    }

    private static bool InVirtualMachine()
    {
        using var search = new System.Management.ManagementObjectSearcher("SELECT Model FROM Win32_ComputerSystem");
        return search.Get().Cast<System.Management.ManagementObject>().Any(o => o["Model"] as string == "Virtual Machine");
    }

    internal static long PrivateMemory()
    {
        using var me = System.Diagnostics.Process.GetCurrentProcess();
        return me.PrivateMemorySize64;
    }

    /// <summary>No request, however large, may push the layout past the end of the target.</summary>
    private static void CheckLimits(ClonePlan plan)
    {
        void Check(string what)
        {
            var end = plan.Volumes[^1].NewOffset + plan.Volumes[^1].NewLength + plan.Source.TailReserve;
            if (end > plan.TargetLength) throw new Exception($"{what}: layout ends at {end}, target is {plan.TargetLength}");
            for (int i = 1; i < plan.Volumes.Count; i++)
                if (plan.Volumes[i].NewOffset < plan.Volumes[i - 1].NewOffset + plan.Volumes[i - 1].NewLength)
                    throw new Exception($"{what}: volumes overlap");
            if (plan.Volumes.Any(v => v.NewLength < v.Length)) throw new Exception($"{what}: a volume shrank");
        }
        Check("initial");
        foreach (var v in plan.Volumes)
        {
            foreach (var ask in new[] { long.MaxValue, plan.TargetLength, -5, v.Length + plan.Spare / 2, v.Length + plan.Spare / 3 })
            {
                var max = plan.MaxLength(v);
                var set = plan.SetLength(v, ask);
                if (set > max) throw new Exception($"volume {v.Number}: got {set}, allowed {max}");
                Check($"volume {v.Number} asked {ask}");
            }
        }
        var target = plan.TargetLength;
        plan.SetTarget(plan.RequiredLength);
        Check("shrunk target");
        plan.SetTarget(target);
        foreach (var v in plan.Volumes) plan.SetLength(v, 0);
    }

    /// <summary>Reports on the calling thread, so cancelling takes effect at a known point.</summary>
    private sealed class SyncProgress(Action<CloneProgress> report) : IProgress<CloneProgress>
    {
        public void Report(CloneProgress value) => report(value);
    }
}
