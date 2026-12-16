#!/usr/bin/env bash
# PreToolUse-hook (Read/Grep/Bash): blokkeert het lezen van bestanden die geheimen bevatten.
# scan-secrets.sh houdt geheimen tegen die de agent wil schrijven; deze hook houdt ze uit de context.
# Wat de agent leest, gaat naar het model en blijft in het transcript staan.
#
# Standaard geblokkeerd:
#   .env en .env.* (niet .env.example/.sample/.template/.dist), *.pfx, *.p12, *.pem, *.key, *.snk,
#   private SSH-keys (id_rsa, id_ed25519, ...; niet *.pub), *.publishsettings, local.settings.json, secrets.json,
#   alles onder .ssh/, .aws/, .azure/, UserSecrets/, plus .kube/config, .docker/config.json, .git-credentials, .netrc
#   en commando's die tokens of de omgeving tonen: dotnet user-secrets list, az account get-access-token,
#   gh auth token, printenv, env zonder argumenten.
# Extra patronen per repo (globs op de bestandsnaam of het pad, gescheiden door spatie, ':' of ';'):
#   SECRET_READ_PATTERNS="appsettings.Local.json *.tfvars"
# Grenzen: Grep over een hele map zonder path of glob wordt niet tegengehouden (ripgrep slaat .gitignore-bestanden
# meestal over), en een Bash-commando dat het pad zelf opbouwt, ziet de hook niet.
# Uitzetten (alleen door jou): ALLOW_SECRET_READS=1
set -uo pipefail
# shellcheck source=lib.sh
source "$(dirname "${BASH_SOURCE[0]}")/lib.sh"
read_hook_input

[[ -n "${ALLOW_SECRET_READS:-}" ]] && exit 0

extra=()
while IFS= read -r g; do
  extra+=("$(tr '[:upper:]' '[:lower:]' <<< "$g")")
done < <(split_list "${SECRET_READ_PATTERNS:-}")

# is_secret_path <pad>: lijkt dit pad op een bestand met geheimen?
is_secret_path() {
  local p b g
  p="$(to_slash "$1" | tr '[:upper:]' '[:lower:]')"
  p="${p%\"}"; p="${p#\"}"; p="${p%\'}"; p="${p#\'}"
  [[ -z "$p" ]] && return 1
  b="${p##*/}"
  case "$b" in
    .env.example|.env.sample|.env.template|.env.dist|*.pub) return 1 ;;
    .env|.env.*|*.pfx|*.p12|*.pem|*.key|*.snk|id_rsa|id_dsa|id_ecdsa|id_ed25519|*.publishsettings|local.settings.json|secrets.json|.git-credentials|.netrc)
      return 0 ;;
  esac
  case "/$p" in
    */.ssh/*|*/.aws/*|*/.azure/*|*/usersecrets/*|*/.kube/config|*/.docker/config.json) return 0 ;;
  esac
  for g in "${extra[@]}"; do
    # shellcheck disable=SC2053 # $g is bewust een glob
    [[ "$b" == $g || "$p" == $g || "$p" == */$g ]] && return 0
  done
  return 1
}

reason() {
  block "Geblokkeerd: '$1' bevat waarschijnlijk geheimen, en wat je leest komt in de context en het transcript terecht.
Werk met de namen van de instellingen, een .env.example of de documentatie in plaats van de waarden. Heb je een waarde echt nodig, vraag de gebruiker dan om de relevante (niet-geheime) informatie; die kan de controle ook tijdelijk uitzetten met ALLOW_SECRET_READS=1."
}

tool="$(json_top tool_name)"
case "$tool" in
  Read)
    f="$(json_field file_path)"
    is_secret_path "$f" && reason "$(rel_path "$f")"
    ;;
  Grep)
    for field in path glob; do
      v="$(json_field "$field")"
      # Een glob als '.env*' of '**/*.pfx': test hem zonder sterretjes.
      [[ -n "$v" ]] && is_secret_path "${v//\*/}" && reason "$v"
    done
    ;;
  Bash)
    cmd="$(json_field command)"
    [[ -z "$cmd" ]] && exit 0
    if grep -Eq -- 'dotnet[[:space:]]+user-secrets[[:space:]]+list|az[[:space:]]+account[[:space:]]+get-access-token|gh[[:space:]]+auth[[:space:]]+token|(^|[;&|[:space:]])printenv([[:space:]]|$|[;&|])|(^|[;&|])[[:space:]]*env[[:space:]]*($|[;&|])|Get-ChildItem[[:space:]]+Env:' <<< "$cmd"; then
      reason "een commando dat tokens of omgevingsvariabelen toont"
    fi
    while IFS= read -r token; do
      [[ -n "$token" ]] && is_secret_path "$token" && reason "$token"
    done < <(tr '\t;|&<>()=,' '          ' <<< "$cmd" | tr -s ' ' '\n')
    ;;
esac
exit 0
