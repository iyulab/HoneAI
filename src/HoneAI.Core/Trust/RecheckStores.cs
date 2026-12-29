using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace HoneAI.Trust;

/// <summary>In-memory <see cref="IRecheckStore"/> — for tests, examples and a single process.</summary>
public sealed class InMemoryRecheckStore : IRecheckStore
{
    // Kept with the order they came in: two tiers' judgements of one decision share its time, and which came first decides between them.
    private readonly ConcurrentDictionary<(string DecisionId, string TierId, string? CheckedBy), (long Order, RecheckRecord Record)> _records = new();
    private long _order;

    /// <inheritdoc />
    public ValueTask<bool> AppendAsync(RecheckRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        return ValueTask.FromResult(_records.TryAdd((record.DecisionId, record.TierId, record.CheckedBy), (Interlocked.Increment(ref _order), record)));
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<RecheckRecord> ReadAsync(
        string tierId, string sliceKey, DateTimeOffset from, DateTimeOffset to,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        foreach (var (_, record) in _records.Values
                     .Where(r => r.Record.TierId == tierId && r.Record.SliceKey == sliceKey && r.Record.DecidedAt >= from && r.Record.DecidedAt < to)
                     .OrderBy(r => r.Record.DecidedAt).ThenBy(r => r.Order))
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return record;
        }
        await Task.CompletedTask.ConfigureAwait(false);
    }
}

/// <summary>
/// File-backed <see cref="IRecheckStore"/>: one JSON line per recheck, append-only. A record for a
/// decision, tier and checker already in the file is not written again.
/// </summary>
/// <remarks>
/// One writer per file within one process is assumed (appends are serialized by an async lock;
/// processes do not coordinate). The keys already written are read once, on the first append.
/// </remarks>
public sealed class JsonlRecheckStore : IRecheckStore
{
    private readonly JsonlKeyedLog<RecheckRecord, (string, string, string?)> _log;

    /// <param name="path">JSONL file (created on first write, with parent directories).</param>
    public JsonlRecheckStore(string path) => _log = new JsonlKeyedLog<RecheckRecord, (string, string, string?)>(path, r => (r.DecisionId, r.TierId, r.CheckedBy));

    /// <inheritdoc />
    public ValueTask<bool> AppendAsync(RecheckRecord record, CancellationToken cancellationToken = default)
        => _log.AppendAsync(record, cancellationToken);

    /// <inheritdoc />
    public async IAsyncEnumerable<RecheckRecord> ReadAsync(
        string tierId, string sliceKey, DateTimeOffset from, DateTimeOffset to,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var record in _log.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            if (record.TierId == tierId && record.SliceKey == sliceKey && record.DecidedAt >= from && record.DecidedAt < to)
                yield return record;
        }
    }
}

/// <summary>In-memory <see cref="ISentUpRecheckStore"/> — for tests, examples and a single process.</summary>
public sealed class InMemorySentUpRecheckStore : ISentUpRecheckStore
{
    private readonly ConcurrentDictionary<(string DecisionId, string TierId), SentUpRecheck> _records = new();

    /// <inheritdoc />
    public ValueTask<bool> AppendAsync(SentUpRecheck record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        return ValueTask.FromResult(_records.TryAdd((record.DecisionId, record.TierId), record));
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<SentUpRecheck> ReadAsync(
        string tierId, string sliceKey, DateTimeOffset from, DateTimeOffset to,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        foreach (var record in _records.Values
                     .Where(r => r.TierId == tierId && r.SliceKey == sliceKey && r.DecidedAt >= from && r.DecidedAt < to)
                     .OrderBy(r => r.DecidedAt))
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return record;
        }
        await Task.CompletedTask.ConfigureAwait(false);
    }
}

/// <summary>
/// File-backed <see cref="ISentUpRecheckStore"/>: one JSON line per judgment, append-only, once per decision and
/// tier. A file of its own — not the one a <see cref="JsonlRecheckStore"/> writes.
/// </summary>
/// <remarks>
/// One writer per file within one process is assumed (appends are serialized by an async lock;
/// processes do not coordinate). The keys already written are read once, on the first append.
/// </remarks>
public sealed class JsonlSentUpRecheckStore : ISentUpRecheckStore
{
    private readonly JsonlKeyedLog<SentUpRecheck, (string, string)> _log;

    /// <param name="path">JSONL file (created on first write, with parent directories).</param>
    public JsonlSentUpRecheckStore(string path) => _log = new JsonlKeyedLog<SentUpRecheck, (string, string)>(path, r => (r.DecisionId, r.TierId));

    /// <inheritdoc />
    public ValueTask<bool> AppendAsync(SentUpRecheck record, CancellationToken cancellationToken = default)
        => _log.AppendAsync(record, cancellationToken);

    /// <inheritdoc />
    public async IAsyncEnumerable<SentUpRecheck> ReadAsync(
        string tierId, string sliceKey, DateTimeOffset from, DateTimeOffset to,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var record in _log.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            if (record.TierId == tierId && record.SliceKey == sliceKey && record.DecidedAt >= from && record.DecidedAt < to)
                yield return record;
        }
    }
}

/// <summary>In-memory <see cref="IPlantStore"/> — for tests, examples and a single process.</summary>
public sealed class InMemoryPlantStore : IPlantStore
{
    private readonly ConcurrentDictionary<(string PlantId, string TierId, string? JudgedBy), PlantRecord> _records = new();

    /// <inheritdoc />
    public ValueTask<bool> AppendAsync(PlantRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        return ValueTask.FromResult(_records.TryAdd((record.PlantId, record.TierId, record.JudgedBy), record));
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<PlantRecord> ReadAsync(
        string tierId, DateTimeOffset from, DateTimeOffset to,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        foreach (var record in _records.Values
                     .Where(r => r.TierId == tierId && r.JudgedAt >= from && r.JudgedAt < to)
                     .OrderBy(r => r.JudgedAt))
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return record;
        }
        await Task.CompletedTask.ConfigureAwait(false);
    }
}

/// <summary>File-backed <see cref="IPlantStore"/>: one JSON line per judged plant, append-only, once per plant, tier and judge.</summary>
public sealed class JsonlPlantStore : IPlantStore
{
    private readonly JsonlKeyedLog<PlantRecord, (string, string, string?)> _log;

    /// <param name="path">JSONL file (created on first write, with parent directories).</param>
    public JsonlPlantStore(string path) => _log = new JsonlKeyedLog<PlantRecord, (string, string, string?)>(path, r => (r.PlantId, r.TierId, r.JudgedBy));

    /// <inheritdoc />
    public ValueTask<bool> AppendAsync(PlantRecord record, CancellationToken cancellationToken = default)
        => _log.AppendAsync(record, cancellationToken);

    /// <inheritdoc />
    public async IAsyncEnumerable<PlantRecord> ReadAsync(
        string tierId, DateTimeOffset from, DateTimeOffset to,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var record in _log.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            if (record.TierId == tierId && record.JudgedAt >= from && record.JudgedAt < to)
                yield return record;
        }
    }
}

/// <summary>
/// An append-only JSONL file of records, each written once per key. One writer per file within one
/// process (appends are serialized by an async lock; processes do not coordinate); the keys already
/// written are read once, on the first append.
/// </summary>
internal sealed class JsonlKeyedLog<T, TKey> where T : class
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string _path;
    private readonly Func<T, TKey> _keyOf;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private HashSet<TKey>? _keys;

    public JsonlKeyedLog(string path, Func<T, TKey> keyOf)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = path;
        _keyOf = keyOf;
    }

    public async ValueTask<bool> AppendAsync(T record, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_keys is null)
            {
                _keys = [];
                await foreach (var existing in ReadAllAsync(cancellationToken).ConfigureAwait(false))
                    _keys.Add(_keyOf(existing));
            }
            if (!_keys.Add(_keyOf(record)))
                return false;

            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            await File.AppendAllTextAsync(_path, JsonSerializer.Serialize(record, JsonOptions) + Environment.NewLine,
                Encoding.UTF8, cancellationToken).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async IAsyncEnumerable<T> ReadAllAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (!File.Exists(_path))
            yield break;
        await foreach (var line in File.ReadLinesAsync(_path, cancellationToken).ConfigureAwait(false))
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;
            if (JsonSerializer.Deserialize<T>(line, JsonOptions) is { } record)
                yield return record;
        }
    }
}
