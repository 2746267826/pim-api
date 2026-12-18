#!/usr/bin/env bash
# Q01 / e377：从隔离 runner 的服务启动日志提取一次性 bootstrap token。
#
# 用法：
#   scripts/ci/bootstrap-token.sh extract <log-file> [token-out-file]
#   scripts/ci/bootstrap-token.sh redact-line < input > output
#   scripts/ci/bootstrap-token.sh redact-value <value> <file>...
#   scripts/ci/bootstrap-token.sh assert-absent <value> <file>...
#   scripts/ci/bootstrap-token.sh redact-value-file <value-file> <file>...
#   scripts/ci/bootstrap-token.sh assert-absent-file <value-file> <file>...
#
# extract 的行为：
#   1. 等待日志出现一次性 token（默认最多 120s）：
#      - Serilog CompactJsonFormatter：`"BootstrapToken":"<token>"`
#      - 纯文本 sink 兼容：`PIM_BOOTSTRAP_TOKEN=<token>`
#   2. 立即 ::add-mask::，后续输出不再显示原值；
#   3. 把 token 写入权限 600 的临时文件（默认 stdout 不输出 token）；
#   4. 原地把日志里的 token 替换为 [REDACTED_BOOTSTRAP_TOKEN] 并逐值复检。
set -euo pipefail

MODE="${1:-}"
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
CORRELATION="${GITHUB_RUN_ID:-local}-${GITHUB_RUN_ATTEMPT:-0}-${GITHUB_JOB:-local}"

# Q01 复审 6148436009 阻断 1：底层读取/解析/权限异常只允许转换成固定类别、
# 退出码和关联号。诊断不得包含路径、异常正文、响应正文或凭据原值，调用方
# 也不应依赖 stderr 来了解失败原因。
scan_error() {
  echo "::error::scanner-error：$1（关联号 ${CORRELATION}）"
}

redact_line() {
  sed -E \
    -e 's/PIM_BOOTSTRAP_TOKEN=[A-Za-z0-9_-]+/PIM_BOOTSTRAP_TOKEN=[REDACTED_BOOTSTRAP_TOKEN]/g' \
    -e 's/"BootstrapToken"[[:space:]]*:[[:space:]]*"[^"]*"/"BootstrapToken":"[REDACTED_BOOTSTRAP_TOKEN]"/g' \
    2>/dev/null
}

extract() {
  local log_file="${1:?extract 需要日志文件}"
  local out_file="${2:-}"
  local wait_seconds="${BOOTSTRAP_TOKEN_WAIT_SECONDS:-120}"
  local token=""

  for _ in $(seq 1 "$wait_seconds"); do
    if [ -f "$log_file" ]; then
      token="$(grep -oE '"BootstrapToken":"[A-Za-z0-9_-]{20,128}"' "$log_file" 2>/dev/null \
        | tail -n 1 | sed -E 's/^"BootstrapToken":"//; s/"$//' 2>/dev/null || true)"
      if [ -z "$token" ]; then
        token="$(grep -oE 'PIM_BOOTSTRAP_TOKEN=[A-Za-z0-9_-]{20,128}' "$log_file" 2>/dev/null \
          | tail -n 1 | cut -d= -f2- 2>/dev/null || true)"
      fi
    fi
    [ -n "$token" ] && break
    sleep 1
  done

  if [ -z "$token" ]; then
    # 只输出文件级摘要，不回显私有启动日志正文（失败时正文可能含未预期格式的凭据）。
    bash "$SCRIPT_DIR/log-diagnostic.sh" \
      "启动日志未出现一次性 bootstrap token（等待 ${wait_seconds}s）" \
      "$log_file" 2>/dev/null || true
    exit 1
  fi

  # 先遮蔽，再落盘/处理；函数的其余输出都不含原值。
  # 只有 GitHub Actions 认识 ::add-mask::；本地运行时不要把原值打到终端。
  if [ -n "${GITHUB_ACTIONS:-}" ]; then
    echo "::add-mask::$token"
  fi

  if [ -n "$out_file" ]; then
    umask 077
    printf '%s' "$token" > "$out_file"
    chmod 600 "$out_file"
  fi

  # token 走 fd 3，不进 argv / 环境变量，避免出现在进程参数里。
  if ! python3 - "$log_file" 3<<<"$token" <<'PY' 2>/dev/null
from pathlib import Path
import os
import sys

log_path = Path(sys.argv[1])
token = os.fdopen(3, "rb").read().rstrip(b"\n")
raw = log_path.read_bytes()
redacted = raw.replace(token, b"[REDACTED_BOOTSTRAP_TOKEN]")
if redacted != raw:
    log_path.write_bytes(redacted)
if token in log_path.read_bytes():
    raise SystemExit("bootstrap token 仍在日志中：脱敏失败")
PY
  then
    scan_error "启动日志脱敏失败"
    return 1
  fi

  # 只输出来源、布尔状态和长度计数，不输出令牌值。
  echo "startup_token_source=private-startup-log"
  echo "startup_token_observed=true"
  echo "startup_token_chars=${#token}"
}

assert_absent() {
  local value="${1:?assert-absent 需要待检查值}"
  shift
  if [ -z "$value" ]; then
    scan_error "待检查值为空，无法做逐值检查"
    return 2
  fi
  local failed=0
  local tool_error=0
  local index=0
  for file in "$@"; do
    index=$((index + 1))
    if [ ! -e "$file" ]; then
      scan_error "工件缺失（序号 ${index}）"
      tool_error=1
      continue
    fi
    local rc=0
    printf '%s\n' "$value" | grep -Fq -f - -- "$file" 2>/dev/null || rc=$?
    case "$rc" in
      0)
        scan_error "敏感原值命中（序号 ${index}）"
        failed=1
        ;;
      1)
        ;;
      *)
        scan_error "逐值检查工具失败（序号 ${index}，rc=${rc}）"
        tool_error=1
        ;;
    esac
  done
  [ "$tool_error" = "0" ] || return 2
  [ "$failed" = "0" ] || return 1
  echo "逐值检查通过：$# 个工件不含敏感原值"
}

redact_value() {
  local value="${1:?redact-value 需要待脱敏值}"
  shift
  if [ -z "$value" ]; then
    scan_error "待脱敏值为空，无法做逐值检查"
    exit 1
  fi
  local found=0
  local index=0
  for file in "$@"; do
    index=$((index + 1))
    if [ ! -e "$file" ]; then
      scan_error "工件缺失（序号 ${index}）"
      return 2
    fi
    local count
    if ! count="$(python3 - "$file" 3<<<"$value" <<'PY' 2>/dev/null
from pathlib import Path
import os
import sys

path = Path(sys.argv[1])
value = os.fdopen(3, "rb").read().rstrip(b"\n")
raw = path.read_bytes()
count = raw.count(value)
if count:
    path.write_bytes(raw.replace(value, b"[REDACTED]"))
print(count)
PY
    )"; then
      scan_error "脱敏器失败（序号 ${index}）"
      return 2
    fi
    case "$count" in
      ''|*[!0-9]*)
        scan_error "脱敏器输出不可解析（序号 ${index}）"
        return 2
        ;;
    esac
    if [ "$count" != "0" ]; then
      scan_error "敏感原值命中（序号 ${index}，已原地脱敏，出现 ${count} 次）"
      found=1
    fi
  done
  [ "$found" = "0" ] || return 1
  echo "脱敏检查通过：$# 个工件不含敏感原值"
}

redact_value_file() {
  local value_file="${1:?redact-value-file 需要值文件}"
  shift
  if [ ! -f "$value_file" ]; then
    scan_error "值文件缺失或不可读"
    return 2
  fi
  local value
  if ! value="$(cat -- "$value_file" 2>/dev/null)"; then
    scan_error "值文件不可读"
    return 2
  fi
  redact_value "$value" "$@"
}

assert_absent_file() {
  local value_file="${1:?assert-absent-file 需要值文件}"
  shift
  if [ ! -f "$value_file" ]; then
    scan_error "值文件缺失或不可读"
    return 2
  fi
  local value
  if ! value="$(cat -- "$value_file" 2>/dev/null)"; then
    scan_error "值文件不可读"
    return 2
  fi
  assert_absent "$value" "$@"
}

redact_line_mode() {
  redact_line
}

shift || true

case "$MODE" in
  extract) extract "$@" ;;
  redact-line) redact_line_mode ;;
  redact-value) redact_value "$@" ;;
  assert-absent) assert_absent "$@" ;;
  redact-value-file) redact_value_file "$@" ;;
  assert-absent-file) assert_absent_file "$@" ;;
  *)
    echo "用法: $0 extract <log-file> [token-out-file] | $0 redact-line | $0 redact-value <value> <file>... | $0 assert-absent <value> <file>... | $0 redact-value-file <value-file> <file>... | $0 assert-absent-file <value-file> <file>..." >&2
    exit 2
    ;;
esac
