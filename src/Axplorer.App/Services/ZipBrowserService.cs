using System.IO.Compression;
using Axplorer.App.Models;

namespace Axplorer.App.Services;

public static class ZipBrowserService
{
    public const string ZipSeparator = "::";

    public static bool IsZipVirtualPath(string path) =>
        path.Contains(ZipSeparator, StringComparison.Ordinal);

    public static (string ZipFilePath, string InnerPath) SplitVirtualPath(string virtualPath)
    {
        int idx = virtualPath.IndexOf(ZipSeparator, StringComparison.Ordinal);
        if (idx < 0) return (virtualPath, string.Empty);
        var zip = virtualPath[..idx];
        var inner = virtualPath[(idx + ZipSeparator.Length)..].Replace('\\', '/').Trim('/');
        return (zip, inner);
    }

    public static string CombineVirtualPath(string zipFilePath, string innerPath)
    {
        var clean = innerPath.Replace('\\', '/').Trim('/');
        return string.IsNullOrEmpty(clean) ? $"{zipFilePath}{ZipSeparator}" : $"{zipFilePath}{ZipSeparator}{clean}";
    }

    public static List<FileSystemItem> ListZipEntries(string virtualPath)
    {
        var (zipFile, innerPrefix) = SplitVirtualPath(virtualPath);
        var items = new List<FileSystemItem>();
        if (!File.Exists(zipFile)) return items;

        var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string prefix = string.IsNullOrEmpty(innerPrefix) ? string.Empty : innerPrefix + "/";

        using var archive = ZipFile.OpenRead(zipFile);
        foreach (var entry in archive.Entries)
        {
            var full = entry.FullName.Replace('\\', '/').TrimStart('/');
            if (!string.IsNullOrEmpty(prefix) && !full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                continue;

            var rel = string.IsNullOrEmpty(prefix) ? full : full[prefix.Length..];
            if (string.IsNullOrEmpty(rel)) continue;

            int slash = rel.IndexOf('/');
            if (slash >= 0)
            {
                var dirName = rel[..slash];
                if (!string.IsNullOrEmpty(dirName) && seenDirs.Add(dirName))
                {
                    items.Add(new FileSystemItem
                    {
                        Name = dirName,
                        FullPath = CombineVirtualPath(zipFile, string.IsNullOrEmpty(innerPrefix) ? dirName : $"{innerPrefix}/{dirName}"),
                        IsDirectory = true,
                        IsArchiveEntry = true,
                        LastModified = entry.LastWriteTime.DateTime
                    });
                }
            }
            else
            {
                items.Add(new FileSystemItem
                {
                    Name = rel,
                    FullPath = CombineVirtualPath(zipFile, full),
                    IsDirectory = false,
                    IsArchiveEntry = true,
                    SizeBytes = entry.Length,
                    LastModified = entry.LastWriteTime.DateTime
                });
            }
        }
        return items;
    }

    public static string? ExtractEntryToTemp(string virtualPath)
    {
        var (zipFile, innerPath) = SplitVirtualPath(virtualPath);
        if (!File.Exists(zipFile) || string.IsNullOrEmpty(innerPath)) return null;

        using var archive = ZipFile.OpenRead(zipFile);
        var entry = archive.Entries.FirstOrDefault(e =>
            e.FullName.Replace('\\', '/').Trim('/').Equals(innerPath, StringComparison.OrdinalIgnoreCase));
        if (entry is null) return null;

        var tempDir = Path.Combine(Path.GetTempPath(), "Axplorer_ZipPreview");
        Directory.CreateDirectory(tempDir);
        var outPath = Path.Combine(tempDir, Path.GetFileName(innerPath));
        entry.ExtractToFile(outPath, overwrite: true);
        return outPath;
    }
}
