using System.IO;
using System.Windows.Media.Imaging;
using EdgeSense.Core.Collections;

namespace EdgeSense.Shell.Windows;

/// <summary>
/// Bounded LRU off-UI thumbnail decoder (<c>DecodePixelWidth = 96</c>, frozen <see cref="BitmapImage"/>)
/// with bounded decode concurrency so Smart Shelf and Clipboard reloads stay instantaneous without
/// blocking the UI thread or saturating the ThreadPool.
/// </summary>
internal sealed class AsyncThumbnailCache
{
    private readonly BoundedAsyncLoader<string, BitmapImage> _loader;

    public AsyncThumbnailCache(int capacity = 64, int maxConcurrency = 4)
    {
        _loader = new BoundedAsyncLoader<string, BitmapImage>(capacity, maxConcurrency, StringComparer.OrdinalIgnoreCase);
    }

    public bool TryGet(string? fullPath, out BitmapImage? bitmap)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            bitmap = null;
            return false;
        }

        return _loader.TryGet(fullPath, out bitmap);
    }

    public Task<BitmapImage?> LoadAsync(string fullPath, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return Task.FromResult<BitmapImage?>(null);
        }

        return _loader.LoadAsync(fullPath, DecodeThumbnail, ct);
    }

    public void Clear() => _loader.Clear();

    private static BitmapImage? DecodeThumbnail(string fullPath, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || !File.Exists(fullPath))
        {
            return null;
        }

        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = 96;
            bmp.UriSource = new Uri(fullPath, UriKind.Absolute);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }
}
