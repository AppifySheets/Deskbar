#!/usr/bin/env bash
# Watches one open pull request's base and prints a line whenever the session has to act:
# the base branch moved, the pull request was retargeted, or it started to conflict.
# It ends by itself once the pull request is no longer open (merged or closed).
#
# Run it in a Monitor, as the fallback for a session whose prompt line does NOT say that Deskbar
# watches its pull request (gh missing or signed out, Deskbar not running, a pull request no task
# owns). When Deskbar does watch it, do not run this: rebase and push when Deskbar's nudge comes.
# A Monitor lasts at most 30 minutes and dies with the session, so re-arm it when it expires.
# Each printed line except the final "watch ends" one means: run the refresh-pr skill now
# (see docs/claude/pull-requests.md). Start it from the worktree root, since the path is relative.
#
# Usage: bash scripts/watch-pr.sh <pr number> [owner/repo]   (repo defaults to AppifySheets/Deskbar)

pr=${1:?usage: watch-pr.sh <pr number> [owner/repo]}
repo=${2:-AppifySheets/Deskbar}
base=; head=; was=

while true; do
  # One call gives the three facts the loop reacts to; on a network hiccup, try again next minute.
  info=$(gh pr view "$pr" --repo "$repo" --json state,baseRefName,mergeable \
    --jq '"\(.state) \(.baseRefName) \(.mergeable)"') || { sleep 60; continue; }
  set -- $info

  # Merged or closed: nothing left to keep up to date.
  [ "$1" = OPEN ] || { echo "#$pr is $1, watch ends"; exit 0; }

  # Retargeted (the pull request below it in a stack merged and its branch was deleted):
  # remember the new base and forget the old base's head.
  [ "$2" = "$base" ] || { [ -n "$base" ] && echo "#$pr now targets $2"; base=$2; head=; }

  # The base moved: the pull request is behind and needs a rebase.
  h=$(gh api "repos/$repo/commits/$base" --jq .sha) || h=$head
  [ -z "$head" ] || [ "$h" = "$head" ] || echo "$base moved to ${h:0:7}"
  head=$h

  # Report a conflict once, when it starts, not every minute it lasts.
  [ "$3" = CONFLICTING ] && [ "$was" != CONFLICTING ] && echo "#$pr conflicts with $base"
  was=$3

  sleep 60
done
