using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Axplorer.App.Models;

namespace Axplorer.App.Services;

public sealed record RecycleBinEntry(
    string InfoFilePath,
    string DataFilePath,
    string OriginalFullPath,
    string OriginalName,
    long OriginalSizeBytes,
    DateTime DeletedAt,
    bool IsDirectory);

/// <summary>
/// Pure native NTFS Recycle Bin engine ($Recycle.Bin\$I / $R binary metadata parser).
/// Lists, restores, and empties Recycle Bin directly inside Axplorer without launching explorer.exe.
/// </summary>
public static class RecycleBinService
{
    public const string VirtualPath = "RECYCLE_BIN";

    public static string? GetCurrentUserSid()
    {
        try { return WindowsIdentity.GetCurrent().User?.Value; }
        catch { return null; }
    }

    public static List<FileSystemItem> ListRecycleBinItems(AxilEngineService engine)
    {
        var results = new List<FileSystemItem>();
        var sid = GetCurrentUserSid();
        if (string.IsNullOrEmpty(sid)) return results;

        foreach (var drive in DriveInfo.GetDrives())
        {
            if (!drive.IsReady) continue;
            var binDir = Path.Combine(drive.RootDirectory.FullName, "$Recycle.Bin", sid);
            if (!Directory.Exists(binDir)) continue;

            try
            {
                foreach (var infoPath in Directory.EnumerateFiles(binDir, "$I*"))
                {
                    var parsed = ParseInfoFile(binDir, infoPath);
                    if (parsed is null) continue;

                    results.Add(new FileSystemItem
                    {
                        Name = parsed.OriginalName,
                        FullPath = parsed.DataFilePath,
                        RecycleInfoPath = parsed.InfoFilePath,
                        RecycleOriginalPath = parsed.OriginalFullPath,
                        IsRecycleBinItem = true,
                        IsDirectory = parsed.IsDirectory,
                        SizeBytes = parsed.OriginalSizeBytes,
                        LastModified = parsed.DeletedAt
                    });
                }
            }
            catch { /* access denied on system drive etc. */ }
        }

        return results.OrderByDescending(x => x.LastModified).ToList();
    }

    private static RecycleBinEntry? ParseInfoFile(string binDir, string infoPath)
    {
        try
        {
            var fileName = Path.GetFileName(infoPath);
            if (fileName.Length < 3 || !fileName.StartsWith("$I", StringComparison.OrdinalIgnoreCase))
                return null;

            var dataPath = Path.Combine(binDir, "$R" + fileName[2..]);
            bool isDir = Directory.Exists(dataPath);
            if (!isDir && !File.Exists(dataPath)) return null;

            byte[] raw = File.ReadAllBytes(infoPath);
            if (raw.Length < 28) return null;

            long version = BitConverter.ToInt64(raw, 0);
            long origSize = BitConverter.ToInt64(raw, 8);
            long delFileTime = BitConverter.ToInt64(raw, 16);
            DateTime deletedAt = delFileTime > 0
                ? DateTime.FromFileTimeUtc(delFileTime).ToLocalTime()
                : DateTime.MinValue;

            string origPath;
            if (version >= 2 && raw.Length >= 28)
            {
                int charCount = BitConverter.ToInt32(raw, 24);
                int byteLen = Math.Min(charCount * 2, raw.Length - 28);
                origPath = Encoding.Unicode.GetString(raw, 28, Math.Max(0, byteLen)).TrimEnd('\0');
            }
            else
            {
                origPath = Encoding.Unicode.GetString(raw, 24, raw.Length - 24).TrimEnd('\0');
            }

            if (string.IsNullOrWhiteSpace(origPath))
                origPath = fileName;

            var origName = Path.GetFileName(origPath.TrimEnd('\\'));
            if (string.IsNullOrEmpty(origName)) origName = origPath;

            return new RecycleBinEntry(infoPath, dataPath, origPath, origName, origSize, deletedAt, isDir);
        }
        catch
        {
            return null;
        }
    }

    public static async Task<bool> RestoreItemAsync(FileSystemItem item, AxilEngineService engine)
    {
        if (!item.IsRecycleBinItem || string.IsNullOrEmpty(item.RecycleOriginalPath)) return false;

        var targetPath = item.RecycleOriginalPath;
        var parentDir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(parentDir) && !Directory.Exists(parentDir))
            Directory.CreateDirectory(parentDir);

        // Avoid overwriting an existing file at the restore destination
        if (File.Exists(targetPath) || Directory.Exists(targetPath))
        {
            var stem = Path.GetFileNameWithoutExtension(targetPath);
            var ext = Path.GetExtension(targetPath);
            for (int i = 1; i < 1000; i++)
            {
                var cand = Path.Combine(parentDir ?? "", $"{stem} (Restored {i}){ext}");
                if (!File.Exists(cand) && !Directory.Exists(cand)) { targetPath = cand; break; }
            }
        }

        await engine.MovePathAsync(item.FullPath, targetPath);
        if (!string.IsNullOrEmpty(item.RecycleInfoPath) && File.Exists(item.RecycleInfoPath))
            File.Delete(item.RecycleInfoPath);
        return true;
    }

    public static void DeleteFromRecycleBin(FileSystemItem item)
    {
        if (!item.IsRecycleBinItem) return;
        AxilEngineService.DeletePermanently(item.FullPath);
        if (!string.IsNullOrEmpty(item.RecycleInfoPath) && File.Exists(item.RecycleInfoPath))
            File.Delete(item.RecycleInfoPath);
    }

    public static void EmptyAll()
    {
        // SHERB_NOCONFIRMATION (1) | SHERB_NOPROGRESSUI (2) | SHERB_NOSOUND (4)
        SHEmptyRecycleBinW(IntPtr.Zero, null, 0x07);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHEmptyRecycleBinW(IntPtr hwnd, string? pszRootPath, uint dwFlags);
}
