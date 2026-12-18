#!/usr/bin/env bash
# Q01 复审阻断 2：三组验收工件的统一脱敏 + 扫描 + 出件判定。
#
# 用法：scan-acceptance-artifacts.sh <api|multiprocess|web|a05>
# 环境：RUNNER_TEMP；FORCE_SCAN_MODE=none|unsafe|scanner-error|mixed；
#       FORCE_A05_SCAN_MODE=none|unsafe|scanner-error（仅 a05 组覆盖）
# 退出：0=干净；1=命中/强制不安全；2=扫描器错误/超时/结果不可解析
#
# 约束：本脚本只输出状态、计数、错误码和关联号，绝不输出响应正文、异常消息、
# 日志行或凭据原值；任何缺失/不可读/脱敏失败都按扫描器错误 fail-closed。
set -uo pipefail

# 复审 6161313617 阻断 2：脚本入口统一封闭 stderr。任何 shell 重定向、
# 子进程、写入或清理失败都不得把原始路径、权限文本或 traceback 带到
# 控制台；失败只按退出码转换为固定 scanner-error 与关联号。
exec 2>/dev/null

group="${1:?用法: scan-acceptance-artifacts.sh <api|multiprocess|web|a05>}"
script_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
repo_root="$(cd "$script_dir/../.." && pwd)"
runner_temp="${RUNNER_TEMP:-/tmp}"
force_mode="${FORCE_SCAN_MODE:-none}"
force_a05_mode="${FORCE_A05_SCAN_MODE:-none}"
# a05-only-unsafe 只允许作用在 A05 专用扫描：普通组收到该模式时必须保持
# 真实扫描结果，不能反向强制普通扫描失败。
if [ "$force_mode" = "a05-only-unsafe" ]; then
  force_mode=none
fi
correlation="${GITHUB_RUN_ID:-local}-${GITHUB_RUN_ATTEMPT:-0}-${GITHUB_JOB:-local}"
scan_timeout="${CREDENTIAL_SCAN_TIMEOUT_SECONDS:-300}"

scanner_error() {
  echo "::error::$1（关联号 ${correlation}）；不上传工件"
  exit 2
}

is_binary_artifact() {
  case "${1,,}" in
    *.png|*.jpg|*.jpeg|*.webp|*.gif|*.zip|*.gz|*.tgz|*.pdf) return 0 ;;
    *) return 1 ;;
  esac
}

# A05 工件目录由浏览器验收动态生成，文件名和数量不固定；上传清单必须
# 整体进入扫描，不能只扫描外层日志。枚举或读取失败一律 fail-closed。
collect_a05_artifacts() {
  local artifact_dir="$runner_temp/a05-directory-browser"
  local log_path="$runner_temp/a05-directory-browser.log"
  [ -f "$log_path" ] || scanner_error "A05 验收日志缺失"
  [ -d "$artifact_dir" ] || scanner_error "A05 工件目录缺失"
  files+=("a05-directory-browser.log")

  local list_file="$runner_temp/a05-files.list"
  if ! find "$artifact_dir" -type f -print0 > "$list_file"; then
    rm -f -- "$list_file" 2>/dev/null || true
    scanner_error "A05 工件枚举失败"
  fi
  local found=0
  local entry
  while IFS= read -r -d '' entry; do
    files+=("${entry#"$runner_temp/"}")
    found=$((found + 1))
  done < "$list_file"
  rm -f -- "$list_file" 2>/dev/null || scanner_error "A05 工件枚举清理失败"
  [ "$found" -gt 0 ] || scanner_error "A05 工件目录为空"
}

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
    value_files=(bootstrap-token acceptance-password a05-password)
    collect_a05_artifacts
    ;;
  a05)
    files=()
    value_files=(bootstrap-token acceptance-password a05-password)
    collect_a05_artifacts
    ;;
  *)
    echo "::error::未知验收组（关联号 ${correlation}）"
    exit 2
    ;;
esac

# 1) 通用格式脱敏。失败即 scanner-error，不能继续把未脱敏文件当安全件。
for file in "${files[@]}"; do
  path="$runner_temp/$file"
  [ -e "$path" ] || continue
  # 截图/压缩包等二进制件跳过按行 sed 重写（避免破坏内容），但仍会进入
  # 后续逐值脱敏和独立扫描；若其中出现凭据模式，扫描会 fail-closed。
  if is_binary_artifact "$file"; then
    continue
  fi
  tmp="$path.tmp"
  err="$path.redact.err"
  # 重定向顺序必须是 stderr 先落地，再打开输入/输出：否则输入不可读时
  # shell 会在 2>/dev/null 生效前把原始路径和权限错误写到控制台。
  if ! bash "$script_dir/bootstrap-token.sh" redact-line \
    2>"$err" < "$path" > "$tmp"; then
    rm -f -- "$tmp" "$err" 2>/dev/null || true
    scanner_error "通用脱敏失败（${file}）"
  fi
  rm -f -- "$err" 2>/dev/null || scanner_error "通用脱敏清理失败（${file}）"
  if ! mv -- "$tmp" "$path" 2>/dev/null; then
    rm -f -- "$tmp" 2>/dev/null || true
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
      redact-value-file "$value_path" "$path" >/dev/null 2>/dev/null || rc=$?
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
  >/dev/null 2>/dev/null \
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
  >/dev/null 2>/dev/null || validate_rc=$?
if [ "$validate_rc" -ne 0 ]; then
  echo "::error::扫描结果不可解析或不干净（status=scanner-error，rc=${validate_rc}，关联号 ${correlation}）；不上传工件"
  exit 2
fi

# 4) 演练模式在真实扫描之后覆盖结果，确保控制台只出现安全状态。
effective_mode="$force_mode"
if [ "$group" = "a05" ] && [ "$force_a05_mode" != "none" ]; then
  effective_mode="$force_a05_mode"
fi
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
