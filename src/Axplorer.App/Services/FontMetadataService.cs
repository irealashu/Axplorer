using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace Axplorer.App.Services;

public sealed record FontMetadata(
    string FamilyName,
    string SubfamilyName,
    string FullName,
    string Version,
    string Format,
    int GlyphCount);

public static class FontMetadataService
{
    public static bool IsFontExtension(string ext) =>
        ext is ".ttf" or ".otf" or ".ttc" or ".woff" or ".woff2" or ".fon" or ".eot";

    public static bool IsLivePreviewableFont(string ext) =>
        ext is ".ttf" or ".otf" or ".ttc";

    /// <summary>
    /// Fast, zero-dependency binary parser for TrueType/OpenType (.ttf/.otf/.ttc) 'name' and 'maxp' tables.
    /// </summary>
    public static FontMetadata? ReadMetadata(string filePath)
    {
        try
        {
            var ext = Path.GetExtension(filePath).ToLowerInvariant();
            string format = ext switch
            {
                ".ttf" => "TrueType Font",
                ".otf" => "OpenType Font",
                ".ttc" => "TrueType Collection",
                ".woff" => "Web Open Font (WOFF)",
                ".woff2" => "Web Open Font (WOFF2)",
                ".fon" => "Windows Bitmap Font",
                ".eot" => "Embedded OpenType",
                _ => "Font File"
            };

            if (ext is not (".ttf" or ".otf" or ".ttc"))
            {
                return new FontMetadata(
                    Path.GetFileNameWithoutExtension(filePath),
                    "Regular",
                    Path.GetFileNameWithoutExtension(filePath),
                    "",
                    format,
                    0);
            }

            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var br = new BinaryReader(fs);

            long sfntOffset = 0;
            uint tag = ReadUInt32BE(br);
            if (tag == 0x74746366) // 'ttcf' TrueType Collection
            {
                _ = ReadUInt16BE(br); // major
                _ = ReadUInt16BE(br); // minor
                uint numFonts = ReadUInt32BE(br);
                if (numFonts == 0) return null;
                sfntOffset = ReadUInt32BE(br);
                fs.Seek(sfntOffset, SeekOrigin.Begin);
                _ = ReadUInt32BE(br); // sfntVersion
            }

            ushort numTables = ReadUInt16BE(br);
            fs.Seek(sfntOffset + 12, SeekOrigin.Begin);

            uint nameOffset = 0, maxpOffset = 0;
            for (int i = 0; i < numTables; i++)
            {
                uint tTag = ReadUInt32BE(br);
                _ = ReadUInt32BE(br); // checksum
                uint offset = ReadUInt32BE(br);
                _ = ReadUInt32BE(br); // length
                if (tTag == 0x6E616D65) nameOffset = offset; // 'name'
                else if (tTag == 0x6D617870) maxpOffset = offset; // 'maxp'
            }

            int glyphCount = 0;
            if (maxpOffset > 0 && maxpOffset + 6 <= fs.Length)
            {
                fs.Seek(maxpOffset + 4, SeekOrigin.Begin);
                glyphCount = ReadUInt16BE(br);
            }

            string family = "", subfamily = "", fullName = "", version = "", typoFamily = "", typoSub = "";
            if (nameOffset > 0 && nameOffset + 6 <= fs.Length)
            {
                fs.Seek(nameOffset, SeekOrigin.Begin);
                _ = ReadUInt16BE(br); // format
                ushort count = ReadUInt16BE(br);
                ushort stringOffset = ReadUInt16BE(br);

                for (int i = 0; i < count; i++)
                {
                    ushort platformId = ReadUInt16BE(br);
                    ushort encodingId = ReadUInt16BE(br);
                    ushort langId = ReadUInt16BE(br);
                    ushort nameId = ReadUInt16BE(br);
                    ushort len = ReadUInt16BE(br);
                    ushort strOff = ReadUInt16BE(br);

                    if (nameId is not (1 or 2 or 4 or 5 or 16 or 17)) continue;
                    // Prefer Windows Unicode (platform 3) or Unicode (platform 0) or Mac Roman (platform 1)
                    if (platformId is not (3 or 0 or 1)) continue;
                    if (platformId == 3 && langId != 0x0409 && !string.IsNullOrEmpty(family)) continue;

                    long saved = fs.Position;
                    long absPos = nameOffset + stringOffset + strOff;
                    if (absPos + len <= fs.Length && len > 0)
                    {
                        fs.Seek(absPos, SeekOrigin.Begin);
                        byte[] bytes = br.ReadBytes(len);
                        string decoded = (platformId == 3 || platformId == 0)
                            ? Encoding.BigEndianUnicode.GetString(bytes)
                            : Encoding.Latin1.GetString(bytes);
                        decoded = decoded.Trim('\0', ' ');

                        if (!string.IsNullOrEmpty(decoded))
                        {
                            switch (nameId)
                            {
                                case 1: if (platformId == 3 || string.IsNullOrEmpty(family)) family = decoded; break;
                                case 2: if (platformId == 3 || string.IsNullOrEmpty(subfamily)) subfamily = decoded; break;
                                case 4: if (platformId == 3 || string.IsNullOrEmpty(fullName)) fullName = decoded; break;
                                case 5: if (platformId == 3 || string.IsNullOrEmpty(version)) version = decoded; break;
                                case 16: if (platformId == 3 || string.IsNullOrEmpty(typoFamily)) typoFamily = decoded; break;
                                case 17: if (platformId == 3 || string.IsNullOrEmpty(typoSub)) typoSub = decoded; break;
                            }
                        }
                    }
                    fs.Seek(saved, SeekOrigin.Begin);
                }
            }

            var resolvedFamily = !string.IsNullOrWhiteSpace(typoFamily) ? typoFamily
                : (!string.IsNullOrWhiteSpace(family) ? family : Path.GetFileNameWithoutExtension(filePath));
            var resolvedSub = !string.IsNullOrWhiteSpace(typoSub) ? typoSub
                : (!string.IsNullOrWhiteSpace(subfamily) ? subfamily : "Regular");
            var resolvedFull = !string.IsNullOrWhiteSpace(fullName) ? fullName : $"{resolvedFamily} {resolvedSub}".Trim();

            return new FontMetadata(resolvedFamily, resolvedSub, resolvedFull, version, format, glyphCount);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Installs a .ttf/.otf/.ttc font for the current Windows user (no UAC required).
    /// </summary>
    public static (bool Success, string Message) InstallFontForCurrentUser(string sourceFilePath)
    {
        try
        {
            var meta = ReadMetadata(sourceFilePath);
            var fileName = Path.GetFileName(sourceFilePath);
            var ext = Path.GetExtension(sourceFilePath).ToLowerInvariant();
            if (ext is not (".ttf" or ".otf" or ".ttc" or ".fon"))
                return (false, "Only .ttf, .otf, .ttc, and .fon fonts can be installed in Windows.");

            var userFontsDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Microsoft", "Windows", "Fonts");
            Directory.CreateDirectory(userFontsDir);

            var destPath = Path.Combine(userFontsDir, fileName);
            File.Copy(sourceFilePath, destPath, overwrite: true);

            string typeSuffix = ext == ".otf" ? "(OpenType)" : "(TrueType)";
            string regName = $"{meta?.FullName ?? Path.GetFileNameWithoutExtension(fileName)} {typeSuffix}";

            using (var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows NT\CurrentVersion\Fonts"))
            {
                key.SetValue(regName, destPath);
            }

            AddFontResourceW(destPath);
            PostMessageW(HWND_BROADCAST, WM_FONTCHANGE, IntPtr.Zero, IntPtr.Zero);

            return (true, $"Installed \"{regName}\" for current user.");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    /// <summary>
    /// Lists all font families installed on Windows (both System + Current User fonts via Registry).
    /// </summary>
    public static List<string> GetInstalledFontFamilies()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Segoe UI Variable",
            "Segoe UI",
            "Cascadia Mono",
            "Cascadia Code",
            "Consolas",
            "Nirmala UI",
            "Yu Gothic UI",
            "Microsoft YaHei UI",
            "Malgun Gothic"
        };

        void ReadFontsFromKey(RegistryKey root, string subKey)
        {
            try
            {
                using var key = root.OpenSubKey(subKey);
                if (key is null) return;
                foreach (var valName in key.GetValueNames())
                {
                    // Strip trailing " (TrueType)", " (OpenType)", " (All res)"
                    var clean = valName;
                    int paren = clean.LastIndexOf(" (", StringComparison.Ordinal);
                    if (paren > 0) clean = clean[..paren].Trim();
                    // Strip common weight/style suffixes to get family
                    foreach (var suffix in new[] { " Bold Italic", " Bold", " Italic", " Regular", " Semibold", " Light", " Medium", " Black" })
                    {
                        if (clean.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && clean.Length > suffix.Length + 2)
                        {
                            clean = clean[..^suffix.Length].Trim();
                            break;
                        }
                    }
                    if (!string.IsNullOrWhiteSpace(clean) && !clean.Contains('&'))
                        set.Add(clean);
                }
            }
            catch { }
        }

        ReadFontsFromKey(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Fonts");
        ReadFontsFromKey(Registry.CurrentUser, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Fonts");

        return set.OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static ushort ReadUInt16BE(BinaryReader br)
    {
        byte b0 = br.ReadByte(), b1 = br.ReadByte();
        return (ushort)((b0 << 8) | b1);
    }

    private static uint ReadUInt32BE(BinaryReader br)
    {
        byte b0 = br.ReadByte(), b1 = br.ReadByte(), b2 = br.ReadByte(), b3 = br.ReadByte();
        return ((uint)b0 << 24) | ((uint)b1 << 16) | ((uint)b2 << 8) | b3;
    }

    private static readonly IntPtr HWND_BROADCAST = new(0xFFFF);
    private const uint WM_FONTCHANGE = 0x001D;

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern int AddFontResourceW(string lpFileName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool PostMessageW(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);
}
