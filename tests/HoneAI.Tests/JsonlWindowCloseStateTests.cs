using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using HoneAI.Trust;
using Xunit;

namespace HoneAI.Tests;

/// <summary>What <see cref="JsonlWindowCloseState"/> keeps, and what it reads back after a crash.</summary>
public sealed class JsonlWindowCloseStateTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "honeai-state-" + Guid.NewGuid().ToString("N"));
    private string PathOf => Path.Combine(_dir, "state.jsonl");

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    private static readonly DateTimeOffset At = new(2026, 11, 2, 9, 30, 0, TimeSpan.FromHours(9));

    private static WindowCloseState Full()
    {
        var shadow = new SliceStanding(TrustState.Shadow, At.AddDays(-14), "v1");
        var active = new SliceStanding(TrustState.Active, At.AddDays(-7), "v2", PassingWindows: 1);
        return new WindowCloseState
        {
            Standings = new Dictionary<string, SliceStanding> { [WindowCloseState.Key("ml", "s")] = active, [WindowCloseState.Key("ml", "t")] = shadow },
            QualifiedTeachers = new Dictionary<string, bool> { ["llm"] = true, ["old"] = false },
            Calls = new Dictionary<string, ReleaseCall> { [WindowCloseState.Key("ml", "t")] = new(shadow, TrustState.Active, Declined: true) },
            Demotions = new Dictionary<string, PendingDemotion> { [WindowCloseState.Key("ml", "s")] = new(active, RolledBack: false) },
            ClosedAt = At,
            DeclaredLooks = 2,
            LooksTaken = 1,
        };
    }

    // Records holding dictionaries compare by reference: two states are the same when they write the same document.
    private static string Written(WindowCloseState state) => JsonSerializer.Serialize(state);

    [Fact]
    public async Task NothingKept_IsTheEmptyState()
        => Assert.Same(WindowCloseState.Empty, await new JsonlWindowCloseState(PathOf).LoadAsync());

    [Fact]
    public async Task AStateIsReadBackWhole_ByAnotherInstance()
    {
        await new JsonlWindowCloseState(PathOf).SaveAsync(Full());

        var loaded = await new JsonlWindowCloseState(PathOf).LoadAsync();

        Assert.Equal(Written(Full()), Written(loaded));
        // A standing read back is equal to the one kept — what an approval compares against.
        Assert.Equal(Full().Standings[WindowCloseState.Key("ml", "s")], loaded.Standings[WindowCloseState.Key("ml", "s")]);
    }

    [Fact]
    public async Task TheLastSaveIsTheState_AndALineACrashCutShortLeavesTheOneBefore()
    {
        var store = new JsonlWindowCloseState(PathOf);
        await store.SaveAsync(WindowCloseState.Empty with { LooksTaken = 1 });
        await store.SaveAsync(Full());
        Assert.Equal(Written(Full()), Written(await store.LoadAsync()));

        var torn = JsonSerializer.Serialize(WindowCloseState.Empty with { LooksTaken = 9 });
        await File.AppendAllTextAsync(PathOf, torn[..(torn.Length / 2)]);

        Assert.Equal(Written(Full()), Written(await new JsonlWindowCloseState(PathOf).LoadAsync()));
    }
}
