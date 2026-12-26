using System.Globalization;
using HoneAI;
using HoneAI.Trust;

// docs/confidence-threshold.md. args: the folder prepare.py wrote and `mloop predict` answered (rest-pred.csv, rest_f-pred.csv, truth.csv).
const int Weeks = 26, PerWeek = 1000, Tune = 4000;
// Not in the verdict fixed beforehand: the week the stream changes and the active rate, to see what the verdict rests on.
var Change = args.Length > 2 ? int.Parse(args[2]) : 14; var activeRate = args.Length > 3 ? double.Parse(args[3], CultureInfo.InvariantCulture) : 0.3;
var reps = args.Length > 1 ? int.Parse(args[1]) : 200;
double D(string s) => double.Parse(s, CultureInfo.InvariantCulture);
var truth = File.ReadLines(Path.Combine(args[0], "truth.csv")).Skip(1).Select(l => l.Split(',')).Select(f => (Featured: D(f[0]), Mag: D(f[1]))).ToArray();
(bool Featured, double Conf)[] Answers(string name) => [.. File.ReadLines(Path.Combine(args[0], name)).Skip(1).Select(l => l.Split(',')).Select(f => (f[7] == "featured", Math.Max(D(f[9]), 1 - D(f[9]))))];
var good = Answers("rest-pred.csv");
var broken = Answers("rest_f-pred.csv");
if (good.Length != truth.Length || broken.Length != truth.Length) throw new InvalidOperationException("row counts differ");
// The chance that a person drawn from the votes gives the model's answer.
double Agree((bool Featured, double Conf) a, int i) => a.Featured ? truth[i].Featured : 1 - truth[i].Featured;

var tuned = Enumerable.Range(0, Tune).OrderByDescending(i => good[i].Conf).ToArray();
var top = tuned.Take(Tune / 2).Average(i => Agree(good[i], i));
var p0 = Math.Floor(top / 0.05 + 1e-9) * 0.05;
var cuts = new[] { 0.25, 0.5, 0.75 }.Select(q => good[tuned[(int)(Tune * (1 - q))]].Conf).ToArray();
var grid = Enumerable.Range(0, 20).Select(k => good[tuned[Tune * (k + 1) / 20 - 1]].Conf).ToArray();      // the top 5 %, 10 %, … of the tuning rows
int Bin(double c) => c < cuts[0] ? 0 : c < cuts[1] ? 1 : c < cuts[2] ? 2 : 3;
var faintCut = truth.Skip(Tune).Select(t => t.Mag).Order().ElementAt((truth.Length - Tune) * 2 / 3);
var all = Enumerable.Range(Tune, truth.Length - Tune).ToArray();
var faint = all.Where(i => truth[i].Mag > faintCut).ToArray();
Console.WriteLine($"stream rows {all.Length}, faint {faint.Length}; agreement of the top half {top:F4} -> p0 {p0:F2}; whole {Enumerable.Range(0, Tune).Average(i => Agree(good[i], i)):F4}");
Console.WriteLine("tuning agreement by answer and confidence quarter: " + string.Join(" · ", from f in new[] { false, true } from b in Enumerable.Range(0, 4)
    let g = Enumerable.Range(0, Tune).Where(i => good[i].Featured == f && Bin(good[i].Conf) == b).ToArray() select $"{(f ? "featured" : "smooth")}{b} {(g.Length == 0 ? double.NaN : g.Average(i => Agree(good[i], i))):F3} (n {g.Length})"));

double Lower(double p, double n) { const double z = 1.6448536; if (n <= 0) return 0; var z2 = z * z; return (p + z2 / (2 * n) - z * Math.Sqrt(p * (1 - p) / n + z2 / (4 * n * n))) / (1 + z2 / n); }
// Fixed sequence: the lowest confidence down to which every step's bound holds; +inf when the first fails.
double Tested(List<(double Conf, bool Ok, double W)> seen)
{
    var best = double.PositiveInfinity;
    foreach (var t in grid)
    {
        double w = 0, w2 = 0, ok = 0;
        foreach (var s in seen) if (s.Conf >= t) { w += s.W; w2 += s.W * s.W; if (s.Ok) ok += s.W; }
        if (w == 0 || Lower(ok / w, w * w / w2) < p0) break;
        best = t;
    }
    return best;
}
double Observed(List<(double Conf, bool Ok, double W)> seen)
{
    var best = double.PositiveInfinity; double n = 0, ok = 0;
    foreach (var s in seen.OrderByDescending(s => s.Conf)) { n++; if (s.Ok) ok++; if (n >= 20 && ok / n >= p0) best = s.Conf; }
    return best;
}

(int Row, (bool Featured, double Conf) A, double Agree, bool Ok)[][] Stream(char scenario, Random rng) => [.. Enumerable.Range(1, Weeks).Select(week => Enumerable.Range(0, PerWeek).Select(_ =>
{
    var moved = week >= Change;
    var from = moved && scenario == 'D' ? faint : all;
    var i = from[rng.Next(from.Length)];
    var a = moved && scenario == 'F' ? broken[i] : good[i];
    var p = Agree(a, i);
    return (i, a, p, rng.NextDouble() < p);
}).ToArray())];

// What an arm did: people's answers, and for the decisions the model settled their true agreement, by week and by slice.
Tally Threshold((int Row, (bool Featured, double Conf) A, double Agree, bool Ok)[][] weeks, double rate, bool tested, Random rng)
{
    var t = new Tally { Late = Change }; var seen = new List<List<(double, bool, double)>>(); var cut = double.PositiveInfinity;
    for (var w = 1; w <= Weeks; w++)
    {
        var now = new List<(double, bool, double)>();
        foreach (var x in weeks[w - 1])
        {
            if (w <= 2 || x.A.Conf < cut) { t.People++; now.Add((x.A.Conf, x.Ok, 1)); continue; }
            t.Settle(w, x.A.Featured, Bin(x.A.Conf), x.Agree);
            if (rate > 0 && rng.NextDouble() < rate) { t.People++; now.Add((x.A.Conf, x.Ok, 1 / rate)); }
        }
        seen.Add(now);
        if (w == 2) cut = tested ? Tested([.. seen.SelectMany(s => s)]) : Observed([.. seen.SelectMany(s => s)]);
        else if (rate > 0 && w > 2 && (w - 2) % 4 == 0) cut = Tested([.. seen.TakeLast(4).SelectMany(s => s)]);
    }
    return t;
}
var t0 = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
var policy = new ControllerPolicy(
    new LifecyclePolicy
    {
        Targets = new TrustTargets { Agreement = p0, DetectableDrop = 0.03, MissLimit = 0.05, Deadline = TimeSpan.FromDays(7), NothingMustBeCaught = true },
        Margin = 0.01, MinimumEffectiveSample = 100, MinimumDwell = TimeSpan.Zero, StableWindows = 3, AutoRelease = true,
    },
    new IssuePolicy { SoftLife = TimeSpan.FromDays(30), HardLife = TimeSpan.FromDays(40), ActiveRate = activeRate }, new Dictionary<string, double> { ["people"] = 1e9 });
Tally Hone((int Row, (bool Featured, double Conf) A, double Agree, bool Ok)[][] weeks, int closes, Random rng)
{
    var t = new Tally { Late = Change }; var records = new List<RecheckRecord>(); var entries = new Dictionary<string, PolicyEntry>();
    var state = new WindowCloseState { ClosedAt = t0 };
    for (var w = 1; w <= Weeks; w++)
    {
        var count = new Dictionary<string, int>(); var n = 0;
        foreach (var x in weeks[w - 1])
        {
            var bin = Bin(x.A.Conf); var key = (x.A.Featured ? "f" : "s") + bin; n++;
            count[key] = count.GetValueOrDefault(key) + 1;
            var entry = entries.GetValueOrDefault(key);
            var settled = entry is not null && entry.State != TrustState.Shadow;
            var rate = settled ? entry!.SampleRates!.Values.Max() : 1;
            if (settled) t.Settle(w, x.A.Featured, bin, x.Agree);
            if (settled && rng.NextDouble() >= rate) continue;
            t.People++;
            records.Add(new RecheckRecord { DecisionId = $"{w}-{n}", TierId = "ml", SliceKey = key, DecidedAt = t0.AddDays(7 * (w - 1)).AddMinutes(n), Probability = rate, Outcome = x.Ok ? RecheckOutcome.Agreed : RecheckOutcome.Disagreed });
        }
        var r = WindowClose.Run(new WindowCloseInput
        {
            Version = "v" + w, Now = t0.AddDays(7 * w), Window = TimeSpan.FromDays(7), Policy = policy, Teacher = new TeacherPolicy { MinimumRecall = 0.8 },
            Slices = [.. from f in "sf" from b in "0123" let k = $"{f}{b}" select new WindowSlice("ml", k, "people", new SliceTraffic(count.GetValueOrDefault(k), 0), "m1") { WindowCloses = closes }],
        }, new WindowRecords(records, [], []), state);
        state = r.State; entries = r.Step.Snapshot.Entries.ToDictionary(e => e.SliceKey);
        records.RemoveAll(q => q.DecidedAt < t0.AddDays(7 * (w - 5)));
    }
    return t;
}

var arms = new (string Name, Func<(int, (bool, double), double, bool)[][], Random, Tally> Run)[]
{
    ("T0", (s, r) => Threshold(s, 0, false, r)), ("T1", (s, r) => Threshold(s, 0, true, r)), ("T2-10", (s, r) => Threshold(s, 0.1, true, r)), ("T2-30", (s, r) => Threshold(s, 0.3, true, r)),
    ("H4", (s, r) => Hone(s, 4, r)), ("H1", (s, r) => Hone(s, 1, r)),
};
Console.WriteLine($"\n{reps} runs; people = share of {Weeks * PerWeek} decisions a person answered; off weeks = weeks (≥ 50 settled) whose settled answers truly agree under p0 − 0.02\n");
Console.WriteLine("| scenario | arm | people | off weeks | agreement of settled | from the change | settled | settled in slices under p0 − 0.02 |\n|---|---|---|---|---|---|---|---|");
foreach (var scenario in "SDF")
{
    var tallies = new Tally[reps, arms.Length];
    Parallel.For(0, reps, new ParallelOptions { MaxDegreeOfParallelism = 10 }, rep =>
    {
        var s = Stream(scenario, new Random(1000 * scenario + rep));
        for (var a = 0; a < arms.Length; a++) tallies[rep, a] = arms[a].Run(s, new Random(77 + rep));
    });
    for (var a = 0; a < arms.Length; a++)
    {
        var ts = Enumerable.Range(0, reps).Select(r => tallies[r, a]).ToArray();
        double weeks = 0, off = 0, sum = 0, n = 0, lateSum = 0, late = 0, inOff = 0;
        foreach (var t in ts)
        {
            for (var w = 1; w <= Weeks; w++)
            {
                if (t.N[w] >= 50) { weeks++; if (t.Sum[w] / t.N[w] < p0 - 0.02) off++; }
                sum += t.Sum[w]; n += t.N[w]; if (w >= Change) { lateSum += t.Sum[w]; late += t.N[w]; }
            }
            for (var half = 0; half < 2; half++) for (var k = 0; k < 8; k++) if (t.SliceN[half, k] > 0 && t.SliceSum[half, k] / t.SliceN[half, k] < p0 - 0.02) inOff += t.SliceN[half, k];
        }
        var people = ts.Select(t => (double)t.People / (Weeks * PerWeek)).ToArray(); var mean = people.Average();
        var se = Math.Sqrt(people.Sum(v => (v - mean) * (v - mean)) / (reps - 1) / reps);
        Console.WriteLine($"| {scenario} | {arms[a].Name} | {mean:P1} ± {se:P1} | {(weeks == 0 ? "-" : (off / weeks).ToString("P1"))} | {(n == 0 ? double.NaN : sum / n):F4} | {(late == 0 ? double.NaN : lateSum / late):F4} | {n / reps / (Weeks * PerWeek):P1} | {(n == 0 ? 0 : inOff / n):P1} |");
    }
}

sealed class Tally
{
    public int People, Late; public double[] N = new double[27], Sum = new double[27]; public double[,] SliceN = new double[2, 8], SliceSum = new double[2, 8];
    public void Settle(int week, bool featured, int bin, double agree)
    {
        N[week]++; Sum[week] += agree; var h = week >= Late ? 1 : 0; var k = (featured ? 4 : 0) + bin; SliceN[h, k]++; SliceSum[h, k] += agree;
    }
}
