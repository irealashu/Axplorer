using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media.Imaging;

namespace Axplorer.App.Services;

public sealed class ThumbnailService
{
    private readonly ConcurrentDictionary<string, WriteableBitmap?> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _concurrency = new(4, 4);
    private const int MaxCacheEntries = 350;

    public async Task<WriteableBitmap?> GetThumbnailAsync(string path, int size, DispatcherQueue dispatcher, CancellationToken ct = default)
    {
        string key = $"{path}|{size}";
        if (_cache.TryGetValue(key, out var cached)) return cached;

        if (_cache.Count > MaxCacheEntries)
            _cache.Clear();

        await _concurrency.WaitAsync(ct);
        try
        {
            if (_cache.TryGetValue(key, out cached)) return cached;

            var pixels = await Task.Run(() => ExtractBgraPixels(path, size), ct);
            if (pixels is null || ct.IsCancellationRequested)
            {
                _cache[key] = null;
                return null;
            }

            var tcs = new TaskCompletionSource<WriteableBitmap?>();
            dispatcher.TryEnqueue(() =>
            {
                try
                {
                    var wb = new WriteableBitmap(pixels.Value.Width, pixels.Value.Height);
                    using var stream = wb.PixelBuffer.AsStream();
                    stream.Write(pixels.Value.Bgra, 0, pixels.Value.Bgra.Length);
                    wb.Invalidate();
                    _cache[key] = wb;
                    tcs.TrySetResult(wb);
                }
                catch
                {
                    tcs.TrySetResult(null);
                }
            });
            return await tcs.Task;
        }
        catch
        {
            return null;
        }
        finally
        {
            _concurrency.Release();
        }
    }

    private static (byte[] Bgra, int Width, int Height)? ExtractBgraPixels(string path, int size)
    {
        IntPtr pShellItem = IntPtr.Zero;
        IntPtr hBitmap = IntPtr.Zero;
        try
        {
            Guid iid = typeof(IShellItemImageFactory).GUID;
            int hr = SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out pShellItem);
            if (hr != 0 || pShellItem == IntPtr.Zero) return null;

            var factory = (IShellItemImageFactory)Marshal.GetObjectForIUnknown(pShellItem);
            var sz = new SIZE { cx = size, cy = size };
            // SIIGBF_BIGGERSIZEOK (0x01) | SIIGBF_RESIZETOFIT (0x00)
            hr = factory.GetImage(sz, 0x01, out hBitmap);
            if (hr != 0 || hBitmap == IntPtr.Zero) return null;

            var bm = new BITMAP();
            if (GetObject(hBitmap, Marshal.SizeOf<BITMAP>(), ref bm) == 0 || bm.bmWidth <= 0 || bm.bmHeight <= 0)
                return null;

            int w = bm.bmWidth;
            int h = bm.bmHeight;
            var bmi = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = w,
                    biHeight = -h, // top-down DIB
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0 // BI_RGB
                }
            };

            byte[] bgra = new byte[w * h * 4];
            IntPtr hdc = GetDC(IntPtr.Zero);
            try
            {
                int lines = GetDIBits(hdc, hBitmap, 0, (uint)h, bgra, ref bmi, 0);
                if (lines == 0) return null;
            }
            finally
            {
                ReleaseDC(IntPtr.Zero, hdc);
            }

            return (bgra, w, h);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
            if (pShellItem != IntPtr.Zero) Marshal.Release(pShellItem);
        }
    }

    [ComImport]
    [Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig]
        int GetImage(SIZE size, uint flags, out IntPtr phbm);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE { public int cx; public int cy; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAP
    {
        public int bmType, bmWidth, bmHeight, bmWidthBytes;
        public ushort bmPlanes, bmBitsPixel;
        public IntPtr bmBits;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth, biHeight;
        public ushort biPlanes, biBitCount;
        public uint biCompression, biSizeImage;
        public int biXPelsPerMeter, biYPelsPerMeter;
        public uint biClrUsed, biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHCreateItemFromParsingName(string pszPath, IntPtr pbc, ref Guid riid, out IntPtr ppv);

    [DllImport("gdi32.dll")]
    private static extern int GetObject(IntPtr hgdiobj, int cbBuffer, ref BITMAP lpvObject);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(IntPtr hdc, IntPtr hbmp, uint uStartScan, uint cScanLines, [Out] byte[] lpvBits, ref BITMAPINFO lpbi, uint uUsage);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
}
