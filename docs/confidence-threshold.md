# HoneAI against a confidence threshold

The usual way to let a model answer some decisions and send the rest to people is a threshold on its confidence. This page compares the two on public data.
**By the rule fixed before the run, HoneAI is behind: it asks people more often for the same promise.** What it buys is that the promise holds in every
slice, not only on average.

**Which one to use.** If a wrong answer costs the same everywhere and the only aim is to ask people less, take a threshold that is rechecked. If the promise has
to hold for each kind of decision — each defect, line or answer — take HoneAI.

## Result

One weak classifier (AUC 0.74) and people; the promise is agreement with people of 0.75; 26 weeks of 1,000 decisions, 200 runs.

| Stream | Decisions a person answered: HoneAI | rechecked threshold | Weeks below the promise by more than 0.02: HoneAI | rechecked threshold |
|---|---|---|---|---|
| Unchanged | 84.4 % | **72.9 %** | 0.0 % | 0.0 % |
| From week 14 only faint galaxies | 84.0 % | **71.8 %** | 0.0 % | 0.3 % |
| From week 14 two inputs in the wrong unit | 92.2 % | **84.7 %** | 10.1 % | **8.7 %** |

| Unchanged stream | HoneAI | rechecked threshold |
|---|---|---|
| Settled answers in a slice whose agreement is more than 0.02 below the promise | **0.1 %** | 20.9 % |
| Agreement of the settled answers | **0.813** | 0.771 |

- **Why it asks more.** A threshold keeps its promise on average: a slice at 0.72 is made up for by one at 0.80. HoneAI has to show the promise in each slice. It
  also rechecks more here, 30 % of what an active tier settles against 10 %. At 10 % it still asks more: 79.8 %.
- **After a fault.** HoneAI takes a tier back at the end of the first bad week; the threshold waits for its next adjustment, every four weeks. The week fixed for the
  fault happened to be just before one, the best case for the threshold. Moved by one week and by three (not part of the verdict), the weeks below the promise are 9.1 % against 24.2 %, and 7.7 % against 12.1 %.
- **A threshold nobody rechecks** asks people least, 20 to 39 % in the stream with the fault, and is below the promise in more than half of all weeks there.

## Conditions

- **Data**: Galaxy Zoo DECaLS volunteer votes (Walmsley et al., 2022, [doi:10.5281/zenodo.4573248](https://doi.org/10.5281/zenodo.4573248), CC BY 4.0), filtered and resampled. The question is
  smooth or featured. The file has no record of single people, so a person's answer is drawn from the vote shares.
- **Model**: trained by MLoop on 8,000 rows of seven measurements; 4,000 rows set the promise and the slices; the rest is the stream.
- **HoneAI**: `WindowClose.Run` each week over the last four windows; slices are the answer times the confidence quarter (8); `Margin` 0.01, `MinimumEffectiveSample` 100, `ActiveRate` 0.3.
- **Rechecked threshold**: the first two weeks go to people; it is then the lowest confidence down to which a one-sided 95 % bound holds the promise, set again every four weeks from a 10 % recheck.
- **Verdict fixed beforehand**: behind when people answer over 5 % more (relative) on the unchanged stream and neither changed stream has over 2 points fewer bad weeks.

## What it does not show

One dataset, one weak model, two tiers. Ladders of three tiers, answers that must never be missed and teacher qualification were not used. The faint-galaxy stream turned out
to be no test: the model agreed with people there as often as before.

## Run it again

The training is on a time budget, so another model may move the figures a little. Repeating every step from the download on 2026-12-26 gave the same table.

```bash
curl -L -o votes.parquet "https://zenodo.org/records/4573248/files/gz_decals_volunteers_5.parquet?download=1"
mkdir data && python benchmarks/confidence-threshold/prepare.py votes.parquet data      # pandas, pyarrow
mloop init p --task binary-classification && cd p
mloop train ../data/train.csv --label answer --time 60
mloop predict ../data/rest.csv -o ../data/rest-pred.csv
mloop predict ../data/rest_f.csv -o ../data/rest_f-pred.csv
cd .. && dotnet run -c Release --project benchmarks/confidence-threshold -- data 200     # S, D, F are the three streams; H4 is HoneAI above, T2-10 the threshold
```
