#!/usr/bin/env bash
# Q04 deployment probe: verify the public HTTPS entry from the outside,
# independently of the container-internal health check.
#
# What it proves (exactly one GET, to /api/version):
#   * TLS handshake using the normal trust store — certificate chain, validity
#     period and hostname are all verified by curl; it never uses --insecure;
#   * an explicitly supplied private CA (--cacert / PIM_PUBLIC_CACERT) is
#     honoured for isolated acceptance and private-CA deployments — an
#     untrusted, expired or domain-mismatched certificate still fails the
#     handshake before any business request is made;
#   * the effective request scheme seen by the API is https
#     (X-Pim-Request-Scheme), i.e. the reverse proxy forwarded
#     X-Forwarded-Proto: https and the API trusted it;
#   * Strict-Transport-Security is present with a positive max-age, and the
#     API did not mark the request cleartext (X-Pim-Transport): a proxy that
#     forgets X-Forwarded-Proto surfaces here as stage=transport-headers;
#   * /api/version returns HTTP 200 with a JSON object whose "version" is a
#     non-empty string and whose "capabilities" is a string array
#     (the system contract's ApiVersionResponse required fields).
#
# What it does NOT prove: production OpenResty/1Panel routing with a real
# public certificate, or Android/Windows trust anchors. Those stay
# NOT-VERIFIED until checked against the real deployment.
#
# Usage:
#   bash scripts/deploy/verify-public-https.sh https://pim.example.com
#   bash scripts/deploy/verify-public-https.sh https://pim.example.com --cacert ca.pem
#   PIM_PUBLIC_URL=https://pim.example.com PIM_PUBLIC_CACERT=ca.pem \
#     bash scripts/deploy/verify-public-https.sh
#
# Exit codes (also printed as stage=<name>):
#   0   stage=ok                probe passed
#   2   stage=argument|environment  bad arguments or missing dependency
#   10  stage=tls               curl failed before an HTTP response (handshake,
#                               certificate chain/validity/hostname, connect)
#   11  stage=http-status       HTTP status was not 200
#   12  stage=version-json      body was not the expected version JSON
#   13  stage=transport-headers scheme / cleartext marker / HSTS check failed
#
# Requires: bash, curl, python3 (JSON parsing), and a working HTTPS trust store
# (system CA bundle, or --cacert for an authorised private CA).
set -uo pipefail

exit_argument=2
exit_tls=10
exit_http_status=11
exit_version_json=12
exit_transport_headers=13

base=""
cacert="${PIM_PUBLIC_CACERT:-}"

# Print only scheme://authority (no userinfo, path, query or fragment) so that
# credentials and signature parameters in a mistyped address can never leak
# into logs. Anything that cannot be understood becomes [REDACTED-URL].
redacted_display() {
  local url="$1"
  if [[ "$url" =~ ^(https)://[^/]*@([^/@?#[:space:]]+) ]]; then
    printf '%s://%s' "${BASH_REMATCH[1]}" "${BASH_REMATCH[2]}"
  elif [[ "$url" =~ ^(https)://([^/@?#[:space:]]+) ]]; then
    printf '%s://%s' "${BASH_REMATCH[1]}" "${BASH_REMATCH[2]}"
  else
    printf '[REDACTED-URL]'
  fi
}

# Scrub userinfo and query values from arbitrary tool output before printing.
redact_text() {
  sed -E 's#([A-Za-z][A-Za-z0-9+.-]*://)[^/@[:space:]"]+@#\1[REDACTED]@#g; s#([?&][A-Za-z0-9_.-]+)=[^[:space:]"]+#\1=[REDACTED]#g'
}

fail() {
  local stage="$1" code="$2" display="$3"
  shift 3
  printf 'FAIL stage=%s exit=%s %s (%s)\n' "$stage" "$code" "$*" "$display" >&2
  exit "$code"
}

usage() {
  echo "用法：$0 <https://host[:port]> [--cacert <ca.pem>]" >&2
  echo "  或设置 PIM_PUBLIC_URL=https://host[:port]，私有 CA 可用 PIM_PUBLIC_CACERT 显式传入。" >&2
}

while [[ $# -gt 0 ]]; do
  case "$1" in
    --cacert)
      if [[ $# -lt 2 || -z "${2:-}" ]]; then
        fail argument "$exit_argument" "[REDACTED-URL]" "--cacert 缺少文件参数。"
      fi
      cacert="$2"
      shift 2
      ;;
    --cacert=*)
      cacert="${1#--cacert=}"
      if [[ -z "$cacert" ]]; then
        fail argument "$exit_argument" "[REDACTED-URL]" "--cacert 文件参数为空。"
      fi
      shift
      ;;
    -h|--help)
      usage
      exit 0
      ;;
    -*)
      fail argument "$exit_argument" "[REDACTED-URL]" "未知选项：$1"
      ;;
    *)
      if [[ -n "$base" ]]; then
        fail argument "$exit_argument" "$(redacted_display "$1")" "只能接受一个探测地址。"
      fi
      base="$1"
      shift
      ;;
  esac
done

if [[ -z "$base" && -n "${PIM_PUBLIC_URL:-}" ]]; then
  base="$PIM_PUBLIC_URL"
fi

display_base="$(redacted_display "$base")"

if [[ -z "$base" ]]; then
  usage
  fail argument "$exit_argument" "$display_base" "缺少 HTTPS 探测地址。"
fi

# The probe speaks to exactly one authorised origin: scheme + authority only,
# no credentials, path, query or fragment. A malformed address is never
# handed to curl at all, which is what makes the redacted output sufficient.
if [[ ! "$base" =~ ^https://([^/?#[:space:]]+)/?$ ]]; then
  fail argument "$exit_argument" "$display_base" \
    "探测地址必须是 HTTPS 源地址（不含路径、查询、片段或空白）。"
fi
authority="${BASH_REMATCH[1]}"
if [[ "$authority" == *"@"* ]]; then
  fail argument "$exit_argument" "$display_base" "探测地址不能包含账号或密码。"
fi
base="https://$authority"
display_base="$base"

if [[ -n "$cacert" && ! -f "$cacert" ]]; then
  fail argument "$exit_argument" "$display_base" "显式指定的 CA 文件不存在或不是普通文件。"
fi

for command in curl python3; do
  if ! command -v "$command" >/dev/null 2>&1; then
    fail environment "$exit_argument" "$display_base" "缺少依赖命令：$command"
  fi
done

tmpdir="$(mktemp -d)"
trap 'rm -rf "$tmpdir"' EXIT
headers_file="$tmpdir/headers"
body_file="$tmpdir/body"
curl_err_file="$tmpdir/curl-error"

curl_args=(
  --proto '=https'
  --tlsv1.2
  --request GET
  --silent
  --show-error
  --max-time 15
  --dump-header "$headers_file"
  --output "$body_file"
  --write-out '%{http_code}'
)
if [[ -n "$cacert" ]]; then
  curl_args+=(--cacert "$cacert")
fi
curl_args+=("$base/api/version")

http_code="$(curl "${curl_args[@]}" 2>"$curl_err_file")"
curl_exit=$?

# Any curl failure here happened before a usable HTTP response existed:
# handshake, certificate chain/validity/hostname verification, or connect.
# Fail immediately — no business request has been (or will be) made.
if [[ "$curl_exit" -ne 0 ]]; then
  detail="$(head -c 400 "$curl_err_file" 2>/dev/null | tr '\r\n\t' '   ' | redact_text)"
  detail="$(printf '%s' "$detail" | sed -E 's/[[:space:]]+/ /g; s/^ //; s/ $//')"
  fail tls "$exit_tls" "$display_base" \
    "TLS 握手或证书校验失败（curl_exit=$curl_exit）${detail:+：$detail}。"
fi

if [[ "$http_code" != "200" ]]; then
  fail http-status "$exit_http_status" "$display_base" \
    "/api/version 期望 HTTP 200，实际 ${http_code:-missing}。"
fi

response_header() {
  # tolower() both sides instead of gawk-only IGNORECASE: CI/deployment awk
  # may be mawk, which would otherwise miss X-Pim-Request-Scheme entirely.
  awk -v name="$1" '{ gsub(/\r/, "", $2); if (tolower($1) == name ":") value = $2 } END { print value }' "$headers_file"
}

# --- Transport headers: the API must see HTTPS and must say so via HSTS. ---
# A reverse proxy that forgets X-Forwarded-Proto lands here: the API still
# sees http, marks the request cleartext, and sends no HSTS.
scheme_seen="$(printf '%s' "$(response_header x-pim-request-scheme)" | tr '[:upper:]' '[:lower:]')"
if [[ "$scheme_seen" != "https" ]]; then
  fail transport-headers "$exit_transport_headers" "$display_base" \
    "API 实际看到的协议不是 HTTPS（X-Pim-Request-Scheme=${scheme_seen:-missing}）。请检查反代是否设置 X-Forwarded-Proto: https，以及 PIM_TRUSTED_PROXIES 是否包含反代实际地址。"
fi

transport_seen="$(printf '%s' "$(response_header x-pim-transport)" | tr '[:upper:]' '[:lower:]')"
if [[ "$transport_seen" == "cleartext" ]]; then
  fail transport-headers "$exit_transport_headers" "$display_base" \
    "API 仍把公网入口请求按明文处理（X-Pim-Transport=cleartext）。"
fi

hsts_seen="$(response_header strict-transport-security)"
hsts_lower="$(printf '%s' "$hsts_seen" | tr '[:upper:]' '[:lower:]' | tr -d '[:space:]')"
if [[ ! "$hsts_lower" =~ max-age=([0-9]+) ]]; then
  fail transport-headers "$exit_transport_headers" "$display_base" \
    "响应缺少可解析的 Strict-Transport-Security max-age（实际：${hsts_seen:-missing}）。"
fi
if [[ "${BASH_REMATCH[1]}" =~ ^0+$ ]]; then
  fail transport-headers "$exit_transport_headers" "$display_base" \
    "Strict-Transport-Security 的 max-age 必须为正数（实际：$hsts_seen）。"
fi

# --- Version JSON: system contract ApiVersionResponse requires a string
# "version" and a string-array "capabilities". Anything else is rejected
# here, even if the HTTP status was 200. ---
version_output="$(python3 - "$body_file" 2>/dev/null <<'PY'
import json
import sys

try:
    with open(sys.argv[1], encoding="utf-8") as handle:
        payload = json.load(handle)
except Exception:
    print("invalid-json", file=sys.stderr)
    sys.exit(1)

if not isinstance(payload, dict):
    print("not-an-object", file=sys.stderr)
    sys.exit(1)

version = payload.get("version")
if not isinstance(version, str) or not version.strip():
    print("missing-or-invalid-version", file=sys.stderr)
    sys.exit(1)

capabilities = payload.get("capabilities")
if not isinstance(capabilities, list) or not all(isinstance(item, str) for item in capabilities):
    print("missing-or-invalid-capabilities", file=sys.stderr)
    sys.exit(1)

print(version.strip())
PY
)"
if [[ $? -ne 0 ]]; then
  fail version-json "$exit_version_json" "$display_base" \
    "/api/version 响应不是预期的版本 JSON（version 必须为非空字符串，capabilities 必须为字符串数组）。"
fi

version_seen="$(printf '%s' "$version_output" | tr '\r\n\t' '   ' | cut -c1-120)"

printf 'PASS stage=ok version=%s (%s)\n' "$version_seen" "$display_base"
