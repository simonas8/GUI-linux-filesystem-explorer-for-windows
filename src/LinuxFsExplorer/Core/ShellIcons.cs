using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace LinuxFsExplorer.Core;

/// <summary>Real Windows Explorer icons and type names, looked up by extension (cached).</summary>
public static class ShellIcons
{
    private static readonly Dictionary<string, (ImageSource? icon, string type)> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static void Apply(FsEntry e)
    {
        if (e.IsDirectory)
        {
            var (icon, _) = Lookup("folder", Native.FILE_ATTRIBUTE_DIRECTORY, "folder");
            e.Icon = icon;
            e.TypeName = e.IsLink ? Loc.T("Link to folder") : Loc.T("File folder");
            return;
        }
        switch (e.Kind)
        {
            case 'b': e.TypeName = Loc.T("Block device"); break;
            case 'c': e.TypeName = Loc.T("Character device"); break;
            case 'p': e.TypeName = Loc.T("Named pipe"); break;
            case 's': e.TypeName = Loc.T("Socket"); break;
        }
        var ext = Path.GetExtension(e.Name);
        if (ext.Length > 16 || e.Name.StartsWith('.') && ext == e.Name) ext = "";
        var (ic, type) = Lookup(ext.Length == 0 ? "noext" : ext, Native.FILE_ATTRIBUTE_NORMAL,
            ext.Length == 0 ? "file" : "file" + ext);
        e.Icon = ic;
        if (e.TypeName.Length > 0) return;
        if (e.IsLink && e.TargetKind == 'N') e.TypeName = Loc.T("Broken link");
        else if (ext.Length == 0 && e.Mode.Length > 3 && e.Mode[3] == 'x') e.TypeName = Loc.T("Executable");
        else if (ext.Length == 0) e.TypeName = Loc.T("File");
        else e.TypeName = type.Length > 0 ? type : Loc.F("{0} File", ext[1..].ToUpperInvariant()); // shell names follow the Windows language
        if (e.IsLink && e.TargetKind != 'N') e.TypeName = Loc.F("Link to {0}", e.TypeName.ToLowerInvariant());
    }

    public static ImageSource? Folder => Lookup("folder", Native.FILE_ATTRIBUTE_DIRECTORY, "folder").icon;

    private static (ImageSource? icon, string type) Lookup(string key, uint attr, string path)
    {
        if (Cache.TryGetValue(key, out var v)) return v;
        var info = new Native.SHFILEINFO();
        var flags = Native.SHGFI_ICON | Native.SHGFI_SMALLICON | Native.SHGFI_USEFILEATTRIBUTES | Native.SHGFI_TYPENAME;
        ImageSource? img = null;
        string type = "";
        if (Native.SHGetFileInfo(path, attr, ref info, (uint)Marshal.SizeOf<Native.SHFILEINFO>(), flags) != IntPtr.Zero)
        {
            type = info.szTypeName ?? "";
            if (info.hIcon != IntPtr.Zero)
            {
                try
                {
                    var bs = Imaging.CreateBitmapSourceFromHIcon(info.hIcon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                    bs.Freeze();
                    img = bs;
                }
                finally { Native.DestroyIcon(info.hIcon); }
            }
        }
        Cache[key] = (img, type);
        return (img, type);
    }
}
