using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using EdgeSense.Core.Paths;
using EdgeSense.Core.Vault;
using UglyToad.PdfPig;

namespace EdgeSense.Core.Semantic;

public delegate Task<string?> SilentImageOcrDelegate(byte[] imageBytes, CancellationToken ct);

public sealed record VaultExtractedText(string NormalizedText, string SourceHash);

/// <summary>
/// Pure-.NET offline text extractor for Smart Shelf items (<c>.txt</c>/<c>.md</c>/code,
/// <c>.docx</c> OpenXML with XXE and Zip-Bomb guards, <c>.pdf</c> via PdfPig, and optional
/// silent image OCR).
/// </summary>
public sealed class VaultTextExtractor
{
    public const int MaxExtractedChars = 4000;
    public const int MaxTextReadBytes = 16 * 1024;
    public const int MaxDocxXmlBytes = 10 * 1024 * 1024;
    public const int MaxPdfPages = 10;
    public const int MaxImageReadBytes = 32 * 1024 * 1024;

    private static readonly HashSet<string> PlainTextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".markdown", ".csv", ".tsv", ".json", ".xml", ".yaml", ".yml",
        ".log", ".ini", ".conf", ".cs", ".py", ".js", ".ts", ".tsx", ".jsx",
        ".html", ".css", ".sql", ".ps1", ".sh"
    };

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".bmp", ".webp", ".gif", ".tif", ".tiff"
    };

    private static readonly Regex HorizontalWhitespaceRegex = new(@"[ \t]+", RegexOptions.Compiled);

    private readonly EdgeSensePaths _paths;
    private readonly SilentImageOcrDelegate? _silentImageOcr;

    public VaultTextExtractor(EdgeSensePaths paths, SilentImageOcrDelegate? silentImageOcr = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _paths = paths;
        _silentImageOcr = silentImageOcr;
    }

    public async Task<VaultExtractedText> ExtractAsync(
        VaultItem item,
        string modelId = EmbeddingModelManager.ModelId,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        ct.ThrowIfCancellationRequested();

        var parts = new List<string>(4);
        AddPartIfNotBlank(parts, item.Title);

        switch (item.Kind)
        {
            case VaultItemKind.Text:
                AddPartIfNotBlank(parts, item.TextContent);
                break;

            case VaultItemKind.Url:
                AddPartIfNotBlank(parts, item.Url);
                break;

            case VaultItemKind.Image:
            {
                if (_silentImageOcr is not null && !string.IsNullOrWhiteSpace(item.StoredRelativePath))
                {
                    var imagePath = _paths.ResolveDataRelativePath(item.StoredRelativePath);
                    var ocrText = await TryRunImageOcrAsync(imagePath, ct).ConfigureAwait(false);
                    AddPartIfNotBlank(parts, ocrText);
                }

                break;
            }

            case VaultItemKind.FileRef:
                await ExtractFileRefPartsAsync(item, parts, ct).ConfigureAwait(false);
                break;
        }

        AddPartIfNotBlank(parts, item.Tags);

        var normalized = NormalizeAndCap(parts);
        var sourceHash = ComputeSourceHash(modelId, normalized);
        return new VaultExtractedText(normalized, sourceHash);
    }

    private async Task ExtractFileRefPartsAsync(VaultItem item, List<string> parts, CancellationToken ct)
    {
        string? filePath = null;
        if (item.IsLockedCopy && !string.IsNullOrWhiteSpace(item.StoredRelativePath))
        {
            filePath = _paths.ResolveDataRelativePath(item.StoredRelativePath);
        }
        else if (!string.IsNullOrWhiteSpace(item.ExternalSourcePath))
        {
            filePath = item.ExternalSourcePath;
        }

        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        var fileName = Path.GetFileName(filePath);
        if (!string.IsNullOrWhiteSpace(fileName) &&
            !string.Equals(fileName, item.Title?.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            AddPartIfNotBlank(parts, fileName);
        }

        if (!File.Exists(filePath))
        {
            return;
        }

        var ext = Path.GetExtension(filePath);
        if (PlainTextExtensions.Contains(ext))
        {
            var text = await ReadBoundedUtf8TextAsync(filePath, ct).ConfigureAwait(false);
            AddPartIfNotBlank(parts, text);
            return;
        }

        if (string.Equals(ext, ".docx", StringComparison.OrdinalIgnoreCase))
        {
            var docxText = ExtractDocxText(filePath, ct);
            AddPartIfNotBlank(parts, docxText);
            return;
        }

        if (string.Equals(ext, ".pdf", StringComparison.OrdinalIgnoreCase))
        {
            var pdfText = TryExtractPdfText(filePath, ct);
            AddPartIfNotBlank(parts, pdfText);
            return;
        }

        if (ImageExtensions.Contains(ext) && _silentImageOcr is not null)
        {
            var ocrText = await TryRunImageOcrAsync(filePath, ct).ConfigureAwait(false);
            AddPartIfNotBlank(parts, ocrText);
        }
    }

    private async Task<string?> TryRunImageOcrAsync(string imagePath, CancellationToken ct)
    {
        if (_silentImageOcr is null || !File.Exists(imagePath))
        {
            return null;
        }

        var info = new FileInfo(imagePath);
        if (info.Length <= 0 || info.Length > MaxImageReadBytes)
        {
            return null;
        }

        try
        {
            var bytes = await File.ReadAllBytesAsync(imagePath, ct).ConfigureAwait(false);
            return await _silentImageOcr(bytes, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<string> ReadBoundedUtf8TextAsync(string filePath, CancellationToken ct)
    {
        await using var fs = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite,
            bufferSize: 4096,
            useAsync: true);

        var buffer = new byte[MaxTextReadBytes];
        var totalRead = 0;
        while (totalRead < buffer.Length)
        {
            var read = await fs.ReadAsync(buffer.AsMemory(totalRead, buffer.Length - totalRead), ct).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            totalRead += read;
        }

        if (totalRead == 0)
        {
            return string.Empty;
        }

        var mayBeTruncated = totalRead == MaxTextReadBytes && fs.ReadByte() != -1;
        return DecodeUtf8Safely(buffer.AsSpan(0, totalRead), mayBeTruncated);
    }

    private static string DecodeUtf8Safely(ReadOnlySpan<byte> bytes, bool mayBeTruncated)
    {
        // Strip UTF-8 BOM if present.
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            bytes = bytes[3..];
        }

        if (mayBeTruncated && bytes.Length > 0)
        {
            // Back off an incomplete trailing multi-byte UTF-8 sequence so we never emit U+FFFD at the boundary.
            var end = bytes.Length;
            var continuationCount = 0;
            while (end > 0 && continuationCount < 3 && (bytes[end - 1] & 0b1100_0000) == 0b1000_0000)
            {
                end--;
                continuationCount++;
            }

            if (end > 0)
            {
                var lead = bytes[end - 1];
                var expectedLen = lead switch
                {
                    < 0x80 => 1,
                    >= 0xC2 and <= 0xDF => 2,
                    >= 0xE0 and <= 0xEF => 3,
                    >= 0xF0 and <= 0xF4 => 4,
                    _ => 1
                };

                var actualLen = bytes.Length - (end - 1);
                if (actualLen < expectedLen)
                {
                    bytes = bytes[..(end - 1)];
                }
            }
        }

        return Encoding.UTF8.GetString(bytes);
    }

    private static string ExtractDocxText(string filePath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var archive = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false);

        var entry = archive.Entries.FirstOrDefault(static e =>
            string.Equals(e.FullName.Replace('\\', '/'), "word/document.xml", StringComparison.OrdinalIgnoreCase));
        if (entry is null)
        {
            return string.Empty;
        }

        if (entry.Length > MaxDocxXmlBytes)
        {
            throw new InvalidDataException(
                $"DOCX XML entry size {entry.Length} exceeds maximum allowed {MaxDocxXmlBytes} bytes.");
        }

        using var entryStream = entry.Open();
        using var boundedStream = new BoundedReadStream(entryStream, MaxDocxXmlBytes);
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaxDocxXmlBytes
        };

        using var xmlReader = XmlReader.Create(boundedStream, settings);
        var doc = XDocument.Load(xmlReader);

        var sb = new StringBuilder();
        foreach (var paragraph in doc.Descendants().Where(static e => e.Name.LocalName == "p"))
        {
            ct.ThrowIfCancellationRequested();

            var paraBuilder = new StringBuilder();
            foreach (var textNode in paragraph.Descendants().Where(e =>
                e.Name.LocalName == "t" &&
                ReferenceEquals(e.Ancestors().FirstOrDefault(static a => a.Name.LocalName == "p"), paragraph)))
            {
                paraBuilder.Append(textNode.Value);
            }

            if (paraBuilder.Length == 0)
            {
                continue;
            }

            if (sb.Length > 0)
            {
                sb.Append('\n');
            }

            sb.Append(paraBuilder);
            if (sb.Length >= MaxExtractedChars)
            {
                break;
            }
        }

        return sb.ToString();
    }

    private static string? TryExtractPdfText(string filePath, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            using var document = PdfDocument.Open(filePath);
            var pageCount = Math.Min(document.NumberOfPages, MaxPdfPages);
            var sb = new StringBuilder();

            for (var pageNumber = 1; pageNumber <= pageCount; pageNumber++)
            {
                ct.ThrowIfCancellationRequested();
                var page = document.GetPage(pageNumber);
                var pageText = page.Text;
                if (string.IsNullOrWhiteSpace(pageText))
                {
                    continue;
                }

                if (sb.Length > 0)
                {
                    sb.Append('\n');
                }

                sb.Append(pageText);
                if (sb.Length >= MaxExtractedChars)
                {
                    break;
                }
            }

            return sb.ToString();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static void AddPartIfNotBlank(List<string> parts, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            parts.Add(value);
        }
    }

    private static string NormalizeAndCap(IReadOnlyList<string> parts)
    {
        if (parts.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        foreach (var part in parts)
        {
            var normalizedPart = part.Replace("\r\n", "\n", StringComparison.Ordinal)
                .Replace('\r', '\n');
            var lines = normalizedPart.Split('\n');
            foreach (var rawLine in lines)
            {
                var line = HorizontalWhitespaceRegex.Replace(rawLine, " ").Trim();
                if (line.Length == 0)
                {
                    continue;
                }

                if (sb.Length > 0)
                {
                    sb.Append('\n');
                }

                var remaining = MaxExtractedChars - sb.Length;
                if (remaining <= 0)
                {
                    break;
                }

                if (line.Length <= remaining)
                {
                    sb.Append(line);
                }
                else
                {
                    var sliceLen = remaining;
                    if (sliceLen > 0 && char.IsHighSurrogate(line[sliceLen - 1]))
                    {
                        sliceLen--;
                    }

                    if (sliceLen > 0)
                    {
                        sb.Append(line.AsSpan(0, sliceLen));
                    }

                    break;
                }
            }

            if (sb.Length >= MaxExtractedChars)
            {
                break;
            }
        }

        return sb.ToString();
    }

    private static string ComputeSourceHash(string modelId, string normalizedText)
    {
        var payload = Encoding.UTF8.GetBytes($"{modelId}:{normalizedText}");
        return Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
    }

    private sealed class BoundedReadStream : Stream
    {
        private readonly Stream _inner;
        private readonly long _maxBytes;
        private long _totalRead;

        public BoundedReadStream(Stream inner, long maxBytes)
        {
            _inner = inner;
            _maxBytes = maxBytes;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => _totalRead;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (count == 0)
            {
                return 0;
            }

            if (_totalRead >= _maxBytes)
            {
                if (_inner.ReadByte() != -1)
                {
                    throw new InvalidDataException($"Decompressed stream exceeded limit of {_maxBytes} bytes.");
                }

                return 0;
            }

            var allowed = (int)Math.Min(count, _maxBytes - _totalRead);
            var read = _inner.Read(buffer, offset, allowed);
            _totalRead += read;
            return read;
        }

        public override int Read(Span<byte> buffer)
        {
            if (buffer.IsEmpty)
            {
                return 0;
            }

            if (_totalRead >= _maxBytes)
            {
                if (_inner.ReadByte() != -1)
                {
                    throw new InvalidDataException($"Decompressed stream exceeded limit of {_maxBytes} bytes.");
                }

                return 0;
            }

            var allowed = (int)Math.Min(buffer.Length, _maxBytes - _totalRead);
            var read = _inner.Read(buffer[..allowed]);
            _totalRead += read;
            return read;
        }

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
