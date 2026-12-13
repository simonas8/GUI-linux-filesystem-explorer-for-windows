# Clone disks and images, with per-volume expansion

Approved in chat on 2026-12-12.

**Intent.** Clone image → disk, disk → disk and disk → image. Each volume on the copy can be made
larger independently, and the app never accepts a size the target cannot hold. Typical use: moving
a retro-handheld SD card or USB stick (odd MBR signature, boot loader before the first partition,
FAT32 + ext4) to a bigger one.

## Behaviour
- **Clone…** on each disk card and next to the disk image buttons opens one window: source, target,
  and a table of volumes (current size, new size, largest allowed).
- Sizes are chosen before copying. Raising one volume lowers the maximum of the others. A larger
  value is clamped, and the limits are checked again against the real device at start.
- Can grow: ext2/3/4, single-device btrfs, XFS, f2fs, FAT32. Everything else keeps its size and the
  window says why.
- Disk → image: the user picks the image size, limited by free space where it is saved.
- Tables are kept as they are (GPT, MBR with logical partitions, MBR with an invalid signature).

## Safety
- The source is opened read-only. The Windows system disk is neither a source nor a target.
- The target is confirmed by name and size before it is erased.
- The copy is read back and compared, then every grown volume is checked.
- The partition table is written last, so an interrupted clone never looks complete.
- Cancelling never touches the source.

## Limits
- Volumes cannot shrink: the target must hold all partitions at their current size.
- Disk and filesystem IDs are kept so the copy still boots.

## Approaches
1. **Copy each partition to its final position, then grow it (chosen).** One pass over the data.
2. Copy the whole disk, then move partitions. Moves most data twice; a failure mid-move loses data.
3. Use a separate cloning tool. Extra dependency, and unlikely to accept the non-standard table.
