using System.Diagnostics;

namespace Axplorer.App.Services;

public sealed record TransferProgressInfo(
    string OperationTitle,
    string CurrentItemName,
    double Percent,
    double SpeedMbps,
    int DoneItems,
    int TotalItems);

/// <summary>
/// Non-blocking background file copy/move engine with live progress, MB/s speed, and cancellation.
/// </summary>
public static class FileTransferService
{
    public static async Task CopyOrMoveAsync(
        List<string> sourcePaths,
        string destinationDir,
        bool isMove,
        AxilEngineService engine,
        Func<string, string, string> uniquePathResolver,
        IProgress<TransferProgressInfo>? progress,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        long totalBytesCopied = 0;
        int total = sourcePaths.Count;
        string opName = isMove ? "Moving" : "Copying";

        for (int i = 0; i < total; i++)
        {
            ct.ThrowIfCancellationRequested();
            var src = sourcePaths[i];
            var name = Path.GetFileName(src.TrimEnd('\\'));
            var dst = uniquePathResolver(destinationDir, name);

            progress?.Report(new TransferProgressInfo(
                $"{opName} {total} item(s)",
                name,
                (double)i / Math.Max(1, total) * 100.0,
                sw.Elapsed.TotalSeconds > 0.05 ? (totalBytesCopied / (1024.0 * 1024.0)) / sw.Elapsed.TotalSeconds : 0,
                i,
                total));

            if (isMove)
            {
                await engine.MovePathAsync(src, dst);
            }
            else if (Directory.Exists(src))
            {
                await Task.Run(() => AxilEngineService.CopyDirectoryRecursive(src, dst), ct);
            }
            else if (File.Exists(src))
            {
                long copied = await Task.Run(() => engine.CopyFileNative(src, dst), ct);
                totalBytesCopied += copied;
                double speed = sw.Elapsed.TotalSeconds > 0.05
                    ? (totalBytesCopied / (1024.0 * 1024.0)) / sw.Elapsed.TotalSeconds
                    : 0;
                progress?.Report(new TransferProgressInfo(
                    $"{opName} {total} item(s)",
                    name,
                    ((i + 1.0) / Math.Max(1, total)) * 100.0,
                    speed,
                    i + 1,
                    total));
            }
        }

        progress?.Report(new TransferProgressInfo($"{opName} complete", "", 100, 0, total, total));
    }

    private static async Task CopyFileChunkedAsync(string src, string dst, Action<long> onChunk, CancellationToken ct)
    {
        const int BufSize = 1048576; // 1 MB chunks
        await using var input = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.Read, BufSize, useAsync: true);
        await using var output = new FileStream(dst, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufSize, useAsync: true);
        byte[] buf = new byte[BufSize];
        int read;
        while ((read = await input.ReadAsync(buf, 0, buf.Length, ct)) > 0)
        {
            await output.WriteAsync(buf, 0, read, ct);
            onChunk(read);
        }
    }
}
