using System.Buffers;
using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using Axplorer.App.Models;

namespace Axplorer.App.Services;

public sealed record DirectoryLoadResult(
    List<FileSystemItem> Items,
    double ElapsedMs,
    string EngineName);

public sealed record FolderStatsResult(
    long Files,
    long Directories,
    long TotalBytes,
    double ElapsedMs);

public sealed record FileHashResult(
    ulong Fnv1a64,
    long ByteCount,
    double ElapsedMs,
    bool Success);

public sealed class AxilEngineService : IDisposable
{
    private const string DllRelPath = @"engine\axplorer_engine.dll";
    private readonly string _dllPath;
    private readonly bool _dllLoaded;

    public AxilEngineService()
    {
        var baseDir = AppContext.BaseDirectory;
        var candidate1 = Path.Combine(baseDir, "engine", "axplorer_engine.dll");
        var candidate2 = Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "..", "engine", "axplorer_engine.dll"));
        _dllPath = File.Exists(candidate1) ? candidate1 : candidate2;
        if (File.Exists(_dllPath))
        {
            _dllLoaded = NativeLibrary.TryLoad(_dllPath, out _);
        }
    }

    public bool IsNativeEngineAvailable => _dllLoaded;
    public string EnginePath => _dllPath;

    /// <summary>
    /// Calls our in-process 8 KB Axil Stage 8 PE32+ DLL (axil_list_nt), which invokes
    /// 11-arg ntdll!NtQueryDirectoryFile directly in native Win64 x86-64 machine code.
    /// Zero child processes, zero pipes, 100% lossless UTF-16LE (Hindi/CJK/Emoji).
    /// </summary>
    public Task<DirectoryLoadResult> ListDirectoryAsync(string path, CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            var sw = Stopwatch.StartNew();
            var items = _dllLoaded ? ListDirectoryViaAxilDll(path) : ListDirectoryManagedFallback(path);
            sw.Stop();
            return new DirectoryLoadResult(items, sw.Elapsed.TotalMilliseconds, _dllLoaded ? "Axil Stage 8 DLL" : "Managed Fallback");
        }, ct);
    }

    private static unsafe List<FileSystemItem> ListDirectoryViaAxilDll(string path)
    {
        const int NtBufLen = 1048576;       // 1 MB kernel buffer
        const int OutBufCap = 8 * 1024 * 1024; // 8 MB packed record buffer
        byte[] ntBuf = ArrayPool<byte>.Shared.Rent(NtBufLen);
        byte[] outBuf = ArrayPool<byte>.Shared.Rent(OutBufCap);
        try
        {
            long count;
            fixed (byte* pNt = ntBuf)
            fixed (byte* pOut = outBuf)
            {
                count = axil_list_nt(path, pNt, NtBufLen, pOut, OutBufCap);
                var items = new List<FileSystemItem>((int)Math.Max(16, count));
                string dirPrefix = path.EndsWith('\\') ? path : path + "\\";

                byte* cur = pOut;
                for (long i = 0; i < count; i++)
                {
                    uint attrs = *(uint*)cur;
                    uint charLen = *(uint*)(cur + 4);
                    long size = *(long*)(cur + 8);
                    long mtime = *(long*)(cur + 16);
                    char* namePtr = (char*)(cur + 24);

                    string name = new(namePtr, 0, (int)charLen);
                    bool isDir = (attrs & 0x10) != 0;
                    items.Add(new FileSystemItem
                    {
                        Name = name,
                        FullPath = string.Concat(dirPrefix, name),
                        RawAttributes = attrs,
                        IsDirectory = isDir,
                        IsHidden = (attrs & 0x02) != 0,
                        IsSystem = (attrs & 0x04) != 0,
                        SizeBytes = isDir ? 0 : size,
                        LastModified = SafeFromFileTime(mtime)
                    });

                    cur += 24 + (charLen << 1);
                }
                return items;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(ntBuf);
            ArrayPool<byte>.Shared.Return(outBuf);
        }
    }

    public Task<(List<DriveItem> Drives, double ElapsedMs)> GetDrivesAsync(CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            var sw = Stopwatch.StartNew();
            var drives = new List<DriveItem>();

            if (_dllLoaded)
            {
                unsafe
                {
                    byte* outBuf = stackalloc byte[26 * 24];
                    byte* scratch = stackalloc byte[64];
                    long count = axil_drives(outBuf, scratch);
                    for (long i = 0; i < count; i++)
                    {
                        byte* rec = outBuf + i * 24;
                        char letter = (char)(*(uint*)rec);
                        uint dtype = *(uint*)(rec + 4);
                        long freeBytes = *(long*)(rec + 8);
                        long totalBytes = *(long*)(rec + 16);
                        string root = $"{letter}:\\";

                        string label = string.Empty;
                        try
                        {
                            var di = new DriveInfo(root);
                            if (di.IsReady) label = di.VolumeLabel;
                        }
                        catch { }

                        drives.Add(new DriveItem
                        {
                            RootPath = root,
                            Label = label,
                            DriveType = dtype,
                            FreeBytes = freeBytes,
                            TotalBytes = totalBytes
                        });
                    }
                }
            }

            if (drives.Count == 0)
            {
                foreach (var di in DriveInfo.GetDrives())
                {
                    long free = 0, total = 0;
                    string label = string.Empty;
                    try
                    {
                        if (di.IsReady)
                        {
                            free = di.AvailableFreeSpace;
                            total = di.TotalSize;
                            label = di.VolumeLabel;
                        }
                    }
                    catch { }
                    drives.Add(new DriveItem
                    {
                        RootPath = di.Name,
                        Label = label,
                        DriveType = (uint)di.DriveType,
                        FreeBytes = free,
                        TotalBytes = total
                    });
                }
            }

            sw.Stop();
            return (drives, sw.Elapsed.TotalMilliseconds);
        }, ct);
    }

    public Task<DirectoryLoadResult> DeepSearchAsync(string rootDir, string query, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query))
            return ListDirectoryAsync(rootDir, ct);

        return Task.Run(() =>
        {
            var sw = Stopwatch.StartNew();
            if (_dllLoaded)
            {
                const int ScratchLen = 2 * 1024 * 1024;
                const int OutCap = 4 * 1024 * 1024;
                byte[] scratch = ArrayPool<byte>.Shared.Rent(ScratchLen);
                byte[] outBuf = ArrayPool<byte>.Shared.Rent(OutCap);
                try
                {
                    unsafe
                    {
                        fixed (byte* pScr = scratch)
                        fixed (byte* pOut = outBuf)
                        {
                            long hits = axil_deep_search_w(rootDir, query, pScr, pOut, OutCap);
                            var results = new List<FileSystemItem>((int)Math.Max(16, hits));
                            byte* cur = pOut;
                            for (long i = 0; i < hits; i++)
                            {
                                uint attrs = *(uint*)cur;
                                uint charLen = *(uint*)(cur + 4);
                                long size = *(long*)(cur + 8);
                                long mtime = *(long*)(cur + 16);
                                char* pathPtr = (char*)(cur + 24);

                                string fullPath = new(pathPtr, 0, (int)charLen);
                                string name = Path.GetFileName(fullPath);
                                bool isDir = (attrs & 0x10) != 0;
                                results.Add(new FileSystemItem
                                {
                                    Name = string.IsNullOrEmpty(name) ? fullPath : name,
                                    FullPath = fullPath,
                                    RawAttributes = attrs,
                                    IsDirectory = isDir,
                                    IsHidden = (attrs & 0x02) != 0,
                                    IsSystem = (attrs & 0x04) != 0,
                                    SizeBytes = isDir ? 0 : size,
                                    LastModified = SafeFromFileTime(mtime)
                                });
                                cur += 24 + (charLen << 1);
                            }
                            sw.Stop();
                            return new DirectoryLoadResult(results, sw.Elapsed.TotalMilliseconds, "Axil Stage 8 Search");
                        }
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(scratch);
                    ArrayPool<byte>.Shared.Return(outBuf);
                }
            }

            sw.Stop();
            return new DirectoryLoadResult([], sw.Elapsed.TotalMilliseconds, "Fallback");
        }, ct);
    }

    public Task<FolderStatsResult> GetFolderStatsAsync(string dirPath, CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            var sw = Stopwatch.StartNew();
            if (_dllLoaded)
            {
                const int ScratchSize = 2 * 1024 * 1024;
                byte[] scratch = ArrayPool<byte>.Shared.Rent(ScratchSize);
                try
                {
                    unsafe
                    {
                        ulong* outStats = stackalloc ulong[3];
                        fixed (byte* pScr = scratch)
                        {
                            axil_folder_stats(dirPath, pScr, outStats);
                        }
                        sw.Stop();
                        return new FolderStatsResult((long)outStats[0], (long)outStats[1], (long)outStats[2], sw.Elapsed.TotalMilliseconds);
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(scratch);
                }
            }
            sw.Stop();
            return new FolderStatsResult(0, 0, 0, sw.Elapsed.TotalMilliseconds);
        }, ct);
    }

    public Task<FileHashResult> ComputeFnv1aHashAsync(string filePath, CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            var sw = Stopwatch.StartNew();
            if (_dllLoaded)
            {
                byte[] buf = ArrayPool<byte>.Shared.Rent(1048576);
                try
                {
                    unsafe
                    {
                        ulong* info = stackalloc ulong[2];
                        fixed (byte* pBuf = buf)
                        {
                            long ok = axil_hash_file_w(filePath, pBuf, info);
                            sw.Stop();
                            return new FileHashResult(info[0], (long)info[1], sw.Elapsed.TotalMilliseconds, ok != 0);
                        }
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buf);
                }
            }
            sw.Stop();
            return new FileHashResult(0, 0, sw.Elapsed.TotalMilliseconds, false);
        }, ct);
    }

    public long CopyFileNative(string srcPath, string dstPath)
    {
        if (!_dllLoaded)
        {
            File.Copy(srcPath, dstPath, overwrite: false);
            return new FileInfo(dstPath).Length;
        }
        byte[] buf = ArrayPool<byte>.Shared.Rent(1048576);
        try
        {
            unsafe
            {
                fixed (byte* pBuf = buf)
                {
                    long copied = axil_copy_file_w(srcPath, dstPath, pBuf);
                    if (copied < 0)
                    {
                        File.Copy(srcPath, dstPath, overwrite: false);
                        return new FileInfo(dstPath).Length;
                    }
                    return copied;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    public Task<bool> CreateDirectoryAsync(string path)
    {
        return Task.Run(() =>
        {
            if (_dllLoaded && axil_mkdir_w(path) != 0) return true;
            Directory.CreateDirectory(path);
            return true;
        });
    }

    public Task<bool> MovePathAsync(string src, string dst)
    {
        return Task.Run(() =>
        {
            if (_dllLoaded && axil_move_w(src, dst) != 0) return true;
            if (Directory.Exists(src)) Directory.Move(src, dst);
            else File.Move(src, dst);
            return true;
        });
    }

    public void Dispose() { }

    // ==================== SHELL & FILE UTILITIES ====================
    public static bool SendToRecycleBin(string path)
    {
        var fs = new SHFILEOPSTRUCT
        {
            wFunc = FO_DELETE,
            pFrom = path + '\0' + '\0',
            fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT
        };
        return SHFileOperation(ref fs) == 0;
    }

    public static void DeletePermanently(string path)
    {
        if (Directory.Exists(path))
            Directory.Delete(path, recursive: true);
        else if (File.Exists(path))
            File.Delete(path);
    }

    public static void OpenWithDialog(string path)
    {
        Process.Start(new ProcessStartInfo
        {
            FileName = "rundll32.exe",
            Arguments = $"shell32.dll,OpenAs_RunDLL \"{path}\"",
            UseShellExecute = false
        });
    }

    public static async Task CompressToZipAsync(List<string> paths, string destZip)
    {
        await Task.Run(() =>
        {
            if (File.Exists(destZip)) File.Delete(destZip);
            using var archive = ZipFile.Open(destZip, ZipArchiveMode.Create);
            foreach (var p in paths)
            {
                if (File.Exists(p))
                {
                    archive.CreateEntryFromFile(p, Path.GetFileName(p), CompressionLevel.Optimal);
                }
                else if (Directory.Exists(p))
                {
                    var rootName = Path.GetFileName(p.TrimEnd('\\'));
                    foreach (var file in Directory.EnumerateFiles(p, "*", SearchOption.AllDirectories))
                    {
                        var rel = Path.GetRelativePath(p, file);
                        archive.CreateEntryFromFile(file, Path.Combine(rootName, rel), CompressionLevel.Optimal);
                    }
                }
            }
        });
    }

    public static async Task ExtractZipAsync(string zipPath, string destDir)
    {
        await Task.Run(() =>
        {
            Directory.CreateDirectory(destDir);
            ZipFile.ExtractToDirectory(zipPath, destDir, overwriteFiles: true);
        });
    }

    public static void CopyDirectoryRecursive(string sourceDir, string destinationDir)
    {
        var fullSrc = Path.GetFullPath(sourceDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var fullDst = Path.GetFullPath(destinationDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (fullDst.StartsWith(fullSrc, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Cannot copy a folder into itself or one of its subfolders.");

        Directory.CreateDirectory(destinationDir);
        foreach (var file in Directory.GetFiles(sourceDir))
        {
            var destFile = Path.Combine(destinationDir, Path.GetFileName(file));
            File.Copy(file, destFile, overwrite: false);
        }
        foreach (var dir in Directory.GetDirectories(sourceDir))
        {
            var destSub = Path.Combine(destinationDir, Path.GetFileName(dir));
            CopyDirectoryRecursive(dir, destSub);
        }
    }

    public static async Task<string> ComputeSha256Async(string filePath, CancellationToken ct = default)
    {
        await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536, useAsync: true);
        var hash = await System.Security.Cryptography.SHA256.HashDataAsync(fs, ct);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static (bool Success, string? Error) OpenWithDefaultApp(string fullPath)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = fullPath, UseShellExecute = true });
            return (true, null);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private static List<FileSystemItem> ListDirectoryManagedFallback(string path)
    {
        var items = new List<FileSystemItem>();
        try
        {
            var dirInfo = new DirectoryInfo(path);
            foreach (var entry in dirInfo.EnumerateFileSystemInfos())
            {
                bool isDir = entry is DirectoryInfo;
                var attrs = entry.Attributes;
                items.Add(new FileSystemItem
                {
                    Name = entry.Name,
                    FullPath = entry.FullName,
                    RawAttributes = (uint)attrs,
                    IsDirectory = isDir,
                    IsHidden = (attrs & FileAttributes.Hidden) != 0,
                    IsSystem = (attrs & FileAttributes.System) != 0,
                    SizeBytes = isDir ? 0 : ((FileInfo)entry).Length,
                    LastModified = entry.LastWriteTime
                });
            }
        }
        catch { }
        return items;
    }

    private static DateTime SafeFromFileTime(long fileTime)
    {
        if (fileTime <= 0) return DateTime.MinValue;
        try { return DateTime.FromFileTime(fileTime); }
        catch { return DateTime.MinValue; }
    }

    // ==================== AXIL STAGE 8 IN-PROCESS DLL P/INVOKE ====================
    [DllImport(DllRelPath, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private static extern unsafe long axil_list_nt(string path_u16, byte* nt_buf, long nt_buf_len, byte* out_buf, long out_cap);

    [DllImport(DllRelPath, CallingConvention = CallingConvention.Cdecl)]
    private static extern unsafe long axil_drives(byte* out_buf, byte* scratch_buf);

    [DllImport(DllRelPath, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private static extern unsafe long axil_folder_stats(string path_u16, byte* scratch_buf, ulong* out_stats);

    [DllImport(DllRelPath, CallingConvention = CallingConvention.Cdecl)]
    private static extern unsafe ulong axil_hash_fnv1a(byte* buf_ptr, long byte_len, ulong seed);

    [DllImport(DllRelPath, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private static extern unsafe long axil_deep_search_w(string root_u16, string query_u16, byte* scratch_buf, byte* out_buf, long out_cap);

    [DllImport(DllRelPath, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private static extern unsafe long axil_hash_file_w(string path_u16, byte* read_buf, ulong* out_info);

    [DllImport(DllRelPath, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private static extern unsafe long axil_copy_file_w(string src_u16, string dst_u16, byte* copy_buf);

    [DllImport(DllRelPath, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private static extern long axil_mkdir_w(string path_u16);

    [DllImport(DllRelPath, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private static extern long axil_move_w(string src_u16, string dst_u16);

    // ==================== WIN32 SHELL P/INVOKE ====================
    private const int FO_DELETE = 0x0003;
    private const ushort FOF_SILENT = 0x0004;
    private const ushort FOF_NOCONFIRMATION = 0x0010;
    private const ushort FOF_ALLOWUNDO = 0x0040;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        public int wFunc;
        [MarshalAs(UnmanagedType.LPWStr)] public string pFrom;
        [MarshalAs(UnmanagedType.LPWStr)] public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperation(ref SHFILEOPSTRUCT FileOp);
}
