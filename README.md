# GUI Linux Filesystem Explorer for Windows

A Windows 11 file explorer for **Linux filesystems**: browse, read and write ext2/ext3/ext4,
btrfs, XFS, f2fs (and more) on **USB sticks, hard drives and disk images**, directly from Windows.


## How it works

Instead of re-implementing filesystems (and risking your data), the app uses the **real Linux
kernel drivers that ship with WSL 2**:

```
 USB stick / HDD / .img file                     WSL 2 (Linux kernel)
 ┌──────────────────────────┐   NBD protocol   ┌────────────────────────────────┐
 │ \\.\PhysicalDriveN  or   │ ◄──────────────► │ /dev/nbd0 ─► /dev/nbd0p1 (ext4) │
 │ image file (raw sectors) │  over wsl.exe    │            └► mount /mnt/wsl/lfx│
 └──────────────────────────┘   stdio pipes    └────────────────────────────────┘
        LinuxFsExplorer.exe (WPF)  ◄── file operations as root via a bash session
```

1. The app opens the disk (or image file) on the Windows side and serves its raw sectors with a
   tiny built-in **NBD server** (`Core/NbdServer.cs`).
2. A small Python bridge inside WSL (`Scripts/nbd_bridge.py`) attaches that stream to the
   kernel's `/dev/nbdX` device. No TCP, no firewall rules: the data flows through `wsl.exe` pipes.
3. The kernel scans the partition table, `blkid` detects each filesystem and the app mounts it
   under `/mnt/wsl/lfx/…` with the native driver (full journaling, permissions, symlinks).
4. The GUI browses and edits files through a persistent root shell in WSL.

Unlike `wsl --mount`, this also works with **removable USB flash drives and SD cards**, which
`wsl --mount` refuses because Windows cannot take them offline.

Open-source parts it builds on: the WSL 2 Linux kernel (ext4/btrfs/xfs/f2fs/nbd drivers),
util-linux (`mount`, `blkid`, `losetup`), coreutils, and the NBD protocol.

## Requirements

- Windows 11 (or Windows 10 22H2) with **WSL 2** and a Linux distro (Ubuntu recommended):
  `wsl --install -d Ubuntu`
- `python3` and util-linux in that distro (present in Ubuntu/Debian by default)
- .NET 10 SDK to build
- **Administrator rights** for physical disks (USB sticks, HDDs) and VHD/VHDX. Raw image files
  work without elevation; the app offers "Restart as administrator" when needed.

## Build & run

```powershell
cd src\LinuxFsExplorer
dotnet build -c Release
.\bin\Release\net10.0-windows10.0.19041.0\LinuxFsExplorer.exe
```

Self-contained single-file build (no .NET install needed on the target machine):

```powershell
dotnet publish src\LinuxFsExplorer -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o dist
```

## Features

- **Interface language**: English (default) or Greek (Ελληνικά), chosen from the 🌐 drop-down
  in the status bar. The switch is instant and remembered. Translations live in
  `Core/StringsGreek.cs` (English text is the key; anything untranslated falls back to English).
- **Home**: mounted Linux volumes (with free space) and all physical disks, with partition types
  and, when running as admin, the detected filesystem and label of each partition.
- **Mount / Read-only** for any non-system disk; Linux partitions are mounted, while partitions
  Windows already uses (NTFS/FAT/exFAT) are left alone. Hot-plug is detected automatically.
- **Disk images**: `.img .raw .bin .dd .iso .ext4 …` with or without a partition table, plus
  VHD/VHDX (attached via Windows, admin). Drop an image on the Home page, or pass it on the
  command line (`LinuxFsExplorer.exe [--ro] disk.img`), e.g. via "Open with…".
- **Explorer-style browsing**: breadcrumb address bar (click it to type a path), back/forward/up,
  folder tree, details view with real Windows icons, natural sort, filter box, hidden files toggle.
- **File operations**: new folder/file, rename (F2), delete (Del), cut/copy/paste within and
  across Linux volumes, **paste files copied in Windows Explorer**, **drag & drop from
  Explorer**, "Copy to Windows…" export.
- **Open & edit**: double-click opens a file with its Windows app; when you save, the changes are
  written back to the Linux volume (keeping the file's owner and permissions).
- **Properties**: size, times, inode, owner; edit permissions (checkboxes or octal) and
  owner:group, optionally recursively.
- **Clone**: image → disk, disk → disk, disk → image or image → image, with a **new size for each
  volume**, and backups that are **compressed while they are made**. The **Windows disk can be cloned while
  Windows is running**. See [Cloning](#cloning).
- **Safe removal**: "Unmount" syncs and detaches; busy volumes are reported with the processes
  using them. Unmounting happens automatically on exit.
- Files copied from Windows get mode 644/755 and the owner of the destination folder, so they
  are immediately usable on the Linux machine.

Keyboard: Enter, Backspace, Alt+←/→/↑, F2, Del, F5, Ctrl+C/X/V/A, Ctrl+L, Ctrl+F,
Ctrl+Shift+N, Alt+Enter.

## Cloning

Use **Clone…** on a disk, or **Clone image…** on the Home page. Choose where to copy from and to, then
set the size of each volume by typing it, with the slider, or with **Max**. The limits follow the
target: a volume can never be made larger than what is still free on it, and enlarging one volume
lowers the maximum of the others. For an image file, you also choose the size of the image, up to
the free space where it is saved.

- **Can be enlarged**: ext2/3/4, btrfs, XFS, f2fs, FAT32 and NTFS. NTFS is enlarged by Windows itself, which needs a
  disk as the target: in an image it keeps its size, and can be enlarged when the image is copied back. ext, btrfs, XFS and f2fs need their usual
  tools in the WSL distro (`e2fsprogs`, `btrfs-progs`, `xfsprogs`, `f2fs-tools`); the window says so when
  one is missing. Everything else (exFAT, FAT12/16, swap, LUKS, LVM, boot loader areas) is copied at its
  current size. Volumes cannot be made smaller.
- **Partition tables**: MBR (with logical partitions) and GPT are rewritten for the new sizes. Non-standard
  MBRs keep their signature. A layout the app does not fully understand is copied exactly, without resizing.
- **The source is only opened for reading**, and the disk Windows is running from can never be a target.
- **Everything on a target disk is erased**, after a confirmation that names the disk. The copy is then read back
  and compared, and each enlarged filesystem is checked. The partition table is written last, so a
  cancelled or failed copy is not mistaken for a good one.
- If a drive is in use, the app asks before taking it from other programs. WSL keeps hard drives
  open while it runs, so this is normal for them. The drive then disappears from `/mnt` in WSL until
  you run `wsl --shutdown`.
- The copy has the same disk and filesystem IDs as the original. Windows may show only one of the two while
  both are plugged in.
- Disks with different sector sizes (512 and 4096 bytes) cannot be cloned to each other.
- VHD/VHDX files: attach them in Windows first (double-click), then choose them as a disk.

### The Windows disk, while it is in use

Choose **Clone…** on the Windows disk. Keep working: the app takes a *shadow copy* (Windows' own Volume Shadow Copy Service),
so the copy shows the disk as it was when you pressed **Start cloning**. Unused space, and the contents of the page and
hibernation files, are skipped. The shadow copy is removed afterwards; if the app is killed, Windows removes it after some minutes.

- **To start from the copy**, shut down, disconnect the old disk, and start the PC. Both disks have the same IDs, so Windows
  keeps the copy offline while both are connected.
- **To restore an image of the Windows disk**, connect the new disk to another Windows PC with this app and clone the image to it.
- **BitLocker**: the copy of an unlocked drive is **not encrypted**. The app warns you before it starts. You can turn
  BitLocker on again once Windows runs from the copy. A drive that is locked is copied as it is, encrypted.
- C: needs some free space for the shadow copy: everything that changes during the copy is kept twice. If the space runs
  out, Windows drops the shadow copy and cloning stops with a message. Avoid large downloads and updates meanwhile.
- The target cannot be smaller than the volumes, even if they are mostly empty, and needs the same sector size.
- Space that is skipped is not erased on a target disk. Old data there can be recovered with special tools.
- Dynamic disks and Windows software RAID cannot be cloned this way.
- The copy may not start on a different kind of controller (for example SATA to NVMe, or with RAID turned on or off) or in another PC
  until the right driver is enabled, and Windows may ask to be activated. Windows does not normally start from USB drives.

### Compressed images

When you copy to an image, **Compression** offers zstd, gzip and xz. The image is compressed while the source is
read, so a full-size file is never written, and the finished file is read back from the drive, unpacked in memory and
compared. To restore it, choose the compressed file under **Copy from**; it is unpacked on the way to the disk.

| | File | 11.6 GB card | 14.6 GB card, full of games | Speed |
|---|---|---|---|---|
| zstd | `.img.zst` | 3.8 GB | 11.0 GB | fast |
| gzip | `.img.gz` | 4.2 GB | 11.5 GB | fast; opens in most programs |
| xz | `.img.xz` | 3.0 GB | 10.7 GB | slow; uses `xz` in the WSL distro (`xz-utils`) |

- Volumes keep their size in a compressed image. Choose new sizes when you restore it.
- Unused space after the last volume is left out.
- The final size is not known beforehand. If the drive fills up, copying stops and the unfinished file is deleted.
- The files are standard: 7-Zip, `zstd`, `gzip` and `xz` unpack them to a raw image.
- The app restores compressed images it made itself. They are stored in independent pieces with an index, which files
  made by other programs usually lack: decompress those first.
- Compressed images cannot be mounted to browse their files.

## Notes & limitations

- Linux volumes have no Recycle Bin: delete is permanent (the app asks first).
- **Damaged or non-standard partition tables** (e.g. an MBR whose `55 AA` signature is missing,
  as on some handheld/retro-gaming SD cards and sticks): Windows and Linux both ignore such tables.
  The app reads the entries anyway, including logical partitions, and mounts each filesystem
  through a loop device at that offset. Nothing is written to the table.
- LVM, LUKS-encrypted and RAID members are detected but not mounted.
- qcow2/vmdk/vdi images must be converted to raw first (`qemu-img convert -O raw`);
  compressed images cannot be mounted (see [Compressed images](#compressed-images) for restoring them).
- "Open in Explorer" opens `\\wsl.localhost\<distro>\mnt\wsl\lfx\…`. Access there runs as
  your normal WSL user, so root-owned folders may be read-only in Windows Explorer; the app
  itself always works as root.
- **Always unmount before unplugging** a USB stick, like on Linux.
- Physical drives are opened with sharing enabled, and the Windows system disk is always blocked.
  Windows itself refuses raw writes to sectors of volumes it has mounted.

## Testing

A headless end-to-end self-test mounts an image, then imports, renames, copies, exports,
writes back, deletes and unmounts:

```powershell
LinuxFsExplorer.exe --selftest C:\path\to\test.img   # writes test.img.selftest.log, exit code 0 = pass
LinuxFsExplorer.exe --selftest-disk 13               # physical disk 13, READ-ONLY (admin); log in %TEMP%
LinuxFsExplorer.exe --selftest-disk 13 --rw          # also write tests (creates and deletes a test folder)
LinuxFsExplorer.exe --selftest-clone a.img b.img --size 3000 2=300 3=max
                                                     # clone a.img to a 3000 MB image; volume 2 gets 300 MB, 3 the rest
LinuxFsExplorer.exe --selftest-clone a.img b.img.zst  # compressed backup (.zst, .gz or .xz); also works as the source
LinuxFsExplorer.exe --selftest-clone-window a.img b.img C:\folder el
                                                     # the same through the clone window, with screenshots (en or el)
                                                     # "windows" as the source chooses the Windows disk (admin)
$env:LFX_SELFTEST_BIG_MB=300                          # optional: also copy a 300 MB file both ways and compare SHA-256
```

Measured on the development machine (1 GB ext4 image on SSD, WSL kernel 6.18):
about **130 MB/s writing** and **115 MB/s reading** through the NBD bridge. `e2fsck -f` reported
the filesystems clean after all tests. Mounting a real USB stick (14.6 GB, non-standard MBR with FAT
and ext4 partitions) was tested read-only.

`--selftest-clone` also accepts `disk:N`, but as a target only for virtual (VHD) disks or inside a Hyper-V virtual machine, so a
test cannot erase a real one. Cloning was tested with images, virtual disks and a 256 GB SD card in a USB reader: the image of a full
16 GB ArkOS card (non-standard MBR) was cloned to it with the FAT32 volume enlarged from 12.9 to 231.4 GB, and all 34,163
files matched afterwards. Enlarging ext4, btrfs, XFS and f2fs, and cloning straight from one disk to another, have only
been tested with images and virtual disks. Two real card images were compressed and restored in all three formats with
identical checksums. An xz backup made straight from a 16 GB card was also restored to a physical 256 GB card: all volumes
came back identical. Cloning a running Windows was tested in a virtual machine only (Windows 11 25H2, GPT, Secure Boot): to a
larger disk with C: enlarged, with and without BitLocker, with all volumes enlarged, and restored from a zstd image. Windows started from each of these
copies, with all test files identical and no problems found by `chkdsk` and `sfc`. It has not been tried on real disks, on Windows 10, with fast startup or
hibernation turned on, with the boot files on another disk, or with a Windows that starts in legacy BIOS mode. Enlarging volumes while restoring a compressed image has only been tested with images and virtual disks.

## Project layout

```
src/LinuxFsExplorer/
  Core/NbdServer.cs        NBD transmission-phase server
  Core/BlockDevices.cs     raw access to \\.\PhysicalDriveN and image files
  Core/DeviceManager.cs    attach → detect → mount → unmount → detach
  Core/LinuxFileSystem.cs  file operations (as root inside WSL)
  Core/WslShell.cs         persistent, byte-exact root bash session
  Core/DiskEnumerator.cs   Windows disks/partitions (WMI) + superblock sniffing
  Core/Clone/              cloning: read layout, plan sizes, copy + verify, expand, write table, compressed images
  Scripts/nbd_bridge.py    kernel NBD attach (runs in WSL)
  MainWindow.xaml(.cs)     Explorer UI (WPF, Windows 11 Fluent theme)
  Dialogs/                 rename/new-item, Properties and Clone dialogs
  SelfTest.cs              headless end-to-end test
  CloneSelfTest.cs, CloneWindowTest.cs   the same for cloning
```

## License

MIT, see [LICENSE](LICENSE). The release `.exe` bundles the .NET runtime (MIT); see
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

This software writes directly to disks. It is provided without warranty: **back up anything
important before writing to a drive**.

"Linux" is the registered trademark of Linus Torvalds. This project is not affiliated with
the Linux Foundation or Microsoft.
