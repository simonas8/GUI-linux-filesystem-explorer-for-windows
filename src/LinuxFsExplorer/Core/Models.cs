using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;

namespace LinuxFsExplorer.Core;

public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
    protected void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    /// <summary>Re-reads every bound property (after the interface language changed).</summary>
    public void RefreshText() => Raise(string.Empty);
}

/// <summary>A physical disk as Windows sees it.</summary>
public sealed class WinDisk : Observable
{
    public int Number { get; init; }
    public string FriendlyName { get; init; } = "";
    public long Size { get; init; }
    public string BusType { get; init; } = "";
    public bool IsRemovable { get; init; }
    public bool IsSystem { get; init; }
    public bool IsBoot { get; init; }
    public int SectorSize { get; init; } = 512;
    public string PartitionStyle { get; init; } = "";
    public List<WinPartition> Partitions { get; init; } = new();

    private bool _attached;
    public bool IsAttached { get => _attached; set { Set(ref _attached, value); Raise(nameof(CanAttach)); } }

    public bool IsProtected => IsSystem || IsBoot;
    public bool CanAttach => !IsProtected && !IsAttached;
    public bool CanClone => Size > 0;
    /// <summary>The Windows disk can be copied, but never overwritten.</summary>
    public bool CanCloneTo => CanClone && !IsProtected;
    public bool HasLinuxPartition => Partitions.Exists(p => p.LooksLinux);
    public string Icon => IsRemovable ? "" : "";
    public string Title => $"{FriendlyName}";
    public string Subtitle =>
        Loc.F("Disk {0}", Number) + $" · {Format.Size(Size)} · {Loc.T(BusType)}" + (IsProtected ? " · " + Loc.T("Windows system disk (protected)") : "");
    public string PartitionSummary
    {
        get
        {
            if (Partitions.Count == 0) return Loc.T("No partitions");
            var parts = new List<string>();
            foreach (var p in Partitions) parts.Add(p.Summary);
            return string.Join("\n", parts);
        }
    }
}

public sealed class WinPartition
{
    public int Number { get; init; }
    public long Offset { get; init; }
    public long Size { get; init; }
    public string TypeHint { get; init; } = "";
    /// <summary>Read from a partition table Windows/Linux reject (invalid MBR signature).</summary>
    public bool FromDamagedTable { get; init; }
    public char? DriveLetter { get; init; }
    public string? ProbedFs { get; set; }
    public string? ProbedLabel { get; set; }
    public bool LooksLinux => ProbedFs is not null && FsInfo.IsLinuxNative(ProbedFs) || TypeHint.StartsWith("Linux", StringComparison.Ordinal);

    public string Summary
    {
        get
        {
            var fs = ProbedFs ?? Loc.T(TypeHint);
            if (FromDamagedTable) fs += " " + Loc.T("(damaged table)");
            var label = string.IsNullOrEmpty(ProbedLabel) ? "" : $" \"{ProbedLabel}\"";
            var letter = DriveLetter is char c ? $" ({c}:)" : "";
            return $"  #{Number}  {fs}{label}  {Format.Size(Size)}{letter}";
        }
    }
}

/// <summary>A Windows block source currently connected to WSL as /dev/nbdX.</summary>
public sealed class AttachedDevice : Observable
{
    public string Name { get; init; } = "";
    public string SourcePath { get; init; } = "";
    public bool IsImage { get; init; }
    public int? DiskNumber { get; init; }
    public string? VhdPath { get; init; }
    public bool ReadOnly { get; init; }
    public string NbdDevice { get; set; } = "";
    public string? LoopDevice { get; set; }
    public List<string> ExtraLoops { get; } = new();
    public ObservableCollection<MountedVolume> Volumes { get; } = new();
    public List<string> Notes { get; } = new();

    internal IBlockDevice? Block;
    internal Process? Bridge;
    internal NbdServer? Server;
    internal Thread? ServerThread;
    internal volatile bool Stopping;

    public string Icon => IsImage ? "" : "";
}

/// <summary>A filesystem mounted inside WSL under /mnt/wsl/lfx/...</summary>
public sealed class MountedVolume : Observable
{
    public AttachedDevice Owner { get; init; } = null!;
    public string Device { get; init; } = "";
    public string FsType { get; init; } = "";
    public string Label { get; init; } = "";
    public string MountPoint { get; init; } = "";
    public bool ReadOnly { get; init; }

    private long _size, _free;
    public long Size { get => _size; set { Set(ref _size, value); Raise(nameof(SpaceText)); Raise(nameof(UsedPercent)); } }
    public long Free { get => _free; set { Set(ref _free, value); Raise(nameof(SpaceText)); Raise(nameof(UsedPercent)); } }

    public string DisplayName => string.IsNullOrEmpty(Label) ? Loc.F("{0} volume ({1})", FsType, System.IO.Path.GetFileName(Device)) : Label;
    public string SpaceText => Size > 0 ? Loc.F("{0} free of {1}", Format.Size(Free), Format.Size(Size)) : "";
    public double UsedPercent => Size > 0 ? 100.0 * (Size - Free) / Size : 0;
    public string Details => $"{FsType}{(ReadOnly ? " · " + Loc.T("read-only") : "")} · {Owner.Name}";
    public string Icon => "\uEDA2";
}

public sealed class FsEntry
{
    public string Name { get; init; } = "";
    public string FullPath { get; init; } = "";
    public char Kind { get; init; }          // f d l b c p s
    public char TargetKind { get; init; }    // for symlinks: kind of target (N = broken)
    public long Size { get; init; }
    public DateTime Modified { get; init; }
    public string Mode { get; init; } = "";
    public string Owner { get; init; } = "";
    public string Group { get; init; } = "";
    public string LinkTarget { get; init; } = "";

    public bool IsDirectory => Kind == 'd' || (Kind == 'l' && TargetKind == 'd');
    public bool IsLink => Kind == 'l';
    public bool IsHidden => Name.StartsWith('.');
    public bool IsRegular => Kind == 'f' || (Kind == 'l' && TargetKind == 'f');

    public System.Windows.Media.ImageSource? Icon { get; set; }
    public string TypeName { get; set; } = "";
    public string SizeText => IsDirectory || Kind is 'b' or 'c' or 'p' or 's' ? "" : Format.Size(Size);
    public string ModifiedText => Modified == default ? "" : Modified.ToString("g");
    public string OwnerText => Owner == "0" && Group == "0" ? "root" : Owner == Group ? Owner : $"{Owner}:{Group}";
    public double Opacity => IsHidden ? 0.6 : 1.0;
}

public static class Format
{
    public static string Size(long bytes)
    {
        string[] u = { "bytes", "KB", "MB", "GB", "TB", "PB" };
        double v = bytes;
        int i = 0;
        while (v >= 1024 && i < u.Length - 1) { v /= 1024; i++; }
        return i == 0 ? $"{bytes:N0} {Loc.T("bytes")}" : $"{v:0.#} {u[i]}";
    }
}

public static class FsInfo
{
    public static readonly HashSet<string> LinuxNative = new(StringComparer.OrdinalIgnoreCase)
        { "ext2", "ext3", "ext4", "btrfs", "xfs", "f2fs", "jfs", "reiserfs", "nilfs2", "squashfs", "erofs" };

    /// <summary>Filesystems Windows mounts by itself; never mount these from a live physical disk.</summary>
    public static readonly HashSet<string> WindowsNative = new(StringComparer.OrdinalIgnoreCase)
        { "vfat", "exfat", "ntfs", "refs" };

    public static readonly HashSet<string> Unsupported = new(StringComparer.OrdinalIgnoreCase)
        { "swap", "LVM2_member", "crypto_LUKS", "linux_raid_member", "zfs_member", "bcache", "BitLocker" };

    public static bool IsLinuxNative(string fs) => LinuxNative.Contains(fs);

    /// <summary>Kernel modules that may need loading before mount.</summary>
    public static string? Module(string fs) => fs switch
    {
        "btrfs" => "btrfs",
        "f2fs" => "f2fs",
        "exfat" => "exfat",
        "jfs" => "jfs",
        "reiserfs" => "reiserfs",
        "nilfs2" => "nilfs2",
        "erofs" => "erofs",
        "squashfs" => "squashfs",
        _ => null,
    };
}
