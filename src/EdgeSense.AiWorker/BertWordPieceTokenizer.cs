using System.Globalization;
using System.Text;
using EdgeSense.Core.Semantic;

namespace EdgeSense.AiWorker;

/// <summary>
/// Encoded BERT WordPiece token tensors padded or truncated to a fixed sequence length.
/// </summary>
internal readonly record struct WordPieceEncoding(
    long[] InputIds,
    long[] AttentionMask,
    long[] TokenTypeIds);

/// <summary>
/// Pure C# BERT WordPiece tokenizer (<c>do_lower_case = true</c>) compatible with <c>BAAI/bge-small-zh-v1.5</c>.
/// </summary>
internal sealed class BertWordPieceTokenizer
{
    private const int MaxInputCharsPerWord = 200;

    private readonly IReadOnlyDictionary<string, int> _vocab;

    public int PadTokenId { get; }
    public int UnkTokenId { get; }
    public int ClsTokenId { get; }
    public int SepTokenId { get; }

    public BertWordPieceTokenizer(string vocabPath)
        : this(LoadVocab(vocabPath))
    {
    }

    internal BertWordPieceTokenizer(IReadOnlyDictionary<string, int> vocab)
    {
        ArgumentNullException.ThrowIfNull(vocab);
        _vocab = vocab;

        PadTokenId = vocab.TryGetValue("[PAD]", out var pad) ? pad : 0;
        UnkTokenId = vocab.TryGetValue("[UNK]", out var unk) ? unk : 100;
        ClsTokenId = vocab.TryGetValue("[CLS]", out var cls) ? cls : 101;
        SepTokenId = vocab.TryGetValue("[SEP]", out var sep) ? sep : 102;
    }

    public WordPieceEncoding Encode(
        string text,
        int sequenceLength = EmbeddingModelManager.DefaultStaticSequenceLength)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (sequenceLength < 3)
        {
            throw new ArgumentOutOfRangeException(nameof(sequenceLength), "Sequence length must be at least 3.");
        }

        var inputIds = new long[sequenceLength];
        var attentionMask = new long[sequenceLength];
        var tokenTypeIds = new long[sequenceLength];
        EncodeInto(text, inputIds, attentionMask, tokenTypeIds);
        return new WordPieceEncoding(inputIds, attentionMask, tokenTypeIds);
    }

    internal void EncodeInto(
        string text,
        Span<long> inputIds,
        Span<long> attentionMask,
        Span<long> tokenTypeIds)
    {
        ArgumentNullException.ThrowIfNull(text);
        int sequenceLength = inputIds.Length;
        if (sequenceLength < 3)
        {
            throw new ArgumentOutOfRangeException(nameof(inputIds), "Sequence length must be at least 3.");
        }

        if (attentionMask.Length != sequenceLength || tokenTypeIds.Length != sequenceLength)
        {
            throw new ArgumentException("All destination token spans must match sequence length.");
        }

        inputIds.Clear();
        attentionMask.Clear();
        tokenTypeIds.Clear();

        var tokenIds = TokenizeToIds(text);
        var maxContentTokens = sequenceLength - 2;
        var count = Math.Min(tokenIds.Count, maxContentTokens);

        inputIds[0] = ClsTokenId;
        attentionMask[0] = 1;

        for (var i = 0; i < count; i++)
        {
            inputIds[i + 1] = tokenIds[i];
            attentionMask[i + 1] = 1;
        }

        inputIds[count + 1] = SepTokenId;
        attentionMask[count + 1] = 1;

        if (PadTokenId != 0)
        {
            for (var i = count + 2; i < sequenceLength; i++)
            {
                inputIds[i] = PadTokenId;
            }
        }
    }

    internal List<int> TokenizeToIds(string text)
    {
        var outputIds = new List<int>();
        if (string.IsNullOrEmpty(text))
        {
            return outputIds;
        }

        var basicTokens = BasicTokenize(text);
        foreach (var token in basicTokens)
        {
            WordPieceTokenize(token, outputIds);
        }

        return outputIds;
    }

    private static List<string> BasicTokenize(string text)
    {
        // Clean control characters and isolate CJK characters with surrounding spaces.
        var cleaned = new StringBuilder(text.Length + 16);
        foreach (var rune in text.EnumerateRunes())
        {
            var cp = rune.Value;
            if (cp == 0 || cp == 0xFFFD || IsControlRune(rune))
            {
                continue;
            }

            if (IsWhitespaceRune(rune))
            {
                cleaned.Append(' ');
                continue;
            }

            if (IsChineseChar(cp))
            {
                cleaned.Append(' ');
                cleaned.Append(rune.ToString());
                cleaned.Append(' ');
            }
            else
            {
                cleaned.Append(rune.ToString());
            }
        }

        var whitespaceTokens = cleaned.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var result = new List<string>(whitespaceTokens.Length);

        foreach (var rawToken in whitespaceTokens)
        {
            var normalized = NormalizeLowerAndStripAccents(rawToken);
            SplitOnPunctuation(normalized, result);
        }

        return result;
    }

    private static string NormalizeLowerAndStripAccents(string token)
    {
        var lowered = token.ToLowerInvariant();
        var nfd = lowered.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(nfd.Length);
        var skipNonSpacing = false;

        foreach (var rune in nfd.EnumerateRunes())
        {
            var cat = Rune.GetUnicodeCategory(rune);
            if (cat == UnicodeCategory.NonSpacingMark)
            {
                if (!skipNonSpacing)
                {
                    continue;
                }
            }
            else
            {
                // Preserve non-Latin diacritics (e.g., Japanese Kana dakuten) while stripping Latin accents.
                skipNonSpacing = rune.Value >= 0x3000;
            }

            sb.Append(rune.ToString());
        }

        return sb.ToString();
    }

    private static void SplitOnPunctuation(string token, List<string> output)
    {
        var current = new StringBuilder();
        foreach (var rune in token.EnumerateRunes())
        {
            if (IsPunctuationRune(rune))
            {
                if (current.Length > 0)
                {
                    output.Add(current.ToString());
                    current.Clear();
                }

                output.Add(rune.ToString());
            }
            else
            {
                current.Append(rune.ToString());
            }
        }

        if (current.Length > 0)
        {
            output.Add(current.ToString());
        }
    }

    private void WordPieceTokenize(string token, List<int> outputIds)
    {
        if (token.Length > MaxInputCharsPerWord)
        {
            outputIds.Add(UnkTokenId);
            return;
        }

        var subIds = new List<int>();
        var start = 0;
        var isBad = false;

        while (start < token.Length)
        {
            var end = token.Length;
            var curMatch = -1;

            while (start < end)
            {
                var slice = token.Substring(start, end - start);
                var candidate = start == 0 ? slice : "##" + slice;
                if (_vocab.TryGetValue(candidate, out var id))
                {
                    curMatch = id;
                    break;
                }

                end--;
            }

            if (curMatch < 0)
            {
                isBad = true;
                break;
            }

            subIds.Add(curMatch);
            start = end;
        }

        if (isBad)
        {
            outputIds.Add(UnkTokenId);
        }
        else
        {
            outputIds.AddRange(subIds);
        }
    }

    private static Dictionary<string, int> LoadVocab(string vocabPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(vocabPath);
        if (!File.Exists(vocabPath))
        {
            throw new FileNotFoundException($"WordPiece vocabulary file not found at '{vocabPath}'.", vocabPath);
        }

        var lines = File.ReadAllLines(vocabPath, Encoding.UTF8);
        var vocab = new Dictionary<string, int>(lines.Length, StringComparer.Ordinal);
        for (var i = 0; i < lines.Length; i++)
        {
            vocab.TryAdd(lines[i], i);
        }

        return vocab;
    }

    private static bool IsWhitespaceRune(Rune rune) =>
        rune.Value is ' ' or '\t' or '\n' or '\r' ||
        Rune.GetUnicodeCategory(rune) == UnicodeCategory.SpaceSeparator;

    private static bool IsControlRune(Rune rune)
    {
        if (rune.Value is '\t' or '\n' or '\r')
        {
            return false;
        }

        var cat = Rune.GetUnicodeCategory(rune);
        return cat is UnicodeCategory.Control or UnicodeCategory.Format;
    }

    private static bool IsPunctuationRune(Rune rune)
    {
        var cp = rune.Value;
        if ((cp >= 33 && cp <= 47) ||
            (cp >= 58 && cp <= 64) ||
            (cp >= 91 && cp <= 96) ||
            (cp >= 123 && cp <= 126))
        {
            return true;
        }

        var cat = Rune.GetUnicodeCategory(rune);
        return cat is UnicodeCategory.ConnectorPunctuation
            or UnicodeCategory.DashPunctuation
            or UnicodeCategory.OpenPunctuation
            or UnicodeCategory.ClosePunctuation
            or UnicodeCategory.InitialQuotePunctuation
            or UnicodeCategory.FinalQuotePunctuation
            or UnicodeCategory.OtherPunctuation;
    }

    private static bool IsChineseChar(int cp) =>
        (cp >= 0x4E00 && cp <= 0x9FFF) ||
        (cp >= 0x3400 && cp <= 0x4DBF) ||
        (cp >= 0x20000 && cp <= 0x2A6DF) ||
        (cp >= 0x2A700 && cp <= 0x2B73F) ||
        (cp >= 0x2B740 && cp <= 0x2B81F) ||
        (cp >= 0x2B820 && cp <= 0x2CEAF) ||
        (cp >= 0xF900 && cp <= 0xFAFF) ||
        (cp >= 0x2F800 && cp <= 0x2FA1F);
}
