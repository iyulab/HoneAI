using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace HoneAI.Trust;

/// <summary>Where the driver keeps what it carries between windows (<see cref="WindowCloseState"/>).</summary>
public interface IWindowCloseState
{
    /// <summary>The state kept at the last close; <see cref="WindowCloseState.Empty"/> before the first.</summary>
    ValueTask<WindowCloseState> LoadAsync(CancellationToken cancellationToken = default);

    /// <summary>Keeps <paramref name="state"/>, replacing what was kept.</summary>
    ValueTask SaveAsync(WindowCloseState state, CancellationToken cancellationToken = default);
}

/// <summary>A <see cref="IWindowCloseState"/> in memory — for a host that lives as long as its windows, and for tests.</summary>
public sealed class InMemoryWindowCloseState : IWindowCloseState
{
    private WindowCloseState _state = WindowCloseState.Empty;

    /// <inheritdoc />
    public ValueTask<WindowCloseState> LoadAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(Volatile.Read(ref _state));

    /// <inheritdoc />
    public ValueTask SaveAsync(WindowCloseState state, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        Volatile.Write(ref _state, state);
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// File-backed <see cref="IWindowCloseState"/>: every save appends the state as one JSON line, and the last line is the state. It
/// outlives the process, so a host that runs once per window — a schedule, a command — closes the next window from where the last one
/// left it, and an approval given in another process commits against the state the close kept. The file is also the history of the
/// standings, one line per close and per approval.
/// </summary>
/// <remarks>
/// A line a crash cut short is skipped, so the state is the one before it — the close that was being saved did not happen, and running
/// it again is the recovery. One close at a time per file, as for every <see cref="IWindowCloseState"/>; saves in one process are
/// serialized. A reference implementation: each load reads the file through.
/// </remarks>
public sealed class JsonlWindowCloseState : IWindowCloseState
{
    private readonly string _path;
    private readonly SemaphoreSlim _lock = new(1, 1);

    /// <param name="path">The JSONL file (created on the first save, with its parent directories).</param>
    public JsonlWindowCloseState(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = path;
    }

    /// <inheritdoc />
    public async ValueTask<WindowCloseState> LoadAsync(CancellationToken cancellationToken = default)
    {
        var state = WindowCloseState.Empty;
        await foreach (var kept in JsonlFile.ReadAsync<WindowCloseState>(_path, cancellationToken).ConfigureAwait(false))
            state = kept;
        return state;
    }

    /// <summary>
    /// Every state kept, oldest first: one per close, per look that was kept and per word of a person (<see cref="WindowCloseState.Decided"/> says which).
    /// Read it for how a standing came to be. A line a crash cut short is skipped.
    /// </summary>
    public IAsyncEnumerable<WindowCloseState> HistoryAsync(CancellationToken cancellationToken = default)
        => JsonlFile.ReadAsync<WindowCloseState>(_path, cancellationToken);

    /// <inheritdoc />
    public async ValueTask SaveAsync(WindowCloseState state, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await JsonlFile.AppendAsync(_path, state, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }
    }
}

/// <summary>
/// Closes a window against the stores: reads the recheck records (and the sampled judgments of sent-up decisions, when given a
/// store of them) of the closed window — further back for a slice whose window spans several closes — and of the stretch before it, and the plant records of the closed window, loads
/// the state, runs <see cref="WindowClose.Run"/> and keeps the state it returns. When to call it, and what to do with the snapshot, the
/// awaiting releases and the retrain decisions, is the consumer's — a schedule, an HTTP host, a person at a prompt.
/// </summary>
/// <remarks>
/// One close at a time per state: two calls at once read the same state and the later save wins. A release that waits for approval
/// (<see cref="ControllerStep.AwaitingApproval"/>) is committed once a person approved it, by <see cref="ApproveAsync(SliceOutcome, CancellationToken)"/>.
/// </remarks>
public sealed class WindowCloser
{
    private readonly IRecheckStore _rechecks;
    private readonly IPlantStore _plants;
    private readonly IWindowCloseState _state;
    private readonly ISentUpRecheckStore? _sentUp;

    /// <summary>Creates a closer over the stores, for slices whose sent-up decisions the tier above judges every one of.</summary>
    public WindowCloser(IRecheckStore rechecks, IPlantStore plants, IWindowCloseState state)
    {
        _rechecks = rechecks ?? throw new ArgumentNullException(nameof(rechecks));
        _plants = plants ?? throw new ArgumentNullException(nameof(plants));
        _state = state ?? throw new ArgumentNullException(nameof(state));
    }

    /// <summary>
    /// Creates a closer that also reads the sampled judgments of sent-up decisions — what a slice that declares
    /// <see cref="WindowSlice.SentUpSampled"/> is closed on. It reads them for every slice it closes, so that judgments
    /// recorded for a slice that does not declare a sample are refused (<see cref="WindowClose.Run"/>).
    /// </summary>
    public WindowCloser(IRecheckStore rechecks, IPlantStore plants, IWindowCloseState state, ISentUpRecheckStore sentUp)
        : this(rechecks, plants, state)
    {
        _sentUp = sentUp ?? throw new ArgumentNullException(nameof(sentUp));
    }

    /// <summary>
    /// Keeps the standing a release would become, after a person approved it (<see cref="WindowCloseState.Approve"/> — refused when the
    /// release is no longer waiting or the slice has moved on). Returns the state kept.
    /// </summary>
    public async ValueTask<WindowCloseState> ApproveAsync(SliceOutcome waiting, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(waiting);
        var approved = (await _state.LoadAsync(cancellationToken).ConfigureAwait(false)).Approve(waiting);
        await _state.SaveAsync(approved, cancellationToken).ConfigureAwait(false);
        return approved;
    }

    /// <summary>
    /// Approves the release of <paramref name="tierId"/> in <paramref name="sliceKey"/> that the last close left waiting, from the kept state alone — for a
    /// program that ran the close in another process. The state kept says who approved and when (<see cref="WindowCloseState.Decided"/>).
    /// </summary>
    /// <exception cref="InvalidOperationException">No release of that tier and slice waits (<see cref="WindowCloseState.Waiting"/>).</exception>
    public async ValueTask<WindowCloseState> ApproveAsync(
        string tierId, string sliceKey, string? by, DateTimeOffset? at, CancellationToken cancellationToken = default)
    {
        var state = await _state.LoadAsync(cancellationToken).ConfigureAwait(false);
        var approved = state.Approve(WaitingIn(state, tierId, sliceKey), by, at);
        await _state.SaveAsync(approved, cancellationToken).ConfigureAwait(false);
        return approved;
    }

    /// <summary>Declines the release the last close left waiting, on the same terms as <see cref="ApproveAsync(string, string, string?, DateTimeOffset?, CancellationToken)"/>.</summary>
    /// <exception cref="InvalidOperationException">No release of that tier and slice waits.</exception>
    public async ValueTask<WindowCloseState> RejectAsync(
        string tierId, string sliceKey, string? by, DateTimeOffset? at, CancellationToken cancellationToken = default)
    {
        var state = await _state.LoadAsync(cancellationToken).ConfigureAwait(false);
        var rejected = state.Reject(WaitingIn(state, tierId, sliceKey), by, at);
        await _state.SaveAsync(rejected, cancellationToken).ConfigureAwait(false);
        return rejected;
    }

    private static SliceOutcome WaitingIn(WindowCloseState state, string tierId, string sliceKey)
        => state.Waiting().FirstOrDefault(o => o.TierId == tierId && o.SliceKey == sliceKey)
            ?? throw new InvalidOperationException($"No release of tier '{tierId}' in slice '{sliceKey}' waits for a person.");

    /// <summary>Keeps that a person declined <paramref name="waiting"/> (<see cref="WindowCloseState.Reject"/>): the same release is not put forward again while the evidence keeps proposing it.</summary>
    public async ValueTask<WindowCloseState> RejectAsync(SliceOutcome waiting, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(waiting);
        var rejected = (await _state.LoadAsync(cancellationToken).ConfigureAwait(false)).Reject(waiting);
        await _state.SaveAsync(rejected, cancellationToken).ConfigureAwait(false);
        return rejected;
    }

    /// <summary>
    /// Looks at the running window — from the last close to <see cref="WindowTightenInput.Now"/> — and tightens where
    /// it shows it (<see cref="WindowClose.Tighten"/>), keeping the state. Send the returned snapshot, when there is one, to the sites, and keep
    /// it as the snapshot in force for the next look.
    /// </summary>
    public async ValueTask<WindowTightenResult> TightenAsync(WindowTightenInput input, PolicySnapshot inForce, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(inForce);
        if (_sentUp is null && input.Slices.FirstOrDefault(s => s.SentUpSampled) is { } unread)
            throw new InvalidOperationException(
                $"Tier '{unread.TierId}' in slice '{unread.SliceKey}' declares {nameof(WindowSlice.SentUpSampled)}, and this closer has no " +
                $"{nameof(ISentUpRecheckStore)} to read the sample from.");
        var state = await _state.LoadAsync(cancellationToken).ConfigureAwait(false);
        var from = state.ClosedAt
            ?? throw new InvalidOperationException("The state records no close; a window is looked at between two closes, after the first.");

        var rechecks = new List<RecheckRecord>();
        var sentUp = new List<SentUpRecheck>();
        foreach (var cell in input.Slices.Select(s => (s.TierId, s.SliceKey, Since: WindowClose.WindowStart(s, state, from, input.Looks))).Distinct())
        {
            await foreach (var record in _rechecks.ReadAsync(cell.TierId, cell.SliceKey, cell.Since, input.Now, cancellationToken).ConfigureAwait(false))
                rechecks.Add(record);
            if (_sentUp is null)
                continue;
            await foreach (var record in _sentUp.ReadAsync(cell.TierId, cell.SliceKey, cell.Since, input.Now, cancellationToken).ConfigureAwait(false))
                sentUp.Add(record);
        }
        var plants = new List<PlantRecord>();
        foreach (var teacher in input.Slices.Where(s => s.TeacherTierId is not null).Select(s => s.TeacherTierId!).Distinct(StringComparer.Ordinal))
        {
            await foreach (var record in _plants.ReadAsync(teacher, from, input.Now, cancellationToken).ConfigureAwait(false))
                plants.Add(record);
        }

        var result = WindowClose.Tighten(input, new WindowRecords(rechecks, [], plants) { SentUp = sentUp }, state, inForce);
        await _state.SaveAsync(result.State, cancellationToken).ConfigureAwait(false);
        return result;
    }

    /// <summary>Closes the window of <paramref name="input"/> and keeps the state.</summary>
    public async ValueTask<WindowCloseResult> CloseAsync(WindowCloseInput input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (input.Window <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(input), input.Window, "The window has a length.");
        if (_sentUp is null && input.Slices.FirstOrDefault(s => s.SentUpSampled) is { } unread)
            throw new InvalidOperationException(
                $"Tier '{unread.TierId}' in slice '{unread.SliceKey}' declares {nameof(WindowSlice.SentUpSampled)}, and this closer has no " +
                $"{nameof(ISentUpRecheckStore)} to read the sample from.");
        var from = input.Now - input.Window;
        var before = from - input.Window;
        var state = await _state.LoadAsync(cancellationToken).ConfigureAwait(false);

        var rechecks = new List<RecheckRecord>();
        var previous = new List<RecheckRecord>();
        var sentUp = new List<SentUpRecheck>();
        var previousSentUp = new List<SentUpRecheck>();
        foreach (var cell in input.Slices.Select(s => (s.TierId, s.SliceKey, Since: WindowClose.WindowStart(s, state, from, input.LooksBetweenCloses))).Distinct())
        {
            await foreach (var record in _rechecks.ReadAsync(cell.TierId, cell.SliceKey, cell.Since, input.Now, cancellationToken).ConfigureAwait(false))
                rechecks.Add(record);
            await foreach (var record in _rechecks.ReadAsync(cell.TierId, cell.SliceKey, before, from, cancellationToken).ConfigureAwait(false))
                previous.Add(record);
            if (_sentUp is null)
                continue;
            await foreach (var record in _sentUp.ReadAsync(cell.TierId, cell.SliceKey, cell.Since, input.Now, cancellationToken).ConfigureAwait(false))
                sentUp.Add(record);
            await foreach (var record in _sentUp.ReadAsync(cell.TierId, cell.SliceKey, before, from, cancellationToken).ConfigureAwait(false))
                previousSentUp.Add(record);
        }
        var plants = new List<PlantRecord>();
        foreach (var teacher in input.Slices.Where(s => s.TeacherTierId is not null).Select(s => s.TeacherTierId!).Distinct(StringComparer.Ordinal))
        {
            await foreach (var record in _plants.ReadAsync(teacher, from, input.Now, cancellationToken).ConfigureAwait(false))
                plants.Add(record);
        }

        var records = new WindowRecords(rechecks, previous, plants) { SentUp = sentUp, PreviousSentUp = previousSentUp };
        var result = WindowClose.Run(input, records, state);
        await _state.SaveAsync(result.State, cancellationToken).ConfigureAwait(false);
        return result;
    }
}
