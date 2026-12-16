#!/usr/bin/env bash
# PreToolUse-hook (Edit/Write/MultiEdit): vangt de bekende manieren om een build of test groen te krijgen
# zonder iets op te lossen. Een Stop-hook als verify-dotnet beloont anders precies dat gedrag.
#
# De hook vergelijkt de nieuwe tekst met de oude (old_string bij Edit, het bestaande bestand bij Write) en
# reageert alleen als er iets bijkomt, zodat bestaande uitzonderingen elders in het bestand niet hinderen:
#   - tests overslaan: [Skip], [Ignore], [Explicit], Skip = "...", Skip.Test(...), Assert.Inconclusive(...)
#   - waarschuwingen of analyzers uitzetten: #pragma warning disable, <NoWarn>, [SuppressMessage],
#     TreatWarningsAsErrors=false, RunAnalyzers=false, dotnet_diagnostic.X.severity = none/silent/suggestion,
#     #nullable disable, [ExcludeFromCodeCoverage]
#   - minder asserts in een testbestand (alleen in tests; kan ook een gewone refactor zijn)
# Gegenereerde code (*.Designer.cs, *.g.cs, *ModelSnapshot.cs, ...) wordt overgeslagen.
#
# Standaard vraagt de hook jou om bevestiging (ask): jij beslist, de agent kan er niet omheen. In claude -p
# (geen mens om te vragen) wordt de wijziging dan geweigerd. Met TEST_WEAKENING_MODE=deny blokkeert hij altijd.
# Uitzetten: ALLOW_TEST_WEAKENING=1
set -uo pipefail
# shellcheck source=lib.sh
source "$(dirname "${BASH_SOURCE[0]}")/lib.sh"
read_hook_input

[[ -n "${ALLOW_TEST_WEAKENING:-}" ]] && exit 0

file="$(json_field file_path)"
[[ -z "$file" ]] && exit 0
rel="$(rel_path "$file")"
case "$rel" in
  # Gegenereerde code (EF Core-migraties, designers, source generators) zet zelf waarschuwingen uit.
  *.Designer.cs|*.designer.cs|*.g.cs|*.g.i.cs|*.generated.cs|*ModelSnapshot.cs) exit 0 ;;
  *.cs|*.csproj|*.props|*.targets|*.editorconfig|*.globalconfig) ;;
  *) exit 0 ;;
esac

# Nieuwe en oude tekst van de aanroep.
if has_jq; then
  new="$(jq -r '[.tool_input.content, .tool_input.new_string, (.tool_input.edits[]?.new_string)] | map(select(. != null)) | join("\n")' <<< "$HOOK_INPUT" 2>/dev/null)"
  old="$(jq -r '[.tool_input.old_string, (.tool_input.edits[]?.old_string)] | map(select(. != null)) | join("\n")' <<< "$HOOK_INPUT" 2>/dev/null)"
  is_write="$(jq -r 'if .tool_input.content != null then "1" else "" end' <<< "$HOOK_INPUT" 2>/dev/null)"
else
  # Zonder jq: MultiEdit (edits[]) wordt niet gezien. Regeleinden blijven als \n staan; voor de patronen maakt dat niet uit.
  content="$(json_field content)"
  new="$content$(json_field new_string)"
  old="$(json_field old_string)"
  is_write=""
  [[ -n "$content" ]] && is_write=1
fi
[[ -z "$new" ]] && exit 0

# Bij Write vervangt de nieuwe inhoud het hele bestand: vergelijk met wat er nu staat.
if [[ -n "$is_write" ]]; then
  existing="$(to_slash "$file")"
  old="$(cat "$existing" 2>/dev/null || true)"
fi

count() { # count <regex> <tekst>
  local n
  n="$(grep -Eo -- "$1" <<< "$2" | wc -l)"
  printf '%s' "${n//[[:space:]]/}"
}

skips='\[(Skip|Ignore|Explicit)[](]|Skip[[:space:]]*=[[:space:]]*"|Skip\.(Test|If|Unless|When)[[:space:]]*\(|Assert\.(Inconclusive|Ignore)[[:space:]]*\('
suppress='#pragma[[:space:]]+warning[[:space:]]+disable|<NoWarn>|SuppressMessage(Attribute)?[[:space:]]*\(|ExcludeFromCodeCoverage|<(TreatWarningsAsErrors|RunAnalyzers|RunAnalyzersDuringBuild|EnforceCodeStyleInBuild)>[[:space:]]*false|dotnet_diagnostic\.[A-Za-z0-9_]+\.severity[[:space:]]*=[[:space:]]*(none|silent|suggestion)|#nullable[[:space:]]+disable|<Nullable>[[:space:]]*disable'
asserts='\.Should\(\)|Assert\.[A-Z]|\.Received\(|\.DidNotReceive\(|ShouldSucceed\(|ShouldFail\(|Verify(Async)?\('

found=()
(( $(count "$skips" "$new") > $(count "$skips" "$old") )) && found+=("een test wordt overgeslagen")
(( $(count "$suppress" "$new") > $(count "$suppress" "$old") )) && found+=("waarschuwingen, analyzers of coverage worden uitgezet")
case "$rel" in
  *[Tt]est*)
    if [[ -n "$old" ]] && (( $(count "$asserts" "$new") < $(count "$asserts" "$old") )); then
      found+=("er verdwijnen asserts uit een test")
    fi
    ;;
esac
[[ ${#found[@]} -eq 0 ]] && exit 0

what="$(printf '%s; ' "${found[@]}")"
what="${what%; }"
msg="Deze wijziging in $rel verzwakt mogelijk een controle: $what.
Los de oorzaak op in plaats van de controle uit te zetten. Is dit echt de bedoeling, leg dan uit waarom."

if [[ "${TEST_WEAKENING_MODE:-ask}" == "deny" ]]; then
  block "Geblokkeerd: $msg Vraag de gebruiker om het zelf te doen of het toe te staan met ALLOW_TEST_WEAKENING=1."
fi
ask "$msg"
