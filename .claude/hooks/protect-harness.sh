#!/usr/bin/env bash
# PreToolUse-hook (Edit/Write/MultiEdit/NotebookEdit en Bash): de agent mag zijn eigen harness niet aanpassen.
# Zonder deze hook kan een agent die vastloopt op verify-dotnet of een architectuurtest de hook, de instellingen
# of de test veranderen in plaats van de code. Beschermd zijn standaard:
#   .claude/hooks/*, .claude/settings.json, .claude/settings.local.json, .github/workflows/*
# Extra paden per repo (globs relatief aan de root, gescheiden door spatie, ':' of ';'):
#   HARNESS_PROTECTED_PATHS="tests/Acme.ArchitectureTests/*"
# Een '*' matcht ook over mappen heen. Bash-commando's worden geblokkeerd als ze een beschermd pad noemen en
# iets lijken te schrijven, verplaatsen of verwijderen (een grove controle, geen garantie).
# Uitzetten (alleen door jou, in je eigen shell of sessie): ALLOW_HARNESS_EDITS=1
set -uo pipefail
# shellcheck source=lib.sh
source "$(dirname "${BASH_SOURCE[0]}")/lib.sh"
read_hook_input

[[ -n "${ALLOW_HARNESS_EDITS:-}" ]] && exit 0

globs=()
while IFS= read -r g; do
  globs+=("$g")
done < <(split_list ".claude/hooks/* .claude/settings.json .claude/settings.local.json .github/workflows/* ${HARNESS_PROTECTED_PATHS:-}")

reason() {
  block "Geblokkeerd: '$1' hoort bij de harness (hooks, instellingen, CI of tests die de regels bewaken) en mag je niet aanpassen.
Faalt een controle, los dan de oorzaak in de code op. Moet dit bestand echt veranderen, leg dan aan de gebruiker uit wat en waarom; die doet het zelf of zet de bescherming tijdelijk uit met ALLOW_HARNESS_EDITS=1."
}

tool="$(json_top tool_name)"

if [[ "$tool" == "Bash" ]]; then
  cmd="$(json_field command)"
  [[ -z "$cmd" ]] && exit 0
  # Schrijven, verplaatsen of verwijderen; '2>/dev/null' en '>&' tellen niet als schrijven.
  writes='((^|[^0-9&>])>>?[^&]|(^|[^[:alnum:]_.-])(tee|rm|mv|cp|ln|chmod|truncate|dd|install|rsync|unlink|Set-Content|Add-Content|Out-File|Remove-Item|Move-Item|Copy-Item)([^[:alnum:]_-]|$)|sed[[:space:]]+(-[a-zA-Z]*[[:space:]]+)*-[a-zA-Z]*i|perl[[:space:]]+-[a-zA-Z]*i|git[[:space:]]+(checkout|restore|rm|mv|apply|stash)([[:space:]]|$)|(python3?|node|pwsh|powershell)[[:space:]])'
  grep -Eq -- "$writes" <<< "$cmd" || exit 0
  for g in "${globs[@]}"; do
    prefix="${g%%\**}"
    [[ -n "$prefix" ]] || continue
    if [[ "$cmd" == *"$prefix"* ]]; then
      reason "$prefix"
    fi
  done
  exit 0
fi

file="$(json_field file_path)"
[[ -z "$file" ]] && file="$(json_field notebook_path)"
[[ -z "$file" ]] && exit 0
rel="$(rel_path "$file")"

for g in "${globs[@]}"; do
  # shellcheck disable=SC2053 # $g is bewust een glob
  if [[ "$rel" == $g ]]; then
    reason "$rel"
  fi
done
exit 0
