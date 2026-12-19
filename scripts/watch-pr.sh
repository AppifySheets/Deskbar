#!/usr/bin/env bash
# Watches one open pull request and prints a line whenever the session has to act: GitHub cannot
# rebase and merge it by itself, or it was retargeted. It ends by itself once the pull request is
# no longer open (merged or closed).
#
# A base that merely MOVED is not a reason to act (Deskbar task cf33474c, the user: "only do rebases
# if pr is still open AND it can't be rebase and merged from within gh"). GitHub's "Rebase and merge"
# rebases a pull request that is only behind by itself; a session's rebase there is a wasted CI run
# and can race the user's merge. So this prints only when GitHub says it cannot land it:
#   - mergeable CONFLICTING (a real conflict),
#   - mergeable MERGEABLE but canBeRebased false (its commits do not replay one by one),
#     Only where the repository allows rebase merging: a squash-only repository answers
#     canBeRebased false for every pull request (Deskbar-reports #61, #71), so it is ignored there.
#     Nor while the branch already sits on the base's tip (its first commit's only parent is the
#     base's head, Deskbar-reports #150): a rebase there changes nothing, whatever the flag says.
#   - mergeStateStatus BEHIND (the repository requires it to be up to date before it merges;
#     a repository without that rule reports CLEAN however far behind it is, measured 2026-12-04).
# UNKNOWN means GitHub is still computing: nothing is printed until it answers.
#
# Run it in a Monitor, as the fallback for a session whose prompt line does NOT say that Deskbar
# watches its pull request (gh missing or signed out, Deskbar not running, a pull request no task
# owns). When Deskbar does watch it, do not run this: act when Deskbar's nudge comes.
# A Monitor lasts at most 30 minutes and dies with the session, so re-arm it when it expires.
# A "cannot land" line means: run the refresh-pr skill now, which checks the state again first
# (see docs/claude/pull-requests.md). A "now targets" line is information only: the pull request
# below it in a stack merged, and a "cannot land" line follows if GitHub cannot land this one.
# Start it from the worktree root, since the path is relative.
#
# Usage: bash scripts/watch-pr.sh <pr number> [owner/repo]   (repo defaults to AppifySheets/Deskbar)

pr=${1:?usage: watch-pr.sh <pr number> [owner/repo]}
repo=${2:-AppifySheets/Deskbar}
owner=${repo%%/*}; name=${repo#*/}
base=; was=

while true; do
  # One GraphQL call gives every fact the loop reacts to (gh pr view has no canBeRebased);
  # on a network hiccup, try again next minute.
  # ontip is true when the first commit's only parent is the base's head (see the header); false
  # when anything is missing, which keeps the canBeRebased rule as it was.
  info=$(gh api graphql -F number="$pr" -f owner="$owner" -f name="$name" -f query='
    query($owner: String!, $name: String!, $number: Int!) {
      repository(owner: $owner, name: $name) {
        rebaseMergeAllowed
        pullRequest(number: $number) { state baseRefName mergeable mergeStateStatus canBeRebased
          baseRef { target { oid } }
          commits(first: 1) { nodes { commit { parents(first: 2) { totalCount nodes { oid } } } } } }
      }
    }' --jq '.data.repository | .rebaseMergeAllowed as $r | .pullRequest | "\(.state) \(.baseRefName) \(.mergeable) \(.mergeStateStatus) \(.canBeRebased) \($r) \((.commits.nodes[0].commit.parents // {}) as $p | .baseRef.target.oid as $b | $b != null and $p.totalCount == 1 and $p.nodes[0].oid == $b)"') \
    || { sleep 60; continue; }
  set -- $info

  # Merged or closed: nothing left to do.
  [ "$1" = OPEN ] || { echo "#$pr is $1, watch ends"; exit 0; }

  # Retargeted (the pull request below it in a stack merged and its branch was deleted).
  [ "$2" = "$base" ] || { [ -n "$base" ] && echo "#$pr now targets $2"; base=$2; }

  # Why GitHub cannot land it, or nothing when it can (or has not decided yet).
  why=
  if [ "$3" = CONFLICTING ]; then why="conflicts with $base"
  elif [ "$3" = MERGEABLE ] && [ "$5" = false ] && [ "$6" != false ] && [ "$7" != true ]; then why="cannot be rebased onto $base by GitHub"
  elif [ "$3" = MERGEABLE ] && [ "$4" = BEHIND ]; then why="is behind $base, which must be up to date to merge"
  fi

  # Report a block once, when it starts, not every minute it lasts; UNKNOWN keeps the last answer.
  [ "$3" = UNKNOWN ] || {
    [ -n "$why" ] && [ "$why" != "$was" ] && echo "#$pr cannot land: it $why"
    was=$why
  }

  sleep 60
done
