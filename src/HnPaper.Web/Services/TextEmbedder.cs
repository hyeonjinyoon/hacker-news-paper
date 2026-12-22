using System.Text.RegularExpressions;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.Tokenizers;

namespace HnPaper.Web.Services;

public sealed class TextEmbedder : IDisposable
{
    public sealed record Settings(
        string Source,
        string Revision,
        int Dimensions,
        int MaxTokens,
        string QueryPrefix,
        string DocumentPrefix,
        float MinScore,
        string Tokenizer,
        string? PreTokenizer,
        int[] PrefixIds,
        int[] SuffixIds,
        int PadId,
        IReadOnlyDictionary<string, float>? MinScoreByLang = null,
        float? RelevanceScore = null,
        IReadOnlyDictionary<string, float>? RelevanceScoreByLang = null)
    {
        public int SpecialTokens => PrefixIds.Length + SuffixIds.Length;

        public float MinScoreFor(string query, bool relevance = false)
        {
            var lang = query.Any(c => c is >= '가' and <= '힣' or >= 'ㄱ' and <= 'ㆎ') ? "ko"
                : query.Any(c => c is >= 'ぁ' and <= 'ヺ' or >= '一' and <= '鿿') ? "zh"
                : "en";
            var (score, byLang) = relevance && RelevanceScore is { } r ? (r, RelevanceScoreByLang) : (MinScore, MinScoreByLang);
            return byLang is not null && byLang.TryGetValue(lang, out var found) ? found : score;
        }
    }

    private static readonly string[] InputNames = ["input_ids", "attention_mask"];
    private static readonly string[] OutputNames = ["embedding"];

    private const int BatchTokens = 4096;

    private readonly InferenceSession _session;
    private readonly Tokenizer _tokenizer;

    private TextEmbedder(Settings settings, Tokenizer tokenizer, InferenceSession session)
    {
        Config = settings;
        _tokenizer = tokenizer;
        _session = session;
    }

    public Settings Config { get; }
    public int Dimensions => Config.Dimensions;

    public static TextEmbedder? Load(string directory, int threads = 0)
    {
        var modelPath = Path.Combine(directory, "model.onnx");
        var settingsPath = Path.Combine(directory, "embedding.json");
        if (!File.Exists(modelPath) || !File.Exists(settingsPath))
            return null;

        var settings = PaperJson.Read<Settings>(settingsPath)
            ?? throw new InvalidDataException($"embedding.json을 읽지 못했습니다: {settingsPath}");
        var tokenizer = LoadTokenizer(directory, settings);

        using var options = new Microsoft.ML.OnnxRuntime.SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            IntraOpNumThreads = threads > 0 ? threads : Math.Max(1, Environment.ProcessorCount / 2),
        };
        var session = new InferenceSession(modelPath, options);
        return new TextEmbedder(settings, tokenizer, session);
    }

    private static Tokenizer LoadTokenizer(string directory, Settings settings)
    {
        switch (settings.Tokenizer)
        {
            case "unigram":
                using (var json = File.OpenRead(Path.Combine(directory, "tokenizer.json")))
                    return SentencePieceTokenizer.CreateFromTokenizerJson(json, addBeginningOfSentence: false, addEndOfSentence: false);
            case "bpe" when settings.PreTokenizer is { } pattern:
                return BpeTokenizer.Create(new BpeOptions(Path.Combine(directory, "vocab.json"), Path.Combine(directory, "merges.txt"))
                {
                    ByteLevel = true,
                    PreTokenizer = new RegexPreTokenizer(new Regex(pattern, RegexOptions.Compiled), null),
                });
            default:
                throw new InvalidDataException($"지원하지 않는 토크나이저입니다: {settings.Tokenizer}");
        }
    }

    public int[] Tokenize(string text)
    {
        var pieces = _tokenizer.EncodeToIds(Nfc(text));
        var (prefix, suffix) = (Config.PrefixIds, Config.SuffixIds);
        var count = Math.Min(pieces.Count, Config.MaxTokens - Config.SpecialTokens);
        var ids = new int[prefix.Length + count + suffix.Length];
        prefix.CopyTo(ids, 0);
        for (var i = 0; i < count; i++)
            ids[prefix.Length + i] = pieces[i];
        suffix.CopyTo(ids, prefix.Length + count);
        return ids;
    }

    public int CountTokens(string text) => _tokenizer.CountTokens(Nfc(text));

    public float[] EmbedQuery(string query) => EmbedTokens([Tokenize(Config.QueryPrefix + query)])[0];

    public float[][] EmbedDocuments(IReadOnlyList<string> texts)
    {
        var tokens = texts.Select(t => Tokenize(Config.DocumentPrefix + t)).ToArray();
        var result = new float[texts.Count][];
        var order = Enumerable.Range(0, texts.Count).OrderBy(i => tokens[i].Length).ToArray();

        var start = 0;
        while (start < order.Length)
        {
            var end = start + 1;
            while (end < order.Length && (end - start + 1) * tokens[order[end]].Length <= BatchTokens)
                end++;
            var batch = order[start..end];
            var vectors = EmbedTokens(batch.Select(i => tokens[i]).ToArray());
            for (var j = 0; j < batch.Length; j++)
                result[batch[j]] = vectors[j];
            start = end;
        }
        return result;
    }

    public float[][] EmbedTokens(IReadOnlyList<int[]> batch)
    {
        var length = batch.Max(t => t.Length);
        var ids = new long[batch.Count * length];
        var mask = new long[batch.Count * length];
        Array.Fill(ids, Config.PadId);
        for (var i = 0; i < batch.Count; i++)
        {
            for (var j = 0; j < batch[i].Length; j++)
            {
                ids[i * length + j] = batch[i][j];
                mask[i * length + j] = 1;
            }
        }

        long[] shape = [batch.Count, length];
        using var idsValue = OrtValue.CreateTensorValueFromMemory(ids, shape);
        using var maskValue = OrtValue.CreateTensorValueFromMemory(mask, shape);
        using var runOptions = new RunOptions();
        using var outputs = _session.Run(runOptions, InputNames, [idsValue, maskValue], OutputNames);

        var data = outputs[0].GetTensorDataAsSpan<float>();
        var vectors = new float[batch.Count][];
        for (var i = 0; i < batch.Count; i++)
            vectors[i] = data.Slice(i * Dimensions, Dimensions).ToArray();
        return vectors;
    }

    private static string Nfc(string text)
    {
        try
        {
            return text.Normalize();
        }
        catch (ArgumentException)
        {
            return text;
        }
    }

    public void Dispose() => _session.Dispose();
}
