using System.Collections.Generic;
using System.Linq;
using HoneAI.Learning;
using Xunit;

namespace HoneAI.Tests;

/// <summary>
/// Raising a slice's held-out share keeps every earlier assignment: keys outside the slice stay where they were, and the
/// slice's held-out keys become a superset — the evaluation set stays continuous when a slice is given a bigger share.
/// </summary>
public class LabelSplitTests
{
    private static readonly string[] Keys = [.. Enumerable.Range(0, 4000).Select(i => $"key-{i}")];

    private static HashSet<string> HeldOut(LabelSplit split, string slice)
        => [.. Keys.Where(k => split.Assign(k, slice).Share == LabelShare.Evaluation)];

    [Fact]
    public void ASliceShare_LeavesOtherSlicesAsTheyWere_AndAddsToItsOwn()
    {
        var before = new LabelSplit { EvaluationShare = 0.1 };
        var after = before with { BySlice = new Dictionary<string, double> { ["night"] = 0.3 } };

        Assert.Equal(HeldOut(before, "day"), HeldOut(after, "day"));
        var night = HeldOut(after, "night");
        Assert.Superset(HeldOut(before, "night"), night);
        Assert.InRange(night.Count, 0.25 * Keys.Length, 0.35 * Keys.Length);
    }

    [Fact]
    public void AShareDealtBySplitKey_IsMonotoneToo()
    {
        var before = new LabelSplit { EvaluationShare = 0.1 };
        var after = before with { BySlice = new Dictionary<string, double> { ["night"] = 0.3 } };

        foreach (var key in Keys)
            if (before.Assign("d-" + key, "night", splitKey: key).Share == LabelShare.Evaluation)
                Assert.Equal(LabelShare.Evaluation, after.Assign("d-" + key, "night", splitKey: key).Share);
    }
}
