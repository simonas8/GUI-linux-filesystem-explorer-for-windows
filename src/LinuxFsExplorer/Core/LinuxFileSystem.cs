using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace LinuxFsExplorer.Core;

public enum ConflictMode { Replace, Skip }

/// <summary>File operations on mounted Linux volumes, executed as root inside WSL.</summary>
public sealed class LinuxFileSystem(DeviceManager dm)
{
    private WslShell Shell => dm.Shell;
    private static string Q(string s) => Wsl.Q(s);

    public static string Combine(string dir, string name) => dir.EndsWith('/') ? dir + name : dir + "/" + name;

    public static string Parent(string path)
    {
        var t = path.TrimEnd('/');
        var i = t.LastIndexOf('/');
        return i <= 0 ? "/" : t[..i];
    }

    public static string NameOf(string path)
    {
        var t = path.TrimEnd('/');
        return t[(t.LastIndexOf('/') + 1)..];
    }

    public static void ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.Contains('/') || name.Contains('\0'))
            throw new ArgumentException(Loc.T("A name cannot be empty, \".\" or \"..\", or contain \"/\"."));
        if (Encoding.UTF8.GetByteCount(name) > 255)
            throw new ArgumentException(Loc.T("The name is too long (max 255 bytes)."));
    }

    public async Task<List<FsEntry>> ListAsync(string dir, CancellationToken ct = default)
    {
        var r = await Shell.RunAsync(
            $"cd -- {Q(dir)} && find . -mindepth 1 -maxdepth 1 -printf '%y\\0%Y\\0%s\\0%T@\\0%M\\0%U\\0%G\\0%l\\0%P\\0'", ct);
        if (!r.Ok && r.Stdout.Length == 0) r.ThrowIfFailed("Reading folder");

        var list = new List<FsEntry>();
        var fields = Encoding.UTF8.GetString(r.Stdout).Split('\0');
        for (int i = 0; i + 8 < fields.Length; i += 9)
        {
            double.TryParse(fields[i + 3], NumberStyles.Float, CultureInfo.InvariantCulture, out var epoch);
            long.TryParse(fields[i + 2], out var size);
            var name = fields[i + 8];
            list.Add(new FsEntry
            {
                Kind = fields[i].Length > 0 ? fields[i][0] : '?',
                TargetKind = fields[i + 1].Length > 0 ? fields[i + 1][0] : '?',
                Size = size,
                Modified = epoch > 0 ? DateTimeOffset.FromUnixTimeMilliseconds((long)(epoch * 1000)).LocalDateTime : default,
                Mode = fields[i + 4],
                Owner = fields[i + 5],
                Group = fields[i + 6],
                LinkTarget = fields[i + 7],
                Name = name,
                FullPath = Combine(dir, name),
            });
        }
        return list;
    }

    public async Task<List<string>> ListSubfoldersAsync(string dir)
    {
        var r = await Shell.RunAsync($"find {Q(dir)} -mindepth 1 -maxdepth 1 -xtype d -printf '%P\\0'");
        return Encoding.UTF8.GetString(r.Stdout).Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<bool> IsDirectoryAsync(string path)
        => (await Shell.RunAsync($"test -d {Q(path)}")).Ok;

    public async Task<string> CreateFolderAsync(string parent, string name)
    {
        ValidateName(name);
        var p = Combine(parent, name);
        await Shell.RunCheckedAsync("Creating folder",
            $"mkdir -- {Q(p)} && {{ chown --reference={Q(parent)} -- {Q(p)} 2>/dev/null; true; }}");
        return p;
    }

    public async Task<string> CreateFileAsync(string parent, string name)
    {
        ValidateName(name);
        var p = Combine(parent, name);
        await Shell.RunCheckedAsync("Creating file",
            $"[ -e {Q(p)} ] && {{ echo 'An item with that name already exists.' >&2; exit 1; }}; " +
            $": > {Q(p)} && {{ chown --reference={Q(parent)} -- {Q(p)} 2>/dev/null; true; }}");
        return p;
    }

    public async Task<string> RenameAsync(string path, string newName)
    {
        ValidateName(newName);
        var dest = Combine(Parent(path), newName);
        await Shell.RunCheckedAsync("Renaming",
            $"[ -e {Q(dest)} ] && {{ echo 'An item with that name already exists.' >&2; exit 1; }}; mv -- {Q(path)} {Q(dest)}");
        return dest;
    }

    public Task DeleteAsync(IReadOnlyList<string> paths, CancellationToken ct)
        => JobAsync("Deleting", $"rm -rf -- {string.Join(" ", paths.Select(Q))}", ct);

    /// <summary>Returns the names (of <paramref name="names"/>) that already exist in <paramref name="destDir"/>.</summary>
    public async Task<List<string>> FindConflictsAsync(IEnumerable<string> names, string destDir)
    {
        var sb = new StringBuilder($"cd -- {Q(destDir)} || exit 1\n");
        foreach (var n in names) sb.Append($"[ -e {Q(n)} ] || [ -L {Q(n)} ] && printf '%s\\0' {Q(n)}\n");
        sb.Append("true");
        var r = await Shell.RunAsync(sb.ToString());
        return Encoding.UTF8.GetString(r.Stdout).Split('\0', StringSplitOptions.RemoveEmptyEntries).ToList();
    }

    /// <summary>Copy or move items within the Linux side (any mounted volume).</summary>
    public Task CopyWithinAsync(IReadOnlyList<string> sources, string destDir, bool move, ConflictMode mode, CancellationToken ct)
    {
        foreach (var s in sources)
        {
            var t = s.TrimEnd('/');
            if (destDir == t || destDir.StartsWith(t + "/", StringComparison.Ordinal))
                throw new InvalidOperationException(Loc.F(move ? "Cannot move \"{0}\" into itself." : "Cannot copy \"{0}\" into itself.", NameOf(s)));
        }
        var sb = new StringBuilder("rc=0\n");
        foreach (var s in sources)
        {
            var target = Combine(destDir, NameOf(s));
            if (Parent(s) == destDir.TrimEnd('/') && !move)
            {
                // Copy into the same folder -> "name - Copy"
                sb.Append($$"""
                    n={{Q(NameOf(s))}}; base="${n%.*}"; ext="${n##*.}"; [ "$base" = "$n" ] && ext="" || ext=".$ext"
                    [ -z "$base" ] && { base="$n"; ext=""; }
                    t={{Q(destDir)}}/"$base - Copy$ext"; i=2
                    while [ -e "$t" ]; do t={{Q(destDir)}}/"$base - Copy ($i)$ext"; i=$((i+1)); done
                    cp -a -- {{Q(s)}} "$t" || rc=1

                    """);
                continue;
            }
            if (mode == ConflictMode.Skip)
                sb.Append($"if [ ! -e {Q(target)} ]; then ");
            else if (move)
                sb.Append($"[ -d {Q(target)} ] && [ ! -L {Q(target)} ] && rm -rf -- {Q(target)}; ");
            sb.Append(move
                ? $"mv -f -- {Q(s)} {Q(destDir)}/ || rc=1"
                : $"cp -a -f -- {Q(s)} {Q(destDir)}/ || rc=1");
            if (mode == ConflictMode.Skip) sb.Append("; fi");
            sb.Append('\n');
        }
        sb.Append("exit $rc\n");
        return JobAsync(move ? "Moving" : "Copying", sb.ToString(), ct);
    }

    /// <summary>Converts a Windows path to its WSL path, mounting the drive with drvfs if needed (e.g. USB drives).</summary>
    public async Task<string> ToWslPathAsync(string winPath)
    {
        winPath = Path.GetFullPath(winPath);
        if (winPath.StartsWith(@"\\", StringComparison.Ordinal))
            throw new NotSupportedException(Loc.T("Network paths are not supported. Copy the files to a local drive first."));
        var drive = char.ToLowerInvariant(winPath[0]);
        var r = await Shell.RunCheckedAsync("Converting path", $$"""
            root=$(wslpath -u {{Q(drive + @":\")}} 2>/dev/null) || root=/mnt/{{drive}}/
            root=${root%/}
            if ! mountpoint -q "$root"; then mkdir -p "$root" && mount -t drvfs {{Q(char.ToUpperInvariant(drive) + ":")}} "$root"; fi
            wslpath -u {{Q(winPath)}} 2>/dev/null || printf '%s/%s\n' "$root" {{Q(winPath[3..].Replace('\\', '/'))}}
            """);
        return r.Text.Trim().Split('\n').Last();
    }

    /// <summary>Copies Windows files/folders onto the Linux volume.</summary>
    public async Task ImportAsync(IReadOnlyList<string> winPaths, string destDir, ConflictMode mode, CancellationToken ct)
    {
        var sb = new StringBuilder("umask 022; rc=0\n");
        foreach (var w in winPaths)
        {
            var src = await ToWslPathAsync(w);
            var name = Path.GetFileName(w.TrimEnd('\\'));
            var target = Combine(destDir, name);
            if (mode == ConflictMode.Skip) sb.Append($"if [ ! -e {Q(target)} ]; then\n");
            else sb.Append($"[ -d {Q(target)} ] && [ ! -d {Q(src)} ] && rm -rf -- {Q(target)}\n");
            // Windows files have no meaningful Unix modes: use 644/755 and take the owner of the destination folder.
            sb.Append($"cp -r -f --preserve=timestamps --no-preserve=mode -- {Q(src)} {Q(destDir)}/ || rc=1\n");
            sb.Append($"chown -R --reference={Q(destDir)} -- {Q(target)} 2>/dev/null\n");
            if (mode == ConflictMode.Skip) sb.Append("fi\n");
        }
        sb.Append("sync -f ").Append(Q(destDir)).Append(" 2>/dev/null; exit $rc\n");
        await JobAsync("Copying to the Linux volume", sb.ToString(), ct);
    }

    /// <summary>Copies Linux files/folders to a Windows folder.</summary>
    public async Task ExportAsync(IReadOnlyList<string> linuxPaths, string winDestDir, CancellationToken ct)
    {
        var dest = await ToWslPathAsync(winDestDir);
        var sb = new StringBuilder("rc=0\n");
        foreach (var p in linuxPaths)
            sb.Append($"cp -r -L -f --preserve=timestamps --no-preserve=mode,ownership -- {Q(p)} {Q(dest)}/ || rc=1\n");
        sb.Append("exit $rc\n");
        await JobAsync("Copying to Windows", sb.ToString(), ct);
    }

    /// <summary>Copies a single file to a fresh temp folder on Windows and returns its Windows path.</summary>
    public async Task<string> ExportToTempAsync(string linuxPath, CancellationToken ct)
    {
        var dir = Path.Combine(Path.GetTempPath(), "LinuxFsExplorer", "open", Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var winName = SafeWindowsName(NameOf(linuxPath));
        var winFile = Path.Combine(dir, winName);
        var dest = await ToWslPathAsync(winFile);
        await JobAsync("Opening", $"cp -L -- {Q(linuxPath)} {Q(dest)}", ct);
        return winFile;
    }

    /// <summary>Writes an edited temp file back, keeping the Linux file's inode, owner and mode.</summary>
    public async Task WriteBackAsync(string winFile, string linuxPath)
    {
        var src = await ToWslPathAsync(winFile);
        await Shell.RunCheckedAsync("Saving changes", $"cat -- {Q(src)} > {Q(linuxPath)} && sync -f {Q(linuxPath)}");
    }

    public async Task<Dictionary<string, string>> StatAsync(string path)
    {
        var r = await Shell.RunCheckedAsync("Reading properties",
            $"stat --printf '%F\\n%s\\n%A\\n%a\\n%U\\n%G\\n%u\\n%g\\n%x\\n%y\\n%z\\n%i\\n%h\\n%N\\n' -- {Q(path)}");
        var l = r.Text.Split('\n');
        string At(int i) => i < l.Length ? l[i] : "";
        return new Dictionary<string, string>
        {
            ["Type"] = At(0), ["Size"] = At(1), ["Mode"] = At(2), ["Octal"] = At(3), ["Owner"] = At(4),
            ["Group"] = At(5), ["Uid"] = At(6), ["Gid"] = At(7), ["Accessed"] = At(8), ["Modified"] = At(9),
            ["Changed"] = At(10), ["Inode"] = At(11), ["Links"] = At(12), ["Name"] = At(13),
        };
    }

    public async Task<string> DiskUsageAsync(string path, CancellationToken ct)
    {
        var r = await Wsl.RunJobAsync(dm.Distro, $"du -sb -- {Q(path)} | cut -f1; find {Q(path)} -mindepth 1 | wc -l", ct, KillGroupAsync);
        var l = r.Text.Trim().Split('\n');
        if (l.Length < 2 || !long.TryParse(l[0], out var bytes)) return "";
        return $"{Format.Size(bytes)} ({bytes:N0} bytes) in {l[1].Trim()} items";
    }

    public Task SetPermissionsAsync(string path, string octal, bool recursive)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(octal, "^[0-7]{3,4}$"))
            throw new ArgumentException(Loc.T("Permissions must be an octal number such as 644 or 0755."));
        return Shell.RunCheckedAsync("Changing permissions", $"chmod {(recursive ? "-R " : "")}{octal} -- {Q(path)}");
    }

    public Task SetOwnerAsync(string path, string owner, bool recursive)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(owner, @"^[A-Za-z0-9_.\-]+(:[A-Za-z0-9_.\-]+)?$"))
            throw new ArgumentException(Loc.T("Owner must look like user, user:group, or uid:gid."));
        return Shell.RunCheckedAsync("Changing owner", $"chown {(recursive ? "-R " : "")}{owner} -- {Q(path)}");
    }

    private async Task JobAsync(string what, string script, CancellationToken ct)
    {
        var r = await Wsl.RunJobAsync(dm.Distro, script, ct, KillGroupAsync);
        r.ThrowIfFailed(what);
    }

    private Task KillGroupAsync(int sid) => Shell.RunAsync($"pkill -TERM -s {sid}; sleep 0.2; pkill -KILL -s {sid}; true");

    private static string SafeWindowsName(string name)
    {
        var bad = Path.GetInvalidFileNameChars();
        var s = new string(name.Select(c => bad.Contains(c) ? '_' : c).ToArray()).TrimEnd('.', ' ');
        return s.Length == 0 ? "file" : s;
    }
}
