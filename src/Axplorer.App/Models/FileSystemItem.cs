using System.ComponentModel;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Axplorer.App.Models;

public sealed class FileSystemItem : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    public string Name { get; init; } = string.Empty;
    public string FullPath { get; init; } = string.Empty;
    public bool IsDirectory { get; init; }
    public bool IsArchiveEntry { get; init; }
    public bool IsRecycleBinItem { get; init; }
    public string? RecycleInfoPath { get; init; }
    public string? RecycleOriginalPath { get; init; }
    public bool HideExtension { get; set; }
    public string DisplayName => (!IsDirectory && HideExtension && !string.IsNullOrEmpty(Extension))
        ? Path.GetFileNameWithoutExtension(Name)
        : Name;

    private ImageSource? _thumbnail;
    public ImageSource? Thumbnail
    {
        get => _thumbnail;
        set
        {
            if (!ReferenceEquals(_thumbnail, value))
            {
                _thumbnail = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Thumbnail)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ThumbnailVisibility)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(GlyphVisibility)));
            }
        }
    }

    public Visibility ThumbnailVisibility => _thumbnail is not null ? Visibility.Visible : Visibility.Collapsed;
    public Visibility GlyphVisibility => _thumbnail is null ? Visibility.Visible : Visibility.Collapsed;
    public bool SupportsShellThumbnail => !IsArchiveEntry && !IsDirectory &&
        Extension is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif" or ".webp" or ".ico" or ".mp4" or ".mkv" or ".mov" or ".avi" or ".pdf" or ".exe" or ".lnk";
    public bool IsHidden { get; init; }
    public bool IsSystem { get; init; }
    public long SizeBytes { get; init; }
    public DateTime LastModified { get; init; }
    public uint RawAttributes { get; init; }

    public string Extension => IsDirectory ? string.Empty : Path.GetExtension(Name).ToLowerInvariant();

    public string TypeDescription
    {
        get
        {
            if (IsDirectory) return "File folder";
            if (string.IsNullOrEmpty(Extension)) return "File";
            return Extension switch
            {
                ".axil" => "Axil Source",
                ".cs" => "C# Source",
                ".xaml" => "WinUI XAML",
                ".ts" or ".tsx" => "TypeScript",
                ".js" or ".jsx" => "JavaScript",
                ".py" => "Python Script",
                ".rs" => "Rust Source",
                ".cpp" or ".c" or ".h" => "C/C++ Source",
                ".json" => "JSON File",
                ".xml" or ".csproj" or ".sln" => "Project / XML",
                ".md" => "Markdown",
                ".txt" or ".log" => "Text Document",
                ".pdf" => "PDF Document",
                ".docx" or ".doc" => "Word Document",
                ".xlsx" or ".xls" or ".csv" => "Spreadsheet",
                ".pptx" or ".ppt" => "Presentation",
                ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp" or ".svg" or ".ico" => "Image",
                ".mp4" or ".mkv" or ".avi" or ".mov" or ".webm" => "Video",
                ".mp3" or ".wav" or ".flac" or ".ogg" or ".m4a" => "Audio",
                ".zip" or ".7z" or ".rar" or ".tar" or ".gz" => "Archive",
                ".exe" or ".msi" => "Application",
                ".dll" or ".sys" => "System Library",
                ".ps1" or ".bat" or ".cmd" or ".sh" => "Shell Script",
                ".ttf" => "TrueType Font",
                ".otf" => "OpenType Font",
                ".ttc" => "TrueType Collection",
                ".woff" => "WOFF Web Font",
                ".woff2" => "WOFF2 Web Font",
                ".fon" => "Bitmap Font",
                ".eot" => "Embedded Font",
                _ => $"{Extension.TrimStart('.').ToUpperInvariant()} File"
            };
        }
    }

    public string SizeDisplay => IsDirectory ? "" : FormatBytes(SizeBytes);

    public string ModifiedDisplay => LastModified == DateTime.MinValue
        ? ""
        : LastModified.ToString("yyyy-MM-dd  HH:mm");

    public string Glyph => IsDirectory ? "\uE8B7" : Extension switch
    {
        ".axil" => "\uE945", // Lightning / High-perf Axil
        ".cs" or ".xaml" or ".ts" or ".tsx" or ".js" or ".jsx" or ".py" or ".rs" or ".c" or ".cpp" or ".h" or ".json" or ".xml" or ".html" or ".css" => "\uE943",
        ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp" or ".svg" or ".ico" => "\uE91B",
        ".mp4" or ".mkv" or ".avi" or ".mov" or ".webm" => "\uE714",
        ".mp3" or ".wav" or ".flac" or ".ogg" or ".m4a" => "\uE8D6",
        ".zip" or ".7z" or ".rar" or ".tar" or ".gz" => "\uF012",
        ".exe" or ".msi" => "\uE756",
        ".pdf" => "\uEA90",
        ".md" or ".txt" or ".log" or ".docx" or ".doc" => "\uE8A5",
        ".xlsx" or ".xls" or ".csv" => "\uE9F9",
        ".ps1" or ".bat" or ".cmd" or ".sh" => "\uE756",
        ".ttf" or ".otf" or ".ttc" or ".woff" or ".woff2" or ".fon" or ".eot" => "\uE8D2",
        _ => "\uE7C3"
    };

    private static readonly Dictionary<Color, SolidColorBrush> BrushCache = new();

    public SolidColorBrush IconBrush
    {
        get
        {
            var c = IconColor;
            if (!BrushCache.TryGetValue(c, out var brush))
            {
                brush = new SolidColorBrush(c);
                BrushCache[c] = brush;
            }
            return brush;
        }
    }

    public Color IconColor => IsDirectory
        ? Color.FromArgb(255, 245, 194, 66) // Warm Windows 11 folder gold
        : Extension switch
        {
            ".axil" => Color.FromArgb(255, 56, 189, 248),     // Axil Cyan
            ".cs" or ".xaml" => Color.FromArgb(255, 168, 85, 247),
            ".ts" or ".tsx" or ".js" => Color.FromArgb(255, 59, 130, 246),
            ".py" => Color.FromArgb(255, 250, 204, 21),
            ".rs" => Color.FromArgb(255, 251, 146, 60),
            ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp" or ".svg" => Color.FromArgb(255, 52, 211, 153),
            ".mp4" or ".mkv" or ".avi" or ".mov" or ".webm" => Color.FromArgb(255, 244, 114, 182),
            ".mp3" or ".wav" or ".flac" or ".ogg" or ".m4a" => Color.FromArgb(255, 251, 113, 133),
            ".zip" or ".7z" or ".rar" or ".tar" or ".gz" => Color.FromArgb(255, 251, 191, 36),
            ".exe" or ".msi" or ".ps1" or ".bat" => Color.FromArgb(255, 96, 165, 250),
            ".pdf" => Color.FromArgb(255, 248, 113, 113),
            ".xlsx" or ".xls" or ".csv" => Color.FromArgb(255, 34, 197, 94),
            ".ttf" or ".otf" or ".ttc" or ".woff" or ".woff2" or ".fon" or ".eot" => Color.FromArgb(255, 192, 132, 252),
            _ => Color.FromArgb(255, 148, 163, 184)
        };

    public double ItemOpacity => IsHidden ? 0.58 : 1.0;

    public bool IsImageFile => !IsDirectory && Extension is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif" or ".webp" or ".ico";

    public bool IsFontFile => !IsDirectory && Extension is ".ttf" or ".otf" or ".ttc" or ".woff" or ".woff2" or ".fon" or ".eot";

    public bool IsTextPreviewable => !IsDirectory && Extension is
        ".axil" or ".cs" or ".xaml" or ".txt" or ".md" or ".json" or ".xml" or ".csproj" or ".sln" or
        ".ts" or ".tsx" or ".js" or ".jsx" or ".py" or ".rs" or ".c" or ".cpp" or ".h" or
        ".ps1" or ".bat" or ".cmd" or ".sh" or ".yml" or ".yaml" or ".toml" or ".ini" or ".cfg" or ".log" or ".csv" or ".html" or ".css";

    public static string FormatBytes(long bytes)
    {
        if (bytes < 0) return "0 B";
        string[] units = ["B", "KB", "MB", "GB", "TB", "PB"];
        double value = bytes;
        int unit = 0;
        while (value >= 1024.0 && unit < units.Length - 1)
        {
            value /= 1024.0;
            unit++;
        }
        return unit == 0 ? $"{bytes:N0} B" : $"{value:0.##} {units[unit]}";
    }
}
