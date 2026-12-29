# HoneAI

[![CI](https://github.com/iyulab/HoneAI/actions/workflows/ci.yml/badge.svg)](https://github.com/iyulab/HoneAI/actions/workflows/ci.yml)
[![Release](https://github.com/iyulab/HoneAI/actions/workflows/release.yml/badge.svg)](https://github.com/iyulab/HoneAI/actions/workflows/release.yml)
[![NuGet](https://img.shields.io/nuget/v/HoneAI.Agents.svg?label=HoneAI.Agents)](https://www.nuget.org/packages/HoneAI.Agents)
[![License](https://img.shields.io/badge/license-Apache--2.0-blue.svg)](LICENSE)

> Provenance-first predictions for .NET — combine verified ML models with LLM
> reasoning, and make every answer carry its source.

HoneAI is a small .NET library for coordinating **tiers of judges** — ML models,
memories and rules, LLMs and VLMs, people — so that a cheap tier answers what it has
earned the right to answer, everything else goes up, and **every answer says which
tier gave it and why**. It is aimed at classification and value-prediction workloads
such as quality inspection, log triage and predictive maintenance.

Background article: [Predictions that say who answered and why](https://research.iyulab.com/en/technology/honeai/) ([한국어](https://research.iyulab.com/technology/honeai/))

It is built on four ideas:

1. **Tiers, cheapest first, trusted per slice** — a decision climbs a ladder of
   tiers. A lower tier settles only where it has earned that in the input's slice
   (shadow → active → stable, carried in a policy snapshot), and only with an
   answer it may settle; answers that must never be missed always go to the top,
   whatever a tier between makes of them.
   Confidence is not a licence to settle — [compared with a confidence threshold](docs/confidence-threshold.md),
   HoneAI keeps the promise in every slice and asks people more often for it.
2. **Blind rechecks with recorded odds** — a share of the decisions a lower tier
   settles is drawn, deterministically and with its probability π recorded
   before anyone above answers, to be judged again by a tier above that never sees
   the lower answer. That is what lets trust be measured instead of assumed.
3. **Prediction provenance** — every prediction carries a `PredictionProvenance`
   stamp: which tier answered, in which slice and state, under which policy, what
   the tiers below it did, and whether it was drawn. *A prediction without
   provenance must not compile* — `ITracedPrediction<T>` makes the stamp
   structurally required.
4. **People are a tier** — the top of the ladder is usually a person, reached
   through an async approval gate.

## Packages

| Package | What it contains | Dependencies |
|---|---|---|
| `HoneAI.Abstractions` | Contracts only: `IJudge<,>`, `Tier`, `JudgeKind`, `ISettlementPolicy<>`, `ISliceKey<>`, `PolicySnapshot`, `PredictionProvenance`, `ITracedPrediction<T>`, `IReasoningRouter<,>`, `IMLoopClient`, `IProvenanceSink`, `IReviewStore`, `IPromotionGate`, `IModelLifecycle`, `ILifecycleStore`, `AgentRole` | none |
| `HoneAI.Core` | Reference implementations: `TieredRouter<,>`, `RecheckDraw`, `MemoryJudge<,>`, `SettlementPolicy`, `HttpMLoopClient`, `JsonlProvenanceSink`, `InMemoryReviewStore`, `JsonlReviewStore`, `InMemoryLifecycleStore`, `JsonlLifecycleStore`, `ModelLifecycle`, `ReviewPromotionGate`, `EvidencePromotionGate`, `RolePersona` | none (third-party-free) |
| `HoneAI.Agents` | An MLOps agent loop that drives the [MLoop](https://github.com/iyulab/MLoop) CLI through [mloop-mcp](https://github.com/iyulab/mloop-mcp) tools, using any `Microsoft.Extensions.AI` `IChatClient` | IronHive.Agent, ModelContextProtocol |

`HoneAI.Core` reaches ML backends over transport (HTTP), never as an SDK
reference — swapping the model server does not change your dependency graph.

All three packages are published on NuGet (versions move together):

```bash
dotnet add package HoneAI.Abstractions
dotnet add package HoneAI.Core
dotnet add package HoneAI.Agents
```

## Quick start

### First adoption: a model served by MLoop earns its slice

The whole loop, end to end — a model trained and served by [MLoop](https://github.com/iyulab/MLoop) as the lowest tier,
a teacher above it, the evidence kept in files between runs. Its runnable form is
[`MLoopReferenceRunTests`](tests/HoneAI.Tests/MLoopReferenceRunTests.cs), which CI runs against a real `mloop serve`; the
sections below explain each part.

```csharp
using HoneAI;
using HoneAI.Routing;
using HoneAI.Trust;

// The model behind `mloop serve`, as a judge: its answer is the class MLoop predicts.
var mloop = new HttpMLoopClient(new HttpClient { BaseAddress = new Uri("http://localhost:5000/") /* + a bearer token */ });
var model = Judge.From<Part, string>(new Tier { Id = "model", Kind = JudgeKind.Ml, Version = "exp-001", CostRank = 1 },
    async (part, _, ct) =>
    {
        var answer = await mloop.PredictAsync(new MLoopPredictionRequest(new Dictionary<string, object?> { ["x1"] = part.X1, ["x2"] = part.X2 }), ct);
        return JudgeVerdict<string>.Answer(answer.Value.Outputs["predictedLabel"]!.ToString()!, answer.Provenance.Confidence);
    });
var teacher = Judge.From<Part, string>(new Tier { Id = "teacher", Kind = JudgeKind.Llm, Version = "t1", CostRank = 2 },
    async (part, _, ct) => JudgeVerdict<string>.Answer(await AskTheTeacherAsync(part, ct)));
var settlement = SettlementPolicy.Categorical(settleable: ["normal"], mustCatch: ["defect"]);

// Every decision: route under the snapshot in force (null before the first close: the model is in shadow), and record
// what the ledger counts — the model's shadow answers checked against the tier that settled, the must-catch answers it sent up.
PolicySnapshot? snapshot = null;
var router = new TieredRouter<Part, string>([model, teacher], settlement, SliceKey.From<Part>("line-v1", p => p.Line),
    part => part.Id, () => snapshot);
var rechecks = new JsonlRecheckStore("state/rechecks.jsonl");
var decision = await router.DecideAsync(part);
foreach (var record in RecheckRecords.FromShadow(decision, settlement))
    await rechecks.AppendAsync(record);
caught += RecheckRecords.CaughtBy(decision, settlement).Count(tier => tier == "model");
if (decision.Prediction.Provenance is { TierId: "model", Sample.Drawn: true })   // settled by the model and drawn: recheck it blind
    await rechecks.AppendAsync(RecheckRecords.From(decision, await router.RecheckAsync(part, decision.DecisionId, "teacher"), settlement));

// Every week: close the window over the stores, and send the snapshot to the sites.
var closer = new WindowCloser(rechecks, new JsonlPlantStore("state/plants.jsonl"), new JsonlWindowCloseState("state/window-state.jsonl"));
var closed = await closer.CloseAsync(new WindowCloseInput
{
    Version = "line-2026-48", Now = now, Window = TimeSpan.FromDays(7), Policy = policy,
    Slices = [new WindowSlice("model", "line-a", "plant", traffic, "exp-001") { TeacherTierId = "teacher", Caught = caught }],
    Teacher = new TeacherPolicy { MinimumRecall = 0.8, Margin = 0.05 },
});
snapshot = closed.Step.Snapshot;

// When a person approves a release the close put forward, keep it; the next close issues it.
foreach (var waiting in closed.Step.AwaitingApproval)
    if (await APersonApprovesAsync(waiting))
        await closer.ApproveAsync(waiting);
```

These settings matter on the first day:

- **MLoop's request limit.** `mloop serve` limits each caller to `Serve:RateLimit:PermitsPerMinute` requests (600 by default),
  and a router calls `/predict` once per decision. A refused call is an abstention: the decision goes up to the teacher without
  an error, the shadow window fills more slowly and the teacher's bill grows. The limit is one server setting applied to every
  caller: raise it above the router's peak rate (`0` = none), for example `Serve__RateLimit__PermitsPerMinute=0` in the server's environment.
- **How long a snapshot lives.** A site whose snapshot is past `IssuePolicy.HardLife` fails closed — every tier below the top goes
  up — and only a close issues a new one. Close at least as often as a snapshot lives.
- **What your windows can show.** A release needs the miss rate's upper bound under `TrustTargets.MissLimit`, and with no miss at
  all that bound still shrinks only with the must-catch items a window holds: in the reference run, some 80 a week bound it at
  2.4 % — over a 2 % limit, so the run declares 5 %. Set the limit against your traffic, or the window length.
- **Work with nothing that must be caught.** Picking one of hundreds of codes may have no must-catch value at all. Say so with
  `TrustTargets.NothingMustBeCaught`: the release then asks for no miss rate, and the snapshot and the reason of a release record that it did
  not. It is never inferred from an empty list, and it ends when a must-catch decision turns up: the tier goes back to shadow. A
  teacher qualifies by its recall of must-catch plants, which such work has none of, so the close does not ask for it. On a ladder of three
  tiers or more, name the `TeacherTierId` all the same: a tier is then released only on what that teacher judged.
- **A slice that rarely sees one.** There is no miss rate to bound where none was caught, and nothing is released until
  `TrustTargets.HiddenMustCatchLimit` says how many hidden must-catch decisions a window may hold. Rechecks at a rate π can show no fewer
  than about 3/π, so set it above that for the smallest rate you recheck at while a tier is active: 10 or more at 0.3.

### A ladder of tiers (`TieredRouter`)

Wrap each backend as a judge, say which answers a tier may settle, and route:

```csharp
using HoneAI;
using HoneAI.Routing;

var model    = Judge.From<LogLine, string>(
    new Tier { Id = "edge-model", Kind = JudgeKind.Ml, Version = "m-14", CostRank = 1 },
    async (line, ctx, ct) => await ClassifyWithModelAsync(line, ct));   // answer, or Abstain("...")
var teacher  = Judge.From<LogLine, string>(
    new Tier { Id = "teacher", Kind = JudgeKind.Llm, Version = "prompt-7", CostRank = 2 },
    async (line, ctx, ct) => await ClassifyWithLlmAsync(line, ct));
var reviewer = Judge.From<LogLine, string>(
    new Tier { Id = "reviewer", Kind = JudgeKind.Human, Version = "1", CostRank = 3 },
    async (line, ctx, ct) => await AskAPersonAsync(line, ct));

var router = new TieredRouter<LogLine, string>(
    new[] { model, teacher, reviewer },
    SettlementPolicy.Categorical(settleable: new[] { "normal", "low" }, mustCatch: new[] { "high" }),
    SliceKey.From<LogLine>("template-v1", line => line.TemplateKey),
    decisionIdOf: line => line.Id,
    snapshot: () => currentPolicySnapshot);   // null until a policy is issued: every slice in shadow

ITracedPrediction<string> prediction = await router.RouteAsync(line);

Console.WriteLine(prediction.Value);
Console.WriteLine(prediction.Provenance.TierId);         // which tier settled it
Console.WriteLine(prediction.Provenance.Sample?.Drawn);  // drawn for a blind recheck?
```

A tier settles only where the snapshot says it is `Active` or `Stable` for the
input's slice; in `Shadow` its answer is recorded (`DecideAsync` returns every
tier's verdict) and the decision goes up. A judge that throws or times out has
abstained.

A standing is of one version of a tier. When the answer comes from another — `JudgeVerdict.Version`, which a judge over a
model server sets on every answer, else `Tier.Version` — than the one the snapshot's entry names (`PolicyEntry.TierVersion`), it
is recorded as in shadow, whatever the entry says, and the reason names both. When the snapshot's hard expiry has passed, lower tiers go up; if
nothing above answers, the answer is used and marked `Unverified`.

### Earning trust (`HoneAI.Trust`)

A tier earns the right to settle a slice from rechecks, not from its own confidence. Each window:

1. **Ledger** — `TrustLedger.Compute` turns the window's blind rechecks into a `LedgerCell`:
   1/π-weighted agreement with its interval, the conditional must-catch miss rate with both bounds,
   the tier above's failures, the effective sample size. `TeacherLedger` measures the teacher on
   planted items whose answer is known — on a rung of people, each person on their own plants: the
   person's judge answers with `judgedBy` (a pseudonymous key, never a name), and `Compute(..., judgedBy:)`
   reads that person's cell, or the rung pooled without it.
   `DoubleCheckMeasure` reads two judges' blind answers to the same decisions: two of one kind (two
   people) by Cohen's κ on the must-catch call; two of different kinds by whether their errors coincide on
   known answers (`ErrorOverlap` — 1 is independent — with an exact p-value) and how many must-catch items
   both missed, which is what a check of one by the other cannot catch.
   `RepeatConsistency` asks one judge the same input twice, blind (the second time under another decision id,
   so it cannot remember): how often it holds its answer and its must-catch call, and on known answers how its
   errors split — `SystematicErrorRate` (the same wrong answer twice: a bias asking again will not average
   away) against `NoiseRate` (the answer moved: a disagreeing repeat is a reason to send the item up).
   `LatentTruth.Estimate` (experimental — opt in by suppressing `HONEAI001`) takes nobody's answer as the
   truth: it estimates every item's truth and every judge's confusion matrix together (Dawid–Skene, EM),
   holding planted or consensus items at their known truth. It runs only where it is identified — three or
   more judges, or some known items — and refuses otherwise. Being identified is not being reliable: when some
   judges answer nearly everything and agree among themselves, a judge that answers few items is measured
   against that block unless items of known truth anchor the estimate (it starts from them), and even then the
   plain share of known items each judge gets right is the closer figure to compare with (see the remarks on
   `LatentTruth`). `LatentTruthEstimate.FinalMovement` says how far from still a run that hit its round limit was.
   `LedgerShrinkage.Agreement` lets a slice with few rechecks borrow strength from the slices like it (slice →
   your group → every slice, empirical Bayes), as far as they are alike. It orders and reports — which small
   slice looks worst, what a cold one probably is — and is never what a slice gains ground on: a release rests
   on the slice's own rechecks, or a rare danger in a small slice would ride on its siblings.
2. **Lifecycle** — `TrustLifecycle.Release` moves shadow → active → stable only at a window's end,
   on every condition at once; `TrustLifecycle.Tighten` moves back at any time (a new version, a
   seen miss, agreement shown low, drift — `StalenessWatch` reads MLoop's `GET /drift`).
   Tightening between two closes — after each judgment is recorded, say — looks at the same growing cell again
   and again, and a test at 95 % repeated on it is not a test at 95 %: in a simulation, fifty looks at 0.95 each
   tightened a tier standing exactly on the tightening bar in 21 % of windows. `WindowClose.Tighten` (or
   `WindowCloser.TightenAsync` over the stores) is that look. Declare how many looks a window gets, spaced evenly in
   rechecks (`WindowTightenInput.Looks`); each look and the close then judge at
   `TrustLedger.ConfidenceForLooks(looks + 1)`, and the close is told the same number
   (`WindowCloseInput.LooksBetweenCloses`). That keeps the bound-based rules (agreement shown low, miss rate shown
   high) within the family confidence; the rules that read no bound — a seen miss on a stable tier, drift, a teacher
   shown unqualified — act when they are seen, so looks bring them forward. So does a seen miss at recheck
   probability 1, which is counted exactly: its miss-rate lower bound is 1/(1 + caught), and early in a window, with
   few decisions caught, it sends the tier to shadow. The window runs from the last close, and only
   the rechecks of the version the standing is of are counted. A look only tightens: it commits a demotion at once, says when production
   must be put back (once a window, judged from the standing the window began with), withdraws a release waiting for
   approval, and returns the snapshot in force with the moved entries re-issued — same issue time and expiries — to
   send to the sites. The close counts the window's demotion toward retraining. Releasing has no such form —
   `Release` is a test on a closed window — so when something asks whether a tier is eligible, answer from the last
   close (`AwaitsApproval`), not from the window that is still filling.
3. **Rate** — `RecheckRate.Solve` derives the recheck probability a stable tier needs from what you
   promise (`TrustTargets`: agreement, detectable drop, miss limit, deadline) and the slice's traffic.
4. **Pool** — `RecheckBudget.Allocate` shares the tier above's capacity, floors first, the largest
   possible misses next. Rechecks drawn earlier and still waiting go in as a `RecheckBacklog` (`WindowCloseInput.Backlogs`), not out of
   the budget: their share is set aside before new draws are funded. `BudgetAllocation.OverBudget` says more is drawn than can be judged;
   `BacklogChange` and `WindowsToClear` say whether the waiting ones shrink, and when they are gone.
5. **Snapshot** — `PolicySnapshotIssuer.Issue` writes the `PolicySnapshot` the router judges by,
   each entry saying what set its rate.

`TrustController.Close` runs 2–5 in that order for every tier and slice. Releases wait for a person
(`StandingChange.AwaitsApproval`) unless `LifecyclePolicy.AutoRelease` is on; tightening never waits.
Every number a promise is made of — targets, margins, deadlines, budgets — is yours to set.

**Closing a window in one call.** `WindowClose.Run(input, records, state)` does steps 1–5 and the retraining
decision for a window that is ending, as a pure function of the recorded evidence, the kept state and the numbers you
set: it computes the ledger cell of every tier in every slice from the rechecks, judges each teacher on its plants
(`TeacherPolicy` — the recall floor and the margin that keeps a teacher on the line from flipping), reads a change of a
teacher's version from the recheck records, runs `TrustController.Close`, and asks each learning tier's
`RetrainPolicy.Decide` with the window's drift and demotions added to its signals. `WindowCloser` reads the stores
(`IRecheckStore`, `IPlantStore`), calls it and keeps the state (`IWindowCloseState`). A host that runs once per window — a
schedule, a command — keeps it in a file: `JsonlWindowCloseState` (beside `JsonlRecheckStore` and `JsonlPlantStore`) reads back
what the last close and approval kept, so the next process carries on from there; `InMemoryWindowCloseState` lives as long as
its process. The kept state holds the snapshot in force, what the last close judged and what a person decided, so one save is the whole
close: a process stopped in the middle has closed nothing. A window is closed once; closing it again throws. The schedule, the hosting, the
person's approval and starting a run stay yours: after a person approves a release, `ApproveAsync(outcome)` keeps the
standing it would become (it refuses a release that is not waiting, or one whose slice has moved on since). The approved
standing reaches the router with the **next close's** snapshot: the close allocated the window's rechecks for the standing it
kept, and a snapshot patched in between would spend rechecks nobody budgeted. Close at least as often as a snapshot lives
(`IssuePolicy.HardLife`): a site whose snapshot is past its hard life fails closed, and every tier below the top goes up until
the next close issues a new one.

`WindowSlice.Caught` is a count, and a count says the tier above judged everything the tier sent up. Where it judges
those only by sample — one queue over settled and sent-up decisions alike (`PoolItem.SentUp`, below) — declare
`SentUpSampled` on the slice, keep `PoolAccount.SentUp` in an `ISentUpRecheckStore` beside the rechecks, and give that
store to the closer. The slice is then computed from the sample, an empty one included; passing the seen ones as
`Caught` instead would weight the misses by 1/π and not the confirmations.

Declare it too where the tier above judges them all but decisions come in bundles — several photographs of one part, the lines of
one order. Keep `RecheckRecords.SentUpCaught(decision, policy, bundleKey)` in that store instead of adding up `CaughtBy`, and name the same
bundle on the rechecks. `MissRateUpperAhead` then counts parts and not photographs, a part with one photograph missed being a missed part:
ten parts caught in forty photographs bound the miss rate at 0.26, not at 0.07.

**When one miss should not put a tier back.** Where everything settled is rechecked, one miss beside four catches is a share of 0.20, over a limit of 0.10, and the
tier goes back to shadow; in short windows that happens to tiers that keep their limit. `LifecyclePolicy.TightenOnMissRateAhead` puts a tier back only when a rate over
the limit is shown for decisions to come (`LedgerCell.MissRateLowerAhead`): three misses beside four catches. Name the bundles where decisions come in them, or four
photographs of one missed part count as four misses. In a simulation of 50 parts a week, a tenth of them defective, limit 0.10, looked at weekly in four-week windows, a tier
missing 5 % was put back 5.6 times a year without it and 0.02 times with it; a tier that got worse, to 40 %, was put back after 1.4 weeks and 2.8 missed parts without it, and after 3.5 weeks and 7.0 with it. Leave it
off where those misses cost more than the extra questions. A stable tier goes back to active on the first miss either way.

**A ladder of three tiers or more.** Two things a close does not do for you:

- *Who judged the rechecks.* The lowest tier's shadow answers are compared with whatever tier settled the decision. While a middle tier settles,
  that is the middle tier and not the `TeacherTierId` you declared, and two tiers that learned from the same data can agree on the same mistakes. A
  slice that declares its teacher is therefore released only on what that teacher judged; checks by another tier still tighten it, and
  `WindowCloseResult.CheckedByOthers` counts them. So that the shadow tier does not starve, give it the teacher's answers you already pay for —
  the blind rechecks of what the middle tier settled. A decision both tiers judged has a record of each, in whichever order they come, and the
  teacher's is the one counted (a store of your own keeps both: its key is the decision, the tier and `CheckedBy`):

  ```csharp
  foreach (var record in RecheckRecords.FromShadow(decision, settlement))            // the teacher settled it: probability 1
      await rechecks.AppendAsync(record);
  if (decision.Prediction.Provenance.Sample is { Drawn: true })                      // a middle tier settled it and it was drawn
  {
      var recheck = await router.RecheckAsync(item, decision.DecisionId, "teacher");
      await rechecks.AppendAsync(RecheckRecords.From(decision, recheck, settlement));        // the middle tier's record
      foreach (var record in RecheckRecords.FromShadow(decision, recheck, settlement))       // the shadow tier's, from the same answer
          await rechecks.AppendAsync(record);
  }
  ```

  The decisions the teacher settles itself are the hard ones, so without the rechecks a shadow tier is judged on too few and too hard. A middle
  tier that is stable is rechecked rarely, and the shadow tier below it then waits longer.
- *What reaches a middle tier changes when the tier below does.* Once the lower tier settles, the one above sees only what was let through: fewer
  decisions, and harder ones. Its standing was earned on the old mix. At the close after a lower tier's state changed, pass `WindowSlice.Drifted = true` for
  the tier above it: a stable one goes back to active and is rechecked at the active rate, an active one stays. If you list that tier in
  `Learners`, the same flag also counts toward retraining it. Where the middle tier's windows are too thin for
  the close's `MinimumEffectiveSample`, give that slice a longer window rather than a smaller sample: at
  80 rechecks a week, a floor of 30 let a tier exactly at its target through in 24 % of simulated half-years, a four-week window in 2 %, and
  at 30 a week no floor released anything from one-week windows. `WindowSlice.Lifecycle` gives the tier its own floor when you still need one.

**A window longer than the close, for the slices that need it.** `WindowSlice.WindowCloses = 4` on a slice of a weekly close gathers four weeks of
its rechecks and judges a release on all of them at the fourth close; the closes before it only tighten, at the confidence of every judgement the
window gets. The other slices close every week as before, and so does the snapshot. `Caught` and `Traffic` stay those of one close. The window ends early
when the slice moves or a warning is raised (drift, a new teacher version, a teacher shown unqualified), and the next one starts at that close. In a
simulation at 80 rechecks a week, a tier at 95 % against a target of 90 % was released in its fourth week, where one-week windows
of the same floor (100) never released it; a settling tier that fell to 80 % was put back in its first week, where closing everything every four weeks took
four. Closes of such a slice leave no gap: each starts where the last ended (`WindowCloseState.ClosedAt`). If you call `WindowClose.Run` yourself, give
the slice's records from `WindowClose.WindowStart` on; `WindowCloser` does.

A person can hold a slice: pass `SliceWindow.Freeze` (`SliceFreeze` — who, when, why, and the lowest rate a stable
slice may be rechecked at) and the controller stops releasing it — no step toward active or stable, no window counted
toward stable, no approval queued. Tightening is not held: a frozen slice that gets worse is still demoted and
rechecked more, so the lever that stops an automatic change does not stop the safety net. Windows keep being judged,
and the step says what the hold held. Keep the freeze where you keep standings; lift it by not passing it. A freeze
reaches the router with the next snapshot, not the one already issued. Wrap the promotion gate in
`FreezablePromotionGate` to hold a new version's promotion the same way; a refusal and a rollback are not held.

### A judge that comes when it comes (`RecheckPool`)

`TieredRouter.RecheckAsync` calls the tier above there and then — right for a model. A person, or an expensive model
run in spare time, judges when it can: put the drawn decisions in a pool (`IRecheckPoolStore` — in-memory and JSONL
reference implementations; a `PoolItem` has room for the input reference and nothing a tier answered), show them with
`RecheckPool.PresentAsync` — in an order fixed by a hash of the decision and the session, never by the item, each held
for the reviewer for a while — and record each `PoolResponse` (answered, or seen and passed). When a window of decision
time closes, `RecheckPool.AccountAsync` turns the reached items into rechecks for the ledger: since the order owes
nothing to the item, the reached ones are a random thinning of the pooled ones, so each counts at π × r (r the share
of its tier and slice reached) and the unreached are left out instead of counted as failures. A pass is a failure of
the tier above, counted as an abstention is.

A session can mix more in, at shares you set (`SessionMix`): planted items (`PoolItemKind.Plant` — the judge's own
measurement, each judge once), repeats of what this judge answered a while ago (`RepeatConsistency`), and second
opinions on what another judge answered (`DoubleCheckMeasure`) — shuffled among the rechecks by the same hash, so
the judge cannot tell them apart; `PoolPresentation.Purpose` is for your backend, not the judge's screen. One answer
then goes everywhere through `PoolAnswers`: the response to record, the blind `RecheckResult` the measurements take,
and — once its window is accounted — the draw (π × r) to confirm a label with.

One person answering one pooled item, start to finish:

```csharp
var store = new JsonlRecheckPoolStore(directory);           // or InMemoryRecheckPoolStore
await store.AddAsync(new PoolItem
{
    DecisionId = "d-1", TierId = "ml", SliceKey = "line-3",   // TierId: the tier that settled it — the one being measured
    DecidedAt = decidedAt, Probability = 0.1,
    InputRef = "images/1.png",                                // the input only; nothing a tier answered
    ExpiresAt = expiresAt,
});

var shown = await RecheckPool.PresentAsync(
    store, reviewerKey: "r-1", sessionKey: "s-1", count: 1, now, hold, tierId: "ml");

// The person looks at shown[0].InputRef and answers; settled is the answer the tier gave, which only your backend knows.
var response = PoolAnswers.Response(
    shown[0], checkedBy: "people", reviewerKey: "r-1",
    JudgeVerdict<string>.Answer("defect", judgedBy: "r-1"), settled: "ok", policy, now);
await store.RespondAsync(response);                           // the first recheck response to an item stands

var account = await RecheckPool.AccountAsync(store, from, to, now);   // account.Records only once account.Closed
```

Three different names stand for "who", and only some are keys the ledger keeps:

- `TierId` — on the item, the hold and the response — is the tier that **settled** the decision: the one being measured,
  and the key trust is kept under with the slice. It must be the id the router gave that decision.
- `CheckedBy` is the tier that **judged** (a rung of people, say). It is copied onto the recheck record; a slice that declares its teacher is released only on that teacher's (`CheckedByOthers` reports the rest).
- A person is `ReviewerKey` in the pool (the hold and the response are keyed on it) and `JudgeVerdict.JudgedBy` in the
  ledger: a `JudgeIdentity` is the tier id plus that, and trust is measured per identity. The planted, repeated and
  second-opinion answers reach the ledger through `PoolAnswers.Result(shown, checker, verdict, at)`, where `checker` is
  the rung of people as a `Tier` (`Kind = JudgeKind.Human`, a `CostRank` above the machines', a `Version` of the
  instructions that you raise when they change). That `Tier.Id` and the verdict's `judgedBy` are what the teacher ledger
  keeps, so choose both once, pseudonymous and stable — and pass the same key as `reviewerKey` and as `judgedBy` so one
  person is one name in the pool and in the ledger.

`PoolEntry.Response` is the **recheck** response only; read the others with `ResponsesOf(PoolPurpose.Plant)` (and
`Repeat`, `SecondOpinion`) — the response's purpose decides where it is kept, not the item's kind. `PoolAccount.Closed`
is a property of the **window**: every recheck item decided in it has been answered, passed, marked unsure or has expired.
Until then there are no records, because an item still waiting could yet be reached. `PoolReach.Pooled` counts every
item of the window, expired ones included — that is what makes the unreached count against `Rate` and not as failures.

### Learning from what was confirmed (`HoneAI.Learning`)

A cheap tier gets better by learning from answers the tiers above it confirmed — never its own.
`LabelConfirmation.Decide` turns upper answers into a `ConfirmedLabel` for a learning tier:

- only a tier above the learner confirms;
- a decision that went up reached the confirming tier with certainty (π = 1); one the learner settled is
  a label only if it was drawn for recheck, at its draw's π;
- judges above that disagree where one says must-catch produce no label (`NeedsConsensus`) — neither
  side wins automatically. Two or more judges — two people on one rung count as two — then settle it together, comparing their grounds; hand the
  result (`ConsensusJudgment<T>`) to `LabelConfirmation.Settle` and it becomes the label, at the decision's π,
  trusted as `LabelTrustDefaults.Consensus` (1 unless you set it — `LabelTrustBasis.Consensus`). How the judges
  meet is yours; a consensus is also a known answer to plant for teachers (`PlantRecords.From`, truth source
  `consensus`);
- trust is the teacher ledger's measured accuracy for the confirming judge — the tier, or the person on a
  rung of people (`JudgeIdentity`) — else its kind's default (`LabelTrustDefaults`), and the label says which
  (`LabelTrustBasis`).

A label measuring the learner must not be one it learned from. Pass a `LabelSplit` (a share of decisions, overall
or per slice) and each label says which share its decision falls in — `LabelShare.Training` or `Evaluation`, fixed
by a hash of the decision id, so every label a decision ever gets lands in the same one. Held-out labels are where a
challenger is measured against the model in production; `LabelShareSink<T>` routes each share to its sink, and the
MLoop sink refuses a held-out label. No slice is held out whole — the hard decisions are learned from too.

When the unit that must not straddle the shares is bigger than a decision — near-duplicate inputs, one document, one
session — pass its key as `splitKey` to `Decide` / `Settle` (the same key at both): the split is dealt by the key,
so those decisions fall in one share, and `TrainingSets.Summarize` counts the held-out share in independent units
and warns if a key has labels in both shares.

How many is enough? Train at a few budgets (`TrainingSetSelector` at several `MaxLabels`), measure each on the held-out
share with its standard error, and `TrainingSizeCurve.Recommend` gives the smallest size beyond which none is
significantly better — or says the curve is still rising and the largest measured is the answer.

More labels than should be learned from? `TrainingSetSelector.Select(labels, policy)` picks the set: at most so many
per near-duplicate unit, per slice and in all, with floors that keep a rare slice whole, the same set for the same
labels and policy. A cap rebalances the set — a big slice counts for less than it had; `Compensate` makes the labels
kept carry the weight of those left out instead. The manifest says what was offered and what each limit left out.
Some labels are worth more to learn from than others — the ones the cheap tier most likely got wrong. Pass a `priority`
(`TrainingSetSelector.PriorityFrom` takes it from the selection fitted for the recheck) and a limit keeps those with
the higher chance instead of an even one — a fixed-size draw, so the same labels and policy still give the same set — and with
`Compensate` the set still stands for the labels left out. An even share of the chance (`PriorityUniformMix`) keeps a badly
ranking signal from costing much.

Which items to put to which judge by which method — recheck, double check, repeat, plant, anchoring — is one
policy: `ProbeSelector.Select` takes the candidates (each with a value you compute) and the pools' budgets, and gives
each probe its probability π and a replayable draw. Priority enters only through π, so weighting by 1/π keeps the
measurement unbiased; each method keeps its own π and its own denominator in the ledger. How a probe is put is the
adapter's, and that is all that differs by kind of judge: `ProbeDispatch.RunAsync(plan, adapters)` hands each drawn probe to
the first `IProbeAdapter` that accepts its target and method — `MachineProbeAdapter` calls a tier of the router
(blind, or shown an answer for anchoring), `PoolProbeAdapter` sets a recheck or a plant in the recheck pool at the probe's own
π — and says what became of each (`Judged`, `Queued`, `Declined`); a probe drawn and put to nobody is counted as not
reached, not dropped. A new tier is a `Tier` and, for a new kind of judge, an adapter.

A teacher that is wrong in a systematic way is agreed with by a lower tier with the same bias, so agreement with the
teacher cannot see it. `MetaMaskMeasure` asks the teacher again with one piece of the input's metadata masked (you do
the masking) and counts, per metadata value and answer, the moves off and onto it — symmetric if the metadata changes
nothing, lopsided where the teacher leans on it. It marks where to look; it is not a verdict and moves no standing.

A decision can be labelled twice — a teacher first, a person or a consensus later. MLoop counts the most recent
feedback of a prediction, so send a later label only when `LabelConfirmation.Supersedes(previous, next)` says it
replaces the earlier one: a consensus over any one judge, otherwise the more trusted.

Which confirmations may become labels is yours to set (`LabelAdmission`): a judge that is not qualified — a teacher
whose must-catch recall has not cleared the floor — cannot confirm, an unmeasured judge's default trust can be capped,
and a label under a minimum trust is kept out (`ConfirmationOutcome.NotAdmitted`, with the reason).
A person's own correction of a decision nothing drew has no π, and people correct what they see wrong — such
labels are a sample of the errors. `LabelConfirmation.Volunteer` makes them as voluntary labels (`LabelOrigin.Voluntary`):
they teach, at a weight capped by `LabelAdmission.VoluntaryWeightCap` (1 by default), and never measure — a decision the
split holds out takes none — and the feedback source and the manifest count them apart.
An answer a person gave for one decision of a cluster can be spread to the cluster's others as a propagated label
(`ClusterPropagation.Propagate`, `LabelOrigin.Propagated`): it is an estimate of what a person would say, so it teaches and
never measures. Only a cluster that passed its purity check spreads (`ClusterPropagation.Assess` over the decisions a
person checked beside the representative); the label weighs the representative's trust times the checked agreement, capped
by `PropagationPolicy.WeightCap`, with no π, in the training share only — a decision the split holds out takes none, a
propagated label is not spread again, and a label someone judged always replaces it (`Supersedes`). How many decisions to
check, how much agreement is enough and how much a spread label may weigh are the `PropagationPolicy` you pass; HoneAI sets
none of them. A person who is shown a pooled item and cannot tell leaves an `Unsure` response (`PoolAnswers.Unsure`): the
item was reached, it is no label and no failure of the tier above, and `PoolReach.Unsure` counts them — watch that count
beside the agreement, for the inputs people cannot tell are the hard ones.
A judge that does not hold its own answer when the same input is asked again (`RepeatConsistency.Pair`, passed as
`repeats:`) is unsteady on that decision: `UnsteadyTrustCap` holds the label's trust under a cap, `RefuseUnsteady` keeps it out.

What a run learned from is a `TrainingSetManifest` (`TrainingSets.Manifest` over the labels you kept): counts by
confirming judge, trust basis, slice and value, the time span, the split, and a hash of the contents. Pass it as
`LifecycleRequest.TrainingSet` and it is saved with the run; `TrainingSets.Compare` says what changed between two.

The label's `Weight` is trust / (π · q), q the probability of its share. Send it to each engine's `IConfirmedLabelSink<T>`:
`MLoopFeedbackSink<T>` records it as weighted feedback on the ML tier's MLoop prediction
(`MLoopPredictionResult.PredictionId` — keep `MLoopFeedbackSink.ReferenceTo(result)` with the decision and pass it to
`Decide` as `annotations`),
which MLoop turns into a retraining set (`POST /samples`). `ModelLifecycle` closes the loop: a run started with
`LifecycleRequest.Feedback` builds that set, trains on the data with it merged in — weighted — and goes on to review
and promotion. Other engines — a memory's settlement — implement the sink themselves.

### Talking to an MLoop model server (`HttpMLoopClient`)

[`MLoop`](https://github.com/iyulab/MLoop) is an open-source AutoML CLI/server
for ML.NET. `HttpMLoopClient` implements `IMLoopClient` over its REST API
(`/predict`, `/embed`, `/train`, `/jobs/{id}`, `/promote`, `/info`, `/drift`, `/feedback`), returning
predictions already stamped with `JudgeKind.Ml` provenance. `MLoopJudge<TInput>` makes a classification model a tier: it reads
the version of the model from every answer (`exp-002@1f0c9a7be2d4`), keeps the id the server logged the prediction under, and
abstains with a reason when the server cannot answer.

Images travel by their contents, so the MLoop server can be on another machine: `PredictImagesAsync`
classifies them with an image-classification model (one traced prediction per image, in order), and
`EmbedAsync` turns them into vectors with an encoder installed on the server — the input of a
nearest-neighbour judge over confirmed cases. The embedding names its encoder; keep it beside the vectors
and do not mix vectors of two encoders. `Patches: true` adds a vector per patch of each image (MLoop 0.46+),
for a small local difference one vector per image averages away — and where in the image it is.

```csharp
var embedding = await mloop.EmbedAsync(new MLoopEmbeddingRequest([imageBytes], Encoder: "dinov2-small"));
var key = (embedding.Encoder.Id, embedding.Encoder.Sha256, embedding.Encoder.Preprocessor);   // the space these vectors live in

var local = await mloop.EmbedAsync(new MLoopEmbeddingRequest([imageBytes], Patches: true));
// local.Grid: 16 × 16 patches; local.Patches[0].Crop: the region they tile, in the image's pixels
```

`EmbedTextsAsync` does the same for texts with a text encoder (MLoop 0.46+, e.g. `multilingual-minilm` — Korean and
some fifty other languages): sentence vectors whose cosine says how close two texts are in meaning. A text encoder's
identity includes its tokenizer (`Encoder.TokenizerSha256`), and `Truncated` counts the texts longer than it reads.

```csharp
var sentences = await mloop.EmbedTextsAsync(new MLoopTextEmbeddingRequest(["배송이 빨라서 좋았어요", "The delivery was fast"]));
var space = (sentences.Encoder.Id, sentences.Encoder.Sha256, sentences.Encoder.TokenizerSha256, sentences.Encoder.Preprocessor);
```

### Audit trail (`IProvenanceSink`)

`JsonlProvenanceSink` appends every provenance stamp to a JSONL file — an
append-only, grep-friendly record of what answered and why.

Records written by older versions keep reading as the current contract, and a line cut
short by a crash mid-append is skipped. The same read rules apply wherever the JSONL
ended up — a blob, a database column, an HTTP response — through
`JsonlProvenanceSink.ReadFromAsync(TextReader | Stream)`:

```csharp
await foreach (var record in JsonlProvenanceSink.ReadFromAsync(new StringReader(downloadedJsonl)))
    Console.WriteLine($"{record.SubjectId}: {record.Provenance.Kind}");
```

### Human review (`IReviewStore`)

A review is stored state, not a wait in memory: a producer opens it, a reviewer (UI,
chat-ops, CLI) decides it — in another process, hours or days later — and anyone reads
it. Open and decide are idempotent by review id; the first decision stands.
`InMemoryReviewStore` and `JsonlReviewStore` are reference implementations; operational
storage (a database table) implements the interface. `WaitForDecisionAsync` is there for a
caller that holds a process for the review anyway.

### Model lifecycle (`IModelLifecycle`)

`ModelLifecycle` orchestrates a retraining pass — train → poll job → human review →
promote — as a **resumable run**. `StartAsync` drives it to the open review and returns
(`waiting_review`); once the review is decided, `ResumeAsync(runId)` promotes (or stops on a
rejection). Every step is saved to an `ILifecycleStore`, so a run started by a queue worker is
finished by whichever process resumes it — after a restart too — and a run interrupted while
training resumes by polling its recorded job instead of training again. Once the job is submitted, a call
to MLoop that gets no answer (a dropped connection, a timeout, a 5xx / 408 / 429) does not end the run: it
stays `running`, the trail gets a `retrying` step, and the next `ResumeAsync` repeats that stage — only an
answer settles it (a job reported `failed`, a refusal, a 4xx). The sample export and the training submission
are not repeated (a lost answer may mean the job exists). If you implement `IMLoopClient` yourself, its XML
documentation lists the exception types that count as «no answer»; anything else ends the run.

How long a training takes is MLoop's to decide, not the orchestrator's: leave `TrainingRequest.TimeLimitSeconds` empty and
MLoop uses the project's own setting or estimates a budget from the data. One call waits for the job for `maxPolls` ×
`pollDelay` (150 × 2 seconds, five minutes, unless you say otherwise). A training that takes longer is not a failure: the
call returns the run as `running`, the job keeps training, and `ResumeAsync` goes on waiting for the same job. So call
`ResumeAsync` on a schedule until the run leaves `running`, or raise `maxPolls` where the process may stay.

```csharp
var reviews = new JsonlReviewStore("reviews.jsonl");
var lifecycle = new ModelLifecycle(mloop, reviews, new JsonlLifecycleStore("runs.jsonl"));
var run = await lifecycle.StartAsync(new LifecycleRequest(training));       // → waiting_review
// … later, wherever the reviewer is:
await reviews.DecideAsync(run.ReviewId!, new ReviewDecision("approve", ReviewerKey: "r-7"));
await lifecycle.ResumeAsync(run.RunId);                                       // → promoted, completed
```

The review stage is a promotion gate (`IPromotionGate`); a person's review (`ReviewPromotionGate`) is what the
`IReviewStore` constructor wires. `EvidencePromotionGate` decides without a person: the candidate and the model in
production are scored on the same held-out labels (`LabelShare.Evaluation`, written to a file in the MLoop project)
and paired per row (MLoop `POST /evaluate` with `against`), and the candidate is promoted when the upper end of the
interval for its loss minus production's stays within a margin you register beforehand — with, when you name the
must-catch classes, a recall of them no lower than production's. Thin evidence refuses; production stays. If you
keep the version in use in a registry of your own and leave MLoop's production empty, name that experiment on each
run (`LifecycleRequest.BaselineExperimentId`): without it every candidate is a first model and is promoted. Each
promoted model is the next one's baseline, so a margin allows its loss again at every promotion; name an anchor
(`LifecycleRequest.AnchorExperimentId`), an experiment you keep fixed, and the candidate has to stay within the margin of
that one too. Move the anchor to a candidate whose `anchor_loss_difference_upper` is under 0: it was shown better. The
verdict lists each rule with its value, limit and outcome (`PromotionVerdict.Rules`, `LifecycleRun.PromotionRules`). A
promotion it makes sets `LifecycleRun.ProvenNoWorse` — the new version keeps its standing in the trust lifecycle
(`LiveSignals.VersionProvenNoWorse`) instead of starting again in shadow.

```csharp
var gate = new EvidencePromotionGate(mloop, new EvidenceCriteria
{
    EvaluationDataPath = "datasets/held-out.csv", Weight = "weight", Margin = 0.01, MustCatch = ["danger"],
});
var run = await new ModelLifecycle(mloop, gate, runs).StartAsync(new LifecycleRequest(training));  // → completed
```

`ShadowPromotionGate` lets the candidate earn its standing instead: it runs as a shadow version of the learning tier
(MLoop `POST /predict?experiment=`), its answers rechecked like any tier's, and is promoted once the trust lifecycle
has released it in every slice you watch it in — refused if it has not within the time you give it. It reads the
standings you keep; while `LifecyclePolicy.AutoRelease` is off, each release out of shadow waits for a person's
approval on the ledger's numbers, so the gate promotes only what was let out.

A promoted version that the ledger then demotes — `RollbackRule.Demands(before, change)`: the same version fallen
from active or stable to shadow — is put back with `lifecycle.RollBackAsync(runId, reason)`, which needs no approval
(tightening never does). The same call is the after-the-fact veto of a person reviewing a promoted model. It puts
back exactly what the run's promotion replaced (`LifecycleRun.ReplacedExperimentId`), and only while the run's model
is still the one in production — a later promotion is not undone in its name.

When to retrain is read from the same measurements (`RetrainPolicy.Decide`): enough new learning labels — counted
by their effective sample (`RetrainSignals.EffectiveSample`), so a few heavily weighted ones do not pass for many — or
a stale or demoted model with anything new to learn; never two runs at once, never closer than a minimum interval.
HoneAI answers; starting the run is yours.

### Agent roles

`AgentRole` names the seats an agent can occupy when reasoning about a
prediction — `Translator`, `Orchestrator`, `DomainExpert`, `Inspector`,
`Operator`, `Arbiter` — and is stamped onto provenance alongside the judge kind,
so an audit trail records not just *which tier* but *which role* produced an
answer. `HoneAI.Agents` hosts an agent loop over MLoop's MCP tools; see
[`src/HoneAI.Agents/README.md`](src/HoneAI.Agents/README.md).

## Build

```bash
dotnet build HoneAI.slnx
dotnet test HoneAI.slnx
```

Targets `net10.0`, uses Central Package Management, and builds with
warnings-as-errors.

## Status

Early development (0.x). APIs may still change between minor versions, with one
carve-out: the **contract floor** — `ITracedPrediction<T>`, `PredictionProvenance`,
`IReviewStore`, `IJudge<,>`, `JudgeKind` — is **additive-only** within 0.x. Those types may
gain a nullable property, an enum value, or a default interface method, but not a new
`required` member, a new abstract interface member, or a renumbered enum value.
`ContractFloorCompatibilityTests` enforces this; a deliberate exception ships with a
CHANGELOG migration note. See the
[`HoneAI.Abstractions` README](src/HoneAI.Abstractions/README.md#compatibility) for the
consumer-side view.

## License

[Apache-2.0](LICENSE)
