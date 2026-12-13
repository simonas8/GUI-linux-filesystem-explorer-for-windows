using System;
using System.Collections.Generic;
using System.Linq;
using System.Management;
using System.Security.Principal;
using System.Text;

namespace LinuxFsExplorer.Core;

/// <summary>Enumerates physical disks and partitions via the Windows Storage WMI provider.</summary>
public static class DiskEnumerator
{
    public static bool IsElevated
    {
        get
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }

    internal static readonly Dictionary<string, string> GptTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["{0fc63daf-8483-4772-8e79-3d69d8477de4}"] = "Linux filesystem",
        ["{4f68bce3-e8cd-4db1-96e7-fbcaf984b709}"] = "Linux root (x86-64)",
        ["{44479540-f297-41b2-9af7-d131d5f0458a}"] = "Linux root (x86)",
        ["{b921b045-1df0-41c3-af44-4c6f280d3fae}"] = "Linux root (ARM64)",
        ["{933ac7e1-2eb4-4f13-b844-0e14e2aef915}"] = "Linux /home",
        ["{3b8f8425-20e0-4f3b-907f-1a25a76f98e8}"] = "Linux /srv",
        ["{bc13c2ff-59e6-4262-a352-b275fd6f7172}"] = "Linux /boot (XBOOTLDR)",
        ["{0657fd6d-a4ab-43c4-84e5-0933c84b4f4f}"] = "Linux swap",
        ["{e6d6d379-f507-44c2-a23c-238f2a3df928}"] = "Linux LVM",
        ["{a19d880f-05fc-4d3b-a006-743f0f84911e}"] = "Linux RAID",
        ["{ca7d7ccb-63ed-4c53-861c-1742536059cc}"] = "Linux LUKS",
        ["{ebd0a0a2-b9e5-4433-87c0-68b6b72699c7}"] = "Basic data",
        ["{c12a7328-f81f-11d2-ba4b-00a0c93ec93b}"] = "EFI System",
        ["{e3c9e316-0b5c-4db8-817d-f92df00215ae}"] = "Microsoft reserved",
        ["{de94bba4-06d1-4d40-a16a-bfd50179d6ac}"] = "Windows recovery",
        ["{21686148-6449-6e6f-744e-656564454649}"] = "BIOS boot",
    };

    internal static string MbrType(int t) => t switch
    {
        0x83 => "Linux",
        0x82 => "Linux swap",
        0x8E => "Linux LVM",
        0xFD => "Linux RAID",
        0x07 => "NTFS/exFAT",
        0x0B or 0x0C => "FAT32",
        0x0E or 0x06 or 0x04 => "FAT",
        0x05 or 0x0F => "Extended",
        0xEF => "EFI",
        0x27 => "Windows recovery",
        _ => $"Type 0x{t:X2}",
    };

    private static string Bus(int t) => t switch
    {
        1 => "SCSI", 2 => "ATAPI", 3 => "ATA", 4 => "IEEE 1394", 5 => "SSA", 6 => "Fibre Channel",
        7 => "USB", 8 => "RAID", 9 => "iSCSI", 10 => "SAS", 11 => "SATA", 12 => "SD", 13 => "MMC",
        14 => "Virtual", 15 => "File-backed virtual", 16 => "Storage spaces", 17 => "NVMe", _ => "Unknown bus",
    };

    public static List<WinDisk> GetDisks()
    {
        var disks = new List<WinDisk>();
        var scope = new ManagementScope(@"\\.\root\Microsoft\Windows\Storage");
        scope.Connect();

        var parts = new Dictionary<int, List<WinPartition>>();
        using (var ps = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT * FROM MSFT_Partition")))
        {
            foreach (ManagementObject p in ps.Get())
            {
                using (p)
                {
                    var disk = Convert.ToInt32(p["DiskNumber"]);
                    string hint = "";
                    var gpt = p["GptType"] as string;
                    if (!string.IsNullOrEmpty(gpt))
                        hint = GptTypes.TryGetValue(gpt, out var g) ? g : "GPT " + gpt;
                    else if (p["MbrType"] != null)
                        hint = MbrType(Convert.ToInt32(p["MbrType"]));
                    char? letter = null;
                    if (p["DriveLetter"] is char c && c != '\0') letter = c;
                    else if (p["DriveLetter"] is ushort us && us != 0) letter = (char)us;

                    if (!parts.TryGetValue(disk, out var list)) parts[disk] = list = new();
                    list.Add(new WinPartition
                    {
                        Number = Convert.ToInt32(p["PartitionNumber"]),
                        Offset = Convert.ToInt64(p["Offset"]),
                        Size = Convert.ToInt64(p["Size"]),
                        TypeHint = hint,
                        DriveLetter = letter,
                    });
                }
            }
        }

        using (var ds = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT * FROM MSFT_Disk")))
        {
            foreach (ManagementObject d in ds.Get())
            {
                using (d)
                {
                    var number = Convert.ToInt32(d["Number"]);
                    var busType = Convert.ToInt32(d["BusType"] ?? 0);
                    var style = Convert.ToInt32(d["PartitionStyle"] ?? 0);
                    var list = parts.TryGetValue(number, out var l) ? l.OrderBy(x => x.Number).ToList() : new();
                    disks.Add(new WinDisk
                    {
                        Number = number,
                        FriendlyName = (d["FriendlyName"] as string ?? d["Model"] as string ?? $"Disk {number}").Trim(),
                        Size = Convert.ToInt64(d["Size"] ?? 0L),
                        BusType = Bus(busType),
                        IsRemovable = busType is 7 or 12 or 13,
                        IsSystem = d["IsSystem"] is true,
                        IsBoot = d["IsBoot"] is true,
                        SectorSize = Convert.ToInt32(d["LogicalSectorSize"] ?? 512),
                        PartitionStyle = style switch { 1 => "MBR", 2 => "GPT", _ => "RAW" },
                        Partitions = list,
                    });
                }
            }
        }

        if (IsElevated)
        {
            foreach (var disk in disks.Where(d => !d.IsProtected))
            {
                try { Probe(disk); } catch { /* best effort */ }
            }
        }

        return disks.OrderBy(d => d.Number).ToList();
    }

    /// <summary>Reads partition superblocks directly (admin only) to show filesystem type and label before mounting.</summary>
    private static void Probe(WinDisk disk)
    {
        using var dev = HandleBlockDevice.OpenPhysicalDisk(disk.Number, readOnly: true);
        var buf = new byte[0x11000];
        if (disk.Partitions.Count == 0 && disk.Size > buf.Length)
        {
            // Superfloppy: filesystem directly on the disk
            dev.Read(0, buf);
            var (fs, label) = FsProbe.Detect(buf);
            if (fs != null)
                disk.Partitions.Add(new WinPartition { Number = 0, Offset = 0, Size = disk.Size, TypeHint = "Whole disk", ProbedFs = fs, ProbedLabel = label });
            return;
        }
        // Windows shows media whose partition table it cannot parse as one pseudo-partition at offset 0.
        // Read the real entries the same way mounting will (damaged / non-standard MBR).
        if (disk.Partitions.Count == 1 && disk.Partitions[0].Offset == 0)
        {
            dev.Read(0, buf);
            var (wholeFs, _) = FsProbe.Detect(buf);
            if (wholeFs == null)
            {
                var loose = LooseMbr.Parse(dev);
                if (loose.Count > 0)
                {
                    disk.Partitions.Clear();
                    foreach (var lp in loose)
                        disk.Partitions.Add(new WinPartition
                        {
                            Number = lp.Index, Offset = lp.Offset, Size = lp.Length,
                            TypeHint = MbrType(lp.Type), FromDamagedTable = true,
                        });
                }
            }
        }
        foreach (var p in disk.Partitions)
        {
            if (p.Size < buf.Length) continue;
            dev.Read(p.Offset, buf);
            var (fs, label) = FsProbe.Detect(buf);
            p.ProbedFs = fs;
            p.ProbedLabel = label;
        }
    }
}

/// <summary>Tiny superblock sniffer, enough to label partitions in the UI.</summary>
public static class FsProbe
{
    public static (string? fs, string? label) Detect(ReadOnlySpan<byte> b)
    {
        // ext2/3/4: magic 0xEF53 at 1024+56
        if (b.Length > 1400 && b[1080] == 0x53 && b[1081] == 0xEF)
        {
            var compat = BitConverter.ToUInt32(b[(1024 + 92)..]);
            var incompat = BitConverter.ToUInt32(b[(1024 + 96)..]);
            var fs = (incompat & (0x40 | 0x80 | 0x200)) != 0 ? "ext4" : (compat & 0x4) != 0 ? "ext3" : "ext2";
            return (fs, CStr(b.Slice(1024 + 120, 16)));
        }
        // btrfs: "_BHRfS_M" at 0x10040, label at 0x1012B
        if (b.Length >= 0x10200 && b.Slice(0x10040, 8).SequenceEqual("_BHRfS_M"u8))
            return ("btrfs", CStr(b.Slice(0x1012B, 256)));
        // xfs: "XFSB" at 0, label at 108
        if (b[..4].SequenceEqual("XFSB"u8)) return ("xfs", CStr(b.Slice(108, 12)));
        // f2fs: 0xF2F52010 at 1024
        if (BitConverter.ToUInt32(b[1024..]) == 0xF2F52010) return ("f2fs", null);
        // squashfs: "hsqs"
        if (b[..4].SequenceEqual("hsqs"u8)) return ("squashfs", null);
        // LUKS
        if (b[..6].SequenceEqual(new byte[] { (byte)'L', (byte)'U', (byte)'K', (byte)'S', 0xBA, 0xBE })) return ("crypto_LUKS", null);
        // LVM: "LABELONE" in sector 1
        if (b.Slice(512, 8).SequenceEqual("LABELONE"u8)) return ("LVM2_member", null);
        // swap: "SWAPSPACE2" at 4086
        if (b.Slice(4086, 10).SequenceEqual("SWAPSPACE2"u8)) return ("swap", null);
        // NTFS / FAT / exFAT (Windows handles these)
        if (b.Slice(3, 8).SequenceEqual("NTFS    "u8)) return ("ntfs", null);
        if (b.Slice(3, 8).SequenceEqual("EXFAT   "u8)) return ("exfat", null);
        if (b.Slice(82, 5).SequenceEqual("FAT32"u8) || b.Slice(54, 3).SequenceEqual("FAT"u8)) return ("vfat", null);
        return (null, null);
    }

    private static string? CStr(ReadOnlySpan<byte> s)
    {
        var z = s.IndexOf((byte)0);
        if (z >= 0) s = s[..z];
        var str = Encoding.UTF8.GetString(s).Trim();
        return str.Length == 0 ? null : str;
    }
}
