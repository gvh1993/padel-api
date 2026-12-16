#!/usr/bin/env bash
# Gedeelde hulpfuncties voor de Claude Code hooks. Wordt ge-source'd, niet direct uitgevoerd.
# Een hook krijgt een JSON-object op stdin (tool_name, tool_input, ...).

# Leest stdin één keer in HOOK_INPUT.
read_hook_input() {
  HOOK_INPUT="$(cat)"
}

# json_field <naam>: geeft de waarde van tool_input.<naam> (string) terug, leeg als die ontbreekt.
# Gebruikt jq als dat er is, anders een sed-fallback die voor gewone paden en commando's volstaat.
json_field() {
  local name="$1"
  if command -v jq >/dev/null 2>&1 && [[ -z "${HOOKS_FORCE_SED:-}" ]]; then
    printf '%s' "$HOOK_INPUT" | jq -r --arg n "$name" '.tool_input[$n] // empty' 2>/dev/null || true
  else
    printf '%s' "$HOOK_INPUT" \
      | sed -nE 's/.*"'"$name"'"[[:space:]]*:[[:space:]]*"(([^"\\]|\\.)*)".*/\1/p' \
      | head -n 1 \
      | sed -e 's/\\"/"/g' -e 's/\\\\/\\/g'
  fi
}

# json_top <naam>: geeft een veld op het hoogste niveau van de invoer terug (string, getal of boolean),
# leeg als het ontbreekt. Voor velden als session_id en stop_hook_active die niet onder tool_input staan.
json_top() {
  local name="$1"
  if command -v jq >/dev/null 2>&1 && [[ -z "${HOOKS_FORCE_SED:-}" ]]; then
    printf '%s' "$HOOK_INPUT" | jq -r --arg n "$name" '.[$n] // empty | tostring' 2>/dev/null || true
  else
    printf '%s' "$HOOK_INPUT" \
      | sed -nE 's/.*"'"$name"'"[[:space:]]*:[[:space:]]*("(([^"\\]|\\.)*)"|([A-Za-z0-9._-]+)).*/\2\4/p' \
      | head -n 1
  fi
}

# Geeft de naam van de huidige branch van het project, of leeg bij geen git-repo of detached HEAD.
current_branch() {
  local dir="${CLAUDE_PROJECT_DIR:-$PWD}" b
  b="$(git -C "$dir" rev-parse --abbrev-ref HEAD 2>/dev/null || true)"
  [[ "$b" == "HEAD" ]] && b=""
  printf '%s' "$b"
}

# Is deze branchnaam beschermd (nooit rechtstreeks op werken of naartoe pushen)?
is_protected_branch() {
  [[ "$1" =~ ^(master|main|release([/_-].*)?|releases/.*)$ ]]
}

# has_jq: is jq beschikbaar (en niet uitgezet voor tests)?
has_jq() {
  command -v jq >/dev/null 2>&1 && [[ -z "${HOOKS_FORCE_SED:-}" ]]
}

# to_slash <pad>: backslashes naar slashes (Windows geeft file_path met backslashes).
to_slash() {
  printf '%s' "${1//\\//}"
}

# rel_path <pad>: het pad relatief aan de projectroot, met slashes. Paden buiten het project blijven absoluut.
rel_path() {
  local p root
  p="$(to_slash "$1")"
  root="$(to_slash "${CLAUDE_PROJECT_DIR:-$PWD}")"
  root="${root%/}"
  # Windows: hoofdletters in de schijfletter kunnen verschillen. (tr i.p.v. ${p,,}: macOS heeft bash 3.2.)
  local lp lroot
  lp="$(tr '[:upper:]' '[:lower:]' <<< "$p")"
  lroot="$(tr '[:upper:]' '[:lower:]' <<< "$root")"
  if [[ "$lp" == "$lroot/"* ]]; then
    p="${p:$(( ${#root} + 1 ))}"
  fi
  printf '%s' "${p#./}"
}

# split_list <tekst>: splitst een lijst gescheiden door ':', ';' of witruimte in losse regels.
split_list() {
  tr ':;' '  ' <<< "$1" | tr -s '[:space:]' '\n' | sed '/^$/d'
}

# ask <bericht>: laat de gebruiker de tool-aanroep bevestigen in plaats van hem te blokkeren.
# Zonder iemand om te vragen (claude -p) wordt de aanroep geweigerd en leest Claude het bericht.
ask() {
  local msg="$1"
  if has_jq; then
    jq -cn --arg r "$msg" '{hookSpecificOutput: {hookEventName: "PreToolUse", permissionDecision: "ask", permissionDecisionReason: $r}}'
  else
    msg="${msg//\\/\\\\}"; msg="${msg//\"/\\\"}"; msg="${msg//$'\n'/\\n}"
    printf '{"hookSpecificOutput": {"hookEventName": "PreToolUse", "permissionDecision": "ask", "permissionDecisionReason": "%s"}}\n' "$msg"
  fi
  exit 0
}

# block <bericht>: stopt de tool-aanroep (exit 2); het bericht gaat naar Claude.
block() {
  printf '%s\n' "$1" >&2
  exit 2
}
