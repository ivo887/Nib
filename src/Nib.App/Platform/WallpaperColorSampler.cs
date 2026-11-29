using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Nib.Core.Model;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace Nib.App.Platform;

/// <summary>
/// Samples the active Windows desktop wallpaper (or solid desktop color fallback) into dominant chromatic hues
/// without allocating UI objects or blocking the UI thread. Native AOT safe.
/// </summary>
internal static class WallpaperColorSampler
{
    private const uint SPI_GETDESKWALLPAPER = 0x0073;
    private const int COLOR_DESKTOP = 1;
    private const int MaxPathChars = 260;

    private static readonly object CacheLock = new();
    private static string? s_cachedPath;
    private static DateTime s_cachedWriteUtc;
    private static long s_cachedLength;
    private static uint s_cachedFallbackPrimary, s_cachedFallbackSecondary;
    private static (uint Primary, uint Secondary) s_cachedColors;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern unsafe bool SystemParametersInfoW(uint uiAction, uint uiParam, char* pvParam, uint fWinIni);

    [DllImport("user32.dll")]
    private static extern uint GetSysColor(int nIndex);

    public static Task<(uint Primary, uint Secondary)?> SampleAsync(uint fallbackPrimary, uint fallbackSecondary) =>
        Task.Run<(uint Primary, uint Secondary)?>(async () =>
        {
            try
            {
                string? path = TryGetWallpaperPath();
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                {
                    string themesDir = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                        "Microsoft", "Windows", "Themes");
                    string transcoded = Path.Combine(themesDir, "TranscodedWallpaper");
                    if (File.Exists(transcoded))
                    {
                        path = transcoded;
                    }
                    else
                    {
                        path = null;
                        string cachedDir = Path.Combine(themesDir, "CachedFiles");
                        if (Directory.Exists(cachedDir))
                        {
                            FileInfo? best = null;
                            foreach (var f in Directory.EnumerateFiles(cachedDir, "CachedImage_*.*"))
                            {
                                var candidate = new FileInfo(f);
                                if (best is null || candidate.LastWriteTimeUtc > best.LastWriteTimeUtc)
                                    best = candidate;
                            }
                            path = best?.FullName;
                        }
                    }
                }

                if (path is null)
                {
                    uint colorRef = GetSysColor(COLOR_DESKTOP);
                    if ((colorRef & 0x00FFFFFFu) == 0) return null;
                    uint desktopArgb = 0xFF000000u
                        | ((colorRef & 0xFFu) << 16)
                        | (colorRef & 0xFF00u)
                        | ((colorRef >> 16) & 0xFFu);
                    return (desktopArgb, fallbackSecondary);
                }

                var fi = new FileInfo(path);
                DateTime writeUtc = fi.LastWriteTimeUtc;
                long length = fi.Length;
                if (length <= 0) return null;

                lock (CacheLock)
                {
                    if (string.Equals(s_cachedPath, path, StringComparison.OrdinalIgnoreCase)
                        && s_cachedWriteUtc == writeUtc
                        && s_cachedLength == length
                        && s_cachedFallbackPrimary == fallbackPrimary
                        && s_cachedFallbackSecondary == fallbackSecondary)
                    {
                        return s_cachedColors;
                    }
                }

                byte[] fileBytes = ReadSharedFileBytes(path, length);
                if (fileBytes.Length == 0) return null;

                using var ras = new InMemoryRandomAccessStream();
                using (var writer = new DataWriter(ras))
                {
                    writer.WriteBytes(fileBytes);
                    await writer.StoreAsync();
                    writer.DetachStream();
                }
                ras.Seek(0);

                var decoder = await BitmapDecoder.CreateAsync(ras);
                var transform = new BitmapTransform
                {
                    ScaledWidth = 32,
                    ScaledHeight = 32,
                    InterpolationMode = BitmapInterpolationMode.Linear,
                };
                var pixelData = await decoder.GetPixelDataAsync(
                    BitmapPixelFormat.Bgra8,
                    BitmapAlphaMode.Ignore,
                    transform,
                    ExifOrientationMode.IgnoreExifOrientation,
                    ColorManagementMode.ColorManageToSRgb);
                var bgra = pixelData.DetachPixelData();
                var colors = DynamicThemeMath.ExtractWallpaperColors(bgra, fallbackPrimary, fallbackSecondary);

                lock (CacheLock)
                {
                    s_cachedPath = path;
                    s_cachedWriteUtc = writeUtc;
                    s_cachedLength = length;
                    s_cachedFallbackPrimary = fallbackPrimary;
                    s_cachedFallbackSecondary = fallbackSecondary;
                    s_cachedColors = colors;
                }
                return colors;
            }
            catch (Exception)
            {
                return null;
            }
        });

    private static unsafe string? TryGetWallpaperPath()
    {
        char* buf = stackalloc char[MaxPathChars];
        buf[0] = '\0';
        if (!SystemParametersInfoW(SPI_GETDESKWALLPAPER, MaxPathChars, buf, 0))
            return null;
        int len = 0;
        while (len < MaxPathChars && buf[len] != '\0') len++;
        return len == 0 ? null : new string(buf, 0, len);
    }

    private static byte[] ReadSharedFileBytes(string path, long expectedLength)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        int cap = (int)Math.Clamp(expectedLength, 0, 32 * 1024 * 1024);
        using var ms = new MemoryStream(cap);
        fs.CopyTo(ms);
        return ms.ToArray();
    }
}
