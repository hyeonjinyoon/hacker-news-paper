using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics.Tensors;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HnPaper.Web.Models;

namespace HnPaper.Web.Services;

public sealed class SemanticIndex(PaperOptions options, EditionStore store, ILogger<SemanticIndex> logger, string? model = null, int threads = 0, bool enabled = true)
    : BackgroundService
{
    public const string DefaultModel = "Qwen3-Embedding-0.6B";

    private static readonly TimeSpan SyncInterval = TimeSpan.FromMinutes(10);
    private const int SyncBatch = 32;
    private const int MaxCachedQueries = 256;

    private static readonly byte[] FileMagic = "HNVE"u8.ToArray();
    private const int FileVersion = 1;

    private sealed record Chunk(UInt128 Key, string Text);

    public sealed record Match(StoryView Story, float Score);

    private sealed record Entry(string Title, string? Description, string? EnglishPath, DateTime EnglishStamp, Chunk[] Chunks);

    private readonly Lazy<TextEmbedder?> _embedder = new(() => enabled ? LoadEmbedder(options, logger, model ?? DefaultModel, threads) : Disabled(logger));
    private readonly ConcurrentDictionary<UInt128, Half[]> _vectors = new();
    private readonly Dictionary<string, HashSet<UInt128>> _saved = [];
    private readonly ConcurrentDictionary<(string Date, long Id), Entry> _chunks = new();
    private volatile IReadOnlyDictionary<long, string[]> _english = new Dictionary<long, string[]>();
    private readonly ConcurrentDictionary<string, float[]> _queries = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _wake = new(0, 1);
    private volatile bool _loaded;

    public string Model { get; } = string.IsNullOrWhiteSpace(model) ? DefaultModel : model;

    public TextEmbedder? Embedder => _embedder.Value;

    private static TextEmbedder? Disabled(ILogger logger)
    {
        logger.LogInformation("의미 검색을 꺼 두어(Paper:SemanticSearch) 키워드로만 검색합니다.");
        return null;
    }

    private static TextEmbedder? LoadEmbedder(PaperOptions options, ILogger logger, string model, int threads)
    {
        var dir = options.ModelDirectory(string.IsNullOrWhiteSpace(model) ? DefaultModel : model);
        try
        {
            var embedder = TextEmbedder.Load(dir, threads);
            if (embedder is null)
                logger.LogInformation("의미 검색 모델이 없어 키워드로만 검색합니다: {Directory}", dir);
            else
                logger.LogInformation("의미 검색 모델을 읽었습니다: {Directory} ({Source})", dir, embedder.Config.Source);
            return embedder;
        }
        catch (Exception e)
        {
            logger.LogError(e, "의미 검색 모델을 읽지 못해 키워드로만 검색합니다: {Directory}", dir);
            return null;
        }
    }

    public bool Ready => _loaded && Embedder is not null;

    public IReadOnlyList<Match> Similar(string query, IEnumerable<StoryView> stories, bool relevance = false, int max = int.MaxValue)
    {
        if (!_loaded || Embedder is not { } embedder)
            return [];
        var threshold = embedder.Config.MinScoreFor(query, relevance);
        return Score(query, stories).Where(m => m.Score >= threshold).OrderByDescending(m => m.Score).Take(max).ToList();
    }

    public IReadOnlyList<Match> Score(string query, IEnumerable<StoryView> stories)
    {
        if (!_loaded || Embedder is not { } embedder)
            return [];

        var queryVector = QueryVector(embedder, query);
        var buffer = new float[embedder.Dimensions];
        var matches = new List<Match>();
        var missing = false;
        foreach (var story in stories)
        {
            var bestScore = float.NegativeInfinity;
            foreach (var chunk in ChunksOf(embedder, story))
            {
                if (!_vectors.TryGetValue(chunk.Key, out var vector))
                {
                    missing = true;
                    continue;
                }
                TensorPrimitives.ConvertToSingle(vector, buffer);
                bestScore = Math.Max(bestScore, TensorPrimitives.Dot(queryVector, buffer));
            }
            if (bestScore > float.NegativeInfinity)
                matches.Add(new Match(story, bestScore));
        }
        if (missing)
            Wake();
        return matches;
    }

    private float[] QueryVector(TextEmbedder embedder, string query)
    {
        if (_queries.TryGetValue(query, out var cached))
            return cached;
        var vector = embedder.EmbedQuery(query);
        if (_queries.Count >= MaxCachedQueries)
            _queries.Clear();
        _queries[query] = vector;
        return vector;
    }

    private Chunk[] ChunksOf(TextEmbedder embedder, StoryView story)
    {
        var raw = story.Raw;
        var key = (story.Date, raw.Id);
        if (_chunks.TryGetValue(key, out var entry) && entry.Title == raw.Title && entry.Description == raw.Description)
            return entry.Chunks;

        var path = EnglishPath(_english, story.Date, raw.Id);
        var (body, stamp) = ReadEnglish(path);
        var chunks = Split(raw.Title, body, raw.Description, embedder.CountTokens, embedder.Config.MaxTokens - embedder.Config.SpecialTokens)
            .Select(text => new Chunk(Key(embedder, text), text))
            .ToArray();
        _chunks[key] = new Entry(raw.Title, raw.Description, path, stamp, chunks);
        return chunks;
    }

    private string? EnglishPath(IReadOnlyDictionary<long, string[]> index, string date, long id) =>
        EnglishBodies.Resolve(index, date, id) is { } found ? options.EnglishBodyPath(found, id) : null;

    private static (string? Body, DateTime Stamp) ReadEnglish(string? path)
    {
        if (path is null)
            return (null, default);
        try
        {
            var stamp = File.GetLastWriteTimeUtc(path);
            return (PaperJson.Read<TranslatedItem>(path)?.Body, stamp);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return (null, default);
        }
    }

    private void RefreshEnglish()
    {
        var index = EnglishBodies.Index(options);
        _english = index;
        foreach (var (key, entry) in _chunks)
        {
            var path = EnglishPath(index, key.Date, key.Id);
            if (path != entry.EnglishPath || path is not null && File.GetLastWriteTimeUtc(path) != entry.EnglishStamp)
                _chunks.TryRemove(key, out _);
        }
    }

    private static IReadOnlyList<string> Split(string title, string? body, string? description, Func<string, int> countTokens, int maxTokens)
    {
        title = Nfc(title).Trim();
        if (body is null)
        {
            var summary = Nfc(description ?? "").Trim();
            return [summary.Length == 0 ? title : title + "\n" + summary];
        }

        var chunks = new List<string>();
        foreach (var (heading, blocks) in MarkdownRenderer.Sections(Nfc(body)))
        {
            var header = heading is null ? title : title + "\n" + heading;
            foreach (var piece in Pieces(blocks, countTokens, maxTokens - countTokens(header) - 1))
                chunks.Add(header + "\n" + piece);
        }
        return chunks.Count > 0 ? chunks : [title];
    }

    private static IEnumerable<string> Pieces(IReadOnlyList<string> blocks, Func<string, int> countTokens, int maxTokens)
    {
        var builder = new StringBuilder();
        var tokens = 0;
        foreach (var block in blocks)
        {
            var blockTokens = countTokens(block);
            if (builder.Length > 0 && tokens + 1 + blockTokens > maxTokens)
            {
                yield return builder.ToString();
                builder.Clear();
                tokens = 0;
            }
            if (builder.Length > 0)
            {
                builder.Append('\n');
                tokens++;
            }
            builder.Append(block);
            tokens += blockTokens;
        }
        if (builder.Length > 0)
            yield return builder.ToString();
    }

    private static UInt128 Key(TextEmbedder embedder, string text)
    {
        var config = embedder.Config;
        var bytes = Encoding.UTF8.GetBytes($"{config.Revision}\n{config.DocumentPrefix}\n{config.MaxTokens}\n{text}");
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(bytes, hash);
        return BinaryPrimitives.ReadUInt128LittleEndian(hash);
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

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        if (Embedder is null)
            return;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Run(() => SyncAsync(stoppingToken), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                logger.LogError(e, "의미 검색 벡터를 만들지 못했습니다.");
            }

            try
            {
                await _wake.WaitAsync(SyncInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private void Wake()
    {
        try
        {
            if (_wake.CurrentCount == 0)
                _wake.Release();
        }
        catch (SemaphoreFullException)
        {
        }
    }

    public async Task<int> SyncAsync(CancellationToken cancellationToken)
    {
        if (Embedder is not { } embedder)
            return 0;

        await _gate.WaitAsync(cancellationToken);
        try
        {
            RefreshEnglish();
            if (!_loaded)
            {
                LoadVectors(embedder);
                _loaded = true;
            }

            var editions = new List<(string Date, List<Chunk> Chunks, List<Chunk> Missing)>();
            foreach (var date in Lang.All
                         .SelectMany(l => store.List(l).Select(e => e.Date))
                         .Distinct()
                         .OrderByDescending(d => d, StringComparer.Ordinal))
            {
                var chunks = Lang.All
                    .Select(l => store.Load(l, date))
                    .OfType<EditionView>()
                    .SelectMany(e => e.All)
                    .DistinctBy(s => s.Raw.Id)
                    .SelectMany(s => ChunksOf(embedder, s))
                    .DistinctBy(c => c.Key)
                    .ToList();
                editions.Add((date, chunks, chunks.Where(c => !_vectors.ContainsKey(c.Key)).ToList()));
            }

            var total = editions.SelectMany(e => e.Missing).Select(c => c.Key).Distinct().Count();
            if (total > 0)
                logger.LogInformation("의미 검색 벡터를 만듭니다: 조각 {Total}개", total);

            var made = 0;
            var watch = Stopwatch.StartNew();
            var lastLog = TimeSpan.Zero;
            foreach (var (date, chunks, missing) in editions)
            {
                foreach (var batch in missing.Where(c => !_vectors.ContainsKey(c.Key)).Chunk(SyncBatch))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var vectors = embedder.EmbedDocuments(batch.Select(c => c.Text).ToList());
                    for (var i = 0; i < batch.Length; i++)
                        _vectors[batch[i].Key] = ToHalf(vectors[i]);
                    made += batch.Length;
                    if (watch.Elapsed - lastLog > TimeSpan.FromMinutes(1))
                    {
                        lastLog = watch.Elapsed;
                        logger.LogInformation("의미 검색 벡터: {Made}/{Total}개 ({Minutes:0}분)", made, total, watch.Elapsed.TotalMinutes);
                    }
                }

                var keys = chunks.Select(c => c.Key).ToHashSet();
                if (!_saved.TryGetValue(date, out var saved) || !saved.SetEquals(keys))
                {
                    Save(embedder, date, chunks);
                    _saved[date] = keys;
                }
            }

            if (made > 0)
                logger.LogInformation("의미 검색 벡터를 만들었습니다: 조각 {Made}개, {Seconds:0.0}초", made, watch.Elapsed.TotalSeconds);
            return made;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static Half[] ToHalf(float[] vector)
    {
        var half = new Half[vector.Length];
        TensorPrimitives.ConvertToHalf(vector, half);
        return half;
    }

    private void Save(TextEmbedder embedder, string date, IReadOnlyList<Chunk> chunks)
    {
        var dir = options.VectorDirectory(Model);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, date + ".bin");
        var temp = $"{path}.{Environment.ProcessId}.tmp";
        var present = chunks.Where(c => _vectors.ContainsKey(c.Key)).ToList();
        using (var stream = File.Create(temp))
        using (var writer = new BinaryWriter(stream))
        {
            writer.Write(FileMagic);
            writer.Write(FileVersion);
            writer.Write(embedder.Dimensions);
            writer.Write(present.Count);
            foreach (var chunk in present)
            {
                writer.Write((ulong)chunk.Key);
                writer.Write((ulong)(chunk.Key >> 64));
                writer.Write(MemoryMarshal.AsBytes(_vectors[chunk.Key].AsSpan()));
            }
        }
        File.Move(temp, path, overwrite: true);
    }

    private void LoadVectors(TextEmbedder embedder)
    {
        var dir = options.VectorDirectory(Model);
        if (Directory.Exists(dir))
        {
            foreach (var path in Directory.EnumerateFiles(dir, "*.bin"))
            {
                try
                {
                    using var stream = File.OpenRead(path);
                    using var reader = new BinaryReader(stream);
                    if (!reader.ReadBytes(FileMagic.Length).AsSpan().SequenceEqual(FileMagic)
                        || reader.ReadInt32() != FileVersion
                        || reader.ReadInt32() != embedder.Dimensions)
                    {
                        logger.LogWarning("형식이 다른 벡터 파일이라 다시 만듭니다: {Path}", path);
                        continue;
                    }
                    var count = reader.ReadInt32();
                    var keys = new HashSet<UInt128>(count);
                    for (var i = 0; i < count; i++)
                    {
                        var low = reader.ReadUInt64();
                        var high = reader.ReadUInt64();
                        var key = new UInt128(high, low);
                        var vector = new Half[embedder.Dimensions];
                        stream.ReadExactly(MemoryMarshal.AsBytes(vector.AsSpan()));
                        _vectors.TryAdd(key, vector);
                        keys.Add(key);
                    }
                    _saved[Path.GetFileNameWithoutExtension(path)] = keys;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    logger.LogWarning(e, "벡터 파일을 읽지 못해 다시 만듭니다: {Path}", path);
                }
            }
        }
        logger.LogInformation("저장해 둔 의미 검색 벡터를 불러왔습니다: 조각 {Count}개", _vectors.Count);
    }

    public override void Dispose()
    {
        base.Dispose();
        if (_embedder.IsValueCreated)
            _embedder.Value?.Dispose();
        _gate.Dispose();
        _wake.Dispose();
    }
}
