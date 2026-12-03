#!/usr/bin/env bash
# Q01 / e377：失败诊断只输出脱敏摘要与关联号，绝不输出业务日志正文/凭据原值。
#
# 用法：bash scripts/ci/log-diagnostic.sh <场景> <日志文件>...
#
# 输出：场景 + 运行关联号；每个文件只输出文件名、字节数、行数、错误标记计数、
# 启动凭据标记计数。不读取或回显任何一行日志内容。
set -uo pipefail

label="${1:?log-diagnostic 需要场景说明}"
shift

correlation="${GITHUB_RUN_ID:-local}-${GITHUB_RUN_ATTEMPT:-0}-${GITHUB_JOB:-local}"
echo "::error::${label}（关联号 ${correlation}）"

if [ "$#" -eq 0 ]; then
  echo "  - 未提供日志文件"
  exit 0
fi

for file in "$@"; do
  name="$(basename -- "$file")"
  if [ ! -e "$file" ]; then
    echo "  - ${name}: 缺失"
    continue
  fi

  bytes="$(wc -c < "$file" 2>/dev/null | tr -d ' ' || true)"
  lines="$(wc -l < "$file" 2>/dev/null | tr -d ' ' || true)"
  errors="$(grep -a -c -E '"@l":"(Error|Fatal|Warning)"|::error::' "$file" 2>/dev/null || true)"
  token_markers="$(grep -a -c -E 'BootstrapToken|PIM_BOOTSTRAP_TOKEN' "$file" 2>/dev/null || true)"
  echo "  - ${name}: bytes=${bytes:-?} lines=${lines:-?} errorMarkers=${errors:-0} tokenMarkers=${token_markers:-0}"
done

exit 0
