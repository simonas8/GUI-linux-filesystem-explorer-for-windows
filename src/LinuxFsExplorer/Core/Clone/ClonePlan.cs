using System;
using System.Collections.Generic;
using System.Linq;

namespace LinuxFsExplorer.Core.Clone;

/// <summary>
/// Sizes and positions of the volumes on the target. Pure arithmetic: it is impossible to reach a
/// state where the volumes do not fit, because every change is clamped to the space that is left.
/// Volumes keep their order; enlarging one moves those behind it. Sizes change in whole MiB, so
/// every partition keeps the alignment it had.
/// </summary>
public sealed class ClonePlan
{
    public const long MiB = 1L << 20;
    /// <summary>Unused space between partitions is only given up beyond this, in case something lives there.</summary>
    internal const long KeptGap = 16 * MiB;

    public CloneSource Source { get; }
    public long TargetLength { get; private set; }
    /// <summary>Whether the target is a disk, so Windows can enlarge NTFS on it. Set before the size.</summary>
    public bool ToDisk { get; set; }
    public IReadOnlyList<CloneVolume> Volumes => Source.Volumes;

    public ClonePlan(CloneSource source, long targetLength)
    {
        Source = source;
        foreach (var v in Volumes) v.NewLength = v.Length;
        SetTarget(targetLength);
    }

    /// <summary>Smallest target that holds every volume at its current size.</summary>
    public long RequiredLength => MinimumEnd(v => v.Length) + Source.TailReserve;

    public bool Fits => RequiredLength <= TargetLength && UsableEnd >= MinimumEnd(v => v.Length);

    /// <summary>Space no volume uses yet.</summary>
    public long Spare => Math.Max(0, UsableEnd - MinimumEnd(v => v.NewLength));

    /// <summary>Where the last partition must end.</summary>
    private long UsableEnd
    {
        get
        {
            var ss = Source.SectorSize;
            var end = TargetLength / ss * ss - Source.TailReserve;
            return Source.Kind == TableKind.Mbr ? Math.Min(end, uint.MaxValue * (long)ss) : end;
        }
    }

    private static long CompactGap(long gap) => gap <= KeptGap ? gap : KeptGap + gap % MiB;

    private long MinimumEnd(Func<CloneVolume, long> length)
    {
        var pos = Source.FirstOffset;
        for (int i = 0; i < Volumes.Count; i++)
        {
            if (i > 0) pos += CompactGap(Volumes[i].SourceOffset - Volumes[i - 1].SourceEnd);
            pos += length(Volumes[i]);
        }
        return pos;
    }

    /// <summary>The largest size this volume can be given right now.</summary>
    public long MaxLength(CloneVolume v)
    {
        if (!v.CanGrow || !Fits || v.NeedsDisk && !ToDisk) return v.Length;
        var max = Math.Min(v.NewLength + Spare, v.FsLimit);
        return max <= v.Length ? v.Length : v.Length + (max - v.Length) / MiB * MiB;
    }

    /// <summary>Sets a new size, limited to what is possible. Returns the size actually set.</summary>
    public long SetLength(CloneVolume v, long bytes)
    {
        var clamped = Math.Clamp(bytes, v.Length, MaxLength(v));
        v.NewLength = v.Length + (clamped - v.Length) / MiB * MiB;
        Arrange();
        return v.NewLength;
    }

    /// <summary>Changes the target size; enlargements that no longer fit are taken back, last volume first.</summary>
    public void SetTarget(long length)
    {
        TargetLength = length;
        if (!ToDisk)
            foreach (var v in Volumes.Where(v => v.NeedsDisk)) v.NewLength = v.Length;
        for (int i = Volumes.Count - 1; i >= 0; i--)
        {
            var over = MinimumEnd(v => v.NewLength) - UsableEnd;
            if (over <= 0) break;
            var v = Volumes[i];
            v.NewLength = v.Length + Math.Max(0, (v.NewLength - v.Length - over) / MiB * MiB);
        }
        Arrange();
    }

    /// <summary>
    /// Every volume at its current size and place, in an image that ends after the last one: all that
    /// is possible in a compressed image, and unused space at the end need not be read.
    /// </summary>
    public void KeepLayout()
    {
        foreach (var v in Volumes) v.NewLength = v.Length;
        SetTarget(Source.Kind is TableKind.Mbr or TableKind.Gpt
            ? CloneSource.RoundUp(Volumes[^1].SourceEnd + Source.TailReserve, MiB)
            : Source.Length);
    }

    private void Arrange()
    {
        // Keep unused gaps as they are while there is room; give them up only when the space is needed.
        var growth = Volumes.Sum(v => v.NewLength - v.Length);
        var keepGaps = Volumes[^1].SourceEnd + growth <= UsableEnd;
        var pos = Source.FirstOffset;
        for (int i = 0; i < Volumes.Count; i++)
        {
            if (i > 0)
            {
                var gap = Volumes[i].SourceOffset - Volumes[i - 1].SourceEnd;
                pos += keepGaps ? gap : CompactGap(gap);
            }
            Volumes[i].NewOffset = pos;
            pos += Volumes[i].NewLength;
        }
    }
}
