namespace bangka.Objects;

/// <summary>
/// The root-owned helper installed on the server by `bangka server init`. It is the
/// ONLY command the deploy (SSH) user may run via sudo. Everything that needs root
/// (systemd units, service control, cloudflared config, trust key) goes through it,
/// and it validates every argument and every staged file itself — so a stolen deploy
/// key can manage Bangka services but cannot become root. Plain file work under
/// /srv/bangka needs no root at all: that tree is owned by the deploy user.
/// </summary>
public static class RemoteHelper
{
    public const string Path = "/usr/local/lib/bangka/bangka-helper";

    /// <summary>Directory (deploy-owned) where files are staged for the helper.</summary>
    public const string StagingDir = bangka_lib.Constants.ServicesBase + "/.staging";

    /// <summary>Bump when the script changes; `server init` reinstalls on mismatch.</summary>
    public const string Version = "1";

    public const string Script = """
#!/bin/bash
# bangka-helper — managed by 'bangka server init'. DO NOT EDIT.
# The only command the bangka deploy user may run via sudo. Validates all input.
set -euo pipefail
umask 022
export PATH=/usr/sbin:/usr/bin:/sbin:/bin
HELPER_VERSION=1
BASE=/srv/bangka
STAGE=$BASE/.staging
UNITDIR=/etc/systemd/system
MARK='# managed-by: bangka'
NAME_RE='^[A-Za-z0-9][A-Za-z0-9_.-]{0,63}$'
HOST_RE='^[A-Za-z0-9]([A-Za-z0-9.-]{0,251}[A-Za-z0-9])?$'
URL_RE='^https?://[A-Za-z0-9._-]+(:[0-9]{1,5})?(/[A-Za-z0-9._~/-]*)?$'

CLEANUP=()
trap 'rm -f -- ${CLEANUP[@]+"${CLEANUP[@]}"}' EXIT
die() { echo "bangka-helper: $*" >&2; exit 1; }
need_name() { [[ "${1:-}" =~ $NAME_RE ]] || die "invalid service name"; [[ "$1" != *..* ]] || die "invalid service name"; }
unit_of() { echo "$UNITDIR/$1.service"; }
is_managed() { [[ -f "$(unit_of "$1")" ]] && head -n1 "$(unit_of "$1")" | grep -qxF "$MARK"; }
need_managed() { is_managed "$1" || die "$1 is not a bangka-managed unit"; }

# Copy a staged, deploy-owned file into a root-owned temp file (no symlinks,
# regular file, size-capped) so later checks can't be raced.
take_staged() {
  local src="$STAGE/$1" max="$2" tmp
  [[ "$1" =~ ^[A-Za-z0-9._-]+$ ]] || die "bad staged name"
  [[ -f "$src" && ! -L "$src" ]] || die "staged file missing: $1"
  [[ $(stat -c %s "$src") -le $max ]] || die "staged file too large: $1"
  tmp=$(mktemp)
  CLEANUP+=("$tmp")
  cat -- "$src" > "$tmp"
  rm -f -- "$src"
  echo "$tmp"
}

validate_unit() {
  local name="$1" f="$2" n=0 line good re
  local en; en=$(printf '%s' "$name" | sed 's/[.]/\\./g')
  local ok=(
    '^$' '^#.*$' '^\[(Unit|Service|Install)\]$'
    '^Description=[^%]*$' '^After=network(-online)?\.target$' '^Wants=network-online\.target$'
    '^Type=simple$' '^DynamicUser=yes$'
    "^StateDirectory=bangka/${en}(/[A-Za-z0-9._-]+)*\$"
    "^WorkingDirectory=/srv/bangka/${en}\$"
    "^ExecStart=/[A-Za-z0-9/._-]+ /srv/bangka/${en}/[A-Za-z0-9._-]+\\.dll\$"
    '^Restart=(no|always|on-failure|on-abnormal|on-abort|on-success)$' '^RestartSec=[0-9]{1,4}$'
    '^Environment=ASPNETCORE_ENVIRONMENT=[A-Za-z0-9_-]*$'
    '^Environment=ASPNETCORE_URLS=http://(0\.0\.0\.0|127\.0\.0\.1|\[::\]):[0-9]{1,5}$'
    '^Environment=DOTNET_[A-Za-z0-9_]+=[A-Za-z0-9_.-]*$'
    "^EnvironmentFile=/srv/bangka/\\.env/${en}\\.env\$"
    "^SyslogIdentifier=${en}\$" '^Standard(Output|Error)=journal$'
    '^(MemoryMax|MemoryHigh)=[0-9]{1,6}[KMG]?$' '^CPUQuota=[0-9]{1,4}%$' '^TasksMax=[0-9]{1,6}$'
    '^(NoNewPrivileges|PrivateTmp|PrivateDevices|ProtectKernelTunables|ProtectKernelModules|ProtectKernelLogs|ProtectControlGroups|ProtectClock|ProtectHostname|RestrictSUIDSGID|RestrictRealtime|LockPersonality|ProtectHome)=yes$'
    '^ProtectSystem=(strict|full)$' '^RestrictAddressFamilies=AF_UNIX AF_INET AF_INET6$'
    '^WantedBy=multi-user\.target$'
  )
  grep -qxF 'DynamicUser=yes' "$f" || die "unit must set DynamicUser=yes"
  while IFS= read -r line || [[ -n "$line" ]]; do
    n=$((n+1)); good=0
    for re in "${ok[@]}"; do [[ "$line" =~ $re ]] && { good=1; break; }; done
    [[ $good == 1 ]] || die "unit line $n is not allowed"
  done < "$f"
  # The interpreter must be a root-owned, non-writable executable.
  local exe; exe=$(sed -n 's/^ExecStart=\([^ ]*\) .*/\1/p' "$f" | head -n1)
  [[ -n "$exe" && -x "$exe" ]] || die "ExecStart interpreter not found"
  exe=$(readlink -f -- "$exe")
  [[ $(stat -c %u "$exe") == 0 ]] || die "interpreter must be root-owned"
  [[ -z $(find "$exe" -maxdepth 0 -perm /022) ]] || die "interpreter must not be group/world writable"
}

cmd_unit_install() {
  local name="$1"; need_name "$name"
  local unit; unit=$(unit_of "$name")
  if [[ -e "$unit" ]] && ! is_managed "$name"; then die "refusing to overwrite unmanaged unit $name"; fi
  local tmp; tmp=$(take_staged "$name.service" 65536)
  CLEANUP+=("$tmp")
  validate_unit "$name" "$tmp"
  { echo "$MARK"; cat "$tmp"; } > "$unit.bangka-new"
  chmod 644 "$unit.bangka-new"; chown root:root "$unit.bangka-new"
  mv -f "$unit.bangka-new" "$unit"
  systemctl daemon-reload
}

cmd_unit_remove() {
  local name="$1"; need_name "$name"
  [[ -e "$(unit_of "$name")" ]] || exit 0
  need_managed "$name"
  systemctl disable --now "$name" >/dev/null 2>&1 || true
  rm -f "$(unit_of "$name")"
  systemctl daemon-reload
  systemctl reset-failed "$name" >/dev/null 2>&1 || true
}

cmd_svc() {
  local action="$1" name="$2"; need_name "$name"
  case "$action" in start|stop|restart|enable|disable|reset-failed) ;; *) die "action not allowed";; esac
  need_managed "$name"
  systemctl "$action" -- "$name"
}

cmd_clean_state() {
  local name="$1"; need_name "$name"
  if is_managed "$name"; then systemctl clean --what=state -- "$name" >/dev/null 2>&1 || true; fi
  rm -rf -- "/var/lib/bangka/$name" "/var/lib/private/bangka/$name"
}

CF_DIR=/etc/cloudflared
CF_MAIN=$CF_DIR/config.yml

cf_reload() { systemctl reload cloudflared >/dev/null 2>&1 || systemctl restart cloudflared >/dev/null 2>&1 || true; }

cmd_cf_add() {
  local name="$1" host="$2" url="$3" tunnel="${4:-}" creds="${5:-}"
  need_name "$name"
  [[ "$host" =~ $HOST_RE ]] || die "invalid hostname"
  [[ "$url" =~ $URL_RE ]] || die "invalid service url"
  mkdir -p "$CF_DIR"
  if [[ -f "$CF_MAIN" ]]; then
    if grep -qE "^[[:space:]]*- hostname: ${host//./\\.}[[:space:]]*$" "$CF_MAIN"; then echo "exists"; exit 0; fi
    local tmp; tmp=$(mktemp); CLEANUP+=("$tmp")
    awk -v h="$host" -v u="$url" '
      !done && /^[[:space:]]*- service: http_status:404/ { print "  - hostname: " h; print "    service: " u; done=1 }
      { print }
      END { if (!done) { print "  - hostname: " h; print "    service: " u } }' "$CF_MAIN" > "$tmp"
    cp --preserve=mode,ownership "$CF_MAIN" "$CF_MAIN.bangka-bak"
    cat "$tmp" > "$CF_MAIN"
  else
    [[ "$tunnel" =~ ^[A-Za-z0-9-]{1,64}$ ]] || die "invalid tunnel id"
    [[ "$creds" =~ ^/etc/cloudflared/[A-Za-z0-9._-]+\.json$ ]] || die "invalid credentials file"
    printf 'tunnel: %s\ncredentials-file: %s\n\ningress:\n  - hostname: %s\n    service: %s\n  - service: http_status:404\n' \
      "$tunnel" "$creds" "$host" "$url" > "$CF_DIR/$name.yml"
  fi
  cf_reload
}

cmd_cf_remove() {
  local name="$1" host="${2:-}"; need_name "$name"
  rm -f -- "$CF_DIR/$name.yml"
  if [[ -n "$host" && -f "$CF_MAIN" ]]; then
    [[ "$host" =~ $HOST_RE ]] || die "invalid hostname"
    local tmp; tmp=$(mktemp); CLEANUP+=("$tmp")
    awk -v h="$host" '
      skip && /^[[:space:]]+service:/ { skip=0; next }
      { skip=0 }
      $0 ~ "^[[:space:]]*- hostname: " h "[[:space:]]*$" { skip=1; next }
      { print }' "$CF_MAIN" > "$tmp"
    cat "$tmp" > "$CF_MAIN"
  fi
  cf_reload
}

cmd_trust_set() {
  local pub fp; pub=$(take_staged trusted.pub 8192); fp=$(take_staged trusted.fingerprint 512)
  CLEANUP+=("$pub" "$fp")
  head -n1 "$pub" | grep -qx -- '-----BEGIN PUBLIC KEY-----' || die "not a PEM public key"
  grep -qvE '^(-----(BEGIN|END) PUBLIC KEY-----|[A-Za-z0-9+/=]+)$' "$pub" && die "malformed public key"
  grep -qvE '^[A-Za-z0-9:+/=_-]+$' "$fp" && die "malformed fingerprint"
  install -d -m 755 -o root -g root /etc/bangka
  install -m 644 -o root -g root "$pub" /etc/bangka/trusted.pub
  install -m 644 -o root -g root "$fp" /etc/bangka/trusted.fingerprint
  rm -f /etc/bangka/trusted.key
}

cmd_trust_clear() { rm -f /etc/bangka/trusted.pub /etc/bangka/trusted.fingerprint /etc/bangka/trusted.key; }

case "${1:-}" in
  version)      echo "$HELPER_VERSION" ;;
  unit-install) cmd_unit_install "${2:-}" ;;
  unit-remove)  cmd_unit_remove "${2:-}" ;;
  svc)          cmd_svc "${2:-}" "${3:-}" ;;
  clean-state)  cmd_clean_state "${2:-}" ;;
  cf-add)       cmd_cf_add "${2:-}" "${3:-}" "${4:-}" "${5:-}" "${6:-}" ;;
  cf-remove)    cmd_cf_remove "${2:-}" "${3:-}" ;;
  trust-set)    cmd_trust_set ;;
  trust-clear)  cmd_trust_clear ;;
  *) die "usage: bangka-helper {version|unit-install|unit-remove|svc|clean-state|cf-add|cf-remove|trust-set|trust-clear}" ;;
esac
""";
}
