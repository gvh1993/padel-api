#!/usr/bin/env bash
# PreToolUse-hook (Bash) voor de subagent ado-reviewer: laat alleen git-leescommando's toe.
#   Toegestaan: git fetch origin [<branch> ...], git diff, git log, git show, git rev-parse, git status.
#   Geblokkeerd: al het andere, shell-operatoren (; & | > < ` $( ), git -c/-C, en opties die schrijven
#   of iets uitvoeren (--output, --ext-diff, --textconv, --upload-pack, --exec).
# Wordt niet in .claude/settings.json geregistreerd, maar in de frontmatter van .claude/agents/ado-reviewer.md.
set -uo pipefail
# shellcheck source=lib.sh
source "$(dirname "${BASH_SOURCE[0]}")/lib.sh"
read_hook_input

cmd="$(json_field command)"
# Overtollige spaties aan begin en eind negeren.
cmd="${cmd#"${cmd%%[![:space:]]*}"}"
cmd="${cmd%"${cmd##*[![:space:]]}"}"

deny() {
  block "Geblokkeerd voor de reviewer: $1 Alleen git fetch origin, git diff, git log, git show, git rev-parse en git status zijn toegestaan, zonder shell-operatoren."
}

[[ -z "$cmd" ]] && deny "leeg commando."
if [[ "$cmd" == *$'\n'* || "$cmd" =~ [\;\&\|\<\>\`] || "$cmd" == *'$('* ]]; then
  deny "shell-operatoren, omleidingen en meerdere commando's zijn niet toegestaan."
fi
if grep -Eq '(^|[[:space:]])(--output|--ext-diff|--textconv|--upload-pack|--exec|--receive-pack)([=[:space:]]|$)' <<< "$cmd"; then
  deny "deze optie kan schrijven of iets uitvoeren."
fi

if [[ "$cmd" =~ ^git[[:space:]]+fetch([[:space:]]+(-q|--quiet|--prune))*[[:space:]]+origin([[:space:]]+[A-Za-z0-9._/][A-Za-z0-9._/-]*)*$ ]]; then
  exit 0
fi
if [[ "$cmd" =~ ^git[[:space:]]+(diff|log|show|rev-parse|status)([[:space:]]|$) ]]; then
  exit 0
fi
deny "'$cmd' is geen toegestaan git-leescommando."
