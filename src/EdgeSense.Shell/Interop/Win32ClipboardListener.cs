using System.Collections.Specialized;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using EdgeSense.Core.Clipboard;

namespace EdgeSense.Shell.Interop;

/// <summary>
/// Zero-polling Win32 clipboard monitor (<c>AddClipboardFormatListener</c>) that enforces Windows
/// privacy exclusion flags and supports loop-free programmatic clipboard writes.
/// </summary>
public sealed class Win32ClipboardListener : IDisposable
{
    private const string ExcludeMonitorFormatName = "ExcludeClipboardContentFromMonitorProcessing";
    private const string CanIncludeHistoryFormatName = "CanIncludeInClipboardHistory";
    private const string ClipboardHistoryFormatName = "ClipboardHistory";

    private readonly Dispatcher _dispatcher;
    private readonly ClipboardCoordinator? _coordinator;
    private readonly uint _excludeMonitorFormatId;

    private HwndSource? _hwndSource;
    private bool _isListening;
    private bool _isSelfWriting;
    private uint? _suppressedSequenceNumber;
    private bool _disposed;

    public Win32ClipboardListener(Dispatcher dispatcher, ClipboardCoordinator? coordinator = null)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        _dispatcher = dispatcher;
        _coordinator = coordinator;
        _excludeMonitorFormatId = NativeMethods.RegisterClipboardFormatW(ExcludeMonitorFormatName);
    }

    public event EventHandler<ClipboardPayload>? ClipboardCaptured;

    public bool IsListening => _isListening;

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_dispatcher.CheckAccess())
        {
            StartOnDispatcher();
        }
        else
        {
            _dispatcher.Invoke(StartOnDispatcher);
        }
    }

    public Task WriteTextAsync(string text, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        return WriteClipboardCoreAsync(
            suppressCapture: false,
            suppressionHash: null,
            () => () => Clipboard.SetText(text, TextDataFormat.UnicodeText),
            ct);
    }

    public Task WriteTextWithSuppressionAsync(string text, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        return WriteClipboardCoreAsync(
            suppressCapture: true,
            suppressionHash: ComputeTextHash(text),
            () => () => Clipboard.SetText(text, TextDataFormat.UnicodeText),
            ct);
    }

    public Task WriteImageAsync(byte[] pngBytes, CancellationToken ct = default)
    {
        ValidatePngBytes(pngBytes);
        return WriteImageCoreAsync(pngBytes, suppressCapture: false, ct);
    }

    public Task WriteImageWithSuppressionAsync(byte[] pngBytes, CancellationToken ct = default)
    {
        ValidatePngBytes(pngBytes);
        return WriteImageCoreAsync(pngBytes, suppressCapture: true, ct);
    }

    public Task WriteFileDropListWithSuppressionAsync(
        IReadOnlyList<string> filePaths,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(filePaths);
        ObjectDisposedException.ThrowIf(_disposed, this);

        var validFiles = filePaths
            .Where(static p => !string.IsNullOrWhiteSpace(p))
            .ToArray();
        if (validFiles.Length == 0)
        {
            throw new ArgumentException("File drop list cannot be empty.", nameof(filePaths));
        }

        return WriteClipboardCoreAsync(
            suppressCapture: true,
            suppressionHash: ComputeFileListHash(validFiles),
            () =>
            {
                var dropList = new StringCollection();
                foreach (var path in validFiles)
                {
                    dropList.Add(path);
                }

                return () => Clipboard.SetFileDropList(dropList);
            },
            ct);
    }

    private static void ValidatePngBytes(byte[] pngBytes)
    {
        ArgumentNullException.ThrowIfNull(pngBytes);
        if (pngBytes.Length == 0)
        {
            throw new ArgumentException("PNG image payload cannot be empty.", nameof(pngBytes));
        }
    }

    private Task WriteImageCoreAsync(byte[] pngBytes, bool suppressCapture, CancellationToken ct) =>
        WriteClipboardCoreAsync(
            suppressCapture,
            suppressCapture ? ComputeImageHash(pngBytes) : null,
            () =>
            {
                var bitmap = DecodePng(pngBytes);
                return () => Clipboard.SetImage(bitmap);
            },
            ct);

    private async Task WriteClipboardCoreAsync(
        bool suppressCapture,
        string? suppressionHash,
        Func<Action> prepareWriteOnDispatcher,
        CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (suppressCapture && suppressionHash is not null)
        {
            _coordinator?.BeginSelfWriteSuppression(suppressionHash);
        }

        await _dispatcher.InvokeAsync(async () =>
        {
            var writeAction = prepareWriteOnDispatcher();
            if (suppressCapture)
            {
                _isSelfWriting = true;
            }
            else
            {
                _suppressedSequenceNumber = null;
            }

            try
            {
                await ExecuteWithClipboardRetryAsync(() =>
                {
                    writeAction();
                    if (suppressCapture)
                    {
                        _suppressedSequenceNumber = NativeMethods.GetClipboardSequenceNumber();
                    }
                }, ct);
            }
            finally
            {
                if (suppressCapture)
                {
                    _isSelfWriting = false;
                }
            }
        }).Task.Unwrap();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_dispatcher.CheckAccess())
        {
            StopOnDispatcher();
        }
        else if (!_dispatcher.HasShutdownStarted && !_dispatcher.HasShutdownFinished)
        {
            try
            {
                _dispatcher.Invoke(StopOnDispatcher);
            }
            catch
            {
                // Dispatcher may already be shutting down.
            }
        }
    }

    private void StartOnDispatcher()
    {
        if (_isListening)
        {
            return;
        }

        var parameters = new HwndSourceParameters("EdgeSenseClipboardListener")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0,
            ParentWindow = NativeMethods.HWND_MESSAGE
        };

        _hwndSource = new HwndSource(parameters);
        _hwndSource.AddHook(WndProc);

        if (NativeMethods.AddClipboardFormatListener(_hwndSource.Handle))
        {
            _isListening = true;
        }
        else
        {
            _hwndSource.RemoveHook(WndProc);
            _hwndSource.Dispose();
            _hwndSource = null;
        }
    }

    private void StopOnDispatcher()
    {
        if (_hwndSource is not null)
        {
            if (_isListening && _hwndSource.Handle != IntPtr.Zero)
            {
                _ = NativeMethods.RemoveClipboardFormatListener(_hwndSource.Handle);
            }

            _hwndSource.RemoveHook(WndProc);
            _hwndSource.Dispose();
            _hwndSource = null;
        }

        _isListening = false;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_CLIPBOARDUPDATE)
        {
            _ = ProcessClipboardUpdateAsync();
        }

        return IntPtr.Zero;
    }

    private async Task ProcessClipboardUpdateAsync()
    {
        try
        {
            if (_disposed || _isSelfWriting)
            {
                return;
            }

            var seq = NativeMethods.GetClipboardSequenceNumber();
            if (_suppressedSequenceNumber is uint suppressed && suppressed == seq)
            {
                return;
            }

            // Fast Win32 privacy flag pre-check before touching DataObject content.
            if (_excludeMonitorFormatId != 0 && NativeMethods.IsClipboardFormatAvailable(_excludeMonitorFormatId))
            {
                return;
            }

            ClipboardPayload? payload = null;
            for (int attempt = 0; attempt < 4; attempt++)
            {
                if (_disposed)
                {
                    return;
                }

                try
                {
                    payload = TryReadClipboardPayload();
                    break;
                }
                catch (COMException)
                {
                    if (attempt == 3)
                    {
                        return;
                    }

                    await Task.Delay(25);
                }
                catch (ExternalException)
                {
                    if (attempt == 3)
                    {
                        return;
                    }

                    await Task.Delay(25);
                }
            }

            if (payload is null ||
                payload.Privacy.ExcludeFromMonitoring ||
                !payload.Privacy.CanIncludeInHistory)
            {
                return;
            }

            ClipboardCaptured?.Invoke(this, payload);
        }
        catch
        {
            // Keep clipboard listener resilient; never leak unobserved task exceptions.
        }
    }

    private static ClipboardPayload? TryReadClipboardPayload()
    {
        var dataObject = Clipboard.GetDataObject();
        if (dataObject is null)
        {
            return null;
        }

        var privacy = ReadPrivacyFlags(dataObject);
        if (privacy.ExcludeFromMonitoring || !privacy.CanIncludeInHistory)
        {
            return null;
        }

        if (dataObject.GetDataPresent(DataFormats.FileDrop, autoConvert: true))
        {
            if (dataObject.GetData(DataFormats.FileDrop, autoConvert: true) is string[] files && files.Length > 0)
            {
                var validFiles = files.Where(static f => !string.IsNullOrWhiteSpace(f)).ToArray();
                if (validFiles.Length > 0)
                {
                    return new ClipboardPayload(
                        ClipboardKind.FileList,
                        Text: null,
                        PngBytes: null,
                        FilePaths: validFiles,
                        Privacy: privacy);
                }
            }
        }

        if (dataObject.GetDataPresent(DataFormats.UnicodeText, autoConvert: true))
        {
            if (dataObject.GetData(DataFormats.UnicodeText, autoConvert: true) is string text &&
                !string.IsNullOrEmpty(text))
            {
                return new ClipboardPayload(
                    ClipboardKind.Text,
                    Text: text,
                    PngBytes: null,
                    FilePaths: null,
                    Privacy: privacy);
            }
        }

        if (dataObject.GetDataPresent(DataFormats.Bitmap, autoConvert: true))
        {
            var bitmap = dataObject.GetData(DataFormats.Bitmap, autoConvert: true) as BitmapSource
                ?? Clipboard.GetImage();
            if (bitmap is not null)
            {
                var pngBytes = EncodePng(bitmap);
                if (pngBytes.Length > 0)
                {
                    return new ClipboardPayload(
                        ClipboardKind.Image,
                        Text: null,
                        PngBytes: pngBytes,
                        FilePaths: null,
                        Privacy: privacy);
                }
            }
        }

        return null;
    }

    private static ClipboardPrivacyFlags ReadPrivacyFlags(IDataObject dataObject)
    {
        bool exclude = dataObject.GetDataPresent(ExcludeMonitorFormatName, autoConvert: false);
        if (exclude)
        {
            return new ClipboardPrivacyFlags(ExcludeFromMonitoring: true, CanIncludeInHistory: false);
        }

        bool canIncludeInHistory = true;
        if (TryReadClipboardDwordFlag(dataObject, CanIncludeHistoryFormatName, out int historyFlag) && historyFlag == 0)
        {
            canIncludeInHistory = false;
        }
        else if (TryReadClipboardDwordFlag(dataObject, ClipboardHistoryFormatName, out int legacyHistoryFlag) && legacyHistoryFlag == 0)
        {
            canIncludeInHistory = false;
        }

        return new ClipboardPrivacyFlags(
            ExcludeFromMonitoring: false,
            CanIncludeInHistory: canIncludeInHistory);
    }

    private static bool TryReadClipboardDwordFlag(IDataObject dataObject, string formatName, out int value)
    {
        value = 1;
        if (!dataObject.GetDataPresent(formatName, autoConvert: false))
        {
            return false;
        }

        object? raw;
        try
        {
            raw = dataObject.GetData(formatName, autoConvert: false);
        }
        catch
        {
            return false;
        }

        switch (raw)
        {
            case int intVal:
                value = intVal;
                return true;
            case uint uintVal:
                value = unchecked((int)uintVal);
                return true;
            case byte[] bytes when bytes.Length >= 4:
                value = BitConverter.ToInt32(bytes, 0);
                return true;
            case MemoryStream ms:
                var arr = ms.ToArray();
                if (arr.Length >= 4)
                {
                    value = BitConverter.ToInt32(arr, 0);
                    return true;
                }
                if (arr.Length == 1)
                {
                    value = arr[0];
                    return true;
                }
                return false;
            default:
                return false;
        }
    }

    private static async Task ExecuteWithClipboardRetryAsync(Action action, CancellationToken ct)
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                action();
                return;
            }
            catch (COMException) when (attempt < 4)
            {
                await Task.Delay(25, ct);
            }
            catch (ExternalException) when (attempt < 4)
            {
                await Task.Delay(25, ct);
            }
        }
    }

    private static byte[] EncodePng(BitmapSource source)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    private static BitmapImage DecodePng(byte[] pngBytes)
    {
        using var stream = new MemoryStream(pngBytes);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = stream;
        image.EndInit();
        image.Freeze();
        return image;
    }

    private static string ComputeTextHash(string text)
    {
        var bytes = Encoding.UTF8.GetBytes("text:" + text);
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    private static string ComputeImageHash(byte[] pngBytes)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hasher.AppendData("image:"u8);
        hasher.AppendData(pngBytes);
        return Convert.ToHexString(hasher.GetHashAndReset());
    }

    private static string ComputeFileListHash(IReadOnlyList<string> files)
    {
        var joined = string.Join('\0', files);
        var bytes = Encoding.UTF8.GetBytes("files:" + joined);
        return Convert.ToHexString(SHA256.HashData(bytes));
    }
}
