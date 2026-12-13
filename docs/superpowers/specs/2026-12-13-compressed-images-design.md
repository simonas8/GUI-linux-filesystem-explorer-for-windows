# Compressed image backups

Approved in chat on 2026-12-13.

**Why:** backups of cards and disks should take less space, made in one pass: no full-size image is written first.

**Goals**
- Copying to an image offers None, zstd, gzip or xz (`.img.zst`, `.img.gz`, `.img.xz`).
- Compressed while the source is read. Read back from the drive, unpacked in memory and compared with the source.
- A compressed image made by the app can be the source of a clone and is restored in one pass.
- The files are standard: zstd, gzip, xz and 7-Zip can unpack them.

**Non-goals:** mounting compressed images; restoring compressed images made by other tools; choosing a compression level.

**Constraints**
- zstd is proposed when a disk is copied to an image, and no compression when the source is an image.
- The image ends after the last volume; unused space behind it is neither read nor stored.
- Volumes keep their size and position in a compressed image, because enlarging needs to rewrite earlier parts. They are enlarged on restore.
- The final size is unknown beforehand: warn when the drive might be too small, stop and delete the partial file when it fills up.

**Approaches**
1. *Independent pieces, compressed in parallel, with an index at the end* (chosen). Any position can be read without unpacking
   what is before it, which restoring needs (partition headers are spread over the disk), and all cores are used.
2. Pipe the whole image through the WSL tools. Less code, but restoring would need a second stage.
3. NTFS compression. Poor ratio, and lost when the file is copied elsewhere.

**Format:** 4 MiB pieces (xz: 16 MiB). zstd: one frame per piece plus the standard seekable-format table. gzip: one member per piece;
the index is in the extra fields of empty members at the end. xz: one stream with a block per piece; xz writes the index itself.
zstd uses ZstdSharp.Port (MIT), gzip the .NET library, xz the tool in WSL.
