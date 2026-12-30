# First adoption: a model earns the right to decide

You have a judge you trust: a person, a rule, a paid LLM. You have a model served by [MLoop](https://github.com/iyulab/MLoop). This
program puts the model below the judge. The judge answers everything at first, and the model's answers are compared with the judge's in
the background. Where the model has shown that it keeps your promise, on one production line and not on another, you let it decide, and the
judge is asked less. When the model gets worse or is replaced, it loses the right without anybody doing anything.

It is a small console program to copy and change, on the package `HoneAI.Core` (0.28.0 or later). Two files hold what is yours: **`settings.json`** (your
data, your judge, your promise) and **`Judges.cs`** (a judge written in C#).

## 1. Stand it up

You need the .NET SDK, 10 or later. The commands are for a Linux or macOS shell; on Windows see [below](#on-windows).

```bash
# The model: a project of MLoop with the sample's training table
dotnet tool install --global mloop
export PATH="$PATH:$HOME/.dotnet/tools"
git clone --depth 1 https://github.com/iyulab/HoneAI
cp -r HoneAI/examples/first-adoption my-loop          # your copy, outside the repository

mloop init parts --task binary-classification
cp my-loop/sample/train.csv parts/datasets/
cd parts
mloop train datasets/train.csv --label result --time 30
# The server. By default it answers 600 requests a minute; a loop asks one for every decision, so the limit is taken off.
Serve__RateLimit__PermitsPerMinute=0 mloop serve --port 5000 > serve.log 2>&1 &
curl -s -w '\n' --retry 30 --retry-delay 1 --retry-connrefused http://localhost:5000/health      # answers once the server is up; if not, see serve.log
export MLOOP_TOKEN=$(mloop token --quiet --expires-hours 8760)      # the program reads the token here; it is in no file
cd ../my-loop

# The program
dotnet publish -o app
app/loop decide sample/ten.csv --as-of 2027-01-04
```

```
ten-0001     line a  normal   by judge  the model said normal (0.98), in shadow on line a
...
10 decided: 0 by the model, 10 by the judge.
```

Every answer says who gave it. The model is *in shadow*: it answers, and nothing is settled on its answer.

## 2. Week by week

`--as-of` gives the day something happens on, so that you can live through some weeks in a minute. In use you leave it out.

```bash
app/loop decide sample/week-01.csv --as-of 2027-01-06
app/loop close --as-of 2027-01-10                      # the one line for your scheduler, once a week

app/loop decide sample/week-02.csv --as-of 2027-01-13
app/loop close --as-of 2027-01-17                      # line a is ready, and waits for you
app/loop approve a --by kim

app/loop decide sample/week-03.csv --as-of 2027-01-20
app/loop close --as-of 2027-01-24                      # the policy that carries your approval

app/loop decide sample/week-04.csv --as-of 2027-01-27
app/loop close --as-of 2027-01-31
app/loop report
```

From the close after your approval on, the model settles line a's `normal` parts by itself. What it calls `defect` still goes to the judge,
and so does three in ten of what it settled, as a *second look* that does not tell the judge what the model said. On line b it misses a fifth of
the defects, however much it agrees otherwise, and the judge keeps that line.

**What a close does.** It compares the model's answers with the judge's since the last close, line by line, asks the judge 30 items whose defect is
known (`known`, so that a judge who stops finding them does not vouch for a model), and issues the policy for the week to come. A line is
released when all of this is shown at once, on one week's answers:

| | |
|---|---|
| agreement with the judge | at least 95%, with one point to spare, at the lower end of its 95% interval |
| of what must be caught, missed | at most 5% **of what is still to come**, at 95% confidence (`missLimit`); a week with 60 defects or more and no miss shows it |
| answers checked | the worth of 250 or more |
| the judge | finds the known items: 80% or more is shown |
| time | a week or more in shadow |

Both numbers of the promise are in `settings.json`; the others are in `Loop.cs`, under `Rules`.

**In a scheduler.** A policy lives eight days. When a week is not closed, the model's right ends and the judge answers everything until the next
close, which then looks back to the last one. A close that is stopped halfway has closed nothing: run the same line again.

```
# cron: Monday at 6. MLOOP_TOKEN is not needed to close.
0 6 * * 1  cd /srv/my-loop && app/loop close >> close.log 2>&1
```

**Released automatically.** `"automaticRelease": true` in `settings.json` lets a close release a line without `approve`, on the same conditions; the
record then says `automatic` and names the numbers. It is off as shipped.

## 3. Put in your own

1. **Your model.** Any classifier MLoop serves. `mloop` and `model` in `settings.json` name the server and the model.
2. **Your data.** A csv with an id, the line (a machine, a customer group, a kind of document: what trust is earned for) and the columns the model was
   trained on. `id` and `line` name the first two; the line is sent to the model as well, under its column's name. An id is decided once.
3. **Your answers.** `mayDecide`: what the model may settle once it has earned it. `mustCatch`: what costs most when it is missed; it goes to the judge
   whoever says it.
4. **Your judge.** One of:
   - a table with the columns `id` and `answer`: `"judge": { "answers": "my-answers.csv" }`;
   - a program in any language: `"judge": { "program": [ "python3", "my-judge.py" ] }`. It gets one item a line as JSON and writes one answer a line,
     at once. An empty line means it has no answer. For example, a judge that looks the answer up:

     ```python
     import csv, json, sys

     answers = {row["id"]: row["answer"] for row in csv.DictReader(open("sample/answers.csv"))}
     for line in sys.stdin:                      # {"id": "w01-0001", "line": "a", "temp": "42.8", ...}
         item = json.loads(line)
         print(answers.get(item["id"], ""), flush=True)
     ```
   - a method in C#, for a screen or an LLM's API: `Judges.cs` says where.
5. **Items whose answer you know.** `known`: a csv like your data with the column `result`, holding items of `mustCatch`. A hundred or more, so that they do not
   come round every few weeks. Your judge has to be able to answer them like any other item. Without them nothing is released.

After a change in a `.cs` file run `dotnet publish -o app` again; `settings.json` is read each time. Start a new record (another folder under
`record`) when the data or the judge is another one.

## 4. The model learns from the judge

The judge's answers are labels. `teach` sends those MLoop has not had to it, each with its weight: 1 where the judge answered everything, 1/p where an answer
was drawn for a second look with probability p. Then one turn of [`mloop retrain`](https://github.com/iyulab/MLoop/blob/main/docs/GUIDE.md#mloop-retrain)
does nothing, or trains and puts a clearly better model in production.

```bash
app/loop teach
(cd ../parts && mloop retrain)
```

**A new model starts in shadow.** Each answer says which version gave it (`exp-002@1f0c9a7be2d4`: the experiment, and the start of the model file's
SHA-256), and a line is earned by one version. From the first answer of another one, whether `mloop retrain`, `mloop promote` or
`mloop rollback` put it there, the judge decides again until the new version has earned the line itself. The server does not have to be restarted, and neither
does this program.

## 5. Ask the record

```bash
app/loop report                 # how the lines stand, and every week
app/loop report 2027-01-24      # one week: who decided, why decisions went to the judge, what it was asked and what was saved
app/loop line a                 # how a line's standing came to be: every change, its date, its numbers, who decided it
app/loop show w04-0001          # one decision: who answered, what each said, under which policy, whether it was looked at twice
```

Each takes `--json`, and so do the other commands. The record is four files in `record/`, one JSON object a line:

| | |
|---|---|
| `decisions.jsonl` | every decision: `provenance` (who, which version, which policy, the draw), `path` (what each said), `secondLook`, and the evidence it is (`checked`, `sentUp`, `label`) |
| `policy.jsonl` | every close and every approval: the standings, the policy in force (`inForce`), what the close judged and on which numbers (`lastClose`) |
| `known.jsonl` | every known item the judge was asked, and whether it found it |
| `taught.jsonl` | the decisions whose labels MLoop has |

In a close, *checked* counts the answers the model may settle (`normal`) that the judge gave an answer to as well. *Agreement* is the weighted share of those that
agreed: weight 1, or 1/p for a second look drawn with probability p. *Missed* is what the judge says must be caught and the model called `normal`; *sent up* is what
the model called `defect` and the judge as well. A `defect` the judge does not confirm costs a question and is in none of them.

A second look can find a defect in a part the model already let through. The answer given stays in the record; `decide` and `report <week>` name such parts, for you to act on.

## 6. When something is down

| What | What happens |
|---|---|
| the server is down, refuses the token or has reached its limit | the judge answers; `decide` says how many decisions that were and why, and `report` counts them apart from those the model was not allowed to settle |
| a table lacks a column the model reads, or holds a value there that it cannot read or never saw | the model gives no answer to those rows, as it earned its lines on whole ones; the judge answers, and `decide` names the column. If gaps are normal in your data, train with them and set `AnswerIncompleteRows` on the `MLoopJudge` in `Loop.cs` |
| the judge has no answer | the model still settles what it has earned; the rest is refused, with the reason, and `decide` ends with exit code 1. Run the same line again later: only those are asked. A second look without an answer is not asked again; `decide` and `close` say how many there were |
| both | everything is refused, with both reasons |
| the judge has no answer to the known items of a close | the week is not closed, and the message says why and how long the policy lasts. Run the same line again |
| a close is stopped, by a kill or a power cut | nothing was closed. Run the same line again; nothing is counted twice |
| a second close starts while one runs, or the week is closed already | it says so, changes nothing, and ends with 0 |
| a line of a file was cut short | it is skipped, and every command names it and says what to run again, until that is done |

A command that fails ends with exit code 1 and one sentence that names the cause.

## On Windows

In PowerShell, with the tool installed the same way:

```powershell
git clone --depth 1 https://github.com/iyulab/HoneAI
Copy-Item -Recurse HoneAI\examples\first-adoption my-loop
mloop init parts --task binary-classification
Copy-Item my-loop\sample\train.csv parts\datasets
cd parts
mloop train datasets/train.csv --label result --time 30
$env:Serve__RateLimit__PermitsPerMinute = "0"
Start-Process mloop -ArgumentList "serve","--port","5000" -WindowStyle Hidden
curl.exe -s --retry 30 --retry-delay 1 --retry-connrefused http://localhost:5000/health
$env:MLOOP_TOKEN = mloop token --quiet --expires-hours 8760
cd ..\my-loop
dotnet publish -o app
app\loop decide sample/ten.csv --as-of 2027-01-04
```

Everything after that is the same with `app\loop`.
