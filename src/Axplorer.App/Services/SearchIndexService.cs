using System.Diagnostics;
using Axplorer.App.Models;

namespace Axplorer.App.Services;

/// <summary>
/// Background Everything-style instant search index powered by Axil Stage 8 DLL.
/// Indexes user folders & key roots asynchronously so global search answers in < 10 ms.
/// </summary>
public sealed class SearchIndexService
{
    private readonly AxilEngineService _engine;
    private volatile List<FileSystemItem> _index = [];
    private int _isBuilding;

    public int IndexedCount => _index.Count;
    public bool IsReady => _index.Count > 0;

    public SearchIndexService(AxilEngineService engine)
    {
        _engine = engine;
    }

    public void StartBackgroundIndex(IEnumerable<string> roots)
    {
        if (Interlocked.Exchange(ref _isBuilding, 1) == 1) return;
        var rootList = roots.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        _ = Task.Run(async () =>
        {
            try
            {
                var built = new List<FileSystemItem>(16384);
                var q = new Queue<string>();
                foreach (var r in rootList) q.Enqueue(r);
                int visitedDirs = 0;
                const int MaxDirs = 6000;
                const int MaxEntries = 150000;

                while (q.Count > 0 && visitedDirs < MaxDirs && built.Count < MaxEntries)
                {
                    var dir = q.Dequeue();
                    visitedDirs++;
                    var res = await _engine.ListDirectoryAsync(dir);
                    foreach (var item in res.Items)
                    {
                        built.Add(item);
                        if (item.IsDirectory && (item.RawAttributes & 0x400) == 0 && !item.IsSystem)
                        {
                            if (item.Name is not ("node_modules" or ".git" or "bin" or "obj" or "$Recycle.Bin" or "WinSxS"))
                            {
                                if (q.Count < MaxDirs) q.Enqueue(item.FullPath);
                            }
                        }
                        if (built.Count >= MaxEntries) break;
                    }
                }
                _index = built;
            }
            catch { }
            finally
            {
                Interlocked.Exchange(ref _isBuilding, 0);
            }
        });
    }

    public DirectoryLoadResult SearchInstant(string query, int maxResults = 500)
    {
        var sw = Stopwatch.StartNew();
        var snapshot = _index;
        var hits = new List<FileSystemItem>(Math.Min(maxResults, 256));
        if (!string.IsNullOrWhiteSpace(query))
        {
            var term = query.Trim();
            for (int i = 0; i < snapshot.Count; i++)
            {
                if (snapshot[i].Name.Contains(term, StringComparison.OrdinalIgnoreCase))
                {
                    hits.Add(snapshot[i]);
                    if (hits.Count >= maxResults) break;
                }
            }
        }
        sw.Stop();
        return new DirectoryLoadResult(hits, sw.Elapsed.TotalMilliseconds, $"Axil Index ({snapshot.Count:N0})");
    }
}

public static class GitStatusService
{
    public static (string? Branch, string? RepoRoot) TryGetGitInfo(string directoryPath)
    {
        try
        {
            if (string.IsNullOrEmpty(directoryPath) || directoryPath == "HOME" || ZipBrowserService.IsZipVirtualPath(directoryPath))
                return (null, null);

            var cur = new DirectoryInfo(directoryPath);
            int depth = 0;
            while (cur is not null && depth < 12)
            {
                var headFile = Path.Combine(cur.FullName, ".git", "HEAD");
                if (File.Exists(headFile))
                {
                    var head = File.ReadAllText(headFile).Trim();
                    string branch = head.StartsWith("ref: refs/heads/", StringComparison.Ordinal)
                        ? head["ref: refs/heads/".Length..]
                        : (head.Length >= 7 ? head[..7] : head);
                    return (branch, cur.FullName);
                }
                cur = cur.Parent;
                depth++;
            }
        }
        catch { }
        return (null, null);
    }
}
