using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace Mechrevo.Console.Services;

/// <summary>
/// Off-UI-thread Win32 executable icon extractor with bounded in-memory pixel cache
/// and zero GDI handle leaks. Produces crisp 48x48 premultiplied BGRA8 bitmaps for WinUI 3 Image controls.
/// </summary>
public static class AppIconHelper
{
    private const int ExtractSize = 48;
    private const int MaxCacheEntries = 256;
    private const uint SHGFI_ICON = 0x000000100;
    private const uint SHGFI_LARGEICON = 0x000000000;
    private const uint DI_MASK = 0x0001;
    private const uint DI_NORMAL = 0x0003;
    private const uint BI_RGB = 0;

    private sealed record CachedIconPixels(byte[] BgraPixels, int Width, int Height);

    private static readonly ConcurrentDictionary<string, CachedIconPixels?> PixelCache = new(StringComparer.OrdinalIgnoreCase);

    public static async void ApplyExecutableIconAsync(
        Border hostBorder,
        string? executablePath,
        double renderSize,
        DispatcherQueue dispatcher,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
            return;

        string key = executablePath.Trim();
        hostBorder.Tag = key;

        if (PixelCache.TryGetValue(key, out var cached))
        {
            if (cached is not null)
                AttachBitmapToHost(hostBorder, key, cached, renderSize);
            return;
        }

        CachedIconPixels? extracted;
        try
        {
            extracted = await Task.Run(() => ExtractAndCache(key), ct).ConfigureAwait(false);
        }
        catch
        {
            return;
        }

        if (ct.IsCancellationRequested || extracted is null)
            return;

        dispatcher.TryEnqueue(() => AttachBitmapToHost(hostBorder, key, extracted, renderSize));
    }

    private static void AttachBitmapToHost(Border hostBorder, string expectedKey, CachedIconPixels data, double renderSize)
    {
        if (!string.Equals(hostBorder.Tag as string, expectedKey, StringComparison.OrdinalIgnoreCase))
            return;

        try
        {
            var wb = new WriteableBitmap(data.Width, data.Height);
            using (var stream = wb.PixelBuffer.AsStream())
            {
                stream.Write(data.BgraPixels, 0, data.BgraPixels.Length);
            }
            wb.Invalidate();

            hostBorder.Child = new Image
            {
                Source = wb,
                Width = renderSize,
                Height = renderSize,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
        }
        catch { }
    }

    private static CachedIconPixels? ExtractAndCache(string exePath)
    {
        if (PixelCache.TryGetValue(exePath, out var existing))
            return existing;

        if (!File.Exists(exePath))
        {
            StoreCache(exePath, null);
            return null;
        }

        IntPtr hIcon = IntPtr.Zero;
        try
        {
            IntPtr[] icons = new IntPtr[1];
            uint[] ids = new uint[1];
            uint count = PrivateExtractIconsW(exePath, 0, ExtractSize, ExtractSize, icons, ids, 1, 0);
            if (count > 0 && icons[0] != IntPtr.Zero)
            {
                hIcon = icons[0];
            }
            else
            {
                var shfi = new SHFILEINFO();
                IntPtr res = SHGetFileInfoW(exePath, 0, ref shfi, (uint)Marshal.SizeOf<SHFILEINFO>(), SHGFI_ICON | SHGFI_LARGEICON);
                if (res != IntPtr.Zero && shfi.hIcon != IntPtr.Zero)
                    hIcon = shfi.hIcon;
            }

            if (hIcon == IntPtr.Zero)
            {
                StoreCache(exePath, null);
                return null;
            }

            var pixels = RenderIconToPremultipliedBgra(hIcon, ExtractSize);
            StoreCache(exePath, pixels);
            return pixels;
        }
        catch
        {
            StoreCache(exePath, null);
            return null;
        }
        finally
        {
            if (hIcon != IntPtr.Zero)
                DestroyIcon(hIcon);
        }
    }

    private static void StoreCache(string key, CachedIconPixels? value)
    {
        if (PixelCache.Count >= MaxCacheEntries)
            PixelCache.Clear();
        PixelCache[key] = value;
    }

    private static CachedIconPixels? RenderIconToPremultipliedBgra(IntPtr hIcon, int size)
    {
        byte[]? colorBytes = DrawIconLayerToBytes(hIcon, size, DI_NORMAL, fillWhite: false);
        if (colorBytes is null) return null;

        bool hasAnyAlpha = false;
        bool hasAnyColor = false;
        for (int i = 0; i < colorBytes.Length; i += 4)
        {
            if (colorBytes[i + 3] != 0) { hasAnyAlpha = true; break; }
            if (colorBytes[i] != 0 || colorBytes[i + 1] != 0 || colorBytes[i + 2] != 0)
                hasAnyColor = true;
        }

        if (!hasAnyAlpha)
        {
            if (!hasAnyColor)
                return null;

            // Legacy 24-bit icon with 1-bit AND mask: reconstruct alpha channel cleanly
            byte[]? maskBytes = DrawIconLayerToBytes(hIcon, size, DI_MASK, fillWhite: true);
            if (maskBytes is not null)
            {
                for (int i = 0; i < colorBytes.Length; i += 4)
                {
                    bool opaque = maskBytes[i] < 128;
                    colorBytes[i + 3] = opaque ? (byte)255 : (byte)0;
                    if (!opaque)
                    {
                        colorBytes[i] = 0;
                        colorBytes[i + 1] = 0;
                        colorBytes[i + 2] = 0;
                    }
                }
            }
            else
            {
                for (int i = 0; i < colorBytes.Length; i += 4)
                    colorBytes[i + 3] = 255;
            }
        }

        return new CachedIconPixels(colorBytes, size, size);
    }

    private static byte[]? DrawIconLayerToBytes(IntPtr hIcon, int size, uint flags, bool fillWhite)
    {
        IntPtr hdc = CreateCompatibleDC(IntPtr.Zero);
        if (hdc == IntPtr.Zero) return null;

        IntPtr hBitmap = IntPtr.Zero;
        IntPtr hOld = IntPtr.Zero;
        try
        {
            var bmi = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = size,
                    biHeight = -size, // top-down DIB
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = BI_RGB
                }
            };

            hBitmap = CreateDIBSection(hdc, ref bmi, 0, out IntPtr bitsPtr, IntPtr.Zero, 0);
            if (hBitmap == IntPtr.Zero || bitsPtr == IntPtr.Zero)
                return null;

            int byteLen = size * size * 4;
            byte[] initBuf = new byte[byteLen];
            if (fillWhite)
                Array.Fill(initBuf, (byte)255);
            Marshal.Copy(initBuf, 0, bitsPtr, byteLen);

            hOld = SelectObject(hdc, hBitmap);
            if (!DrawIconEx(hdc, 0, 0, hIcon, size, size, 0, IntPtr.Zero, flags))
                return null;

            byte[] result = new byte[byteLen];
            Marshal.Copy(bitsPtr, result, 0, byteLen);
            return result;
        }
        finally
        {
            if (hOld != IntPtr.Zero) SelectObject(hdc, hOld);
            if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
            DeleteDC(hdc);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEINFO
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string szTypeName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint PrivateExtractIconsW(
        string szFileName, int nIconIndex, int cxIcon, int cyIcon,
        [Out] IntPtr[] phicon, [Out] uint[] piconid, uint nIcons, uint flags);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfoW(string pszPath, uint dwFileAttributes, ref SHFILEINFO psfi, uint cbFileInfo, uint uFlags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DrawIconEx(
        IntPtr hdc, int xLeft, int yTop, IntPtr hIcon, int cxWidth, int cyHeight,
        uint istepIfAniCur, IntPtr hbrFlickerFreeDraw, uint diFlags);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool DeleteObject(IntPtr ho);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateDIBSection(
        IntPtr hdc, ref BITMAPINFO pbmi, uint usage, out IntPtr ppvBits, IntPtr hSection, uint offset);
}
