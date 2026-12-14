# Cloning the Windows disk while it is in use

Approved 2026-12-14 ("yes, build it with the bitlocker change").

## What the user gets

- **Clone…** works on the Windows disk, as a source only. It can never be erased or overwritten.
- It can be copied to another disk or to an image, with the same compression choices as any other source.
- The copy shows the disk as it was when Start was pressed. Windows stays usable meanwhile.
- C: can be enlarged when the target is a disk; the recovery partition moves behind it.
- Empty space is skipped. The shadow copy is gone afterwards, also after a cancel or a crash.

## Approaches

1. **Windows' shadow copies, read by our own copier (chosen).** Keeps resizing, compression and checking.
2. `wbadmin`: no resizing, no compression, its own backup format.
3. WMI `Win32_ShadowCopy`: simpler to call, but it makes a permanent shadow copy that stays behind
   when the app crashes, takes one volume at a time, and does not tell programs to save their data.

## How

- `ShadowCopy`: `IVssBackupComponents` with the backup context. Windows deletes such a shadow copy by itself
  when the process ends (at once when it is released, about 6 minutes after the app was killed). Writers (programs that save their data first) take part; if they fail, once more without them.
- `LiveDisk`: an `IBlockDevice` that looks like the whole disk. NTFS volumes are read from their shadow
  copies, everything else from the disk itself, so layout reading, the copy and compressed images need no special case.
  - A volume without a drive letter (recovery) is locked instead; if that fails, it gets a shadow copy too.
  - The EFI partition cannot be locked or shadowed. It is read directly.
  - Clusters that `$Bitmap` calls free, and the contents of pagefile.sys, swapfile.sys and hiberfil.sys,
    read as zeros and are not copied to a disk. The start of hiberfil.sys is zeroed, so the copy starts cold.
- **Enlarging NTFS** is left to Windows (`FSCTL_EXTEND_VOLUME`), not to a tool in WSL. After the copy has been
  checked, a temporary table with a random ID and only that volume is written to the target, the filesystem is extended,
  and the table is cleared again. The real table comes last, as always. It needs a disk as the target:
  in an image NTFS keeps its size and can be enlarged when the image is copied back. This works for every source, not only the Windows disk.
- **BitLocker**: shadow copies lie above the encryption, so the copy of an unlocked volume is **not encrypted**. The
  app says so before starting. A locked volume is copied as it is and stays encrypted.

## Refused or warned about

- Refused: dynamic disks and Windows software RAID; targets with another sector size; smaller targets.
- Warned: Windows on this disk but its boot files on another one: the copy does not start by itself.
- On MBR disks a small boot partition in front of Windows keeps its size: Windows is found by its position there.

## Limits to document

Disconnect the old disk before the first start from the copy (same IDs). An image of the Windows disk has to be
restored from another PC that has the app. A different controller (SATA to NVMe, RAID) may need its driver enabled first.
Windows does not normally start from USB. Another PC may need drivers or activation. Skipped space keeps the target's old data.

## Tests

A virtual machine with Windows 11: clone the running system disk to a larger second disk with C: enlarged, to an
image and to a compressed image, with and without BitLocker, with writes going on; then start Windows from
the clone and check it (`chkdsk`, file hashes, `reagentc`). No real disk is written to.
