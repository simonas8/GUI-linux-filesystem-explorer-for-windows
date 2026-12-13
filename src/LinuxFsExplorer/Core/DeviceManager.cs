using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace LinuxFsExplorer.Core;

public sealed class VolumeBusyException(string message, Exception? cause = null) : Exception(message, cause);

/// <summary>
/// Connects Windows block sources (physical disks, image files) to the WSL2 kernel via NBD,
/// detects their partitions/filesystems and mounts them under /mnt/wsl/lfx.
/// </summary>
public sealed partial class DeviceManager : IDisposable
{
    public const string MountRoot = "/mnt/wsl/lfx";
    private const string BridgePath = "/tmp/lfx/nbd_bridge.py";

    private readonly SemaphoreSlim _attachGate = new(1, 1);
    private bool _kernelPartitions = true;

    public WslShell Shell { get; private set; }
    public string Distro => Shell.Distro;
    public ObservableCollection<AttachedDevice> Devices { get; } = new();
    public IEnumerable<MountedVolume> Volumes => Devices.SelectMany(d => d.Volumes);

    /// <summary>Raised (on a background thread) when a device stops without being detached, e.g. the USB stick was pulled.</summary>
    public event Action<AttachedDevice, string>? DeviceLost;

    private DeviceManager(WslShell shell) => Shell = shell;

    public static async Task<DeviceManager> StartAsync(string distro)
    {
        var shell = await WslShell.StartAsync(distro);
        var dm = new DeviceManager(shell);
        try
        {
            await dm.InitAsync();
        }
        catch
        {
            dm.Dispose();
            throw;
        }
        return dm;
    }

    private async Task InitAsync()
    {
        string script;
        using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("nbd_bridge.py")!)
        using (var ms = new MemoryStream())
        {
            await s.CopyToAsync(ms);
            script = Convert.ToBase64String(ms.ToArray());
        }

        var r = await Shell.RunAsync($$"""
            command -v python3 >/dev/null || { echo "python3 is not installed in this WSL distro (sudo apt install python3)" >&2; exit 3; }
            for t in blkid blockdev mount umount losetup; do command -v $t >/dev/null || { echo "$t is missing (install util-linux)" >&2; exit 3; }; done
            mkdir -p /tmp/lfx {{MountRoot}}
            printf %s '{{script}}' | base64 -d > {{BridgePath}}
            if [ ! -e /sys/module/nbd ]; then
              modprobe nbd nbds_max=16 max_part=15 || { echo "Could not load the nbd kernel module" >&2; exit 4; }
            fi
            # Clean up after a previous session that did not exit cleanly.
            awk '$2 ~ "^{{MountRoot}}/" {print $2}' /proc/mounts | sort -r | while read -r m; do umount "$m" 2>/dev/null || umount -l "$m"; done
            pkill -f {{BridgePath}} 2>/dev/null
            for d in {{MountRoot}}/*/; do [ -d "$d" ] && rmdir "$d" 2>/dev/null; done
            cat /sys/module/nbd/parameters/max_part 2>/dev/null || echo 0
            """);
        r.ThrowIfFailed("Preparing WSL");
        var maxPart = r.Text.Trim().Split('\n').LastOrDefault()?.Trim();
        _kernelPartitions = int.TryParse(maxPart, out var mp) && mp > 0;
    }

    // ------------------------------------------------------------------------------------
    // Attach
    // ------------------------------------------------------------------------------------

    public async Task<AttachedDevice> AttachDiskAsync(WinDisk disk, bool readOnly, IProgress<string>? progress = null)
    {
        if (disk.IsProtected) throw new InvalidOperationException(Loc.T("This is the Windows system disk; it cannot be attached."));
        if (!DiskEnumerator.IsElevated) throw new UnauthorizedAccessException(Loc.T("Administrator rights are required to access physical disks."));
        progress?.Report(Loc.F("Opening disk {0}…", disk.Number));
        var blk = HandleBlockDevice.OpenPhysicalDisk(disk.Number, readOnly);
        var dev = new AttachedDevice
        {
            Name = disk.FriendlyName,
            SourcePath = $@"\\.\PhysicalDrive{disk.Number}",
            DiskNumber = disk.Number,
            ReadOnly = readOnly,
        };
        return await AttachAsync(dev, blk, skipWindowsFs: true, progress);
    }

    public async Task<AttachedDevice> AttachImageAsync(string path, bool readOnly, IProgress<string>? progress = null)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is ".vhd" or ".vhdx")
            return await AttachVhdAsync(path, readOnly, progress);
        RequireRawImage(path);

        progress?.Report(Loc.T("Opening image…"));
        var blk = HandleBlockDevice.OpenImage(path, readOnly);
        var dev = new AttachedDevice
        {
            Name = Path.GetFileName(path),
            SourcePath = path,
            IsImage = true,
            ReadOnly = readOnly,
        };
        return await AttachAsync(dev, blk, skipWindowsFs: false, progress);
    }

    /// <summary>Throws, with advice, for image formats that are not plain sectors.</summary>
    internal static void RequireRawImage(string path, bool allowCompressed = false)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is ".vhd" or ".vhdx")
            throw new NotSupportedException(Loc.T("VHD/VHDX files cannot be cloned directly. Double-click the file in Windows to attach it, then choose it as a disk."));
        if (ext is ".qcow2" or ".qcow" or ".vmdk" or ".vdi")
            throw new NotSupportedException(Loc.F("{0} images are not raw disk images. Convert first, e.g.:", ext) + $"\n  qemu-img convert -O raw image{ext} image.img");
        if (ext is ".bz2" or ".zip" or ".7z")
            throw new NotSupportedException(Loc.T("Compressed images must be decompressed first."));
        if (!allowCompressed && Clone.ImageCompressionInfo.FromName(path) != Clone.ImageCompression.None)
            throw new NotSupportedException(Loc.T("Compressed images cannot be opened here. Copy them back to a disk or to a plain image with Clone image…, or decompress them first."));
    }

    private async Task<AttachedDevice> AttachVhdAsync(string path, bool readOnly, IProgress<string>? progress)
    {
        if (!DiskEnumerator.IsElevated) throw new UnauthorizedAccessException(Loc.T("Administrator rights are required to attach VHD/VHDX images."));
        progress?.Report(Loc.T("Attaching virtual disk…"));
        var output = await PowerShellAsync(
            "$ErrorActionPreference='Stop'; " +
            $"$i = Mount-DiskImage -ImagePath $env:LFX_IMG -Access {(readOnly ? "ReadOnly" : "ReadWrite")} -NoDriveLetter -PassThru; " +
            "Start-Sleep -Milliseconds 500; ($i | Get-DiskImage | Get-Disk).Number", path);
        if (!int.TryParse(output.Trim().Split('\n').Last().Trim(), out var number))
            throw new InvalidOperationException(Loc.T("Could not attach the virtual disk:") + "\n" + output);
        try
        {
            var blk = HandleBlockDevice.OpenPhysicalDisk(number, readOnly);
            var dev = new AttachedDevice
            {
                Name = Path.GetFileName(path),
                SourcePath = path,
                IsImage = true,
                DiskNumber = number,
                VhdPath = path,
                ReadOnly = readOnly,
            };
            return await AttachAsync(dev, blk, skipWindowsFs: true, progress);
        }
        catch
        {
            try { await PowerShellAsync("Dismount-DiskImage -ImagePath $env:LFX_IMG | Out-Null", path); } catch { }
            throw;
        }
    }

    /// <summary>Serves a Windows block source to the kernel as /dev/nbdX, without looking at its contents.</summary>
    private async Task ConnectAsync(AttachedDevice dev, IBlockDevice blk, IProgress<string>? progress)
    {
        dev.Block = blk;
        progress?.Report(Loc.T("Connecting to WSL…"));
        var nbd = (await Shell.RunCheckedAsync("Finding a free NBD device", """
            for d in /sys/block/nbd*; do
              [ -e "$d/pid" ] && continue
              echo "/dev/${d##*/}"; exit 0
            done
            echo "All NBD devices are in use" >&2; exit 1
            """)).Text.Trim();
        dev.NbdDevice = nbd;

        var bs = Math.Clamp(blk.SectorSize, 512, 4096);
        var psi = Wsl.StartInfo(Distro, "python3", BridgePath, nbd,
            (blk.Length / bs * bs).ToString(), bs.ToString(), dev.ReadOnly ? "1" : "0");
        var proc = Process.Start(psi) ?? throw new InvalidOperationException("Could not start wsl.exe");
        dev.Bridge = proc;

        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bridgeLog = new StringBuilder();
        proc.ErrorDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            lock (bridgeLog) bridgeLog.AppendLine(e.Data);
            if (e.Data.Contains("LFX-NBD-READY")) ready.TrySetResult();
        };
        proc.EnableRaisingEvents = true;
        proc.Exited += (_, _) =>
        {
            string log;
            lock (bridgeLog) log = bridgeLog.ToString();
            ready.TrySetException(new InvalidOperationException(Loc.T("The NBD bridge exited:") + "\n" + log));
        };
        proc.BeginErrorReadLine();

        dev.Server = new NbdServer(blk, proc.StandardOutput.BaseStream, proc.StandardInput.BaseStream);
        dev.ServerThread = dev.Server.Start(err => OnServerStopped(dev, err));

        await ready.Task.WaitAsync(TimeSpan.FromSeconds(30));

        // Wait for the kernel to bring the device up.
        await Shell.RunCheckedAsync("Starting the NBD device", $$"""
            for i in $(seq 1 100); do [ -e /sys/block/{{Path.GetFileName(nbd)}}/pid ] && exit 0; sleep 0.1; done
            echo "Timed out waiting for {{nbd}}" >&2; exit 1
            """);
    }

    /// <summary>
    /// Runs <paramref name="work"/> with the source connected as /dev/nbdX but nothing mounted, then
    /// disconnects it and closes <paramref name="blk"/>.
    /// </summary>
    internal async Task WithRawDeviceAsync(IBlockDevice blk, Func<string, Task> work)
    {
        // Stopping: a lost device surfaces as an error in "work", not as a lost mount.
        var dev = new AttachedDevice { Name = blk.Description, ReadOnly = blk.ReadOnly, Stopping = true };
        await _attachGate.WaitAsync();
        try
        {
            try { await ConnectAsync(dev, blk, null); }
            catch
            {
                await TeardownAsync(dev, force: true, quiet: true);
                throw;
            }
        }
        finally
        {
            _attachGate.Release();
        }
        try { await work(dev.NbdDevice); }
        finally { await TeardownAsync(dev, force: true, quiet: true); }
    }

    /// <summary>
    /// WSL mounts every fixed Windows drive (K: as /mnt/k). Unmounts one drive
    /// everywhere: elevated and normal WSL sessions have separate mount namespaces.
    /// </summary>
    internal async Task ReleaseWindowsDriveAsync(char letter)
    {
        await Shell.RunAsync($$"""
            seen=
            for p in /proc/[0-9]*; do
              ns=$(readlink "$p/ns/mnt") || continue
              case "$seen" in *"$ns"*) continue;; esac
              seen="$seen $ns"
              awk -v d='{{letter}}:' 'toupper(substr($1, 1, 2)) == d {print $2}' "$p/mounts" 2>/dev/null | sort -r | while read -r m; do
                nsenter -t "${p#/proc/}" -m umount "$m" 2>/dev/null || nsenter -t "${p#/proc/}" -m umount -l "$m"
              done
            done
            true
            """);
    }

    /// <summary>Finds out which filesystems this distro can enlarge, and whether it has xz.</summary>
    internal async Task<Clone.GrowTools> GetGrowToolsAsync()
    {
        var r = await Shell.RunAsync("""
            has() { for t in "$@"; do command -v "$t" >/dev/null || return 1; done; }
            kfs() { grep -qw "$1" /proc/filesystems || modprobe "$1" 2>/dev/null; }
            has e2fsck resize2fs && echo ext
            has btrfs && kfs btrfs && echo btrfs
            has xfs_growfs xfs_repair && kfs xfs && echo xfs
            has fsck.f2fs resize.f2fs && echo f2fs
            has xz && echo xz
            true
            """);
        var found = r.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return new Clone.GrowTools(found.Contains("ext"), found.Contains("btrfs"), found.Contains("xfs"), found.Contains("f2fs")) { Xz = found.Contains("xz") };
    }

    private async Task<AttachedDevice> AttachAsync(AttachedDevice dev, IBlockDevice blk, bool skipWindowsFs, IProgress<string>? progress)
    {
        await _attachGate.WaitAsync();
        try
        {
            await ConnectAsync(dev, blk, progress);

            progress?.Report(Loc.T("Detecting filesystems…"));
            var nbd = dev.NbdDevice;
            var baseDev = nbd;
            if (!_kernelPartitions)
            {
                // nbd was loaded without partition support: let a loop device scan the partitions.
                baseDev = (await Shell.RunCheckedAsync("Scanning partitions",
                    $"losetup -f -P --show {(dev.ReadOnly ? "-r " : "")}{nbd}")).Text.Trim();
                dev.LoopDevice = baseDev;
            }
            else
            {
                await Shell.RunAsync($"blockdev --rereadpt {nbd} 2>/dev/null; sleep 0.3");
            }

            var probe = await Shell.RunCheckedAsync("Detecting filesystems", $$"""
                b={{Path.GetFileName(baseDev)}}
                # The kernel scans the partition table asynchronously: wait for the partition nodes.
                if [ -n "$(blkid -p -o value -s PTTYPE /dev/$b 2>/dev/null)" ]; then
                  for i in $(seq 1 50); do ls -d /sys/block/$b/${b}p* >/dev/null 2>&1 && break; sleep 0.1; done
                  for i in $(seq 1 20); do ls /dev/${b}p* >/dev/null 2>&1 && break; sleep 0.1; done
                fi
                for p in /dev/$b $(cd /sys/block/$b && ls -d ${b}p* 2>/dev/null | sed 's#^#/dev/#'); do
                  [ -b "$p" ] || continue
                  printf 'DEV=%s\nBYTES=%s\n' "$p" "$(blockdev --getsize64 "$p")"
                  blkid -p -o export "$p" 2>/dev/null
                  printf '\036\n'
                done
                """);

            if (Environment.GetEnvironmentVariable("LFX_DEBUG") == "1")
                dev.Notes.Add("probe: " + probe.Text.Replace("\x1e", "<RS>") + " stderr: " + probe.Stderr);
            var records = ParseRecords(probe.Text);
            var partitioned = records.Count > 1;
            await MountRecordsAsync(dev, records.Where(r => !(partitioned && r["DEV"] == "/dev/" + Path.GetFileName(baseDev))).ToList(),
                skipWindowsFs, progress);

            // Rescue: no partition table Linux accepts (e.g. an MBR whose 55AA signature is damaged) and nothing on
            // the whole device either -> read the entries ourselves and probe each one through a loop device.
            var hasTable = records.Any(r => r.ContainsKey("PTTYPE"));
            if (dev.Volumes.Count == 0 && !hasTable && records.All(r => !r.ContainsKey("TYPE")))
            {
                var parts = LooseMbr.Parse(blk);
                if (parts.Count > 0)
                {
                    dev.Notes.Clear();
                    dev.Notes.Add(Loc.T("The partition table is damaged or non-standard (invalid MBR signature); its entries were read anyway."));
                    var rescued = new List<Dictionary<string, string>>();
                    foreach (var part in parts)
                    {
                        progress?.Report(Loc.F("Probing partition at {0}…", Format.Size(part.Offset)));
                        var r = await Shell.RunAsync($$"""
                            l=$(losetup -f --show {{(dev.ReadOnly ? "-r " : "")}}-o {{part.Offset}} --sizelimit {{part.Length}} {{nbd}}) || exit 1
                            printf 'DEV=%s\n' "$l"; blkid -p -o export "$l" 2>/dev/null; true
                            """);
                        var rec = ParseRecords(r.Text).FirstOrDefault();
                        if (rec == null) continue;
                        dev.ExtraLoops.Add(rec["DEV"]);
                        rec["PARTNAME"] = Loc.F("partition {0} (type 0x{1:X2}, {2})", part.Index, part.Type, Format.Size(part.Length));
                        if (!rec.ContainsKey("TYPE")) dev.Notes.Add(Loc.F("{0}: no recognised filesystem", rec["PARTNAME"]));
                        else rescued.Add(rec);
                    }
                    // Windows cannot parse this table either, so it has not mounted any of these partitions.
                    await MountRecordsAsync(dev, rescued, skipWindowsFs: false, progress);
                }
            }

            Devices.Add(dev);
            return dev;
        }
        catch
        {
            await TeardownAsync(dev, force: true, quiet: true);
            throw;
        }
        finally
        {
            _attachGate.Release();
        }
    }

    private async Task MountRecordsAsync(AttachedDevice dev, List<Dictionary<string, string>> records, bool skipWindowsFs, IProgress<string>? progress)
    {
        foreach (var rec in records)
        {
            rec.TryGetValue("TYPE", out var fs);
            var device = rec["DEV"];
            var name = rec.TryGetValue("PARTNAME", out var pn) ? pn : Path.GetFileName(device);
            rec.TryGetValue("LABEL", out var label);
            if (string.IsNullOrEmpty(fs))
            {
                if (!rec.ContainsKey("PTTYPE")) dev.Notes.Add(Loc.F("{0}: no recognised filesystem", name));
                continue;
            }
            if (FsInfo.Unsupported.Contains(fs))
            {
                dev.Notes.Add(Loc.F("{0}: {1} is not supported (skipped)", name, fs));
                continue;
            }
            if (skipWindowsFs && FsInfo.WindowsNative.Contains(fs))
            {
                dev.Notes.Add(Loc.F("{0}: {1} is handled by Windows (skipped)", name, fs));
                continue;
            }
            progress?.Report(Loc.F("Mounting {0} ({1})…", name, fs));
            try
            {
                dev.Volumes.Add(await MountAsync(dev, device, fs, label ?? "", rec));
            }
            catch (Exception ex)
            {
                dev.Notes.Add($"{name} ({fs}): {ex.Message}");
            }
        }
    }

    private async Task<MountedVolume> MountAsync(AttachedDevice dev, string device, string fs, string label, Dictionary<string, string> rec)
    {
        var safeLabel = SafeName().Replace(label, "_").Trim('_');
        var mp = $"{MountRoot}/{Path.GetFileName(device)}{(safeLabel.Length > 0 ? "-" + safeLabel : "")}";
        var forceRo = dev.ReadOnly || fs is "iso9660" or "udf" or "squashfs" or "erofs";
        var type = fs == "ntfs" ? "ntfs3" : fs;

        var attempts = new List<string>();
        if (forceRo)
        {
            attempts.Add("ro");
            if (fs is "ext3" or "ext4") attempts.Add("ro,noload");
            if (fs == "xfs") attempts.Add("ro,norecovery");
        }
        else
        {
            attempts.Add(fs is "vfat" or "exfat" ? "rw,noatime,iocharset=utf8" : "rw,noatime");
            attempts.Add("rw");
        }

        var module = FsInfo.Module(fs);
        string lastErr = "";
        foreach (var opts in attempts)
        {
            var r = await Shell.RunAsync($"""
                mkdir -p {Wsl.Q(mp)}
                {(module != null ? $"modprobe {module} 2>/dev/null" : ":")}
                mount -t {type} -o {opts} {device} {Wsl.Q(mp)}
                """);
            if (r.Ok)
            {
                var vol = new MountedVolume
                {
                    Owner = dev,
                    Device = device,
                    FsType = fs,
                    Label = label,
                    MountPoint = mp,
                    ReadOnly = opts.StartsWith("ro", StringComparison.Ordinal),
                };
                await RefreshSpaceAsync(vol);
                return vol;
            }
            lastErr = r.Stderr.Trim();
        }
        await Shell.RunAsync($"rmdir {Wsl.Q(mp)} 2>/dev/null");
        throw new InvalidOperationException(lastErr.Length > 0 ? lastErr : "mount failed");
    }

    public async Task RefreshSpaceAsync(MountedVolume v)
    {
        var r = await Shell.RunAsync($"df -B1 --output=size,avail {Wsl.Q(v.MountPoint)} | tail -n 1");
        var parts = r.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2 && long.TryParse(parts[0], out var size) && long.TryParse(parts[1], out var free))
        {
            v.Size = size;
            v.Free = free;
        }
    }

    // ------------------------------------------------------------------------------------
    // Detach
    // ------------------------------------------------------------------------------------

    public async Task DetachAsync(AttachedDevice dev, bool force = false)
    {
        await _attachGate.WaitAsync();
        try
        {
            await TeardownAsync(dev, force, quiet: false);
            Devices.Remove(dev);
        }
        finally
        {
            _attachGate.Release();
        }
    }

    public async Task DetachAllAsync(bool force)
    {
        foreach (var d in Devices.ToList())
        {
            try { await DetachAsync(d, force); } catch when (force) { }
        }
    }

    private async Task TeardownAsync(AttachedDevice dev, bool force, bool quiet)
    {
        // 1. unmount
        foreach (var v in dev.Volumes.ToList())
        {
            var r = await Shell.RunAsync($"sync -f {Wsl.Q(v.MountPoint)} 2>/dev/null; umount {Wsl.Q(v.MountPoint)}");
            if (!r.Ok)
            {
                if (!force)
                {
                    var users = (await Shell.RunAsync($$"""
                        for p in /proc/[0-9]*; do
                          c=$(readlink "$p/cwd" 2>/dev/null) || continue
                          case "$c" in {{Wsl.Q(v.MountPoint)}}|{{Wsl.Q(v.MountPoint)}}/*) echo "$(cat $p/comm) (pid ${p#/proc/})";; esac
                        done | sort -u | head -n 5
                        """)).Text.Trim();
                    throw new VolumeBusyException(
                        Loc.F("\"{0}\" is in use and cannot be unmounted.", v.DisplayName) + "\n" +
                        (users.Length > 0 ? Loc.F("Used by: {0}", users.Replace("\n", ", ")) + "\n" : "") +
                        Loc.T("Close any program or Explorer window that is using it, or force the unmount."));
                }
                await Shell.RunAsync($"sync; umount -l {Wsl.Q(v.MountPoint)}");
            }
            await Shell.RunAsync($"rmdir {Wsl.Q(v.MountPoint)} 2>/dev/null");
            dev.Volumes.Remove(v);
        }

        // 2. disconnect the NBD device
        dev.Stopping = true;
        foreach (var l in dev.ExtraLoops)
            await Shell.RunAsync($"losetup -d {l}");
        dev.ExtraLoops.Clear();
        if (dev.LoopDevice != null)
            await Shell.RunAsync($"losetup -d {dev.LoopDevice}");
        if (!string.IsNullOrEmpty(dev.NbdDevice) && dev.Bridge is { HasExited: false })
        {
            await Shell.RunAsync($"blockdev --flushbufs {dev.NbdDevice} 2>/dev/null; python3 {BridgePath} --disconnect {dev.NbdDevice}");
        }

        if (dev.Bridge != null)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await dev.Bridge.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                try { dev.Bridge.Kill(true); } catch { }
            }
            dev.Bridge.Dispose();
            dev.Bridge = null;
        }
        dev.ServerThread?.Join(TimeSpan.FromSeconds(5));
        dev.Block?.Dispose();
        dev.Block = null;

        // 3. release Windows-side resources
        if (dev.VhdPath != null)
        {
            try { await PowerShellAsync("Dismount-DiskImage -ImagePath $env:LFX_IMG | Out-Null", dev.VhdPath); }
            catch when (quiet) { }
        }
    }

    private void OnServerStopped(AttachedDevice dev, Exception? error)
    {
        if (dev.Stopping) return;
        var reason = error?.Message ?? "the device was disconnected";
        _ = Task.Run(async () =>
        {
            try
            {
                foreach (var v in dev.Volumes.ToList())
                    await Shell.RunAsync($"umount -l {Wsl.Q(v.MountPoint)}; rmdir {Wsl.Q(v.MountPoint)} 2>/dev/null");
            }
            catch { }
            DeviceLost?.Invoke(dev, reason);
        });
    }

    // ------------------------------------------------------------------------------------

    private static List<Dictionary<string, string>> ParseRecords(string text)
    {
        var list = new List<Dictionary<string, string>>();
        foreach (var block in text.Split('\x1e'))
        {
            var d = new Dictionary<string, string>();
            foreach (var line in block.Split('\n'))
            {
                var eq = line.IndexOf('=');
                if (eq <= 0) continue;
                d[line[..eq].Trim()] = Unescape(line[(eq + 1)..]);
            }
            if (d.ContainsKey("DEV")) list.Add(d);
        }
        return list;
    }

    private static string Unescape(string s)
    {
        if (!s.Contains('\\')) return s;
        var sb = new StringBuilder();
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] == '\\' && i + 1 < s.Length) i++;
            sb.Append(s[i]);
        }
        return sb.ToString();
    }

    private static async Task<string> PowerShellAsync(string command, string imagePath)
    {
        var psi = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-Command");
        psi.ArgumentList.Add(command);
        psi.Environment["LFX_IMG"] = imagePath;
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEndAsync();
        var e = p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        if (p.ExitCode != 0) throw new InvalidOperationException((await e).Trim());
        return await o;
    }

    [GeneratedRegex("[^A-Za-z0-9._-]+")]
    private static partial Regex SafeName();

    public void Dispose()
    {
        foreach (var d in Devices.ToList())
        {
            d.Stopping = true;
            try { d.Bridge?.Kill(true); } catch { }
            d.Block?.Dispose();
        }
        Shell.Dispose();
    }
}
