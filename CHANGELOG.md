# Changelog

All notable changes to HoneAI are documented here. The format follows
[Keep a Changelog](https://keepachangelog.com/), and versions use semantic versioning
(0.x while the boundary stabilizes).

## [Unreleased]

### Added

- **A judge is not asked the same question again and again.** Items that are near copies of one another can name their bundle (`ProbeCandidate.BundleKey`), and
  `ProbePolicy.MaximumPerBundle` says how many of one bundle a judge is asked by a method in one plan. `Probe.Probability` stays the chance of the item itself, so estimates weighted by 1/π
  count the whole bundle. Without a limit the selection is as before.
- **A standing belongs to the version of the model that earned it.** A judge can say which version gave its verdict (`JudgeVerdict.Version`), a snapshot which version each standing
  is of (`PolicyEntry.TierVersion`), and the router settles nothing when the two differ: the answer is recorded as in shadow and the reason names both. Before, a model promoted on
  the server while a program ran settled decisions on the standing of the one it replaced. The close counts only the rechecks of the version it judges (`RecheckRecord.TierVersion`,
  `SentUpRecheck.TierVersion`), and **reads that version from them when `WindowSlice.TierVersion` is left out**, which is the way for a model behind a server.
- **`MLoopJudge`**: a classification model behind `mloop serve` as a tier in one line. It gives every answer the version that made it (`MLoopModel.Version`, `exp-002@1f0c9a7be2d4`), keeps the id
  MLoop logged it under (`JudgeVerdict.Annotations`), and when the server cannot answer it abstains with a reason a person can act on. A server that was not reached is asked again after five seconds (`PauseAfterFailure`), not for every decision. **A row MLoop warned about gets no answer**: one that lacks a column of the model, or holds a value there that it cannot read or never saw, was answered as surely as any other
  (`AnswerIncompleteRows` gives the answer all the same). The warnings themselves are in `MLoopPredictionResult.Warnings`; the client dropped them before.
- **One save is the whole close.** The kept state holds the snapshot in force (`WindowCloseState.InForce`), what the last close judged and on which numbers (`LastClose`, `SliceOutcome.Window`) and what
  a person said (`Decided`). A process stopped during a close has closed nothing, and one stopped after it has lost nothing.
- **[`examples/first-adoption`](examples/first-adoption/README.md)**: the whole loop as a small console program to copy and change. A model served by MLoop below a judge you trust, week by week: decide,
  close, approve, teach, and a record that answers who decided what, why and under which policy. CI runs its README as written against a real `mloop serve`.
- **The path of a decision says what each tier answered** (`TierStep.Answer`, `TierStep.Confidence`), so the provenance alone shows what a model in shadow said.
- **An expired policy can refuse instead of settling** (`TieredRouterOptions.SettleUnverified = false`): where the policy has run out and nobody above answers, the decision is refused with the cause.
  By default the lowest answer is still given, marked `Unverified`.
- `JsonlWindowCloseState.HistoryAsync()` reads every state the file has held, oldest first: each close, approval and rejection.
- **A release can be approved from another process**: `WindowCloser.ApproveAsync(tierId, sliceKey, by, at)` and `RejectAsync`, over `WindowCloseState.Waiting()`.
- **mloop-mcp can be started without your app's keys** (`McpMloopToolProvider`, `withheldEnvironmentVariables`). The process inherited every environment variable of the
  app, a model provider's key included, though it calls no model. **Name the variables that hold your keys**; unless you do, it is as before.
- **The miss rate for decisions to come counts bundles, where the sent-up decisions name theirs** (`SentUpRecheck.BundleKey`). Ten defective parts photographed four times and
  all caught were read as forty catches: `MissRateUpperAhead` said 0.072, and `ReleaseOnMissRateAhead` released at a limit of 0.10. It says 0.26 now (`MustCatchBundles` 10), and that
  limit takes 29 parts. A part with one photograph missed is a missed part. **To get it, give the caught decisions as records instead of a count**:
  `RecheckRecords.SentUpCaught(decision, policy, bundleKey)`, kept in an `ISentUpRecheckStore`, with `SentUpSampled` on the slice. A count is read as before.
- `PoolItem.BundleKey` carries a bundle through the recheck pool to the ledger; pooled rechecks could not name one.
- **A tier can be put back only when a miss rate over the limit is shown for decisions to come** (`LifecyclePolicy.TightenOnMissRateAhead`, read from the new
  `LedgerCell.MissRateLowerAhead`). The window's own share put a tier back on one miss beside four catches, so in short windows a tier within its limit was put back again and again: 5.6 times a
  year in a simulation, 0.02 with this on. **It is off unless set**, and costs time where a tier did get worse: 7.0 defective parts missed before it was put back, instead of 2.8. The README says when to
  use it.
- **A conversation that comes close to the model's window goes on.** The agent sends its older part summarized (one more model request when that happens); before, every turn after the
  window was full failed. Set `ModelId`, or the new `MloopAgentOptions.MaxContextTokens` for a model whose id does not tell its window. A shorter conversation is sent as before.

### Changed

- **A window is closed once.** Closing it again throws and leaves the state as it was; it used to count the same evidence twice toward a release.
- `WindowSlice.TierVersion` is optional. A program that states it **must give the version its judge answers with** (`Tier.Version`, unless the verdict names one): records and snapshot entries now carry
  it, and what another version answered is not counted. Snapshot content hashes change, as entries name the version.
- Where every sent-up decision was judged and they are given as records (all at probability 1), the bounds of the miss rate are those of giving their count. They were wider when
  the settled decisions were sampled, as if the caught had been sampled too.
- Requires IronHive.Agent 0.106.0 (was 0.103.0). A turn whose tool call was cut off at `MaxTokens` ends with the stop reason `OutputLimit` (was `ToolTerminated`), and a call that brings the same
  result a third time is refused once before it ends the turn. When the results of several tool calls made at once do not fit the window of the model, the larger ones are sent
  shortened, with a note of what was left out; the request failed before.

- **A recheck is recorded once per decision, tier and checker** (`RecheckRecord.CheckedBy`); it was once per decision and tier. If you keep rechecks in an
  `IRecheckStore` of your own on a ladder of three tiers or more, add `CheckedBy` to its key. A ledger still counts a decision once
  (`TrustLedger.OnePerDecision`): the declared teacher's judgement where there is one, the first recorded otherwise. Files written before are read as they are.

### Fixed

- **A tier within its limit could be put back because no decision it had sent up was drawn.** Where the tier above judges the sent-up decisions by sample, a window that reached none of them was read
  as if nothing had been sent up, so every catch went uncounted: with one in ten drawn and twenty decisions to catch, the lower bounds of the miss rate passed the truth in 28 % of windows instead
  of 5 %. **Give the rate** with the new `WindowSlice.SentUpRate` (`sentUpRate` of `TrustLedger.Compute`): they hold, and a tier that catches nothing still loses its right. Without it, as before.
- **Under an expired policy, a must-catch decision the tier missed was counted as one it caught.** The tier's answer was held back and the decision went up, so it read as sent up. It is
  recorded as in shadow now, and the answer above checks it.
- **A line cut short in a file of rechecks, planted items or pooled items stopped every read of it** with a `JsonException` (`JsonlRecheckStore`, `JsonlSentUpRecheckStore`, `JsonlPlantStore`,
  `JsonlRecheckPoolStore`). It is skipped, as in the other files, and the next line starts on its own. New files start without a byte order mark, and a write that failed can be tried again.
- **On a ladder of three tiers, the teacher's recheck is no longer dropped when the middle tier's came first.** The order the README showed lost it: both stores kept
  the first record of a decision, so a shadow tier whose slice names its teacher stayed at `effective sample 0` and was never released.
- **Work declared `NothingMustBeCaught` can name its teacher.** The close asked for a qualification such work cannot show, so the README said to name none, and
  a tier was then released on a middle tier's agreement alone, with nothing in `CheckedByOthers`. The teacher now needs no qualification there (one its plants show bad still does not teach),
  and only its rechecks release. **Name `TeacherTierId` on such slices if you have three tiers or more.**

## [0.27.0] - 2026-12-28

### Added

- **A candidate can be held to a fixed experiment besides the one it would replace** (`PromotionCandidate.AnchorExperimentId`,
  `LifecycleRequest.AnchorExperimentId`; none unless named). `EvidencePromotionGate` compared a candidate only with the model in use, which is the last one
  it promoted, so the loss a `Margin` allows was allowed again at every promotion. In a simulation of 50 candidates, each 0.5 points worse on average, a
  margin of 0.05 lost 21 points of accuracy; with an anchor it lost 1.4. The verdict has one more rule, `anchor_loss_difference_upper`: under 0, the
  candidate was shown better and can be the next anchor. An anchor that is named and not there refuses. `Margin` 0, the default, does not add up.
- **A release can ask that the miss limit is shown for decisions to come** (`LifecyclePolicy.ReleaseOnMissRateAhead`, off unless set; `LedgerCell.MissRateUpperAhead`).
  The window's bound (`MissRateUpper`) is about the must-catch decisions of that window, and in shadow, where all are rechecked, it is the share seen: a tier
  whose true miss rate is a little over the limit stays within it in many windows and was released. The new bound counts how many were seen. It asks for more
  evidence - with no miss, 29 must-catch decisions in a window for a limit of 0.10 and 59 for 0.05 - so a slice with fewer needs a longer window
  (`WindowSlice.WindowCloses`). Tightening is unchanged.
- [HoneAI against a confidence threshold](docs/confidence-threshold.md): on public data HoneAI asks people more often for the same promise and keeps it in every
  slice; with the conditions, what it does not show and the code to run it again (`benchmarks/confidence-threshold`).
- **A candidate can name the experiment it is compared with** (`PromotionCandidate.BaselineExperimentId`, `LifecycleRequest.BaselineExperimentId`; production
  where none is named). A consumer that trains with `promote: false` and keeps the version it uses in its own registry has nothing in MLoop's
  production, so `EvidencePromotionGate` read every candidate as the first model and promoted it, a worse one too. A baseline that is named and not
  there refuses. If you keep such a registry, name the version in use on every candidate.
- **A promotion verdict carries every rule it was judged by** (`PromotionVerdict.Rules`, kept on the run as `LifecycleRun.PromotionRules`): value, limit and
  outcome of the held-out rows, the upper end of the interval and the must-catch recall (`PromotionRuleNames`). All are judged also after one
  failed, and the reason names every one that did; a refusal therefore asks MLoop for the baseline's must-catch recall too.
- **Work that has no must-catch value by definition can say so** (`TrustTargets.NothingMustBeCaught`). A release then asks for no miss
  condition and the recheck rate is sized by the agreement alone, where such work had to accept a number of hidden misses it does not have
  (`HiddenMustCatchLimit`; the two together are refused). `PolicySnapshot.NothingMustBeCaught` and the reason of a release record it. It is
  off unless set, never inferred, and covers the whole work: it cannot be stated for one slice. When a must-catch decision does turn up in a window, nothing is released and a tier
  that was goes back to shadow.
- **A pool that already owes rechecks can say so** (`RecheckBacklog`: how many wait, over how many windows to work them off; an argument of
  `RecheckBudget.Allocate`, `WindowCloseInput.Backlogs` by pool). Their share comes out of the pool before new draws above the floors are funded. The
  allocation answers two questions apart: whether the floors cost more than the pool holds (`OverBudget`, as before) and where the backlog goes
  (`BacklogChange`, `WindowsToClear`). A consumer that took the backlog out of the budget itself read `OverBudget` while its backlog was shrinking:
  give the whole capacity and the backlog instead.
- **A tier in a slice can move by rules of its own** (`WindowSlice.Lifecycle`, `SliceWindow.Lifecycle`; the close's policy where none is given) — on a
  ladder a middle tier sees fewer and harder decisions than the lowest. The confidence stays one per close, and rules that differ on
  `NothingMustBeCaught` are refused. `BudgetRequest.RateFloor`
  carries a slice's own floor.
- **A slice can have a window longer than the close** (`WindowSlice.WindowCloses`, 1 unless set). A slice too thin to show anything in one close gathers several
  and is judged for release at the last, while the others close as often as before; the closes and looks in between tighten it on
  everything gathered so far, and its recheck rate is sized for the longer window. The kept state holds the windows still filling
  (`WindowCloseState.OpenWindows`; a state kept before reads as none). `SliceWindow.WindowCloses` and `ClosesSoFar` say the same to `TrustController.Close`.
- **A close reports the slices whose rechecks were judged by a tier other than the declared teacher** (`WindowCloseResult.CheckedByOthers`): how many,
  by whom, and how many name nobody.
- **A blind recheck also checks the tiers in shadow** (`RecheckRecords.FromShadow(decision, recheck, policy)`): on a ladder of three tiers, the
  teacher's answer about a decision the middle tier settled gives the shadow tier below a record too, at the probability the decision was drawn with
  and at no more cost.

### Changed

- **`MloopAgent` stops a model that repeats itself and retries a dropped request.** It ran tool calls with plain function invocation; it now uses
  IronHive.Agent's tool pipeline (0.103.0). A turn that keeps making the same call without a new result ends with `StopReason` `ToolTerminated`, a call
  with an argument missing tells the model which, and a failed tool's message reaches it. A transient failure of a model request is sent again
  without running a tool twice. If you poll by letting the model repeat one call, poll in your own code instead.
- **A slice that declares its teacher is released only on the rechecks that teacher judged** (`WindowSlice.TeacherTierId`). While a middle tier settled, the
  tier in shadow below it was released on agreement with the middle tier: when the middle repeats its mistakes, a tier at 86 % agreement with the
  teacher was released against a target of 90 % in 62–99 % of simulated windows, and in none once only the teacher's count. Rechecks by another tier
  still tighten, and those that name nobody count as before. Ladders of two tiers are unaffected. **With three or more**, record the new `FromShadow` as
  well, or the tier in shadow waits.
- The reason a slice is held for want of a must-catch decision names a longer window first, and says what `HiddenMustCatchLimit` accepts: it was shown to
  work that does have a must-catch value too, where following it allows real misses.

### Fixed

- `EvidencePromotionGate` refuses a paired interval that comes without an upper end; it was read as within the margin.

## [0.26.1] - 2026-12-23

### Fixed

- **On a ladder of three tiers or more, an answer that must be caught could be settled as something else by a tier between.** When the lowest tier
  answered a must-catch value and an active or stable tier above it answered a settleable one, that tier settled the decision and the top never saw
  it. Now only the top settles a decision once any tier, whatever its state, has answered a must-catch value. The tier between is recorded as
  `Shadowed` with the detail `must-catch value from a tier below`; `RecheckRecords.FromShadow` gives its record against the top's answer, and `CaughtBy` does
  not count it. Under an expired policy the held answer no longer stands in when a tier answered a must-catch value and nothing above could answer:
  the decision is not settled (`DecisionNotSettledException`), as with two tiers. More decisions reach the top where a lower tier raises false alarms.

### Changed

- `HoneAI.Agents` depends on `IronHive.Agent` 0.100.0 (was 0.94.0). No API of this package changed.

### Security

- `HoneAI.Agents` brings `YamlDotNet` 18.1.2 (through `IronHive.Agent` 0.100.0), past GHSA-r5w3-c3gf-w53h in the 18.1.1 of HoneAI 0.26.0. This
  package reads no YAML itself; an application that has the engine read a YAML settings file does.

### Documentation

- The advice to turn off the audit of transitive packages for `HoneAI.Agents` is gone: `SQLitePCLRaw.lib.e_sqlite3` is no longer among its dependencies.
- A window held back for having no must-catch decision to bound the miss rate against now names `TrustTargets.HiddenMustCatchLimit` in its reason,
  and the README and the property say when to set it and how large it has to be (about 3 divided by the recheck rate).
- `RecheckRecord.BundleKey` says that naming bundles slows a tier's way back as well as its way up, and what to do when a consumer starts
  naming them: put the tiers that gained ground on records without a key back in shadow (`SliceStanding.New`). Their standing rests on rechecks
  counted as independent, and windows that name the bundles would take long to show it wrong.

## [0.26.0] - 2026-12-19

### Added

- **Rechecks can name what they were decided together with** (`RecheckRecord.BundleKey` — a session, a task, a batch), and the ledger no longer counts the rechecks of one bundle as independent evidence. The size the agreement interval rests on, and `LedgerCell.EffectiveSampleSize`, are at most Kish's size over the bundles' total weights (`TrustLedger.BundleSize`) — the number of bundles when they weigh the same — so forty agreeing rechecks of four sessions give a lower bound of 0.51, not 0.91. That size holds however closely a bundle's decisions move together. In a simulation (sessions with their own agreement rate, 20,000 windows a cell) the lower bound of the uncorrected interval lay above the true agreement in up to 75 % of windows, and with a within-session correlation of only 0.05 it missed its level in 18 of 32 cells; an interval widened by the bundle-level variance instead still missed in 45 of 144 cells when a window held few bundles; the bundle-count size missed in none. **What it costs**: a tier gains ground only on a window that holds enough bundles, however many rechecks each has, and it waits longer than a ledger fed one recheck per bundle. Run through `TrustLifecycle.Release` (agreement target 0.85 with a margin of 0.05, windows closed at a size of 35, 10,000 decisions, sessions of ten decisions on average), a tier whose true agreement is 0.95 never left shadow: an agreement near 0.95 has a lower bound above 0.90 only from a size of about 150, and with windows closed at 150 it left shadow in 94–96 % of runs after about 4,000 decisions (one recheck per session, windows of 40: 96 % after about 2,800 — it releases on the windows where all 40 happen to agree). A tier at 0.80 never left shadow with keys at any of these sizes, and did in 29–100 % of runs when every recheck was counted. So close a window on its size, not on its number of rechecks, and choose that size for the margin you ask for: `TrustLedger.RecentWindowStartOfSize` gives the latest window whose effective sample size reaches a target (null when the rechecks never reach it). A record without a key is a bundle of its own and every figure is what it was. `RecheckRecords.From` and `FromShadow` take the key as an optional argument. The miss-rate bounds do not read the key.

## [0.25.1] - 2026-12-18

### Fixed

- **`HttpMLoopClient.PredictAsync` refuses an answer that is not one prediction for its one row.** It returned the first of however many came back. MLoop 0.57.2 and earlier answer a row whose text value holds a line break once for each line, so the prediction returned was made from the first line only, with nothing in the result to show it. The call now throws `InvalidOperationException` naming how many predictions came back, as `PredictImagesAsync` does for images. With an MLoop that reads such a value as one row the call answers as before.

## [0.25.0] - 2026-12-17

### Added

- **Input contracts through MLoop** (MLoop's `inputContract`): `MLoopTrainRequest.InputContract` names how the training rows were prepared and `MLoopPredictionRequest.InputContract` / `MLoopImagePredictionRequest.InputContract` how the rows to answer were; MLoop refuses a prediction under another contract than the answering experiment's (`MLoopClientException`, 409), and `MLoopPredictionResult.InputContractUnchecked` (`MLoopUncheckedInputContract`) says when only one side named one. `MLoopModelInfo.InputContract` is production's. A promotion by `ModelLifecycle` that changes production's contract is recorded as a migration — `LifecycleRun.MigratesInputContract` and `ReplacedInputContract`, and the promotion's step says from which to which — and a rollback of it says the old contract is back with the old model. Needs MLoop 0.57.1 or later; a request that names no contract is unchanged.

## [0.24.0] - 2026-12-17

### Added

- **`SessionMix.MixInBefore`**: the mix for a queue that shows its questions one at a time instead of as a session — given the reviewer's key, the question about to be shown and the candidates eligible at that place, it answers whether a planted item, repeat or second opinion goes just before that question, and which (`SessionSlot`, or `null`). Whether one goes and of which purpose follows from the key and the question alone, so questions arriving or leaving the queue do not move a place already shown. The shares keep their meaning (of everything the reviewer is shown), drawn per question; since at most one item goes before a question, shares together above one half are refused here. The candidates are given per place, so the caller can keep a mixed-in item within its question's slice; which one follows from the key, the question and the candidate's id. `SessionMix.Deal` remains the decision for a whole session (exact counts).

### Changed

- **Dependencies**: `HoneAI.Agents` builds on `IronHive.Agent` 0.94.0 (was 0.82.0) and takes `Microsoft.Extensions.AI` 11.1.0 and `Microsoft.Extensions.Logging.Abstractions` 11.0.1 (were 10.11.0 / 10.0.14) — the floor the new engine requires; it still targets `net10.0`, and a consumer that pins those packages lower moves up with them. `HoneAI.Abstractions` and `HoneAI.Core` take no new dependency.
- **Build**: the repository builds with the .NET 11 SDK (`global.json`); the packages keep targeting `net10.0`, and CI tests them on the .NET 10 runtime.

## [0.23.0] - 2026-12-14

### Added

- **`SessionMix.Deal`**: a judging session's mix decided without a pool, for a caller that keeps its own queue of questions — given the session key, its size, the caller's questions in its order and the eligible candidates of each mixed-in purpose (plants, repeats, second opinions), it answers which item takes each place (`SessionSlot`). The shares are counts of the session; which candidates, and the places they take, follow from the key and the candidate's id alone, so a planted item cannot be told from its place; the questions keep the caller's order. `RecheckPool.PresentAsync` deals its sessions through it.

- **`MLoopEvaluation.WeightColumn`**: the column MLoop counted the rows by (`weightColumn` of `POST /evaluate`) — the one asked for, else the one the experiment was trained with when the file has it; `null` when every row counted once. A caller that asks for a weighted evaluation can see whether the weight was used instead of inferring it from the confusion totals.

- **`RecheckRecord.Count`**: one record can stand for many rechecks alike in every other field (same tier, slice, decision time, π and outcome) — 1 by default. `TrustLedger.Compute`, `TrustLedger.RecentWindowStart` and `TrustLedger.ConfidenceRankAuc` read a record of k exactly as k separate records (agreement and its interval, effective sample size, miss rate and its bounds, rank AUC), so a caller with thousands of identical rechecks no longer has to materialize each one. `TrustLedger.KnobSubsample` and `SelectionFit.Fit` place each recheck by its own decision id and refuse a record of more than one.

### Documentation

- **`TrustTargets.MissLimit` and `LedgerCell.MissRate` say how the conditional miss rate relates to a per-decision one** — times the must-catch share of the decisions the tier handled — so a gate stated per decision is not read as this limit.

### Changed

- **`RecheckPool.PresentAsync` shows the reviewer's own held rechecks first among the rechecks** — the places of planted items, repeats and second opinions are as before; the rechecks fill the remaining places in the order they were chosen (own holds, then the session's order), where before every item was ordered by the session alone.

## [0.22.0] - 2026-12-07

### Added

- **`JsonlWindowCloseState` keeps the window-close state in a file.** Every save appends the state as one line and the last line is the state, so a host that closes a window per run — a schedule, a command — carries the standings, the teachers' qualification, the releases already asked about and the pending demotions to the next run, and an approval given in another process commits against what the close kept. Until now the only `IWindowCloseState` was in memory, and such a host started every window from an empty state. A line a crash cut short is skipped (the close that was being saved did not happen; run it again).
- **A window can be tightened between its closes.** `WindowClose.Tighten` (and `WindowCloser.TightenAsync`, which reads the running window from the stores) looks at the window that is still filling and does the tightening a close would — sooner. The running window starts at the last close (`WindowCloseState.ClosedAt`, written by every close). The number of looks is declared (`WindowTightenInput.Looks`), and each look and the close judge at `TrustLedger.ConfidenceForLooks(looks + 1)`, so the window's chance of a bound-based tightening (agreement shown low, miss rate shown high) of a tier that meets its bar stays within the family confidence; the rules that read no bound (a seen miss on a stable tier, drift, a teacher shown unqualified) act when seen, so looks bring them forward. A look past the declared number is refused, and so is a snapshot in force that disagrees with the kept standings. A look commits a demotion in the kept state at once, reports when production must be put back (`RollbackRule.Demands`, once a window, from the standing the window began with), withdraws a release waiting for approval, and returns the snapshot in force with only the moved entries re-issued (same issue time and expiries). A teacher shown unqualified in the running window tightens the tiers it teaches; its qualification is left to the close, and so is a tier whose version changed (rechecks carry no version, so the running window cannot tell the versions apart). `WindowCloseInput.LooksBetweenCloses` tells the close how many looks the window had — it is refused if fewer than were taken, or if its window does not start at the last close — and the close counts a demotion made by a look toward retraining (`RetrainSignals.Demoted`), once. `WindowCloseState` gains `ClosedAt`, `Demotions`, `DeclaredLooks` and `LooksTaken`; a state kept before this loads with none, and can be looked at once it has been closed again. A must-catch miss seen at recheck probability 1 is counted exactly, so its miss-rate lower bound is 1/(1 + caught): at an early look, with few decisions caught, it demotes the slice to shadow — as the close would on the same evidence, only sooner and so more often.
- **`TrustLifecycle.Release` and `SliceWindow` take a separate tightening cell** (`tightenCell`, `SliceWindow.TightenWindow`), so a close can tighten at the confidence of all the window's looks while its release test keeps the fixed-sample cell. Null judges both on the window, as before; the new parameter is optional, so callers compile unchanged but must be rebuilt.
- **`EvaluateAsync` evaluates an image-anomaly model on a folder.** `MLoopEvaluationRequest.NormalClass` names the subfolder of normal pictures (sent only when set, so a server before MLoop 0.55 still takes the body), and `MLoopEvaluation.NormalClasses` / `AnomalyClasses` say which subfolders were scored as which. A picture model's `TestDataPath` may be a folder (MLoop 0.55 or later); the confusion counts of text and image classifiers come through `Confusion` as a table classifier's do.
- **`IMLoopClient.CancelJobAsync` cancels a training job** (MLoop `DELETE /jobs/{id}`, MLoop 0.55 or later). It returns the job as the server answered — a running job keeps reading `running`, with the new `MLoopJob.CancelRequestedAt`, until it stops and reads `cancelled` — or `null` for an unknown job; a job already deciding its promotion completes, and the server's `409` comes back as an `MLoopClientException`. An implementation of `IMLoopClient` adds the member.

### Changed

- **The README opens with a first adoption** — a model served by MLoop as the lowest tier, routed, recorded, closed weekly over JSONL stores and approved — the code of the reference run CI drives against a real `mloop serve`, and the three settings that decide the first weeks (MLoop's per-caller request limit, how long a snapshot lives against how often you close, what miss limit a window's must-catch items can show).
- **The README says when an approval reaches the router, and how often to close.** An approved release is issued by the next close's snapshot — the close allocated the window's rechecks for the standing it kept, so a snapshot patched between closes would spend rechecks nobody budgeted (`TrustController`'s remarks said "issues again", now "the next close issues it"). A site whose snapshot is past `IssuePolicy.HardLife` fails closed, so close at least as often as a snapshot lives.
- **The README says how to tighten between two closes** — with the step above, and that eligibility for a release is read from the last close, not from the window still filling.

### Fixed

- **`HttpMLoopClient.GetJobAsync` reports a job's status in the documented words.** `MLoopJob.Status` is documented as "queued", "running", "completed", "failed" and `TrainAsync` answers "queued", but `GetJobAsync` passed the server's own spelling through ("Running", "Completed", "Failed"), so a caller waiting for "completed" as documented never saw the job end (HoneAI's own `ModelLifecycle` compared without case and was not affected). The status is now lower case. If you compared against "Completed", compare against "completed".
- **A window in which the rechecks saw a must-catch miss is no longer released on `TrustTargets.HiddenMustCatchLimit`.** The limit (L) is documented as the hidden must-catch decisions a window may have, but the release counted the seen misses in it too: with nothing caught (π = 1), one seen miss and L = 8, `TrustLifecycle.Release` moved the slice from shadow to active, and `Tighten` on the same window put it back (miss rate lower bound 100%). Such a window is now judged on the miss rate alone, and the reason says that the allowance covers only misses the rechecks did not see. Windows with no seen miss release on L as before. If you set L to tolerate seen misses as well, this changes your releases.
- **A model lifecycle whose training job was cancelled ends as failed** instead of polling a job that will never run again: `cancelled` is a terminal job status beside `completed` and `failed`.

## [0.21.0] - 2026-11-30

### Added

- **The window-close driver takes a sample of the sent-up decisions.** `TrustLedger.Compute` reads such a sample since 0.20.0, but `WindowClose` took only the count, so a consumer that queued settled and sent-up decisions together and closed its windows with the driver had to pass the seen ones as that count — the inflated rate the sample exists to remove. A slice now says so with `WindowSlice.SentUpSampled`; its sampled judgments come in as `WindowRecords.SentUp` (`PreviousSentUp` for the stretch before), or through the new `ISentUpRecheckStore` port (`InMemorySentUpRecheckStore`, `JsonlSentUpRecheckStore`) given to a new `WindowCloser` constructor. The declaration decides how the slice is computed, not the presence of records: a window that reached no sent-up decision is a sample that saw nothing, not a count of zero. A caught count on a declared slice, judgments recorded for a slice that does not declare a sample, and a declared slice on a closer with no store are refused. A teacher's change of version is read from its judgments of both kinds. Additive: a slice that does not declare a sample closes as before, and no existing signature changed.

## [0.20.0] - 2026-11-27

### Added

- **A miss rate when the tier above judges what was sent up only by sample.** `TrustLedger.Compute` took the sent-up decisions the tier above confirmed as a count, which assumes it judged every one of them. With one blind queue over a tier's settled and sent-up decisions alike — a judge who comes when they can — passing the seen ones as that count mixed misses weighted by 1/π with unweighted confirmations and inflated the rate (one miss and three confirmations seen at π = 0.2 gave 0.625 where the sample says 0.25). The new `sentUp` argument takes the sample of sent-up decisions (`SentUpRecheck`, a type of its own so none can enter the settled rechecks), and the bounds are chosen by the probabilities alone: the window's counts when everything was judged, an exact one-sided binomial bound on the share of must-catch decisions seen that were settled when one probability below 1 covers both, and each count bounded exactly at half the error level when probabilities are mixed (it holds its level and is wide). In a Monte Carlo of the three the one-sided coverage was 0.97 or more at 95 %, failed judgments included. `PoolItem.SentUp` pools a sent-up decision in the same queue, and `PoolAccount.SentUp` gives those apart from `Records` at the same reach; `LedgerCell.SentUpRechecks` says the cell was computed this way, and `LedgerCell.Caught` is then the estimate. A count and a sample together are refused, as is a knob sub-sample with a sample. `TrustController.Exposure` of such a cell is its `MissesUpper` (the product it uses with a count would not be a bound over an estimate). `WindowClose` still takes the count. **Recompile against this version:** `TrustLedger.Compute` gained a parameter, which changes its signature for compiled callers (source that calls it keeps compiling).

### Changed

- **`IMLoopClient` says which exceptions mean «no answer».** `ModelLifecycle` keeps a run going after a call that got no answer and ends it after any other failure, and it tells the two apart by exception type — which only its own source said. The interface documentation now lists them (`HttpRequestException`, `TimeoutException`, a cancellation carrying a `TimeoutException`, `MLoopClientException` 5xx / 408 / 429), for implementations that do not go over HTTP: a database provider's `DbException`, transient or not, is not one of them and has to be translated. Corrected with it: the README said any unanswered call leaves the run going, but the sample export and the training submission are never repeated and a failure there ends the run; and an outdated note that MLoop's packages are not on NuGet is gone. No behaviour change.

## [0.19.0] - 2026-11-23

### Added

- **`MLoopTrainRequest.Portable` asks the server for a model that exports to ONNX, and `MLoopJob.Portable` says whether it did (MLoop 0.52+ `POST /train` `portable`).** A consumer that trains through `IMLoopClient.TrainAsync` could not request one: the field existed on the server's request but not on the client's type, so a model that featurizes a free-text column was refused at export and the only way out was to bypass the client for training. `Portable: true` is sent as `"portable": true`, an explicit `false` as `false` (it overrides a project definition that says portable), and unset leaves the field out — the request is then what it was before this member. `GetJobAsync` reads the job's `portable`, which is the server's echo of the request's field — `true` after a `Portable: true` request means the server took it, `null` means the server does not report it (before 0.52 an unknown request field is ignored), so a caller that asked for a portable model can tell an old server from a new one. `false` means the request did not ask; it does not say the experiment is not portable (the project's definition for the model may still make it so). **Recompile against this version:** both records gained a trailing positional member, which changes their constructors and `Deconstruct` (named and positional construction in source keeps working).

### Fixed

- **A call to MLoop that ends in an exception no longer settles a `ModelLifecycle` run as `failed`.** The run was driven by one rule — any exception from the client is the run's failure — so a connection that dropped for a moment while `GetJobAsync` polled a job that kept training (or `PromoteAsync` / the gate's own evidence call) turned a successful training into a run `ResumeAsync` could not revive, though the class is documented to continue «after a restart, days later». Now an error that says nothing about what was asked — no answer (`HttpRequestException`, a timeout) or the server asking to be tried again (5xx, 408, 429 as `MLoopClientException`) — leaves the run where it was (`running`, or `waiting_review`), and the next `ResumeAsync` repeats the stage. The trail tells it from a failure: a `retrying` step carrying the latest reason (consecutive failures of one stage are one line, not one per tick). An answer is still a verdict: a job MLoop reports as `failed` or no longer knows, a refusal (4xx, e.g. the quality gate's 422), and an exception that is a bug rather than an outage still end the run as `failed`; cancellation still propagates. A run that retries keeps going for as long as the caller resumes it — a consumer that wants to give up reads `LifecycleRun.UpdatedAt` and the `retrying` step.
- **A promotion that has to be repeated is not made twice.** What production held is now taken and saved before `PromoteAsync` is called (a `running` step on the trail until the outcome replaces it), a verdict to promote that is already on the trail is not asked of the gate or the reviewer again, and a promotion begun earlier whose answer never came is checked against production first: if the server did promote, the run records it instead of promoting again — repeating it would have recorded the experiment as replacing itself and a rollback would have put back the same model.

## [0.18.0] - 2026-11-19

### Added

- **`IMLoopClient.UploadDatasetAsync` and `DeleteDatasetAsync` put a training file on the MLoop server and take it off again (MLoop 0.52+ `POST /datasets`).** `MLoopTrainRequest.DataPath` is a path inside the server's project, so a client on another machine had no way to hand the server its data: the file had to be written into the server's folder by some other means first. `UploadDatasetAsync(new MLoopDatasetUpload(fileName, stream, task))` sends the bytes (the file's name decides table or zip; naming the task has the server check the shape now) and answers an `MLoopDataset` whose `DataPath` is what `TrainAsync` takes. `DeleteDatasetAsync` answers `false` when there is no such upload and fails with the server's reason while a job trains on it. **Breaking for a type that implements `IMLoopClient`** (two members added) — there is no default body to inherit: a fake that never uploads throws `NotSupportedException` from them.
- **`WindowClose.Run` closes a window in one call.** The ledger cell of every tier in every slice is computed from the recorded rechecks, each teacher is judged on its plants (`TeacherPolicy` — the recall floor and the margin that keeps a teacher on the line from flipping), a change of a teacher's version is read from the recheck records themselves, the lifecycle moves and the snapshot is issued (`TrustController.Close`, unchanged), and each learning tier's retraining is decided (`RetrainPolicy.Decide`, with the window's drift and demotions added to the signals). It is a pure function of the evidence, the kept state and what people set: no model is called, no clock is read, no threshold is invented, a release still waits for a person unless `AutoRelease` is on, and the same inputs give the same result. A learning tier counts as demoted only when a slice of it moved down within the same version of the tier — a restart on a new version is not a demotion. `WindowCloser` reads the stores, calls it and keeps the state (`IWindowCloseState`, `InMemoryWindowCloseState`); after a person approves a release, `WindowCloser.ApproveAsync` (`WindowCloseState.Approve`) keeps the standing it would become and refuses a release that is not waiting or whose slice has moved on since. Hosting and scheduling stay with the consumer, as does starting a run (`IModelLifecycle.StartAsync`). A release already put in front of a person is not asked again: the kept state remembers it (`WindowCloseState.Calls`), `WindowCloseResult.ToAsk` lists only the releases this close is the first to judge, a person's refusal is kept by `WindowCloseState.Reject` / `WindowCloser.RejectAsync` and holds while the evidence proposes exactly that release, and the memory is dropped when the slice no longer awaits it, so a release that comes back is a new question.

## [0.17.1] - 2026-11-16

### Changed

- **`HoneAI.Agents` builds on `IronHive.Agent` 0.82.0** (was 0.81.0). No API of this package changed; a consumer that pins `IronHive.Agent` itself moves to the same version.

### Fixed

- **`IMLoopClient.TrainAsync` leaves `labelColumn` and `task` out of the request when `MLoopTrainRequest.Label` / `Task` are not set.** They were sent as empty strings, which `mloop serve` read as a column named «» — every image-task run failed with `Could not find input column ''`. An unset field is absent, like the request's other optional fields, and the project's `mloop.yaml` (then the task) decides.
- **A training that is still queued or running when `ModelLifecycle`'s polls run out leaves the run `running` instead of `failed`.** `ResumeAsync` polls the recorded job again, as its documentation says; a training behind a worker that takes longer than `maxPolls` × the poll delay could not be resumed. A job that failed, or that MLoop no longer knows, still ends the run as `failed`.

## [0.17.0] - 2026-11-09

### Added

- **A teacher's standing can be measured for one version of it.** `TeacherLedger.Compute` takes an optional `tierVersion` and the cell it returns names it (`TeacherCell.TierVersion`). Without it a cell pools every version the tier's plants were judged under, so a window that spans a version change counted the old version's plants as the new one's: with 200 plants the old version caught and 20 of which the new one caught 8, the pooled cell qualified the new version at a floor of 0.8 while its own cell did not (and showed it unqualified). A record written before versions were kept belongs to no named version. Nothing changes for a caller that does not pass it.

- **`SeatDecisionRecords.From` reads an agent's decisions in a role it plays in place of an expert (`AgentRole`) into the records the trust ledger and the lifecycle already read.** `SeatDecision` is a decision with the review a person gave it (`SeatReview`: approved, corrected, rejected or unanswered), the probability it was drawn for review with - recorded before the person saw the proposal - and whether the person decided before seeing it. The seat is the tier (`seat:<role>`), the task the slice, the seat's version the tier's version; approval is agreement, a correction or rejection disagreement, no answer a failure of the tier above, and the rejection of a decision that could not be undone a must-catch the seat missed. A review given with the proposal in view is not counted by the ledger, and the record names a kind of checker, never an individual.
- **A tier's standing falls back when the tier that rechecks it changes version.** The standing was earned on the old teacher's rechecks and nothing yet says the new one would have judged the same, but the lifecycle only knew a teacher shown unqualified. `RecheckRecord.CheckedByVersion` (kept from now on, null before) names the version of the checking tier - set by `RecheckRecords.From`, `FromShadow` and the recheck pool (`PoolResponse.CheckedByVersion`; `PoolAnswers.Response` and `Unsure` take it as an optional last argument, and `PoolAnswerRouting.Route` passes the checker's). `TeacherVersions.Changed(previous, current)` reads off the records whether a teacher has a version its earlier records never had, and `LiveSignals.TeacherVersionChanged` tightens as `TeacherDisqualified` does: stable falls to active at once, an active tier's run toward stable starts over, shadow is untouched. It is not a judgment against the new teacher. Records without a version, a first stretch of evidence and a teacher added beside the old one give nothing to compare and are never a change.
- **`MloopToolPolicy` and `PolicedMloopToolProvider` (HoneAI.Agents) limit what an agent can call, by structure and not by its prompt.** Opt-in; without a policy every tool is offered as before. `WithoutTrainingOrPromotion` leaves out `mloop_train`, `mloop_auto_train`, `mloop_quick_start`, `mloop_promote` and `mloop_rollback`; `AllowOnly(...)` offers only the named tools (a tool added to mloop-mcp later is not offered); `ForbidArguments(tool, ...)` takes an argument out of a tool's schema and refuses a call that sets it (`false`, `null` and absent are not set) with a message the model reads, running nothing. Limits on arguments are applied here, on the client: an MCP server publishes one schema for every caller. A policy that leaves no tool is refused, as an agent without tools already is.
- **`PoolAnswerRouting.Route` sends one judge's answer to everything it feeds, in one place.** Given what was shown, who judged, what they did (`PoolJudgment`: `Answer`, `Pass` or `CouldNotTell`) and what the consumer holds to judge it against (`PoolAnswerBasis.ForRecheck` / `ForPlant` / `ForRepeat` / `ForSecondOpinion`), it returns a `RoutedAnswer` with the pool response, the blind judgment, the measurement the purpose calls for (`PlantRecord`, `RepeatRecord` or `DoubleCheckRecord`) and, for an answered recheck, the answer a label is confirmed from - stamped with the tier and the person, which is what ties a person's own repeat to their label. A judge who could not tell yields the response only: it is not counted as a pass, measures nothing and confirms nothing. A basis made for another purpose than the item was shown for is refused, and so is a repeat by another judge or a second opinion by the same one. It is built from the four `PoolAnswers` functions, which are unchanged; the label's sampling weight still comes with the window (`PoolAnswers.ReachedDraw`).
- **A teacher's qualification has a margin, and losing it tightens the tier it taught.** `TeacherLedger.Qualifies(cell, minimumRecall, margin, wasQualified)` qualifies a teacher at the floor and keeps it until the lower bound is under the floor less the margin, so a teacher on the line does not flip with every window (a window with no must-catch plant changes nothing). `TeacherCell.RecallUpper` (the most the plants allow, failed plants counted as caught) and `TeacherLedger.Disqualifies` say when a teacher is *shown* unqualified — even that most is under the band — which is not the opposite of not qualifying: a teacher with few plants is neither. `LiveSignals.TeacherDisqualified` carries it to `TrustLifecycle.Tighten`: a stable tier falls back to active, where it is rechecked at the active rate, and an active tier's run toward stable starts over; tightening does not wait for approval. Without the signal (the default) nothing changes.
- **`RetrainPolicy` can read two more things, both off until asked.** `MinimumEvaluationRows` with `RetrainSignals.NewEvaluationRows`: a run the promotion gate would refuse for want of held-out rows (`EvidenceCriteria.MinimumRows`) is not started, however many labels there are to train on. `ShortcutsAfterRefusal = false` with `RetrainSignals.ConsecutiveRefusals`: once the gate has refused the last run, a stale or demoted model no longer retrains on any new label — the amount that just lost is not tried again — and waits for `MinimumNewLabels`. A signal that leaves the new fields unset, or a policy that leaves the new options at their defaults, decides exactly as before.
- **`MLoopImagePredictionRequest.ScoreThreshold`** - ask an object-detection model for the boxes scoring at least a given value (MLoop 0.49+ `?scoreThreshold=`; above 0 and at most 1, validated before the request). `null` is the server's own operating point (0.5), as before. A detector trained by MLoop 0.49 keeps every box down to 0.05, so a judge that ranks or filters boxes itself can now see the lower-scoring ones; another task ignores the value and a server before 0.49 answers at 0.5.

### Changed

- `HoneAI.Agents` depends on `IronHive.Agent` 0.81.0 (was 0.77.0).
- **`LatentTruth.Estimate` starts from the items of known truth when there are any.** The judges that answered some of them are fitted on those items alone and the other items are read through them before the rounds begin; it used to start from the vote share on every item, so judges that answer nearly everything and share a lean began as the truth and a handful of known items could not pull the estimate out. On simulated grades (three such judges, four sparse ones, one of them leaning), the leaning judge came out worst in 6 to 11 of 20 runs from the vote share (18 in one setting) and in 19 to 20 from the known items, in each of nine settings; with 5 known items, 17 to 19 of 20 against none. Without known items nothing changes. The accuracies it reports were still less exact than the plain share of known items each judge answers right, which the remarks on `LatentTruth` suggest comparing.
- **`LatentTruth.Estimate` runs up to 2000 rounds (was 200) and reports how far it was from still.** On inputs of around ten thousand labels where one judge answers few items and the others share a lean, the EM needed 200–540 rounds, so the old limit cut a third of the runs off and `Converged` read false although every judge's accuracy had settled to the third decimal. `LatentTruthEstimate.FinalMovement` is the largest change of an item's posterior in the last round (at most `Tolerance` exactly when `Converged`), and the remarks on `LatentTruth` now say when the estimate is not to be trusted: with no known items, a dense block of judges that agree decides the answer, and a judge that leans the other way can rank best. Both types are experimental; a `LatentTruthEstimate` built by hand needs the new member.
- **The trust ledger counts only the rechecks whose checker did not see the answer it checks.** `RecheckRecord.Blind` was set (a recheck is blind by default, and `RecheckRecords.From` refuses a shown one) but `TrustLedger.Compute` never read it, so a record stored with `Blind = false` — a person approving a proposal in front of them, say — counted as agreement. A checker who saw the answer agrees with it more often than one who decided alone, and release is judged on the agreement the checker reached alone. Every record HoneAI itself makes is blind, so nothing it produces changes; a consumer that stores shown reviews in the same store now sees them left out of the cell, not counted as evidence.

## [0.16.0] - 2026-11-02

### Added

- **`UpperTierShare.Curve` reports how the share of decisions that reach the tiers above the first changes over time.** From the recorded provenance (`ProvenanceRecord`s), per window of a length you choose counted from an origin, optionally for one slice: the decisions, how many climbed above the first tier (`Escalated`), how many the first tier settled that were drawn for a recheck (`Rechecked`), the calls to upper tiers (a shadow answer is a call), and the `Share` and `CallsPerDecision` they give. It is a report to show a team how much work the first tier has earned, not a target: standing is earned slice by slice from evidence, and a new slice or a new version of a tier climbs back up, so the curve may rise as well as fall.
- **A tier can hand up a decision by its expected loss, not only by its own confidence** (`PolicyEntry.AbstainExpectedLossAbove`). `AbstainQuantile`
  ranks answers by the judge's confidence alone, so a decision that would be costly if wrong but that the judge is sure of settles anyway. The
  line is on the expected loss - the decision's `SelectionSignal.Weight` times the calibrated probability the tier is wrong at its `Risk` (the
  calibration the entry's selection already carries): at or above it the router escalates the decision to the next tier instead of settling it.
  A decision with no risk, an entry with no calibration and an entry without a line settle exactly as before, so a consumer that gives no weights
  sees no change. `ExpectedLoss.Of` works the loss out; `ExpectedLoss.Line(losses, share)` gives the line that hands up a share of a slice's
  recent decisions, which the caller passes in `SliceWindow.AbstainExpectedLossAbove` (the controller carries it into the snapshot unchanged,
  and the canonical JSON gains an `abstainExpectedLossAbove` field only where it is set). The selection signal is asked once per decision, as
  before.

- **`TeacherLedger.MustCatchPlantsToQualify` sizes the planted must-catch items a teacher needs.** `Qualifies` judges a teacher by the lower bound on its
  must-catch recall, so too few plants leave even a flawless teacher "shown nothing" (twenty caught out of twenty cannot clear a 0.90 floor), and until now
  there was no way to say how many to plant. Given the recall the teacher is expected to have, the floor, the confidence and the power wanted, it returns the
  fewest plants from which the teacher qualifies that often and keeps doing so for every larger count (the exact bound moves in steps), or `null` when no
  count up to the cap does - always so for a recall no higher than the floor. At 95 % confidence and power 0.8: a floor of 0.90 needs 46 plants for a teacher
  that catches 99 %, 61 for 98 %; a floor of 0.95 needs 124 and 286. The count is for one cell: a cell pooled over slices cannot see a miss confined to
  one of them, so size the plants for each slice the teacher is to be trusted on.

### Changed

- **`TrustLedger.ConfidenceForLooks` uses Pocock's constant boundary instead of the union bound.** The looks of a window are the same rechecks
  growing, so they are correlated, and dividing the family risk by the number of looks spends only a third of it. The constant boundary keeps
  the same promise — the chance that an interval misses at any look stays within `1 − familyConfidence` — with the narrowest single width that
  does. In a simulation of twelve looks, a tier standing exactly on its tightening line was tightened in 3.6 % of windows (the promise is 5 %)
  against 1.7 % before, and a one-window drop of the agreement was caught 79 % of the time against 72 %. The signature is unchanged; the
  confidence it returns for two or more looks is lower than before (so the cell's interval is narrower and `TrustLifecycle.Tighten` acts
  sooner on the same rechecks), and for one look it is the family confidence. The looks are assumed equally spaced in rechecks. Above
  `TrustLedger.MaxExactLooks` (100) looks the union bound is still used.
- **The packages ship their XML documentation.** `HoneAI.Abstractions`, `HoneAI.Core` and `HoneAI.Agents` carried thorough doc comments in the
  source but never generated the `.xml` file, so IntelliSense and any reader of the package saw none of them - the meaning of
  `PoolResponseKind.Skipped` versus `Unsure`, or of `LabelOrigin.Voluntary`, was only in the source. The file is generated now and the
  build fails on a public member without a summary (the 37 that had none are documented, the parameter tags one method lacked are added and two `cref`s that pointed at nothing are fixed), so
  the documentation cannot fall behind the surface again.

## [0.15.0] - 2026-10-30

### Changed

- **⚠ Breaking: the agreement term of the recheck rate is sized by the release and tightening tests themselves.** `RecheckRate.Solve` and
  `RecheckRate.RechecksForAgreement` take a `LifecyclePolicy` (they need its margin ε) instead of `TrustTargets`. The sample was
  the one-sided test of a drop of δ below the promise; release judges the Wilson lower bound against `p0 + ε` and tightening the
  upper bound against `p0 − ε`, so that sample released a tier δ above the promise only about half the time (measured against the
  exact binomial: 0.52 at 0.98 with the old 326 rechecks). The window now needs the larger of `RechecksToRelease` (a tier δ above the
  release bar clears it with probability `Power`) and `RechecksToTighten` (a tier δ under the tightening bar is tightened with
  probability `Power`), with a continuity correction for the count — about 587 instead of 326 for p0 0.95, ε 0.01, δ 0.03, so
  recheck probabilities rise and small slices reach the ceiling more often. `TrustTargets.DetectableDrop` now means how far across
  its bars a tier must be to be seen. Migration: pass the policy where the targets were passed; budget pools sized against the
  old rates grow by about the same factor.
- **The agreement interval widens where the recheck draw was tilted away from the decisions that fail.** `TrustLedger.Compute` judged the Wilson interval on Kish's effective sample size, which reads only the weights; when rechecks were drawn mostly from the decisions that agree (a selection signal that points the wrong way), the ratio is noisier than that. In a Monte Carlo of 4,000-decision windows the interval then held the true agreement as seldom as 0.906 of the time instead of 0.95, and the lower bound a release is judged on lay above the truth in up to 4.2 % of windows (2.5 % stated). The interval now uses the smaller of Kish's size and the size the ratio's own linearized variance implies: in the same windows coverage is no lower than 0.939 and a lower bound above the truth in at most 3.6 % — closer, not exact (the variance estimate is itself noisy when a few heavy rechecks carry the weight). Equal weights, a draw tilted toward the failing decisions (already conservative: 0.95–0.99) and a window with no variation in its outcomes give the same bounds as before. `LedgerCell.EffectiveSampleSize` (the release condition) is unchanged.
- `HoneAI.Agents` depends on `IronHive.Agent` 0.77.0 (was 0.75.0); `Microsoft.Extensions.Logging.Abstractions` 10.0.14.
- `HoneAI.Core`'s package description says what the package ships now (the tier router, trust ledger and lifecycle, review store), not the pre-tier dual-check router; the doc comments on `PolicySnapshot`'s expiry times and on tightening say what the library does and what the consumer applies.

### Added

- **`AutoFreeze.Decide(events, policy, now)`**: the automatic reasons for the hold a person can also place on a slice (`SliceFreeze`) — consecutive rollbacks with no release between them, and repeated changes of the tier's version, counted over a window of time by the caller's numbers (`AutoFreezePolicy`). It is pure: the caller keeps the slice's events (`StandingEvent`: rolled back, version changed, released) and sets the answer on `SliceWindow.Freeze`; a slice a person already holds is the caller's to skip. The controller reads the hold as it reads a person's — a release is held back, a tier that gets worse is still tightened.

- **`TrustLedger.ConfidenceForLooks(looks, familyConfidence)`**: the confidence to compute a running cell at when `TrustLifecycle.Tighten` will judge it at several points of a window. Each look is a test; at the default 0.95, fifty looks at the same growing set of rechecks tightened a tier that kept its promise in 6.8 % of windows and one exactly at the tightening bar in 21 % (simulated, 583 rechecks a window); at the corrected 0.999 the same tiers were tightened in 0.2 % and 1.3 %. The correction is Bonferroni (`1 − (1 − family) / looks`) and conservative, since the looks share their rechecks. A window closed once (`TrustController.Close`) is one look and needs no correction.
- **`SnapshotExpiry.MayApply(snapshot, step, now)`** and `PolicySnapshot.IsSoftExpired` / `IsHardExpired`: the soft expiry a snapshot has
  always carried now has a reader. A release (shadow → active, active → stable) judged under a snapshot may not take effect at or
  after its soft expiry — it is judged again against a fresh snapshot — while a step that keeps or loses ground (staying, tightening,
  falling back) is never held back by an expiry. The controller releases in one place and issues a fresh snapshot each time, so the
  check belongs where a release that awaited a person's approval is finally applied; which approval path that is stays the
  consumer's. The router now reads the hard expiry through the same predicate.
- `RecheckRecords.FromShadow` — a decision settled by a tier above gives each tier that was in shadow for its slice a ledger record: the
  shadow tier's answer is checked against the settling tier's at probability 1 (knob `shadow`), with the settlement policy's agreement and
  must-catch rules, so a shadow window fills the ledger cell a settling tier's rechecks do and the shadow → active release can be judged on
  it without the consumer building the records. A decision settled unverified gives none.
- **`TrustTargets.HiddenMustCatchLimit` — an absolute allowance for a slice where the tier above caught no must-catch decision.** The
  miss rate is a share of the must-catch decisions the slice has, so with none caught any miss at all makes it 1 and the slice could
  never be released, however many decisions it had. The allowance is the number of hidden must-catch decisions per window a person
  accepts there (default 0: unchanged). A window whose hidden count `LedgerCell.MissesUpper` (new; the count bound behind
  `MissRateUpper`) is shown to be at most the allowance meets the release condition, and the recheck rate's miss term becomes
  `ln(1/α) / max(m·C/(1 − m), L)`. Where decisions are caught, the larger allowance applies.
- Propagated labels — a person's answer to one decision of a cluster, spread to the cluster's others. `ClusterPropagation.Assess`
  judges a cluster from the decisions a person checked beside the representative against a `PropagationPolicy` (the fewest
  decisions to check, the agreement required, the cap on the weight — none has a default); `ClusterPropagation.Propagate`
  makes the `LabelOrigin.Propagated` label of a passing cluster for another decision. It teaches and never measures: training
  share only (a decision the split holds out takes none), weight = the representative's trust × the checked agreement
  (`ConfirmedLabel.Purity`), capped, with no π; it is not spread again, the feedback source ends with `(propagated)`, the
  manifest counts it under `ByOrigin`, and `LabelConfirmation.Supersedes` lets a label someone judged replace it and never
  the reverse.
- `PoolResponseKind.Unsure` and `PoolAnswers.Unsure` — a judge who saw a pooled item and could not tell. The item counts as
  reached (`PoolReach.Reached`, so the reach rate), is no failure of the tier above and leaves no recheck record;
  `PoolReach.Unsure` counts them.

### Fixed

- **`IMLoopClient.PredictImagesAsync` reads an image-anomaly model's answer.** Such a model answers per image under `images` (a distance
  `score`, the scored crop and the patch distances), not under `predictions`, so the call failed with "answered 0 predictions". Each image
  is now one prediction whose outputs are that row, with a confidence of 0: the score is a distance, not a probability, and reading it as
  one would call the worst image certain. The caller compares `score` with a threshold of its own.

## [0.14.0] - 2026-10-27

### Changed
- **Breaking** (source): `IModelLifecycle.RollBackAsync(runId, reason, by = null, cancellationToken = default)` — `by`
  sits before the cancellation token, so a caller that passed the token positionally as the third argument names it
  (`cancellationToken: ct`). An implementer of `IModelLifecycle` takes the same parameter.

### Added
- Probe adapters — how a drawn probe is put to a judge, the part that differs by kind of judge (the selection,
  `ProbeSelector`, is one for all). `IProbeAdapter<TValue>` accepts a candidate (its target and method) and puts a
  drawn probe; `ProbeDispatch.RunAsync(plan, adapters)` puts every drawn probe to the first adapter that accepts it and
  says what became of each (`ProbeDelivery`: `Judged` with the verdict, `Queued`, or `Declined` with the reason).
  `MachineProbeAdapter` puts a probe to a tier of a `TieredRouter` on the spot — the blind `RecheckAsync`, or
  `RecheckShownAsync` with the answer the consumer says to show for an anchoring probe; what the result is for (a recheck
  record, a repeat pair, a plant, a double check) follows the probe's method. `PoolProbeAdapter` sets a recheck or a plant
  in the recheck pool at the π the selector drew it with, for a judge that comes when it comes (`ProbeSubject` carries the
  tier measured, when it was decided, where the input is, when the item expires — the pool's reach accounting and the
  ledger's 1/(π·r) then count it as any pooled item). A repeat and a second opinion are made from answered items by the
  session's mix and an anchoring probe shows another's answer, so the pool does not accept them. A drawn probe nobody puts
  is `Declined`, not dropped (`ProbeRun.Declined` counts them per pool and method): it was drawn at π, so it counts as
  not reached. A judge's capacity is the pool's budget (`ProbePolicy.PoolBudgets`) plus whether the answer comes back at
  once or later; adding a tier to the ladder is a tier and, for a new kind of judge, an adapter.
- `LabelConfirmation.Volunteer(…)`: a person's own correction of a decision nothing drew for recheck. It has no π, and a person
  fixes what they see wrong — the corrections are a sample of the errors, not of the decisions — so the label
  (`ConfirmedLabel.Origin` = `Voluntary`) teaches and never measures: it is in the training share at a weight capped by
  `LabelAdmission.VoluntaryWeightCap` (1 by default, one ordinary example; never divided by a probability it does not have),
  a decision the split holds out for measuring takes none (`NotAdmitted`), and it is told apart on the feedback source
  (`… (voluntary)`) and in the manifest (`TrainingSetManifest.ByOrigin`) so it is not counted with the person's measured
  trust. A decision that did have a π (it went up, or was drawn) stays `Decide`'s, at its weight. `ConfirmedLabel.Weight`
  is now `min(…, WeightCap)`; `WeightCap` is null — no change — for every other label.
- `TrainingSizeCurve.Recommend(curve, higherIsBetter, confidence)`: how large a training set needs to be — the smallest
  size from which no larger measured one is significantly better on the held-out share (one-sided, `confidence` 0.95 by
  default, from each point's standard error). A curve still rising at its largest point says so rather than inventing a
  plateau. Nothing sizes a set unless a consumer asks.
- `MetaMaskMeasure` (experimental, off unless used): whether a teacher leans on an input's metadata. Judge an input
  again with one piece of its metadata masked (the masking is the caller's — HoneAI does not know which part of an input
  is metadata) and pair the two blind judgments (`MetaMaskMeasure.Pair` → `MaskedPairRecord`). `Compute` counts, per
  metadata value and answer, a = the original said it and the masked one did not, c = the opposite, and gives the exact
  McNemar p-value (`AnchoringMeasure.McNemarExactP`) with a Bonferroni correction over the cells tested. A cell says
  *where* the teacher leans on the metadata, not that it is wrong — metadata can rightly bear on the answer — and
  nothing here changes a teacher's qualification.
- `ProbeSelector.Select(candidates, policy, version)`: one selection policy for every judge and every method. A
  `ProbeCandidate` is an item put to a judge (`Target`) by a `ProbeMethod` (recheck, double check, repeat, plant,
  anchoring) from a pool, with a `Value` the consumer computes (risk, disagreement, a new slice, impact, miss exposure,
  staleness); the plan gives each its probability π and a replayable draw (a hash of the item, method, judge and plan
  version). Probabilities are proportional to value within a pool and method, floored (`MinimumProbability`, never
  zero), capped at 1 with the excess spread over the rest; a pool's budget is shared between methods by `MethodShares`
  or equally. π is the method's own — a ledger counts each method on its own denominator. Weighting the drawn probes by
  1/π estimates the whole, whatever the priority. Running a probe stays the caller's (a call for a model, a card in a
  person's queue).
- `FreezablePromotionGate`: wraps a promotion gate and holds a promotion it would grant while the candidate is frozen
  (`SliceFreeze`) — the run waits and goes through once the hold is lifted. The wrapped gate is still asked, so a review
  can be decided during the hold; a refusal passes through. A new version into production is a release, like the ones
  the controller's freeze stops.
- Who decided a step: `LifecycleStep.By` and `PromotionVerdict.By` (the review's `ReviewerKey`) are recorded on the
  review step of a run, `RollBackAsync(…, by:)` on the rollback step (and as the provenance's `JudgedBy`), so a person's
  act and the lifecycle's own are told apart on the trail.
- A person's freeze on a slice: `SliceWindow.Freeze` (`SliceFreeze { By, At, Reason, MinimumRate }`) makes
  `TrustController.Close` stop *releasing* it — no move toward active or stable, no window counted toward stable (so no
  approval is queued either), and a stable slice is rechecked at no less than `MinimumRate` (the extra counts in the
  pool's spending, `RateSetBy` says `freeze`). Tightening is never held: a frozen slice that gets worse is still demoted
  and rechecked more. The window is judged as usual and the step says what it held (`SliceOutcome.Held` / `Freeze`,
  `ControllerStep.Frozen`). The caller keeps the freeze and lifts it by no longer passing it.
- Repeat consistency as an admission rule: `LabelConfirmation.Decide(…, repeats:)` takes the repeats made of the decision
  (`RepeatConsistency.Pair`), and a label whose confirming judge did not hold its own answer on one
  (`RepeatRecord.Consistent` false) is trusted at most `LabelAdmission.UnsteadyTrustCap` (whatever the trust basis) or,
  with `RefuseUnsteady`, kept out — the next admitted judge stands, or `NotAdmitted` says why.
- `TrainingSetSelector.Select(…, priority:)`: active selection — when a limit forces a choice, the labels worth most are
  kept with the higher chance. `priority` is each label's worth relative to an ordinary one (1); a group that has to be
  thinned is drawn at a fixed size by a systematic draw in hash order, with inclusion probabilities proportional to it
  mixed with an even share (`TrainingSetPolicy.PriorityUniformMix`, 0.1 — a signal that ranks badly costs little and no label
  falls to zero), so the same labels and policy still give the same set. Each label's own chance is its keep probability:
  with `Compensate` the labels kept still stand for the ones left out (an unbiased count of the whole), and the manifest
  says `Prioritized`. `TrainingSetSelector.PriorityFrom(selection, signalOf)` takes it from the selection fitted for the
  recheck (`SelectionScore.Priority` — the rule that sets the recheck rate): the decisions most likely wrong are the ones
  most worth learning from. Nothing is prioritized unless a consumer passes one.
- `TrainingSetSelector.Select(labels, policy)`: the training set picked from the labels that stand, by a
  `TrainingSetPolicy` — at most N labels per unit (`MaxPerUnit`, near-duplicates), per slice (`MaxPerSlice`) and in all
  (`MaxLabels`, shared out between slices in proportion after the `MinPerSlice` floors). Each limit thins a group by the
  labels' hash order, so the same labels and policy give the same set. A cap rebalances the set; with `Compensate` the
  labels kept carry their keep probability (`ConfirmedLabel.SelectionProbability`, `Weight` divides by it) and still
  count for everything they stand for. The manifest records what was offered, what was left out by reason, and whether
  the set was compensated.
- `MLoopPredictionRequest.Experiment` / `MLoopImagePredictionRequest.Experiment` (MLoop `POST /predict?experiment=`): a
  candidate experiment answers the same input while production keeps serving — the shadow tier's prediction. The result
  names the experiment that answered (`MLoopPredictionResult.Model`); `HttpMLoopClient` refuses an answer from another
  model or one that names none, which is what a server that does not read `experiment` returns. Nothing changes without it.
- A split key for the held-out split: `LabelConfirmation.Decide` / `Settle` take `splitKey` (the same one at both calls),
  and `LabelSplit.Assign` deals by it instead of the decision id — every decision with one key (the same normalized
  input, document or session) falls in one share, and q is the probability of the key. Without a key the deal is
  unchanged. `ConfirmedLabel.SplitKey` / `Unit` carry it; `LabelSplit.KeyKind` names what the keys are, and
  `TrainingSetManifest.SplitKeyKind` / `Units` record it (`TrainingSets.Compare` reports a different kind of key as a
  changed split). `TrainingSets.Summarize` counts labels and independent units of each share and warns of a key with
  labels in both shares or a held-out share with too few units. Keep a key inside one slice.

## [0.13.0] - 2026-10-27

### Added
- Held-out labels for measuring the learning tier: `LabelSplit` (a share of decisions, overall or per slice, under 1)
  passed to `LabelConfirmation.Decide` / `Settle` sets `ConfirmedLabel.Share` (`LabelShare.Training` / `Evaluation`)
  and `ShareProbability` q, fixed by a hash of the decision id — every label of a decision lands in the same share.
  `Weight` is now trust / (π · q) (unchanged without a split: q = 1). `LabelShareSink<T>` routes each share to its
  sink; `MLoopFeedbackSink<T>` refuses a held-out label, so a model is never trained on what it is measured against.
- `LabelConfirmation.Supersedes(previous, next)`: whether a later label for a decision replaces the one already sent
  — a consensus over any one judge, otherwise the more trusted (on a tie, measured over default trust, then the later).
  MLoop counts the most recent feedback of a prediction, so a less trusted label sent later would win there.
- `LabelAdmission` (passed to `Decide` / `Settle`): which confirmations become labels — `Qualified` (a judge that may
  confirm at all, e.g. a teacher whose must-catch recall clears the floor), `DefaultTrustCap` (an unmeasured judge's
  default trust held under a cap) and `MinimumTrust`. A judge kept out cannot confirm; with none admitted, the new
  `ConfirmationOutcome.NotAdmitted` says why.
- `TrainingSetManifest` and `TrainingSets.Manifest` / `Compare`: what a training run learned from — label counts by
  confirming judge, trust basis, slice and value, the time span, the held-out split and a SHA-256 of the contents —
  and what changed between two runs. `LifecycleRequest.TrainingSet` saves it with the run.
- `IMLoopClient.EmbedTextsAsync(MLoopTextEmbeddingRequest)`: texts to sentence vectors with a text encoder installed on
  the MLoop server (MLoop 0.46+ `POST /embed` with `{"texts": […]}`) — for comparing texts by meaning, in Korean and
  other languages. `MLoopEncoder` gains `Kind` (`image` / `text`) and `TokenizerSha256` (a text encoder's tokenizer,
  part of the space's identity); `MLoopEmbedding` gains `Truncated` (texts longer than the encoder reads).
  **Breaking for implementers**: a class implementing `IMLoopClient` itself (a test double) adds the method.
- `MLoopEmbeddingRequest.Patches`: `EmbedAsync` also returns each image's patch vectors (MLoop 0.46+
  `POST /embed?patches=true`) — `MLoopEmbedding.Grid` (`MLoopPatchGrid`) and `Patches` (`MLoopImagePatches`: the crop
  the grid covers in the image's own pixels, and one vector per patch, row by row). For a local difference one vector
  per image averages away, and where it is. A server that answers without patches is an error, not an empty grid.
- `MLoopEncoder.Preprocessor`: the revision of how MLoop turned the images into the encoder's input (MLoop 0.46+,
  `null` before). Vectors are comparable only when `Id`, `Sha256` and `Preprocessor` all match — the same weights give
  other vectors when it changes.
- `MLoopPredictionResult.Model` and `MLoopForecastResult.Model` (`MLoopModel(ExperimentId, Sha256)`): the MLoop model
  that answered, read from the response's `experimentId` and `modelSha256`. The experiment id names a model inside one
  MLoop project only; the SHA-256 is the same model wherever it is served, as an embedding's `MLoopEncoder.Sha256` is.
  `null` from a server that reports neither.
  Code that constructs either result recompiles unchanged (the parameter is optional); a binary built against 0.12
  must be rebuilt.

- Promotion gates: `ModelLifecycle`'s review stage is an `IPromotionGate` (`PromotionCandidate` →
  `PromotionVerdict`: promote, refuse or wait). `ReviewPromotionGate` is the person's review (what the `IReviewStore`
  constructor wires — unchanged behaviour); `EvidencePromotionGate` promotes a candidate shown no worse than production
  on held-out labels — the paired interval's upper end within a registered `EvidenceCriteria.Margin`, enough rows, and
  must-catch recall no lower than production's when `MustCatch` is named — and refuses otherwise. `LifecycleRun`
  gains `Metrics`, `Warnings` and `ProvenNoWorse`.
- `IMLoopClient.EvaluateAsync(MLoopEvaluationRequest)` (MLoop `POST /evaluate`: metrics, `MLoopConfusion` with
  `Recall(classes)`, and the paired comparison `against` another model) and `RollbackAsync(model, to)` (MLoop
  `POST /rollback`). **Breaking for implementers**, as `EmbedTextsAsync` above.
- `ShadowPromotionGate`: the candidate runs as a shadow version of the learning tier and is promoted once the trust
  lifecycle has released it in every slice it is watched in (from the standings the consumer keeps — with
  `AutoRelease` off, each release waited for a person); refused when it has not within `maximumShadow` of training.
- `IModelLifecycle.RollBackAsync(runId, reason)`: puts production back to exactly what the run's promotion replaced
  (`LifecycleRun.ReplacedExperimentId`, read before promoting), only while the run's model is still in production;
  the run becomes `rolled_back` (`LifecycleStage.Rollback`). `RollbackRule.Demands(before, change)` says when the
  ledger demands it — the same version tightened from active or stable to shadow. `LifecycleRun.TrainedAt`,
  `PromotionCandidate.TrainedAt`, `MLoopModelInfo.ExperimentId` (read from `GET /info`). **Breaking for implementers**
  of `IModelLifecycle`.
- A recheck pool for judges that come when they come (a person, an expensive model in spare time): `PoolItem` (no room
  for any tier's answer), `IRecheckPoolStore` with `InMemoryRecheckPoolStore` / `JsonlRecheckPoolStore`,
  `RecheckPool.PresentAsync` (an order hashed from the decision and the session, a hold per reviewer) and
  `RecheckPool.AccountAsync` — a closed window's reached items as `RecheckRecord`s at π × r, r the reach of their tier
  and slice (`PoolReach`); unreached and expired items are left out, a pass (`PoolResponseKind.Skipped`) counts as the
  tier above failing. `SessionMix` mixes planted items (`PoolItemKind.Plant`), repeats (after `MinimumRepeatGap`) and
  second opinions into a session at set shares, shuffled with the rechecks (`PoolPresentation.Purpose` /
  `PoolResponse.Purpose` — a recheck answered once per item, the rest once per judge); `PoolAnswers` turns one answer
  into the response to record, the blind `RecheckResult` for `PlantRecords` / `RepeatConsistency` /
  `DoubleCheckMeasure`, and the draw (π × r) a label is confirmed with.
- `RetrainPolicy.Decide(RetrainSignals, now)`: whether to start a retraining run — enough new learning labels
  (`MinimumNewLabels`, by Kish's effective sample `RetrainSignals.EffectiveSample`), or a stale or demoted model with
  any new label; never with a run in flight, never within `MinimumInterval` of the last one — with the reason.

### Changed
- **Breaking**: the trust lifecycle's transition record `HoneAI.Trust.LifecycleStep` is renamed `StandingChange` —
  it shared its name with the model lifecycle's `HoneAI.LifecycleStep`, so code using both namespaces could not name
  either without qualifying it. Rename the type where you read `TrustLifecycle.Release` / `Tighten` results or
  `SliceOutcome.Step`; nothing else changes.
- `HoneAI.Agents` depends on `IronHive.Agent` 0.75.0 (was 0.71.0).

## [0.12.0] - 2026-10-24

### Added
- `IMLoopClient.PredictImagesAsync(MLoopImagePredictionRequest)`: classifies images by their contents against an
  MLoop image-classification model (MLoop 0.45+ `POST /predict` with `{"images": [...]}`) — one traced prediction per
  image, in the order sent, with MLoop's confidence. The client no longer needs a path the server can read.
- `IMLoopClient.EmbedAsync(MLoopEmbeddingRequest)`: images to vectors with an encoder installed on the MLoop server
  (MLoop 0.44+ `POST /embed`), with the encoder that made them (`MLoopEncoder`: id, version, SHA-256, dimension,
  normalized) — the key under which vectors are comparable.

### Changed
- **Breaking** for a class that implements `IMLoopClient` itself (a test double, another transport): it has the two
  methods above to implement. Callers are unaffected.

## [0.11.0] - 2026-10-23

### Added
- `JsonlProvenanceSink.ReadFromAsync(TextReader)` and `ReadFromAsync(Stream)` read provenance JSONL that is not
  a local file — a downloaded blob, a database column, an HTTP response — with the same rules as the sink's own
  file: lines written by 0.2.x read as the current contract, and a line cut short mid-append is skipped.
  `ReadAsync()` on a sink is now a thin wrapper over the same reader, so the rules cannot diverge between the two.

## [0.10.0] - 2026-10-23

### Added
- `MLoopTrainRequest` carries the rest of MLoop's `POST /train` options — `Balance`, `TimeLimitSeconds`, `Metric`,
  `TestSplit`, `MaxRows` — and `HttpMLoopClient` sends each only when it is set, so an unset one leaves the choice to
  the project's `mloop.yaml`. An application can now train through `IMLoopClient` exactly as it did with
  `mloop train --balance auto --time 120 --metric auc`.
- `MLoopJob.Promoted`, `KeptInStagingReason` and `StatusMessage`, read from `GET /jobs/{id}` (MLoop 0.42 and later):
  whether MLoop put the experiment in production, why it kept it in staging, why a job failed. `Promoted` is `null`
  when the server does not say — unknown, not «no».
- `ModelLifecycle` records why a training job failed (`StatusMessage`), and notes at evaluation when MLoop promoted an
  experiment the run asked to keep in staging (a server older than 0.42 ignores the request).
- `MLoopJob.Warnings`, read from `GET /jobs/{id}`'s `warnings`: MLoop's diagnostics about the trained model, such as a
  held-out score so near-perfect it may come from a leaked column. `null` from a server that does not report them.
  `ModelLifecycle` puts them in the evaluation step, in front of the reviewer.

### Changed
- The MLOps persona's rule against declaring normalization gives MLoop's current reason: its search scales features
  ahead of linear trainers itself, and trees do not need it.

## [0.9.0] - 2026-10-22

### Changed
- **Breaking: human review is stored state, and a lifecycle run is resumable.** `IHitlGate` awaited a decision in
  process memory, and `ModelLifecycle.StartAsync` held one call open from training through a review that can take
  days, keeping the run only in memory — a restart, or a review decided in another process (a queue worker trains, a
  web request approves), lost both. Now:
  - `IReviewStore` replaces `IHitlGate`: `OpenAsync` (idempotent — returns the review already open),
    `DecideAsync` (the first decision stands; `null` for an unknown id), `GetAsync`, `ListPendingAsync`; a
    `ReviewRecord` carries the subject, when it opened and when it was decided. `WaitForDecisionAsync` polls a
    store for a caller that holds a process for the review anyway. Reference implementations
    `InMemoryReviewStore` and `JsonlReviewStore` (an append-only event file processes on one machine can share)
    replace `InMemoryHitlGate`.
  - `IModelLifecycle.StartAsync` drives a run to its open review and returns (`waiting_review`) instead of
    waiting; `ResumeAsync(runId)` continues it — promotes on an approval, settles on a rejection, stays waiting
    while undecided, and polls the recorded job again for a run interrupted while training. `LifecycleRun` carries
    the request, review id, job id, experiment id and `UpdatedAt`; it is saved after every step to an
    `ILifecycleStore` (`InMemoryLifecycleStore` by default, `JsonlLifecycleStore` on file).
  - Migration: `new ModelLifecycle(mloop, hitl, sink)` → `new ModelLifecycle(mloop, reviews, runs, sink)`; where a
    reviewer called `gate.Submit(id, decision)`, call `reviews.DecideAsync(id, decision)` and then
    `lifecycle.ResumeAsync(runId)` (the review's `Subject` is the run id when the lifecycle opened it).

### Fixed
- A JSONL file whose last line a crash cut short lost the next line appended to it — glued to the torn one — and
  `JsonlProvenanceSink.ReadAsync` stopped at the torn line. Appends now start on a fresh line and reads skip a
  torn one.

### Security
- `HoneAI.Agents` depends on `IronHive.Agent` 0.71.0 (was 0.3.0). The old engine brought in
  `SQLitePCLRaw.lib.e_sqlite3` 2.1.11 transitively (High, GHSA-2m69-gcr7-jv3q); the new dependency graph has no
  known advisories. `Microsoft.Extensions.AI` and `.Abstractions` move to 10.11.0 and
  `Microsoft.Extensions.Logging.Abstractions` to 10.0.13 — the floors the new engine declares.

## [0.8.0] - 2026-10-22

### Added
- `MLoopTrainRequest.Promote` — `false` asks MLoop to keep the trained experiment in staging (`"promote": false` on
  `POST /train`, MLoop 0.42 and later) for the caller to promote with `IMLoopClient.PromoteAsync`.

### Fixed
- `ModelLifecycle` trains with `Promote = false`. Its run is train → review → promote, but MLoop promoted a better
  model as soon as training finished, so it served production before the review had decided — and a rejected review
  left it there. Against an MLoop that does not know the field the old behaviour remains.

## [0.7.0] - 2026-10-22

### Added
- **Consensus judgment.** A decision that waited (`ConfirmationOutcome.NeedsConsensus`) is settled by two or more
  judges together: `ConsensusJudgment<T>` (the value, the participants, when, a reference to the grounds compared)
  goes to `LabelConfirmation.Settle`, which makes the label — at the decision's π, by the same rules as `Decide`;
  every participant sits above the learner, two or more distinct, or it is refused. Its trust is
  `LabelTrustDefaults.Consensus` (default 1 — a consensus is what teachers are measured against), recorded as
  `LabelTrustBasis.Consensus`; `ConfirmedLabel.Participants` names who took part, and the MLoop sink's source reads
  `llm+person-a (consensus)`.
- **People on one rung, measured one by one.** A rung of people is one tier (the ladder's cost ranks are
  distinct), but each person tires, disagrees and is right at their own rate. `JudgeIdentity(TierId, JudgedBy)`
  names one judge within a tier; a judge reports who answered with `JudgeVerdict.Answer(..., judgedBy:)` (a
  pseudonymous key — `ReviewDecision.ReviewerKey`), and it travels onto `PredictionProvenance.JudgedBy`,
  `PlantRecord.JudgedBy` and `ConfirmedLabel.JudgedBy`. `TeacherLedger.Compute(..., judgedBy:)` reads one person's
  cell (none: the rung pooled); plant stores record once per plant, tier and judge; a consensus's participants are
  judges, so two people on one rung are a consensus.
- **Double checks.** `DoubleCheckMeasure.Pair` records one decision judged blind by two judges (unordered,
  scored against a known answer when there is one); `Compute` gives the pair's `DoubleCheckCell` — agreement,
  Cohen's κ on the must-catch call (the spread of judges of one kind), and on known answers each judge's error
  rate, how far their errors coincide beyond independence (`ErrorOverlap`, with a hypergeometric
  `ErrorOverlapP`) and the must-catch items both missed.
- **Repeat consistency.** `RepeatConsistency.Pair` records one input judged twice, blind, by one judge (the
  second may be asked under another decision id); `Compute` gives the judge's `RepeatCell` — consistency,
  must-catch flips, and on known answers the split of its errors into `SystematicErrorRate` (repeated wrong
  answers) and `NoiseRate` (answers that moved), with `AccuracyWhenConsistent`.
- **Latent truth (experimental, `HONEAI001`).** `LatentTruth.Estimate` estimates each item's truth and each
  judge's confusion matrix together from who answered what (Dawid–Skene by expectation–maximisation), with items
  of known truth held fixed. Refuses an unidentified set — fewer than three judges and nothing known. A judge with
  a lean shows it as mass off the diagonal, and a majority that leans no longer outvotes a judge that does not.
- **Hierarchical shrinkage.** `LedgerShrinkage.Agreement` shrinks each slice's agreement toward its group's and
  the groups' toward the whole (empirical Bayes, the between-slice spread by the method of moments) — a small
  slice borrows strength as far as its siblings are alike. For ordering and reporting only; releases still rest
  on a slice's own rechecks.

### Changed
- **Breaking:** `LabelConfirmation.Decide`'s `teacherCell` lookup takes a `JudgeIdentity` instead of a tier id, so
  a label one person confirmed is trusted by that person's plants. Migrate: `id => cellOf(id)` →
  `judge => cellOf(judge.TierId)` keeps the per-tier behaviour; read `judge.JudgedBy` to go per person.

## [0.6.0] - 2026-10-21

### Added
- **Confirmed labels.** `LabelConfirmation.Decide` turns what tiers above a learning tier answered into a
  `ConfirmedLabel<T>` — or says why not (`ConfirmationOutcome`): only a tier above confirms; a settled
  decision is a label only when drawn for recheck, at its draw's π (a decision that went up: π = 1); judges
  above disagreeing on a must-catch value wait for consensus; trust is the teacher ledger's measured
  accuracy, else the kind's default (`LabelTrustDefaults`, recorded as `LabelTrustBasis.Default`). The
  label's `Weight` is trust / π.
- **Sinks.** `IConfirmedLabelSink<T>` delivers a label to an engine; `MLoopFeedbackSink<T>` records it as
  weighted feedback on the ML tier's MLoop prediction, with the confirming tier as the source;
  `MLoopFeedbackSink.ReferenceTo(prediction)` makes the reference a label carries to it.
- `IMLoopClient.RecordFeedbackAsync(MLoopFeedback)` (`POST /feedback` with source and weight), and
  `MLoopPredictionResult.PredictionId` — the id MLoop logged a prediction under, no longer mixed into the
  outputs.
- **Retraining on confirmed labels.** `LifecycleRequest.Feedback` makes a `ModelLifecycle` run first build a
  retraining set from the model's feedback (`IMLoopClient.CreateSampleAsync` — MLoop `POST /samples`, the Export
  stage) and train on the data with it merged in, weighted by the set's weight column.
  `MLoopTrainRequest` gains `AdditionalDataPaths` and `Weight`. Needs an MLoop server at 0.41.0 or later
  (`POST /samples`, and `weight` · `additionalDataFiles` on `POST /train`).

### Changed
- `IMLoopClient` gains `RecordFeedbackAsync` and `CreateSampleAsync` — an implementation of the interface adds them.

### Fixed
- `ModelLifecycle` recorded any failure as a failed Promote stage — a training run MLoop refused read as a promotion
  failure. The failure is recorded at the stage that threw.

## [0.5.0] - 2026-10-21

### Added
- **Closing a window.** `TrustController.Close(version, now, slices, policy)` judges every tier in
  every slice, derives the rate each needs, shares each pool — active tiers' rechecks first, then
  stable tiers by possible misses (u·C/(1 − u) from the window, an unmeasured tier first) — and
  issues the snapshot. A release awaiting approval keeps the old standing in the snapshot
  (`ControllerStep.AwaitingApproval`); tightening is committed at once. The README walks the loop.
- **Abstaining on the least confident answers — only where it works.** `ConfidenceAbstain.Quantile`
  issues a tier's wanted abstain quantile only when its window shows the confidence ranks mistakes
  above chance (the confidence-rank AUC's Hanley–McNeil lower bound over 0.5, on effective agreed
  and disagreed counts) and the tier is calibrated (`SliceWindow.Calibrated`); `TrustController`
  applies it to `SliceWindow.AbstainQuantile`. A confidence that runs against correctness never
  earns it.
- **What a standing inherits.** `SliceStanding.Refined(parent, policy)` — a slice cut from an old one
  by a refined key inherits its standing and dwell, a stable parent's child coming back as active one
  window short of stable. `LiveSignals.VersionProvenNoWorse` — a tier's new version shown no worse on
  the same weighted evaluation set (MLoop's `evaluate --against`) starts active instead of in
  shadow, never above where the old version stood.
- **Recheck probabilities from the promise.** `RecheckRate.Solve(targets, traffic)` derives the rate a
  stable tier needs in a slice from what the consumer promised (`TrustTargets` — agreement p0,
  detectable drop δ, must-catch miss limit m, deadline D, α, power, floor and ceiling) and what the
  slice sees in one window (`SliceTraffic` — decisions, must-catch decisions caught). The miss term
  ln(1/α)·(1 − m)/(m·C) is what zero drawn misses need to bound the conditional miss rate by m; the
  agreement term is the fixed-sample size of the release test over the window's decisions. The
  result says which term set it (`RateTerm`) and whether it hit the ceiling — a slice where risk is
  rare stays with the tier above.
- **The lifecycle of a tier in a slice.** `TrustLifecycle.Release(standing, window, teacherQualified,
  signals, policy, now)` judges a closed window: shadow → active on one window that meets every
  condition (minimum dwell, effective sample, agreement lower bound ≥ p0 + ε, miss-rate upper bound
  ≤ m, a qualified teacher, the tier above answering), active → stable on `StableWindows` in a row.
  `TrustLifecycle.Tighten` judges a running cell at any time: a new tier version → shadow; a miss
  rate shown above m or agreement shown under p0 − ε → shadow; a seen miss, agreement shown under
  p0 or drifted inputs → stable falls back to active. Every step says why (`LifecycleStep.Reason`).
  Releases wait for a person (`AwaitsApproval`) unless `LifecyclePolicy.AutoRelease` is on;
  tightening never waits.
- **Issuing the snapshot.** `PolicySnapshotIssuer.Issue(version, now, slices, policy)` turns committed
  standings and pool grants into the `PolicySnapshot` sites judge by: a shadow tier without rates, an
  active tier's promise knob at `IssuePolicy.ActiveRate`, a stable tier's at its grant, other knobs
  beside it, soft and hard expiry from the issue time — and `RateSetBy` on every entry, so "why this
  π" is answered from the snapshot. The promise knob (`uniform` by default) cannot be set by hand.
- **Staleness from MLoop's drift.** `IMLoopClient.GetDriftAsync(MLoopDriftRequest)` reads MLoop's
  `GET /drift` (`HttpMLoopClient`) into `MLoopDrift` — measured or not and why, every input column's
  PSI and level (a free-text column as its length and unseen-word share, MLoop 0.40+), the answers'
  drift, and one report per slice value. `StalenessWatch.Drifted(drift, level, sliceValue)` is the
  `LiveSignals.Drifted` a stable tier tightens on; a window MLoop could not measure is no evidence
  and does not read as drift, and a level this client does not know reads as moved.
  **Breaking:** an own `IMLoopClient` implementation needs the new member.
- `LedgerCell.MissRateLower` — the miss rate's lower bound, what demotion is judged on (a failed
  recheck counts as no miss here).
- **Sharing a pool of rechecks.** `RecheckBudget.Allocate(budget, requests, floor)` keeps every
  slice's floor first (a settled decision is never beyond recheck, even when the floors overrun the
  pool — `OverBudget`), then funds slices in order of their possible misses, an unmeasured slice
  first. A slice the pool could not fund is marked (`RateTerm.Budget`) and cannot meet its release
  conditions — the shortfall leans toward quality.

## [0.4.0] - 2026-10-21

### Added
- **Measuring what showing the lower answer does.** Rechecks are blind by default because the
  measurement literature says so; `TieredRouter.RecheckShownAsync(input, decisionId, tierId,
  lowerAnswer)` judges the same decision shown the lower answer (under
  `JudgeContext.LowerAnswerHint`, for a tier that accepts hints), and `AnchoringMeasure.Pair` /
  `Compute` turn blind–shown pairs into an `AnchoringCell`: agreement with the lower answer blind and
  shown, the moves each way with an exact McNemar p-value, and — on pairs whose answer is known —
  accuracy blind and shown with its own p-value. A shown judgment is marked
  `RecheckResult.Shown`, and `RecheckRecords.From` and `PlantRecords.From` refuse it: what the
  ledger counts stays blind.
- **Teacher qualification from planted items.** Agreement with a teacher is not correctness: a
  teacher that waves through what it should catch lifts a lower tier that does the same. Items whose
  answer is known (a consensus, a person's settled decision) are judged by the teacher through
  `RecheckAsync` with the plant's id, so it sees them exactly as real rechecks; `PlantRecords.From`
  records the judgment against the known answer (`PlantRecord` — `Correct`, `Wrong`, `Failed`, and
  whether the teacher answered a must-catch value). `TeacherLedger.Compute` gives a `TeacherCell`:
  must-catch recall and accuracy on the planted set, each with an exact (Clopper–Pearson) lower bound
  that counts failed judgments as misses; `TeacherLedger.Qualifies(cell, minimumRecall)` holds only
  when the recall lower bound clears the floor — five out of five does not show 0.9.
  `IPlantStore` with `InMemoryPlantStore` and `JsonlPlantStore` (once per plant and tier).
- **Fitting the selection from what was measured.** `SelectionFit.Fit(rechecks, decided, shape)`
  gives a knob's `KnobSelection`: the calibration from the answered rechecks — bins of equal
  effective size by raw risk, each bin's 1/π-weighted disagreement rate shrunk toward the overall
  rate (a small bin cannot claim zero) and made non-decreasing in risk (pool adjacent violators);
  the mean score from every settled decision's signal (one without a risk scores the mean, so the
  knob keeps its expected rate); and τ from the calibrated risk's AUC on held-out rechecks (the two
  halves of a stable split by decision id score each other): at or below chance τ = 1, else
  max(0.1, 1 − 2·(AUC − 0.5)). Short evidence (under 100 rechecks or 10 disagreements, by default)
  leaves the knob uncalibrated — uniform — and `SelectionFitResult.Reason` says why.
  **Representativeness**: with `SelectionFitOptions.ClusterRecheckCap` (and the knob's rate), a
  meaning cluster the tilt would send more rechecks than the cap in the window is damped
  (`KnobSelection.ClusterFactors`, applied by the router through `SelectionSignal.Cluster`), and the
  mean score is refitted with the damping so the knob keeps its rate. Only the tilted share is
  capped — the uniform share is proportional to a cluster's size already.
  `RecheckRecord.Risk` / `Weight` carry the signal from the draw; `TrustLedger.RankAuc` is the
  weighted Mann–Whitney both the ledger and the fit use.
- **Selection: a recheck probability per decision.** A recheck spent re-confirming a right answer
  buys little; `PolicyEntry.Selection` tilts a knob's rate toward the decisions worth checking
  without changing how many it draws. The consumer supplies what it knows through
  `ISelectionSignals<TInput, TValue>` — a raw `Risk` (any scale, higher = likelier wrong), a
  `Weight` (how bad a mistake would be) and a `Cluster` — and sees every tier's verdict on the way up
  (`SelectionContext`), shadow tiers included. A `KnobSelection` maps the risk through a measured
  calibration (`RiskBin`s) to p, scores it by the knob's `SelectionShape` — `Variance` √(p(1−p)) for
  agreement, `WeightedVariance` w·√(p(1−p)) for misses of what matters, `WeightedRisk` w·p for label
  harvesting — and draws at `rate × ((1 − τ) · score ÷ meanScore + τ)`, capped at 1, floored as
  before. Every decision keeps a rate above zero and the per-decision rates are recorded in
  `SampleDraw.KnobRates`, so 1/π counts stay unbiased; the tilt changes only their precision. An
  uncalibrated signal draws uniformly, a signal source that throws leaves the draw untilted, and
  `SampleDraw.Signal` keeps the signal for every settled decision so the calibration can be fitted
  from what was decided. The canonical snapshot JSON and its hash include the selection.
- **Recheck records and the trust ledger** (first part of the sampler-and-ledger stage).
  `RecheckRecord` — a settled decision that was drawn, its π and knob, its decision time, and how
  the blind recheck came out (`Agreed`, `Disagreed`, `UpperFailed`) and whether the tier above
  answered with a must-catch value. `IRecheckStore` records a decision once per tier (a redelivery
  does not count twice) and reads by decision time, so a late result lands in the window of the
  decision it belongs to; `InMemoryRecheckStore` and `JsonlRecheckStore` are reference stores.
- `TrustLedger.Compute` gives one `LedgerCell` (tier × slice × window): agreement weighted by 1/π
  (Horvitz–Thompson — unbiased however the draw was tilted), a Wilson interval on the Kish effective
  sample size with every failed recheck counted as a disagreement at the lower end and an agreement
  at the upper end, and the conditional must-catch miss rate — misses estimated at 1/π each, caught
  ones counted in full — with an exact binomial upper bound that counts failed rechecks as misses.
  With no miss seen the bound is ln(1/α)/π misses: a few hundred settled decisions at π = 0.01
  cannot show a low miss rate.
- **From the router to the ledger.** `RecheckRecords.From(decision, recheck, policy)` turns a drawn
  decision and its blind recheck into a `RecheckRecord` (agreement by the settlement policy's
  predicate, so a tolerance counts as it settles); `RecheckRecords.CaughtBy` names the tiers that
  sent a must-catch decision up. `RoutedDecision.DecidedAt` carries the decision time.
- **Per-knob counting.** `SampleDraw.KnobRates` (and `RecheckRecord.KnobRates`) keep every knob's
  rate at the draw. Because a decision is drawn when one uniform number fixed by its id and
  snapshot version falls under π, the decisions a single knob would have drawn are exactly those
  under that knob's rate — `TrustLedger.Compute(…, knob: "uniform")` counts the promise on the
  uniform knob's own sub-sample, free of the other knobs' tilt (`TrustLedger.KnobSubsample`).
- **Is confidence worth abstaining on?** `LedgerCell.ConfidenceRankAuc` — the 1/π-weighted
  probability that a disagreed recheck carried lower confidence than an agreed one (ties count
  half; `RecheckRecord.Confidence` from the decision's provenance). A tier should beat 0.5 before
  abstaining on its least confident answers means anything.
- **Recent window.** `TrustLedger.RecentWindowStart(records, tier, slice, asOf, decisions)` finds the
  window that stands for the last N settled decisions (recent rechecks until their 1/π weights add up
  to N) — a cumulative promise lags a tier that has moved.

## [0.3.0] - 2026-10-21

### Changed — breaking
- **Reasoning layers became judges and tiers.** `ReasoningLayer` is replaced by `JudgeKind`
  (`Theory`, `Statistics`, `Ml`, `Llm`, `System1`, `Vlm`, `Human`) and `Tier` — a judge of some kind
  at a site, in a version, with a place in the cost order — so two judges of one kind at different
  sites, or a memory-backed judge, can be told apart. New contracts: `IJudge<TInput, TValue>` (answers
  or abstains, given the input only), `ISettlementPolicy<TValue>` (which answers a tier may settle,
  which must always go up, when two answers agree — predicates, so measured values fit), `ISliceKey<TInput>`,
  and the `PolicySnapshot` read model (`TrustState` per tier and slice, recheck probabilities, soft
  and hard expiry). Core adds `SettlementPolicy.Categorical` / `Tolerance` / `SameSideOf` and `SliceKey`.
- **`PredictionProvenance` v2.** `SourceLayer` → `Kind` (the only `required` member);
  `Confidence` is now optional (`double?`) — a person or a memory may report none. `Agreement` and
  `RequiresReview` are replaced by `Path`, the tiers a decision passed through and what each did
  (`Abstained`, `Escalated`, `Shadowed`, `Settled`). Added: `TierId`, `TierVersion`, `SliceKey`,
  `TrustState`, `SnapshotVersion`, `Sample` (the recheck draw: π, the knob that set it, whether it was
  drawn), `HadHint`, `Unverified`.
- **`ReviewDecision` takes a `ReviewerKey`** — a pseudonymous key, so trust can be measured per
  reviewer. Never a name.
- **`DualCheckRouter` is removed**, replaced by **`TieredRouter<TInput, TValue>`** (`HoneAI.Routing`):
  any number of tiers ordered by cost; a tier below the top settles only where the policy snapshot
  puts it in `Active` or `Stable` for the input's slice and only an answer the settlement policy
  lets it settle — confidence is not a licence; must-catch answers always reach the top; a decision
  that goes up carries no lower answer, and hints travel only to a tier that accepts them; a judge
  that throws or times out has abstained; after the snapshot's hard expiry lower tiers go up and,
  if nothing above answers, the held answer is used and marked `Unverified`; a snapshot computed
  under another slice-key definition does not apply. `DecideAsync` returns every tier's verdict
  (what a shadow tier would have answered), and `DecisionNotSettledException` carries the path when
  no tier settles. Migration: wrap the two delegates as judges (`Judge.From`) and express the
  confidence threshold, if you keep one, as the lower judge abstaining below it.
- **Recheck draw** (`RecheckDraw`) — every decision a lower tier settles is drawn at π (the largest of
  the entry's knob rates, never below `TieredRouterOptions.MinimumSampleRate`, default 0.01) from
  SHA-256 of the decision id and snapshot version, and recorded in `Provenance.Sample` before any
  tier above answers — deterministic across sites and retries.
- **Reference judges**: `Judge.From`, `Judge.Constant`, `MemoryJudge<,>` (`System1`). `JudgeVerdict`
  can carry hints for a tier above.
- **Blind recheck** — `TieredRouter.RecheckAsync(input, decisionId, tierId)` judges a settled decision
  again at the named tier with `IsRecheck` set and no hints, lower answer or abstain quantile, and
  settles nothing; a recheck that throws or times out comes back as an abstained verdict ("drawn but
  not judged"), not an error.
- **`PolicySnapshotJson`** — canonical serialization of a `PolicySnapshot` (one byte sequence per
  content) and its SHA-256 `ContentHash`; `Deserialize` reads it back.
- `ModelLifecycle` records the review step as `JudgeKind.Human` (it was recorded as the LLM layer).
- **Migration**: `ReasoningLayer.AutoMl` → `JudgeKind.Ml`, `Frontier` → `Llm`, `Theory` and
  `Statistics` keep their names (numbers 0–3 unchanged). `new PredictionProvenance { SourceLayer = x,
  Confidence = c }` → `{ Kind = x, Confidence = c }`. Read `Confidence` as nullable. Where you read
  `RequiresReview`, read whether the decision was settled by a person or reached the top of the path
  unsettled; where you read `Agreement`, compare the answers you recorded.
- **Persisted provenance still reads.** `JsonlProvenanceSink` maps a 0.2.x line's `sourceLayer` to
  `kind` (`AutoMl` → `Ml`, `Frontier` → `Llm`) and keeps its `agreement` / `requiresReview` as
  `legacy:agreement` / `legacy:requiresReview` annotations — an audit trail is never rewritten.
- The contract floor is re-declared for the new shape (`HoneAI.Abstractions` README, «Compatibility»;
  `ContractFloorCompatibilityTests`): `PredictionProvenance` requires only `Kind`, `IJudge` has two
  abstract members, `JudgeKind` numbers are pinned.

### Changed
- **Charter revised** (`docs/CHARTER.md`) — HoneAI's essence is now stated as coordinating tiers
  of judges (ML, memory/lightweight judges, LLM/VLM, people) with measured trust and provenance,
  for values and categories alike, rather than value prediction alone. The direction section lists
  the stages that will replace `DualCheckRouter` and `ReasoningLayer`; no code changes in this entry.

## [0.2.2] - 2026-09-09

### Added
- **Contract-floor compatibility policy** — `ITracedPrediction<T>`, `PredictionProvenance`,
  `IHitlGate` and `ReasoningLayer` are now declared additive-only within 0.x (no new `required`
  member, no new abstract interface member, no renumbered enum value). Documented in the
  `HoneAI.Abstractions` README (`## Compatibility`) and enforced by
  `ContractFloorCompatibilityTests`, so a consumer that references only the contracts can rely
  on minor releases not breaking existing object initializers, gate implementations, or
  persisted provenance records.
- **`Annotations` value semantics are now stated in the contract** — `PredictionProvenance.Annotations`
  carries opaque scalar strings; a structured value is encoded by the consumer that writes it, in a
  form safe for arbitrary content, and never by joining with a delimiter (annotation values are
  consumer-supplied and may contain any delimiter). Documented on the property and in the
  `HoneAI.Abstractions` README (`## Compatibility`), and pinned by `ContractFloorCompatibilityTests`
  so the value type cannot widen without that being a deliberate, documented change.

## [0.2.1] - 2026-07-15

### Changed
- **Dependency modernization** — `IronHive.Agent` 0.2.16 → 0.3.0, `Microsoft.Extensions.AI` +
  `Microsoft.Extensions.AI.Abstractions` 10.6.0 → 10.8.0, `Microsoft.Extensions.Logging.Abstractions`
  10.0.8 → 10.0.10. IronHive.Agent's pre-1.0 minor bump is compatible with the `HoneAI.Agents`
  engine wiring — verified by clean build and all 80 tests passing, including `ImportBoundaryTests`
  (HoneAI.Core remains zero-dependency).

## [0.2.0] - 2026-07-08

First version where all three packages (`HoneAI.Abstractions`, `HoneAI.Core`,
`HoneAI.Agents`) are published to NuGet with a single shared version.

### Added
- ④ `IMLoopClient.ForecastAsync` + `HttpMLoopClient` implementation — horizon-based forecasting
  over MLoop 0.20+'s `POST /predict` forecasting contract (`{"horizon":N}` object body, `{}` =
  trained horizon). Returns `MLoopForecastResult` (ordered points with native SSA confidence
  bands) wrapped in `ITracedPrediction` with `ReasoningLayer.AutoMl` provenance; the forecast's
  confidence is its weakest step's (later steps widen their band). A mismatched horizon surfaces
  MLoop's actionable 400 as `MLoopClientException` instead of an empty forecast.
- `HoneAI.Abstractions` and `HoneAI.Core` NuGet publishing gate opened (`IsPackable=true`) —
  previously consumed from source only.

### Security
- Known transitive advisory in `HoneAI.Agents`: `IronHive.Agent` pulls
  `SQLitePCLRaw.lib.e_sqlite3` ≤ 2.1.11 with
  [CVE-2025-6965](https://github.com/advisories/GHSA-2m69-gcr7-jv3q) (High, NU1903);
  no patched version exists upstream. Consumers auditing transitive packages should
  set `NuGetAuditMode=direct` or `NoWarn NU1903` (see package README).

## [0.1.0] - 2026-07-05

First NuGet release — `HoneAI.Agents` only (`MloopAgent` + `McpMloopToolProvider`,
relocated from the now-deprecated `mloop-agent` package).

### Added — Phase 0 (boundary + scaffold)

- Solution scaffold: `HoneAI.Abstractions` (contracts, zero dependencies),
  `HoneAI.Core` (assembly layer), `HoneAI.Tests`; net10, Central Package
  Management, warnings-as-errors.
- Charter + boundary docs (`README.md`, `docs/CHARTER.md`).
- Contract surface (`HoneAI.Abstractions`, interfaces only):
  - `ReasoningLayer` (L0~L3 ladder), `PredictionProvenance` + `ITracedPrediction<T>`
    ("a prediction without provenance must not compile").
  - `IReasoningRouter<,>` ①, `IMLoopClient` ④, `IHitlGate` ③, `IModelLifecycle` ⑤,
    `IProvenanceSink` ② — the five surfaces at least two applications had each built for themselves.
- Import-boundary tests (declared-graph + runtime) and a CI workflow that runs them
  (build/test on ubuntu/windows/macos + vulnerable-package scan).

### Added — Phase 1 (rule-of-two primitive extraction · MLoop + IChatClient only)

- ④ `HttpMLoopClient` — transport client over MLoop's REST API
  (`/predict`, `/train`, `/jobs/{id}`, `/promote`, `/info`); predictions carry
  `ReasoningLayer.AutoMl` provenance with a clamped confidence.
- ② `JsonlProvenanceSink` — append-only JSONL audit sink for `PredictionProvenance`.
- ① `DualCheckRouter<,>` — lower-first, confidence-gated escalation with an
  agreement/residual-confidence review signal (delegate-based; no LLM SDK dependency).
- ③ `InMemoryHitlGate` — TCS-based async human-review gate (submit → await → release).
- ⑤ `ModelLifecycle` — train → poll → review (HITL) → promote orchestration with
  step tracking and optional provenance recording.

### Notes

- `HoneAI.Core` carries no third-party package dependencies; MLoop is reached over
  transport (HTTP), never referenced as an SDK.
- Deferred: MCP transport (`IMLoopClient` over mloop-mcp stdio) — a second transport for ④.
- Showing applications replace their hand-written review and lifecycle code with these contracts is
  outside this repository; the contracts follow the shapes such code takes.
