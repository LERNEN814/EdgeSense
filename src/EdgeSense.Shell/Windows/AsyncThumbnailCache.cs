using System.IO;
using System.Windows.Media.Imaging;
using EdgeSense.Core.Collections;

namespace EdgeSense.Shell.Windows;

/// <summary>
/// Bounded LRU off-UI thumbnail decoder (<c>DecodePixelWidth = 96</c>, frozen <see cref="BitmapImage"/>)
/// keeping Smart Shelf and Clipboard list reloads instantaneous without blocking the UI thread.
/// </summary>
internal sealed class AsyncThumbnailCache
{
    private readonly BoundedLruCache<string, BitmapImage> _cache;

    public AsyncThumbnailCache(int capacity = 64)
    {
        _cache = new BoundedLruCache<string, BitmapImage>(capacity, StringComparer.OrdinalIgnoreCase);
    }

    public bool TryGet(string? fullPath, out BitmapImage? bitmap)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            bitmap = null;
            return false;
        }

        return _cache.TryGet(fullPath, out bitmap);
    }

    public Task<BitmapImage?> LoadAsync(string fullPath, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return Task.FromResult<BitmapImage?>(null);
        }

        if (_cache.TryGet(fullPath, out var cached))
        {
            return Task.FromResult<BitmapImage?>(cached);
        }

        return Task.Run(() =>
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

                if (!ct.IsCancellationRequested)
                {
                    _cache.Set(fullPath, bmp);
                }

                return bmp;
            }
            catch
            {
                return null;
            }
        }, ct);
    }

    public void Clear() => _cache.Clear();
}
