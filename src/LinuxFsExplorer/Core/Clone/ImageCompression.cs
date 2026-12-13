using System.IO;

namespace LinuxFsExplorer.Core.Clone;

public enum ImageCompression { None, Zstd, Gzip, Xz }

internal static class ImageCompressionInfo
{
    /// <summary>Added to the name of the image: backup.img → backup.img.zst.</summary>
    public static string Extension(this ImageCompression c) => c switch
    {
        ImageCompression.Zstd => ".zst",
        ImageCompression.Gzip => ".gz",
        ImageCompression.Xz => ".xz",
        _ => "",
    };

    public static ImageCompression FromName(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".zst" => ImageCompression.Zstd,
        ".gz" => ImageCompression.Gzip,
        ".xz" => ImageCompression.Xz,
        _ => ImageCompression.None,
    };
}
