#!/usr/bin/env bash
# Stop-hook: Claude mag pas stoppen als de solution bouwt en de snelle tests slagen.
# Dit is een sensor: CLAUDE.md kan vragen om te bouwen en te testen, deze hook dwingt het af.
#
# - Draait alleen als er sinds de laatste geslaagde controle iets veranderd is aan code of projectbestanden
#   (of er een nieuwe commit is). Een beurt zonder wijzigingen kost dus niets.
# - Faalt de build of een test, dan blokkeert de hook (exit 2) en krijgt Claude de foutregels te zien.
# - Lusbeveiliging: na VERIFY_DOTNET_MAX_BLOCKS (standaard 3) blokkades op rij laat de hook Claude stoppen
#   en meldt hij aan jou dat de controle nog faalt.
#
# Instellen (bijvoorbeeld in het blok "env" van .claude/settings.json):
#   VERIFY_DOTNET_SOLUTION    solution om te bouwen (standaard: eerste *.slnx, anders *.sln in de root)
#   VERIFY_DOTNET_BUILD_CMD   eigen buildcommando (standaard: dotnet build <solution>)
#   VERIFY_DOTNET_TEST_CMD    testcommando; leeg = alleen bouwen. Houd het snel: unit- en architectuurtests,
#                             geen integratietests die Docker nodig hebben
#   VERIFY_DOTNET_MAX_BLOCKS  maximaal aantal blokkades op rij (standaard 3)
# Uitzetten: SKIP_DOTNET_VERIFY=1
set -uo pipefail
# shellcheck source=lib.sh
source "$(dirname "${BASH_SOURCE[0]}")/lib.sh"
read_hook_input

[[ -n "${SKIP_DOTNET_VERIFY:-}" ]] && exit 0

root="${CLAUDE_PROJECT_DIR:-$PWD}"
cd "$root" || exit 0

# De SDK uit global.json staat soms alleen in %LOCALAPPDATA%\Microsoft\dotnet (installatie zonder adminrechten).
needs_local_sdk() {
  command -v dotnet >/dev/null 2>&1 || return 0
  [[ -f global.json ]] || return 1
  local want
  want="$(sed -nE 's/.*"version"[[:space:]]*:[[:space:]]*"([0-9]+)\..*/\1/p' global.json | head -n 1)"
  [[ -n "$want" ]] || return 1
  grep -qE "^${want}\." <<< "$(dotnet --list-sdks 2>/dev/null)" && return 1
  return 0
}
if [[ -n "${LOCALAPPDATA:-}" ]] && needs_local_sdk; then
  local_sdk="$LOCALAPPDATA/Microsoft/dotnet"
  command -v cygpath >/dev/null 2>&1 && local_sdk="$(cygpath -u "$local_sdk")"
  [[ -d "$local_sdk" ]] && export PATH="$local_sdk:$PATH"
fi
if ! command -v dotnet >/dev/null 2>&1; then
  echo "verify-dotnet: dotnet niet gevonden, controle overgeslagen." >&2
  exit 0
fi

solution="${VERIFY_DOTNET_SOLUTION:-}"
if [[ -z "$solution" ]]; then
  for pattern in '*.slnx' '*.sln'; do
    for f in $pattern; do
      [[ -f "$f" ]] && { solution="$f"; break 2; }
    done
  done
fi
build_cmd="${VERIFY_DOTNET_BUILD_CMD:-}"
if [[ -z "$build_cmd" ]]; then
  [[ -n "$solution" ]] || exit 0
  build_cmd="dotnet build \"$solution\" --nologo -v quiet -tl:off"
fi
test_cmd="${VERIFY_DOTNET_TEST_CMD:-}"
max_blocks="${VERIFY_DOTNET_MAX_BLOCKS:-3}"

# Toestand per project, buiten de repo.
state_dir="${TMPDIR:-/tmp}/claude-verify-dotnet"
mkdir -p "$state_dir" 2>/dev/null || exit 0
key="$(printf '%s' "$root" | sha1sum | cut -c1-16)"
passed_file="$state_dir/$key.passed"
blocks_file="$state_dir/$key.blocks"

# Bestanden die de build of de tests kunnen veranderen.
paths=(
  ':(glob)**/*.cs' ':(glob)**/*.csproj' ':(glob)**/*.props' ':(glob)**/*.targets'
  ':(glob)**/*.slnx' ':(glob)**/*.sln' ':(glob)**/*.razor' ':(glob)**/*.cshtml'
  ':(glob)**/.editorconfig' 'global.json'
)

# Vingerafdruk van HEAD plus alle niet-gecommitte wijzigingen aan die bestanden.
in_git=0
git rev-parse --is-inside-work-tree >/dev/null 2>&1 && in_git=1
fingerprint=""
tree_clean=0
if [[ $in_git -eq 1 ]]; then
  [[ -z "$(git status --porcelain=v1 -uall -- "${paths[@]}" 2>/dev/null)" ]] && tree_clean=1
  fingerprint="$({
    git rev-parse HEAD 2>/dev/null
    git diff HEAD --binary -- "${paths[@]}" 2>/dev/null
    git ls-files -z --others --exclude-standard -- "${paths[@]}" 2>/dev/null | xargs -0 -r sha1sum
  } | sha1sum | cut -d' ' -f1)"
fi

last_passed="$(cat "$passed_file" 2>/dev/null || true)"
if [[ -n "$fingerprint" ]]; then
  [[ "$fingerprint" == "$last_passed" ]] && exit 0
  # Eerste beurt van een sessie zonder wijzigingen: wat gecommit is, is aan CI. Onthoud het als startpunt.
  if [[ $tree_clean -eq 1 && -z "$last_passed" ]]; then
    printf '%s' "$fingerprint" > "$passed_file"
    exit 0
  fi
fi

# Een nieuwe beurt (niet voortgezet door een stop-hook) begint met een schone teller.
[[ "$(json_top stop_hook_active)" == "true" ]] || rm -f "$blocks_file"

log="$(mktemp)"
trap 'rm -f "$log"' EXIT

failed=""
if ! bash -c "$build_cmd" >"$log" 2>&1; then
  failed="build"
  details="$(grep -E 'error [A-Z]+[0-9]+|: error ' "$log" | sort -u | head -n 30)"
  [[ -n "$details" ]] || details="$(tail -n 30 "$log")"
elif [[ -n "$test_cmd" ]] && ! bash -c "$test_cmd" >"$log" 2>&1; then
  failed="tests"
  details="$(grep -iE 'failed|error' "$log" | head -n 40)"
  [[ -n "$details" ]] || details="$(tail -n 40 "$log")"
fi

if [[ -z "$failed" ]]; then
  [[ -n "$fingerprint" ]] && printf '%s' "$fingerprint" > "$passed_file"
  rm -f "$blocks_file"
  exit 0
fi

blocks="$(cat "$blocks_file" 2>/dev/null || echo 0)"
[[ "$blocks" =~ ^[0-9]+$ ]] || blocks=0
if (( blocks >= max_blocks )); then
  rm -f "$blocks_file"
  # Naar jou, niet naar Claude: de lus stopt hier.
  printf '{"systemMessage": "verify-dotnet: de %s faalt nog na %s pogingen. Controleer het zelf."}\n' "$failed" "$max_blocks"
  exit 0
fi
echo $((blocks + 1)) > "$blocks_file"

if [[ "$failed" == "build" ]]; then
  what="De build faalt ($build_cmd)."
else
  what="De tests falen ($test_cmd)."
fi
block "verify-dotnet: $what Je bent nog niet klaar: los dit op en controleer het opnieuw voordat je stopt.
Is de fout niet door jouw wijziging ontstaan of kun je hem niet oplossen, zeg dat dan expliciet in je antwoord.

$details"
