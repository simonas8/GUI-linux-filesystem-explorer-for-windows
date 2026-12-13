# Third-party notices

GUI Linux Filesystem Explorer for Windows is licensed under the MIT License (see `LICENSE`).

The self-contained release (`LinuxFsExplorer.exe`) bundles the following components:

| Component | License | Source |
|---|---|---|
| .NET runtime and base class libraries | MIT | https://github.com/dotnet/runtime |
| Windows Presentation Foundation (WPF) | MIT | https://github.com/dotnet/wpf |
| System.Management | MIT | https://github.com/dotnet/runtime |
| ZstdSharp (a C# port of Zstandard) | MIT; Zstandard itself: BSD-3-Clause | https://github.com/oleg-st/ZstdSharp, https://github.com/facebook/zstd |

ZstdSharp is Copyright (c) 2021 Oleg Stepanischev. Zstandard is Copyright (c) Meta Platforms, Inc. and affiliates.
The other components are Copyright (c) .NET Foundation and Contributors, and are distributed under
the MIT License. Their full license and notice files are in the linked repositories
(`LICENSE.TXT` and `THIRD-PARTY-NOTICES.TXT`).

### ZstdSharp

```
MIT License

Copyright (c) 2021 Oleg Stepanischev

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

### Zstandard

```
BSD License

For Zstandard software

Copyright (c) Meta Platforms, Inc. and affiliates. All rights reserved.

Redistribution and use in source and binary forms, with or without modification,
are permitted provided that the following conditions are met:

 * Redistributions of source code must retain the above copyright notice, this
   list of conditions and the following disclaimer.

 * Redistributions in binary form must reproduce the above copyright notice,
   this list of conditions and the following disclaimer in the documentation
   and/or other materials provided with the distribution.

 * Neither the name Facebook, nor Meta, nor the names of its contributors may
   be used to endorse or promote products derived from this software without
   specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS" AND
ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE IMPLIED
WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT HOLDER OR CONTRIBUTORS BE LIABLE FOR
ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES
(INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES;
LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND ON
ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT
(INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE OF THIS
SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.
```

## Not bundled

The following are used at runtime from the user's own Windows installation and are **not**
distributed with this project:

- **WSL 2** and its Linux kernel, including the ext4, btrfs, XFS, f2fs, NBD and loop drivers
  (Microsoft; the kernel is licensed under GPL-2.0).
- The user's WSL Linux distribution and its tools (`blkid`, `mount`, `losetup`, `e2fsck`, `xz`, ...).
- The Segoe Fluent Icons font and Windows shell icons.

"Linux" is the registered trademark of Linus Torvalds in the U.S. and other countries.
"Windows" is a trademark of the Microsoft group of companies. This project is not affiliated
with or endorsed by either.
