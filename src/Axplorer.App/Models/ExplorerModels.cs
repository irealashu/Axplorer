using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Axplorer.App.Models;

public sealed class DriveItem
{
    public string RootPath { get; init; } = string.Empty;
    public string Label { get; init; } = string.Empty;
    public uint DriveType { get; init; }
    public long FreeBytes { get; init; }
    public long TotalBytes { get; init; }

    public long UsedBytes => Math.Max(0, TotalBytes - FreeBytes);
    public double UsedPercent => TotalBytes > 0 ? Math.Clamp((double)UsedBytes / TotalBytes * 100.0, 0, 100) : 0;

    public string DisplayTitle => string.IsNullOrWhiteSpace(Label)
        ? $"{DriveTypeName} ({RootPath.TrimEnd('\\')})"
        : $"{Label} ({RootPath.TrimEnd('\\')})";

    public string DriveTypeName => DriveType switch
    {
        2 => "Removable Disk",
        3 => "Local Disk",
        4 => "Network Drive",
        5 => "Optical Drive",
        6 => "RAM Disk",
        _ => "Drive"
    };

    public string SpaceSummary => TotalBytes > 0
        ? $"{FileSystemItem.FormatBytes(FreeBytes)} free of {FileSystemItem.FormatBytes(TotalBytes)}"
        : "Ready";

    public string Glyph => DriveType switch
    {
        2 => "\uE88E",
        4 => "\uE8CE",
        5 => "\uE958",
        _ => "\uEDA2"
    };

    public SolidColorBrush UsageBrush => new(UsedPercent >= 90
        ? Color.FromArgb(255, 239, 68, 68)
        : UsedPercent >= 75
            ? Color.FromArgb(255, 245, 158, 11)
            : Color.FromArgb(255, 56, 189, 248));
}

public sealed class QuickAccessItem
{
    public string Name { get; init; } = string.Empty;
    public string Path { get; init; } = string.Empty;
    public string Glyph { get; init; } = "\uE8B7";
    public bool IsPinnedCustom { get; init; }
}

public sealed class BreadcrumbSegment
{
    public string Name { get; init; } = string.Empty;
    public string FullPath { get; init; } = string.Empty;
}

public enum ExplorerViewMode
{
    Details,
    Tiles,
    LargeIcons
}

public enum SortColumn
{
    Name,
    DateModified,
    Type,
    Size
}

public enum GroupByMode
{
    None,
    Type,
    DateModified,
    Size
}

public sealed class ExplorerTabState
{
    public Guid Id { get; } = Guid.NewGuid();
    public string CurrentPath { get; set; } = "HOME";
    public string SearchQuery { get; set; } = string.Empty;
    public bool IsDeepSearch { get; set; }
    public Stack<string> BackStack { get; } = new();
    public Stack<string> ForwardStack { get; } = new();
    public List<FileSystemItem> AllItems { get; set; } = [];
    public double LastEngineMs { get; set; }
    public string LastEngineSource { get; set; } = "Axil Native";

    public string HeaderTitle
    {
        get
        {
            if (CurrentPath == "HOME") return "Home";
            if (CurrentPath == "RECYCLE_BIN") return "Recycle Bin";
            var trimmed = CurrentPath.TrimEnd('\\');
            if (trimmed.Length <= 2 && trimmed.EndsWith(':')) return $"Local Disk ({trimmed})";
            var name = Path.GetFileName(trimmed);
            return string.IsNullOrEmpty(name) ? CurrentPath : name;
        }
    }
}
