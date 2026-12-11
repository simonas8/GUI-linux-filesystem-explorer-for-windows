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
- **Safe removal**: "Unmount" syncs and detaches; busy volumes are reported with the processes
  using them. Unmounting happens automatically on exit.
- Files copied from Windows get mode 644/755 and the owner of the destination folder, so they
  are immediately usable on the Linux machine.

Keyboard: Enter, Backspace, Alt+←/→/↑, F2, Del, F5, Ctrl+C/X/V/A, Ctrl+L, Ctrl+F,
Ctrl+Shift+N, Alt+Enter.

## Notes & limitations

- Linux volumes have no Recycle Bin: delete is permanent (the app asks first).
- **Damaged or non-standard partition tables** (e.g. an MBR whose `55 AA` signature is missing,
  as on some handheld/retro-gaming SD cards and sticks): Windows and Linux both ignore such tables.
  The app reads the entries anyway, including logical partitions, and mounts each filesystem
  through a loop device at that offset. Nothing is written to the table.
- LVM, LUKS-encrypted and RAID members are detected but not mounted.
- qcow2/vmdk/vdi images must be converted to raw first (`qemu-img convert -O raw`);
  compressed images must be decompressed.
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
$env:LFX_SELFTEST_BIG_MB=300                          # optional: also copy a 300 MB file both ways and compare SHA-256
```

Measured on the development machine (1 GB ext4 image on SSD, WSL kernel 6.18):
about **130 MB/s writing** and **115 MB/s reading** through the NBD bridge. `e2fsck -f` reported
the filesystems clean after all tests. Mounting a real USB stick (14.6 GB, non-standard MBR with FAT
and ext4 partitions) was tested read-only.

## Project layout

```
src/LinuxFsExplorer/
  Core/NbdServer.cs        NBD transmission-phase server
  Core/BlockDevices.cs     raw access to \\.\PhysicalDriveN and image files
  Core/DeviceManager.cs    attach → detect → mount → unmount → detach
  Core/LinuxFileSystem.cs  file operations (as root inside WSL)
  Core/WslShell.cs         persistent, byte-exact root bash session
  Core/DiskEnumerator.cs   Windows disks/partitions (WMI) + superblock sniffing
  Scripts/nbd_bridge.py    kernel NBD attach (runs in WSL)
  MainWindow.xaml(.cs)     Explorer UI (WPF, Windows 11 Fluent theme)
  Dialogs/                 rename/new-item and Properties dialogs
  SelfTest.cs              headless end-to-end test
```

## License

MIT, see [LICENSE](LICENSE). The release `.exe` bundles the .NET runtime (MIT); see
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

This software writes directly to disks. It is provided without warranty: **back up anything
important before writing to a drive**.

"Linux" is the registered trademark of Linus Torvalds. This project is not affiliated with
the Linux Foundation or Microsoft.
