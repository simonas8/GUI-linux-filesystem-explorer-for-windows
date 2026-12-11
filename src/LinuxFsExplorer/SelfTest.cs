using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LinuxFsExplorer.Core;

namespace LinuxFsExplorer;

/// <summary>
/// Headless end-to-end test of the backend: LinuxFsExplorer.exe --selftest image.img [distro]
/// Writes a log to image.img.selftest.log and returns exit code 0 on success.
/// </summary>
internal static class SelfTest
{
    public static Task<int> RunAsync(string image, string? distro) => RunAsync(image, null, true, distro, image + ".selftest.log");

    /// <summary>
    /// Physical disk test: LinuxFsExplorer.exe --selftest-disk N [--rw] (needs admin).
    /// Read-only unless --rw: the disk handle is opened without write access and volumes are mounted ro.
    /// </summary>
    public static Task<int> RunDiskAsync(int disk, bool write, string? distro)
        => RunAsync(null, disk, write, distro, Path.Combine(Path.GetTempPath(), "LinuxFsExplorer-disk-selftest.log"));

    private static async Task<int> RunAsync(string? image, int? diskNumber, bool write, string? distro, string logPath)
    {
        var log = new StringWriter();
        void L(string s) { log.WriteLine($"{DateTime.Now:HH:mm:ss.fff} {s}"); }
        var ok = false;
        DeviceManager? dm = null;
        try
        {
            distro ??= Wsl.GetDistros().FirstOrDefault()?.Name ?? throw new Exception("no WSL distro");
            L($"distro: {distro}");
            dm = await DeviceManager.StartAsync(distro);
            L("backend started");
            var fs = new LinuxFileSystem(dm);

            AttachedDevice dev;
            if (diskNumber is int n0)
            {
                L($"elevated: {DiskEnumerator.IsElevated}");
                var disk = DiskEnumerator.GetDisks().FirstOrDefault(d => d.Number == n0) ?? throw new Exception($"disk {n0} not found");
                L($"disk: {disk.Title} | {disk.Subtitle} | sector {disk.SectorSize}\n{disk.PartitionSummary}");
                try
                {
                    using var raw = HandleBlockDevice.OpenPhysicalDisk(n0, readOnly: true);
                    L($"raw open ok: length {raw.Length}, sector {raw.SectorSize}");
                    void Dump(string what, long off, int len)
                    {
                        var b = new byte[len];
                        try { raw.Read(off, b); }
                        catch (Exception ex) { L($"  {what} @ {off}: READ ERROR {ex.GetType().Name}: {ex.Message}"); return; }
                        var zero = b.All(x => x == 0);
                        L($"  {what} @ {off}: {(zero ? "all zeros" : "")}");
                        for (int i = 0; i < len && !zero; i += 32)
                        {
                            var row = b.AsSpan(i, Math.Min(32, len - i));
                            if (row.ToArray().All(x => x == 0)) continue;
                            L($"    {i:x4}: {Convert.ToHexString(row)}  {new string(row.ToArray().Select(c => c is >= 32 and < 127 ? (char)c : '.').ToArray())}");
                        }
                    }
                    Dump("LBA0", 0, 512);
                    Dump("LBA1", 512, 512);
                    foreach (var lp in LooseMbr.Parse(raw))
                        L($"  loose MBR entry {lp.Index}: type 0x{lp.Type:X2} offset {lp.Offset} length {Format.Size(lp.Length)}");
                    foreach (var p in disk.Partitions)
                    {
                        Dump($"part{p.Number} start", p.Offset, 512);
                        Dump($"part{p.Number} +1024 (ext superblock)", p.Offset + 1024, 512);
                    }
                }
                catch (Exception ex) { L("raw open FAILED: " + ex.Message); }
                dev = await dm.AttachDiskAsync(disk, readOnly: !write, new Progress<string>(p => L("  " + p)));
            }
            else
            {
                dev = await dm.AttachImageAsync(image!, readOnly: false, new Progress<string>(p => L("  " + p)));
            }
            L($"attached {dev.NbdDevice}; volumes: {string.Join(", ", dev.Volumes.Select(v => $"{v.Device} {v.FsType} '{v.Label}' at {v.MountPoint} ({v.SpaceText})"))}");
            foreach (var n in dev.Notes) L("  note: " + n);
            if (diskNumber != null)
            {
                var k = await dm.Shell.RunAsync($"blkid -p {dev.NbdDevice}; head -c 512 {dev.NbdDevice} | od -A x -t x1z | head -n 40; dmesg | grep -i nbd | tail -n 8");
                L("  kernel view:\n" + k.Text + k.Stderr);
            }
            if (dev.Volumes.Count == 0) throw new Exception("no volumes mounted");

            foreach (var vol in dev.Volumes)
            {
                var root = vol.MountPoint;
                var entries = await fs.ListAsync(root);
                L($"[{vol.Device}] root: {string.Join(", ", entries.Select(e => e.Name + (e.IsDirectory ? "/" : "")))}");
                // On physical disks, only Linux filesystems are written to; others are just read.
                if (!write || vol.ReadOnly || (diskNumber != null && !FsInfo.IsLinuxNative(vol.FsType)))
                {
                    L($"  mounted read-only: {vol.ReadOnly}");
                    var tree = await dm.Shell.RunAsync($"cd {Wsl.Q(root)} && find . -maxdepth 2 | head -n 25; echo; du -sh . 2>/dev/null");
                    L("  " + tree.Text.Trim().Replace("\n", "\n  "));
                    var firstFile = entries.FirstOrDefault(e => e.IsRegular && e.Size > 0);
                    if (firstFile != null)
                    {
                        var readCopy = await fs.ExportToTempAsync(firstFile.FullPath, CancellationToken.None);
                        L($"  read {firstFile.Name}: {new FileInfo(readCopy).Length} bytes (expected {firstFile.Size})");
                        if (new FileInfo(readCopy).Length != firstFile.Size) throw new Exception("read size mismatch");
                    }
                    continue;
                }

                if (entries.Any(e => e.Name == "Test Folder ü"))
                    await fs.DeleteAsync(new[] { LinuxFileSystem.Combine(root, "Test Folder ü") }, CancellationToken.None);
                var folder = await fs.CreateFolderAsync(root, "Test Folder ü");
                var winTmp = Path.Combine(Path.GetTempPath(), "lfx-selftest");
                Directory.CreateDirectory(winTmp);
                var srcFile = Path.Combine(winTmp, "hello world.txt");
                var payload = "Hello from Windows! " + Guid.NewGuid() + "\n" + new string('x', 200_000);
                await File.WriteAllTextAsync(srcFile, payload);

                await fs.ImportAsync(new[] { srcFile }, folder, ConflictMode.Replace, CancellationToken.None);
                var inFolder = await fs.ListAsync(folder);
                L($"after import: {string.Join(", ", inFolder.Select(e => $"{e.Name} {e.Size}b {e.Mode} {e.OwnerText}"))}");
                if (!inFolder.Any(e => e.Name == "hello world.txt" && e.Size == payload.Length)) throw new Exception("import failed");

                var renamed = await fs.RenameAsync(LinuxFileSystem.Combine(folder, "hello world.txt"), "renamed's file.txt");
                await fs.CopyWithinAsync(new[] { renamed }, folder, move: false, ConflictMode.Replace, CancellationToken.None);
                inFolder = await fs.ListAsync(folder);
                L($"after rename+copy: {string.Join(", ", inFolder.Select(e => e.Name))}");
                if (inFolder.Count != 2) throw new Exception("copy-in-place failed");

                var outDir = Path.Combine(winTmp, "out");
                if (Directory.Exists(outDir)) Directory.Delete(outDir, true);
                Directory.CreateDirectory(outDir);
                await fs.ExportAsync(new[] { folder }, outDir, CancellationToken.None);
                var exported = Path.Combine(outDir, "Test Folder ü", "renamed's file.txt");
                if (await File.ReadAllTextAsync(exported) != payload) throw new Exception("export content mismatch");
                L("export verified");

                var tmp = await fs.ExportToTempAsync(renamed, CancellationToken.None);
                await File.AppendAllTextAsync(tmp, "edited\n");
                await fs.WriteBackAsync(tmp, renamed);
                var st = await fs.StatAsync(renamed);
                L($"write-back: size {st["Size"]} mode {st["Octal"]} owner {st["Owner"]}");
                if (long.Parse(st["Size"]) != payload.Length + 7) throw new Exception("write-back failed");

                if (int.TryParse(Environment.GetEnvironmentVariable("LFX_SELFTEST_BIG_MB"), out var mb) && mb > 0 && !vol.ReadOnly)
                {
                    var big = Path.Combine(winTmp, "big.bin");
                    var data = new byte[1 << 20];
                    await using (var f = File.Create(big))
                        for (int i = 0; i < mb; i++) { Random.Shared.NextBytes(data); await f.WriteAsync(data); }
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    await fs.ImportAsync(new[] { big }, folder, ConflictMode.Replace, CancellationToken.None);
                    var tIn = sw.Elapsed.TotalSeconds;
                    var bigOut = Path.Combine(winTmp, "bigout");
                    if (Directory.Exists(bigOut)) Directory.Delete(bigOut, true);
                    Directory.CreateDirectory(bigOut);
                    // drop the Linux page cache so the export really reads through NBD
                    await dm.Shell.RunAsync("sync; echo 3 > /proc/sys/vm/drop_caches");
                    sw.Restart();
                    await fs.ExportAsync(new[] { LinuxFileSystem.Combine(folder, "big.bin") }, bigOut, CancellationToken.None);
                    var tOut = sw.Elapsed.TotalSeconds;
                    static string Hash(string p) { using var s = File.OpenRead(p); return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(s)); }
                    var same = Hash(big) == Hash(Path.Combine(bigOut, "big.bin"));
                    L($"big file {mb} MB: write {mb / tIn:0.0} MB/s, read {mb / tOut:0.0} MB/s, sha256 match: {same}");
                    if (!same) throw new Exception("big file content mismatch");
                    File.Delete(big);
                    Directory.Delete(bigOut, true);
                }

                await fs.DeleteAsync(new[] { folder }, CancellationToken.None);
                if ((await fs.ListAsync(root)).Any(e => e.Name == "Test Folder ü")) throw new Exception("delete failed");
                L("delete verified");
            }

            if (write)
            {
                // Offline consistency check of every ext volume after the writes (read-only e2fsck).
                foreach (var vol in dev.Volumes.Where(v => v.FsType.StartsWith("ext") && !v.ReadOnly))
                {
                    var ck = await dm.Shell.RunAsync($"sync; umount {Wsl.Q(vol.MountPoint)} || exit 9; e2fsck -fn {vol.Device} 2>&1 | tail -n 3; rc=${{PIPESTATUS[0]}}; mount -t {vol.FsType} -o ro {vol.Device} {Wsl.Q(vol.MountPoint)}; exit $rc");
                    L($"e2fsck {vol.Device} (exit {ck.ExitCode}): {ck.Text.Trim().Replace("\n", " | ")}");
                    if (ck.ExitCode != 0) throw new Exception("filesystem check reported problems");
                }
            }

            await dm.DetachAsync(dev);
            L("detached");
            ok = true;
        }
        catch (Exception ex)
        {
            L("FAILED: " + ex);
        }
        finally
        {
            if (dm != null)
            {
                try { await dm.DetachAllAsync(force: true); } catch { }
                dm.Dispose();
            }
            L(ok ? "SELFTEST PASSED" : "SELFTEST FAILED");
            await File.WriteAllTextAsync(logPath, log.ToString());
        }
        return ok ? 0 : 1;
    }
}
