# Deploy recipes: Deskbar checks a deploy itself, with no session

[Deskbar task 30a1e404](https://deskbar.app/task#30a1e404-1a17-487b-8deb-dd6697cf28b6), a subtask of the 64% limit
spike (a7604100). Approved by Petre on 2026-11-29 ("okay"). The sibling task c423da8b (deploy checks by a short session
per round) owns every deploy check a recipe does not cover; the seam between the two is agreed and written below.

## Why

A deploy check today wakes the task's own session (DeployWaits, SessionBriefing.DeployCheck, CommentWaker). Each wake
resends that session's whole conversation, $2 to $4 a check on 2026-11-29. Most checks are one question with a
mechanical answer: does the commit the app reports hold the merge? Deskbar can answer that with one HTTP GET and the
GitHub compare it already runs for its own builds (GitHubCli.Arrival), for nothing.

Deskbar's own repository needs no recipe: RunningChangeWatch and RunningQuestions already settle its deploys against the
running exe. A recipe for it is refused.

## The recipe

One recipe per task (setting it again replaces it), saved on the task in tasks.json:

    DeployRecipe(Urls, Repository, SetAt, State)
      Urls        one or more absolute http(s) URLs, each a page whose body holds a commit hash
      Repository  "owner/name": the repository whose merged pull requests the pages must hold
      SetAt       when the session handed it over
      State       Live | Matched(At, Evidence) | Dropped(At, Reason)

A recipe stays on the task once matched or dropped, as the record of what was checked and for the "used before" list.

## Handing it over

    task deploy-check - [--repo owner/name] --session <id>      (the pages on stdin, whitespace or line separated)
    task deploy-check <id> - [--repo owner/name]                 (by id, for the manager)

The pages go on stdin, like every other free text (review of the first build): a URL with `&` in its query goes
through deskbar.cmd's `%*` and cmd splits the command there. URLs on the command line still work where they are safe.

* Repository: `--repo` when given, otherwise the one repository among the task's PullRequests (not its
  DeployPullRequests: a stacks pull request pins a version, it is not what the page reports). Refused when the task has
  pull requests in several repositories and no `--repo`, when it has none in the named repository, and when the
  repository is the running build's own, or AppifySheets/Deskbar by name (so a build that does not know its running
  commit yet refuses it too).
* The CLIENT reads each page before it sends the command (the `ctl` process, ControlCommandLine): a GET with a 10 second
  limit on the whole read, headers and body, at most 4 KB of body read. A page that does not answer 2xx, or holds no
  commit, refuses the command there and then (exit code as any refusal, the reason per URL). The client does it because
  the server runs requests on the UI thread, and a slow page must not freeze the bar. The server checks the URL syntax
  and the repository rules only. On success the client adds `deployCheckRead` to the reply, the commit it read from each
  page and the text around it, so the session sees when Deskbar took the wrong token.
* On success Deskbar writes a thread line on the task ("Deskbar checks <url> for this change every 5 minutes") and the
  reply is the task, which carries the recipe.

## Reading a page

`DeployPages.CommitIn(body)`: first a hex run of 7 to 40 digits the body labels as the commit, right after a key named
commit, sha, revision, rev or gitCommit (any case; `"commit": "..."`, `commit=...`, `commit: ...`), the last such one.
Failing that: split the body on every character that is not a letter or digit; the candidates are
tokens of 7 to 40 hex digits; the answer is the LAST candidate holding at least one letter a-f, or failing that the last
candidate. `2026.11.29.14-f1dab20` gives `f1dab20`; `2.6.23+0a1b2c3d4e` gives `0a1b2c3d4e`; a JSON body with a `commit`
field works the same. None when there is no candidate.

## Matching

A URL matches when the page's commit holds every MERGED pull request of the task in the recipe's repository, asked with
GitHubCli.Arrival(link, commit) (GitHub's compare of the merge commit with the page's commit: ahead or identical). A
pull request still open means not yet. One closed without merging is left out. No merged pull request at all is not
yet. The recipe matches when every URL matches.

A page whose commit has not changed since the last look, with the same set of merged pull requests, is not asked of
GitHub again: the answer cannot have changed.

## The watch

`DeployRecipeWatch` (Core, beside RunningChangeWatch and built like it: Rx interval on the UI scheduler, looks off it,
one at a time, a tick skipped while a look is out, a look that throws never leaves the watch stuck: each recipe's look
has its own Catch, so a throw is that recipe's failure and the recipes after it are still looked at). It ticks every
minute and looks at each live recipe of an open task whose last look is 5 minutes old or more, a new recipe at the next
tick. The look's outcome goes to TaskService:

* Match: the merged pull requests of the recipe's repository that the look confirmed, and only those, are reported
  deployed with the evidence (TaskBoard.RecipeDeployed; not MarkDeployed, which stamps every unreported pull request of
  the task in every repository), and the deploy notices go out for that repository alone. The evidence names what was
  read, for example "Deskbar read 2026.11.29.14-f1dab20 at https://app.iam.ge/version, which holds iam.ge #618". Then,
  only if the open question is a deploy hand-over (QuestionIsDeploy) or there is no open question, AND no merged pull
  request of the task in any repository is still unreported (Deskbar's own repository is covered by the running build; a
  state not known yet counts as unreported): the hand-over is settled and the task marked done. Otherwise only the
  deploys and the thread line change. A plain question that only mentions a deploy stays with the task's own session
  (agreed with c423da8b). No session is woken.
* Not yet: nothing changes.
* Failure (no answer, no commit, a compare GitHub cannot do): its first time is kept in memory; once failures have run
  for an hour without a success in between, the recipe is dropped with the last reason.
* An automatic deploy (no QuestionIsDeploy question open) that has not matched 24 hours after SetAt: dropped, reason
  "no match after 24 hours". While the user still owes the deploy (QuestionIsDeploy) there is no such limit: no match
  only means they have not deployed yet.

A drop writes a Deskbar thread line with the reason and sets State = Dropped(At, Reason), which Core can read and which
`task show` returns, so the round session of c423da8b can tell its checker why.

## The seam with the round sessions (c423da8b)

* A task with a LIVE recipe is left out of DeployWaits.WaitsOnDeploy, so no deploy check (today's wake of the task's own
  session, the round tomorrow) touches it.
* A dropped recipe puts the task back in DeployWaits: a task whose recipe was dropped, that has no deploy reported since,
  waits on a deploy check even with no deploy question (its slots counted from the drop), and SessionBriefing.DeployCheck
  says what the recipe was and why it was dropped. Today that check reaches the task's own session; c423da8b turns it into
  a round.
* A task with a live recipe is quiet on purpose: StalledTasks neither asks its session nor hands it back (as with a
  merge the repository watch follows).

## No wakes while a recipe is live

Added on 2026-11-29 after Petre asked "will a nudge on the task waiting for the deploy not wake the task?". A task with a
live recipe must cost no session wake, so every road that wakes a session is closed for it:

* DeployNotices: a deploy another task reports does not notice a task with a live recipe (DeployNotices.Waits leaves it
  out, so StillWaitsOnDeploy drops a queued one too). Instead TaskService.DeployReported tells the watch, which hints
  every live recipe in that repository, so it is looked at on the next tick, for nothing. A hint is kept apart from the
  last look and cleared only by a look that started after it, so one that arrives while that recipe is being looked at
  is not lost.
* A match settles a deploy hand-over on the board (TaskBoard.RecipeDeployed's hand-over settle) and then marks the task
  done; it never goes through TaskService.SettleQuestion, whose merge wake (task ede8dbe8) it would set off. The Deskbar
  thread lines for set, match and drop are Deskbar's own (TaskComment.DeskbarAuthor), which are never announced on
  Commented. A test checks that a match emits nothing on WatchNudges, DeployChecks, StalledNudges, DeployNoticed,
  Commented, Reevaluations or Regenerations.
* AskedPullRequests and RunningQuestions can still settle a question on such a task (a merge question, a question about
  installing a Deskbar build), and that is kept: the board is right. Only the watch nudge that would tell the session of
  a MERGE is not sent while the recipe is live (TaskService.SettleQuestion and SettleRunning); the recipe reports the
  deploy and finishes the task. A pull request closed without a merge is still told: the recipe cannot act on it.
  So is a merge no task records (Deskbar-reports #217).
* A recipe Deskbar dropped puts the task back on the deploy check even with a plain question open. That check tells the
  session to run `task answered` only when the open question is a deploy hand-over, and otherwise to leave the question
  to the user, so it never settles an unrelated question.
* Left as it is: RepoWatch's own nudges about a pull request still open (its base moved, it conflicts, it merged, its
  merge commit's runs finished or failed). Those are work for the session, not a deploy check; a recipe is normally
  handed over after the runs finished, so the green nudge has already been sent.

## What sessions are told

* The session briefing's finishing order gains one line: when the app reports its commit at a URL, hand the check to
  Deskbar with `task deploy-check -`, the URL on stdin, instead of checking it yourself, then stop.
* RepoWatch's nudge once a merge commit's runs finish adds, when earlier recipes in that repository exist, "Used before
  in this repository: <urls> (hand one to Deskbar with task deploy-check -, the URL on stdin)", from the recipes on
  every task, open or closed.
* ControlUsage lists both forms.

## Left for later

A recipe kind for pages that report a version without a commit (an exact text match) waits for a real case. A chip on
the task line for "Deskbar checks the deploy" is not built; the thread line and the status line say it.
