# Third-party notices

GUI Linux Filesystem Explorer for Windows is licensed under the MIT License (see `LICENSE`).

The self-contained release (`LinuxFsExplorer.exe`) bundles the following components:

| Component | License | Source |
|---|---|---|
| .NET runtime and base class libraries | MIT | https://github.com/dotnet/runtime |
| Windows Presentation Foundation (WPF) | MIT | https://github.com/dotnet/wpf |
| System.Management | MIT | https://github.com/dotnet/runtime |

These components are Copyright (c) .NET Foundation and Contributors, and are distributed under
the MIT License. Their full license and notice files are in the linked repositories
(`LICENSE.TXT` and `THIRD-PARTY-NOTICES.TXT`).

## Not bundled

The following are used at runtime from the user's own Windows installation and are **not**
distributed with this project:

- **WSL 2** and its Linux kernel, including the ext4, btrfs, XFS, f2fs, NBD and loop drivers
  (Microsoft; the kernel is licensed under GPL-2.0).
- The user's WSL Linux distribution and its tools (`blkid`, `mount`, `losetup`, `e2fsck`, ...).
- The Segoe Fluent Icons font and Windows shell icons.

"Linux" is the registered trademark of Linus Torvalds in the U.S. and other countries.
"Windows" is a trademark of the Microsoft group of companies. This project is not affiliated
with or endorsed by either.
