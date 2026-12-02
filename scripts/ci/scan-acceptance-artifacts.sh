#!/usr/bin/env bash
# Q01 复审阻断 2：三组验收工件的统一脱敏 + 扫描 + 出件判定。
#
# 用法：scan-acceptance-artifacts.sh <api|multiprocess|web>
# 环境：RUNNER_TEMP；FORCE_SCAN_MODE=none|unsafe|scanner-error|mixed
# 退出：0=干净；1=命中/强制不安全；2=扫描器错误/超时/结果不可解析
#
# 约束：本脚本只输出状态、计数、错误码和关联号，绝不输出响应正文、异常消息、
# 日志行或凭据原值；任何缺失/不可读/脱敏失败都按扫描器错误 fail-closed。
set -uo pipefail

group="${1:?用法: scan-acceptance-artifacts.sh <api|multiprocess|web>}"
script_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
repo_root="$(cd "$script_dir/../.." && pwd)"
runner_temp="${RUNNER_TEMP:-/tmp}"
force_mode="${FORCE_SCAN_MODE:-none}"
correlation="${GITHUB_RUN_ID:-local}-${GITHUB_RUN_ATTEMPT:-0}-${GITHUB_JOB:-local}"
scan_timeout="${CREDENTIAL_SCAN_TIMEOUT_SECONDS:-300}"

case "$group" in
  api)
    files=(api.log acceptance.log ops-logs-evidence.json)
    value_files=(bootstrap-token acceptance-password)
    ;;
  multiprocess)
    files=(
      api-a.log api-b.log first-admin-acceptance.log
      api-rate-a.log api-rate-b.log rate-limit-acceptance.log
    )
    value_files=(
      bootstrap-token-a bootstrap-token-b first-admin-password
      bootstrap-token-rate-a bootstrap-token-rate-b rate-limit-password
    )
    ;;
  web)
    files=(api.log fake-ai.log preview.log)
    value_files=(bootstrap-token acceptance-password)
    ;;
  *)
    echo "::error::未知验收组（关联号 ${correlation}）"
    exit 2
    ;;
esac

scanner_error() {
  echo "::error::$1（关联号 ${correlation}）；不上传工件"
  exit 2
}

# 1) 通用格式脱敏。失败即 scanner-error，不能继续把未脱敏文件当安全件。
for file in "${files[@]}"; do
  path="$runner_temp/$file"
  [ -e "$path" ] || continue
  tmp="$path.tmp"
  # 子工具与 sed 的 stderr 一律不进入控制台；这里只保留固定类别和关联号。
  if ! bash "$script_dir/bootstrap-token.sh" redact-line < "$path" > "$tmp" 2>/dev/null; then
    rm -f -- "$tmp"
    scanner_error "通用脱敏失败（${file}）"
  fi
  if ! mv -- "$tmp" "$path" 2>/dev/null; then
    rm -f -- "$tmp"
    scanner_error "脱敏结果写回失败（${file}）"
  fi
done

# 2) 逐值脱敏。值文件缺失/不可读/脱敏失败都是 scanner-error。
for value_name in "${value_files[@]}"; do
  value_path="$runner_temp/$value_name"
  if [ ! -f "$value_path" ]; then
    scanner_error "凭据值文件缺失（${value_name}）"
  fi
  for file in "${files[@]}"; do
    path="$runner_temp/$file"
    [ -e "$path" ] || continue
    rc=0
    bash "$script_dir/bootstrap-token.sh" \
      redact-value-file "$value_path" "$path" >/dev/null 2>&1 || rc=$?
    if [ "$rc" -ne 0 ]; then
      scanner_error "逐值脱敏失败（${value_name}/${file}，rc=${rc}）"
    fi
  done
done

# 3) 独立扫描器：缺失文件、读取错误、超限、空值文件都退出 2。
result_path="$runner_temp/scan-$group.json"
rm -f -- "$result_path"
scan_args=(--json-out "$result_path")
for file in "${files[@]}"; do
  path="$runner_temp/$file"
  if [ ! -f "$path" ]; then
    scanner_error "扫描输入缺失（${file}）"
  fi
  scan_args+=(--file "$path")
done
for value_name in "${value_files[@]}"; do
  scan_args+=(--value-file "$runner_temp/$value_name")
done

scan_rc=0
timeout -- "$scan_timeout" \
  python3 "$repo_root/scripts/ci/credential-scan.py" "${scan_args[@]}" \
  2>/dev/null \
  || scan_rc=$?
if [ "$scan_rc" -ne 0 ]; then
  result_status="scanner-error"
  if [ "$scan_rc" -eq 1 ] && [ -f "$result_path" ]; then
    result_status="$(python3 - "$result_path" 2>/dev/null <<'PY' || true
import json
import sys
try:
    payload = json.load(open(sys.argv[1], "rb"))
except Exception:
    payload = {}
status = payload.get("status") if isinstance(payload, dict) else None
print(status if status in {"match", "scanner-error"} else "scanner-error")
PY
)"
  fi
  if [ "$result_status" = "match" ]; then
    echo "::error::凭据扫描命中（status=match，rc=1，关联号 ${correlation}）；不上传工件"
    exit 1
  fi
  if [ "$scan_rc" -eq 124 ] || [ "$scan_rc" -eq 137 ]; then
    echo "::error::凭据扫描超时（status=scanner-error，rc=${scan_rc}，关联号 ${correlation}）；不上传工件"
  else
    echo "::error::凭据扫描器失败（status=scanner-error，rc=${scan_rc}，关联号 ${correlation}）；不上传工件"
  fi
  exit 2
fi

# 扫描器正常退出还不足够：结果必须是可解析、字段完整、计数一致的 clean。
validate_rc=0
python3 "$repo_root/scripts/ci/credential-scan.py" \
  --validate-result "$result_path" \
  --expect-files "${#files[@]}" \
  --expect-value-files "${#value_files[@]}" \
  >/dev/null 2>&1 || validate_rc=$?
if [ "$validate_rc" -ne 0 ]; then
  echo "::error::扫描结果不可解析或不干净（status=scanner-error，rc=${validate_rc}，关联号 ${correlation}）；不上传工件"
  exit 2
fi

# 4) 演练模式在真实扫描之后覆盖结果，确保控制台只出现安全状态。
effective_mode="$force_mode"
if [ "$force_mode" = "mixed" ]; then
  case "$group" in
    multiprocess) effective_mode="scanner-error" ;;
    *) effective_mode="unsafe" ;;
  esac
fi
case "$effective_mode" in
  none)
    echo "status=clean group=${group} correlation=${correlation}"
    exit 0
    ;;
  unsafe)
    echo "::error::演练：强制扫描命中（status=match，group=${group}，关联号 ${correlation}）；不上传工件"
    exit 1
    ;;
  scanner-error)
    echo "::error::演练：强制扫描器错误（status=scanner-error，group=${group}，关联号 ${correlation}）；不上传工件"
    exit 2
    ;;
  *)
    echo "::error::未知扫描演练模式（status=scanner-error，group=${group}，关联号 ${correlation}）"
    exit 2
    ;;
esac
