using System.Collections.Specialized;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using EdgeSense.Core.Vault;

namespace EdgeSense.Shell.Interop;

/// <summary>
/// Bidirectional Win32 OLE drag-and-drop bridge for Smart Shelf ingestion and
/// dragging files, images, URLs, or text out to external Windows applications.
/// </summary>
public static class OleDragDropHelper
{
    private const string UniformResourceLocatorWFormat = "UniformResourceLocatorW";
    private const string UniformResourceLocatorFormat = "UniformResourceLocator";
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".gif"
    };

    public static bool CanAcceptDrop(IDataObject? dataObject)
    {
        if (dataObject is null)
        {
            return false;
        }

        return dataObject.GetDataPresent(DataFormats.FileDrop, autoConvert: true) ||
               dataObject.GetDataPresent(DataFormats.Bitmap, autoConvert: true) ||
               dataObject.GetDataPresent(UniformResourceLocatorWFormat, autoConvert: false) ||
               dataObject.GetDataPresent(UniformResourceLocatorFormat, autoConvert: false) ||
               dataObject.GetDataPresent(DataFormats.UnicodeText, autoConvert: true) ||
               dataObject.GetDataPresent(DataFormats.Text, autoConvert: true);
    }

    public static async Task<IReadOnlyList<VaultItem>> ExtractDroppedItemsAsync(
        IDataObject dataObject,
        VaultService vaultService,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(dataObject);
        ArgumentNullException.ThrowIfNull(vaultService);

        var created = new List<VaultItem>();

        if (dataObject.GetDataPresent(DataFormats.FileDrop, autoConvert: true) &&
            dataObject.GetData(DataFormats.FileDrop, autoConvert: true) is string[] files &&
            files.Length > 0)
        {
            foreach (var rawPath in files)
            {
                if (string.IsNullOrWhiteSpace(rawPath) || !File.Exists(rawPath))
                {
                    continue;
                }

                var item = await TryAddImageFileAsync(rawPath, vaultService, ct)
                    ?? await vaultService.AddFileReferenceAsync(rawPath, copyToVault: false, ct: ct);
                created.Add(item);
            }

            if (created.Count > 0)
            {
                return created;
            }
        }

        if (TryExtractUrl(dataObject, out var droppedUrl))
        {
            created.Add(await vaultService.AddUrlAsync(droppedUrl, ct: ct));
            return created;
        }

        if (dataObject.GetDataPresent(DataFormats.Bitmap, autoConvert: true) &&
            dataObject.GetData(DataFormats.Bitmap, autoConvert: true) is BitmapSource bitmap)
        {
            var pngBytes = EncodePng(bitmap);
            if (pngBytes.Length > 0)
            {
                var title = $"拖入图片 {DateTime.Now:HH:mm:ss}";
                created.Add(await vaultService.AddImageAsync(pngBytes, title, ct: ct));
                return created;
            }
        }

        if (TryExtractText(dataObject, out var text))
        {
            if (Uri.TryCreate(text.Trim(), UriKind.Absolute, out var uri) &&
                (uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
                 uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
            {
                created.Add(await vaultService.AddUrlAsync(text.Trim(), ct: ct));
            }
            else
            {
                created.Add(await vaultService.AddTextAsync(text, ct: ct));
            }
        }

        return created;
    }

    public static DragDropEffects BeginDragOut(DependencyObject source, DragOutDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(descriptor);

        var dataObject = new DataObject();
        bool hasPayload = false;

        if ((descriptor.Kind == VaultItemKind.FileRef || descriptor.Kind == VaultItemKind.Image) &&
            !string.IsNullOrWhiteSpace(descriptor.FilePath) &&
            File.Exists(descriptor.FilePath))
        {
            var fileDropList = new StringCollection { descriptor.FilePath };
            dataObject.SetFileDropList(fileDropList);
            hasPayload = true;

            if (descriptor.Kind == VaultItemKind.Image)
            {
                try
                {
                    var bitmap = new BitmapImage();
                    bitmap.BeginInit();
                    bitmap.CacheOption = BitmapCacheOption.OnLoad;
                    bitmap.UriSource = new Uri(descriptor.FilePath, UriKind.Absolute);
                    bitmap.EndInit();
                    bitmap.Freeze();
                    dataObject.SetImage(bitmap);
                }
                catch
                {
                    // FileDrop payload remains valid even if image decoding fails.
                }
            }
        }
        else if (!string.IsNullOrWhiteSpace(descriptor.TextOrUrl))
        {
            dataObject.SetData(DataFormats.UnicodeText, descriptor.TextOrUrl);
            dataObject.SetData(DataFormats.Text, descriptor.TextOrUrl);
            hasPayload = true;
        }

        if (!hasPayload)
        {
            return DragDropEffects.None;
        }

        return DragDrop.DoDragDrop(source, dataObject, DragDropEffects.Copy);
    }

    private static bool TryExtractUrl(IDataObject dataObject, out string url)
    {
        url = string.Empty;
        if (dataObject.GetDataPresent(UniformResourceLocatorWFormat, autoConvert: false) &&
            TryReadUrlData(dataObject.GetData(UniformResourceLocatorWFormat, autoConvert: false), unicode: true, out url))
        {
            return true;
        }

        if (dataObject.GetDataPresent(UniformResourceLocatorFormat, autoConvert: false) &&
            TryReadUrlData(dataObject.GetData(UniformResourceLocatorFormat, autoConvert: false), unicode: false, out url))
        {
            return true;
        }

        return false;
    }

    private static bool TryReadUrlData(object? raw, bool unicode, out string url)
    {
        url = string.Empty;
        string? candidate = raw switch
        {
            string s => s,
            MemoryStream ms => unicode
                ? System.Text.Encoding.Unicode.GetString(ms.ToArray())
                : System.Text.Encoding.ASCII.GetString(ms.ToArray()),
            byte[] bytes => unicode
                ? System.Text.Encoding.Unicode.GetString(bytes)
                : System.Text.Encoding.ASCII.GetString(bytes),
            _ => null
        };

        if (candidate is null)
        {
            return false;
        }

        int nullIdx = candidate.IndexOf('\0');
        if (nullIdx >= 0)
        {
            candidate = candidate[..nullIdx];
        }

        if (string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        candidate = candidate.Trim();
        if (Uri.TryCreate(candidate, UriKind.Absolute, out _))
        {
            url = candidate;
            return true;
        }

        return false;
    }

    private static bool TryExtractText(IDataObject dataObject, out string text)
    {
        text = string.Empty;
        if (dataObject.GetDataPresent(DataFormats.UnicodeText, autoConvert: true) &&
            dataObject.GetData(DataFormats.UnicodeText, autoConvert: true) is string unicodeText &&
            !string.IsNullOrWhiteSpace(unicodeText))
        {
            text = unicodeText;
            return true;
        }

        if (dataObject.GetDataPresent(DataFormats.Text, autoConvert: true) &&
            dataObject.GetData(DataFormats.Text, autoConvert: true) is string ansiText &&
            !string.IsNullOrWhiteSpace(ansiText))
        {
            text = ansiText;
            return true;
        }

        return false;
    }

    private static async Task<VaultItem?> TryAddImageFileAsync(
        string filePath,
        VaultService vaultService,
        CancellationToken ct)
    {
        var ext = Path.GetExtension(filePath);
        if (!ImageExtensions.Contains(ext))
        {
            return null;
        }

        byte[]? pngBytes = null;
        try
        {
            var rawBytes = await File.ReadAllBytesAsync(filePath, ct);
            if (rawBytes.Length == 0)
            {
                return null;
            }

            using var stream = new MemoryStream(rawBytes, writable: false);
            var decoder = BitmapDecoder.Create(
                stream,
                BitmapCreateOptions.PreservePixelFormat,
                BitmapCacheOption.OnLoad);

            if (decoder.Frames.Count == 0)
            {
                return null;
            }

            pngBytes = decoder is PngBitmapDecoder
                ? rawBytes
                : EncodePng(decoder.Frames[0]);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }

        if (pngBytes is null || pngBytes.Length == 0)
        {
            return null;
        }

        var title = Path.GetFileName(filePath);
        if (string.IsNullOrWhiteSpace(title))
        {
            title = $"拖入图片 {DateTime.Now:HH:mm:ss}";
        }

        return await vaultService.AddImageAsync(pngBytes, title, ct: ct);
    }

    private static byte[] EncodePng(BitmapSource source)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }
}
