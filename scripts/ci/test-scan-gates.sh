#!/usr/bin/env bash
# Q01 复审阻断 2 的负向回归：三组扫描在 clean / match / scanner-error /
# timeout 下返回明确状态，任何输出都不得包含合成凭据或日志正文。
set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
root="$(mktemp -d "${RUNNER_TEMP:-/tmp}/pim-scan-gates.XXXXXX")"
trap 'rm -rf -- "$root"' EXIT

python3 "$repo_root/scripts/ci/setup_log_gate.py" --self-test

value_names=(
  bootstrap-token acceptance-password a05-password
  bootstrap-token-a bootstrap-token-b first-admin-password
  bootstrap-token-rate-a bootstrap-token-rate-b rate-limit-password
)
log_names=(
  api.log acceptance.log
  api-a.log api-b.log first-admin-acceptance.log
  api-rate-a.log api-rate-b.log rate-limit-acceptance.log
  fake-ai.log preview.log
  a05-directory-browser.log
)

seed_a05_artifacts() {
  local dir="$1"
  mkdir -p "$dir/a05-directory-browser"
  printf 'PNG-A05-1\n' > "$dir/a05-directory-browser/01-root.png"
  printf 'PNG-A05-2\n' > "$dir/a05-directory-browser/02-parent.png"
  printf '{"noteId":"synthetic"}\n' > "$dir/a05-directory-browser/identities.json"
  printf '0123456789abcdef  a05-directory-browser.log\n' \
    > "$dir/a05-directory-browser/SHA256SUMS"
}

a05_script="${A05_SCRIPT:-$repo_root/web/client-web/scripts/a05-directory-acceptance.mjs}"
a05_verifier="$repo_root/scripts/ci/verify-a05-self-test.py"
io_sentinel="PIM-IO-SENTINEL-$(openssl rand -hex 8)"

# A05 扫描前输出自检：不能只看脚本退出码，必须解析 result.json 并逐项
# 核对预期失败集合与关键安全断言；失败诊断只输出固定名称/分类/关联号。
run_a05_output_gate() {
  local a05_out="$root/a05-output.out"
  local a05_dir="$root/a05-output"
  local verify_out="$root/a05-verify.out"
  local rc=0
  env \
    A05_SAFE_OUTPUT_SELF_TEST=1 \
    A05_SELF_TEST_SENTINEL="$io_sentinel" \
    A05_ARTIFACT_DIR="$a05_dir" \
    node "$a05_script" \
    > "$a05_out" 2>&1 || rc=$?
  if [ "$rc" -ne 0 ]; then
    echo "::error::scan-gates a05/output-self-test: rc=${rc} expected=0"
    return 1
  fi
  if [ ! -f "$a05_dir/result.json" ]; then
    echo "::error::scan-gates a05/output-self-test: 未生成 result.json"
    return 1
  fi
  local verify_rc=0
  python3 "$a05_verifier" \
    --result "$a05_dir/result.json" \
    --correlation selftest \
    > "$verify_out" 2>&1 || verify_rc=$?
  if [ "$verify_rc" -ne 0 ]; then
    echo "::error::scan-gates a05/output-self-test: verifier rc=${verify_rc} expected=0"
    sed -n '1,40p' "$verify_out"
    return 1
  fi
  cat "$verify_out"
  for forbidden in "$io_sentinel" 'A05-FOLDER-' 'response ' 'nested ' 'parsed ' 'message='; do
    if grep -Fq -- "$forbidden" "$a05_out" "$a05_dir/result.json"; then
      echo "::error::scan-gates a05/output-self-test: 控制台出现自由文本 ${forbidden}"
      return 1
    fi
  done
  for fragment in \
    '读取目录范围 ${folderId' \
    '目录索引含“${name}”' \
    '读取原包文件 ${file.index}' \
    '原包文件 ${file.index} 长度' \
    '原包文件 ${file.index} SHA-256' \
    '保存后 URL 含 noteId（${title}）' \
    '目录“${folderName}”'; do
    if grep -Fq -- "$fragment" "$a05_script"; then
      echo "::error::scan-gates a05/output-self-test: 动态服务端值进入检查名称 ${fragment}"
      return 1
    fi
  done
  for required in 'CHECK_NAMES' 'safeCheckName' 'directoryScopeLabel' 'validateFileIndex' 'field=invalid'; do
    if ! grep -Fq -- "$required" "$a05_script"; then
      echo "::error::scan-gates a05/output-self-test: 缺少固定输出登记 ${required}"
      return 1
    fi
  done
  echo "status=ok group=a05 mode=output-self-test rc=${rc} assertions=6/6 expected-failures=3/3 registered=109"
}

if [ "${A05_GATE_SCOPE:-all}" = "a05-only" ]; then
  run_a05_output_gate
  echo "status=clean scope=a05-only"
  exit 0
fi

for group in api multiprocess web a05; do
  case "$group" in
    api) file_count=3; value_count=2 ;;
    multiprocess) file_count=6; value_count=6 ;;
    web) file_count=8; value_count=3 ;;
    a05) file_count=5; value_count=3 ;;
  esac

  for mode in clean unsafe scanner-error; do
    dir="$root/$group-$mode"
    mkdir -p "$dir"
    for name in "${value_names[@]}"; do
      printf 'V%s\n' "$(openssl rand -hex 18)" > "$dir/$name"
    done
    for name in "${log_names[@]}"; do
      printf '%s\n' \
        '{"@t":"2026-12-02T00:00:00Z","@l":"Information","@m":"NORMAL-OPS-MARKER"}' \
        'PIM_BOOTSTRAP_TOKEN=[REDACTED_BOOTSTRAP_TOKEN]' \
        > "$dir/$name"
    done
    printf '%s\n' '{"status":"clean","count":1}' > "$dir/ops-logs-evidence.json"
    case "$group" in
      web|a05) seed_a05_artifacts "$dir" ;;
    esac

    expected=0
    force_mode=none
    case "$mode" in
      unsafe) expected=1; force_mode=unsafe ;;
      scanner-error) expected=2; force_mode=scanner-error ;;
    esac

    out="$dir/helper.out"
    rc=0
    env \
      RUNNER_TEMP="$dir" \
      FORCE_SCAN_MODE="$force_mode" \
      GITHUB_RUN_ID=selftest \
      GITHUB_RUN_ATTEMPT=1 \
      GITHUB_JOB="scan-$group-$mode" \
      bash "$repo_root/scripts/ci/scan-acceptance-artifacts.sh" "$group" \
      > "$out" 2>&1 || rc=$?

    if [ "$rc" -ne "$expected" ]; then
      echo "::error::scan-gates ${group}/${mode}: rc=${rc} expected=${expected}"
      exit 1
    fi
    if grep -Fq 'NORMAL-OPS-MARKER' "$out"; then
      echo "::error::scan-gates ${group}/${mode}: 控制台输出了日志正文"
      exit 1
    fi
    for name in "${value_names[@]}"; do
      value="$(cat "$dir/$name")"
      if grep -Fq -- "$value" "$out"; then
        echo "::error::scan-gates ${group}/${mode}: 控制台输出了合成凭据"
        exit 1
      fi
    done

    if [ "$rc" -eq 0 ]; then
      python3 "$repo_root/scripts/ci/credential-scan.py" \
        --validate-result "$dir/scan-$group.json" \
        --expect-files "$file_count" \
        --expect-value-files "$value_count" \
        >/dev/null
    fi
    echo "status=ok group=${group} mode=${mode} rc=${rc}"
  done

  match_dir="$root/$group-match"
  cp -a "$root/$group-clean" "$match_dir"
  jwt="eyJ$(openssl rand -hex 8).$(openssl rand -hex 8).$(openssl rand -hex 8)"
  case "$group" in
    api) match_file="$match_dir/api.log" ;;
    multiprocess) match_file="$match_dir/api-a.log" ;;
    web) match_file="$match_dir/api.log" ;;
    a05) match_file="$match_dir/a05-directory-browser.log" ;;
  esac
  printf '%s\n' "{\"@m\":\"$jwt\"}" >> "$match_file"
  match_out="$match_dir/helper.out"
  match_rc=0
  env \
    RUNNER_TEMP="$match_dir" \
    FORCE_SCAN_MODE=none \
    GITHUB_RUN_ID=selftest \
    GITHUB_RUN_ATTEMPT=1 \
    GITHUB_JOB="scan-$group-match" \
    bash "$repo_root/scripts/ci/scan-acceptance-artifacts.sh" "$group" \
    > "$match_out" 2>&1 || match_rc=$?
  if [ "$match_rc" -ne 1 ]; then
    echo "::error::scan-gates ${group}/match: rc=${match_rc} expected=1"
    exit 1
  fi
  if grep -Fq -- "$jwt" "$match_out"; then
    echo "::error::scan-gates ${group}/match: 控制台输出了命中值"
    exit 1
  fi
  echo "status=ok group=${group} mode=match rc=${match_rc}"
done

# A05 专用门禁必须独立失败：组扫描保持 clean，只有 A05 覆盖开关强制命中。
a05_only="$root/a05-only-unsafe"
cp -a "$root/a05-clean" "$a05_only"
a05_only_out="$a05_only/helper.out"
a05_only_rc=0
env \
  RUNNER_TEMP="$a05_only" \
  FORCE_SCAN_MODE=none \
  FORCE_A05_SCAN_MODE=unsafe \
  GITHUB_RUN_ID=selftest \
  GITHUB_RUN_ATTEMPT=1 \
  GITHUB_JOB=scan-a05-only-unsafe \
  bash "$repo_root/scripts/ci/scan-acceptance-artifacts.sh" a05 \
  > "$a05_only_out" 2>&1 || a05_only_rc=$?
if [ "$a05_only_rc" -ne 1 ] \
  || ! grep -Fq '演练：强制扫描命中' "$a05_only_out" \
  || ! grep -Fq 'selftest-1-scan-a05-only-unsafe' "$a05_only_out"; then
  echo "::error::scan-gates a05/only-unsafe: rc=${a05_only_rc} expected=1 with correlation"
  exit 1
fi
echo "status=ok group=a05 mode=only-unsafe rc=${a05_only_rc}"

# a05-only-unsafe 只作用于 A05 专用扫描：三个普通组必须保持 clean，
# 不能靠强制普通扫描失败来伪造 A05 门禁证据。
for group in api multiprocess web; do
  only_group_dir="$root/$group-a05-only-unsafe"
  cp -a "$root/$group-clean" "$only_group_dir"
  only_group_out="$only_group_dir/helper.out"
  only_group_rc=0
  env \
    RUNNER_TEMP="$only_group_dir" \
    FORCE_SCAN_MODE=a05-only-unsafe \
    GITHUB_RUN_ID=selftest \
    GITHUB_RUN_ATTEMPT=1 \
    GITHUB_JOB="scan-$group-a05-only-unsafe" \
    bash "$repo_root/scripts/ci/scan-acceptance-artifacts.sh" "$group" \
    > "$only_group_out" 2>&1 || only_group_rc=$?
  if [ "$only_group_rc" -ne 0 ] \
    || ! grep -Fq "status=clean group=$group" "$only_group_out"; then
    echo "::error::scan-gates ${group}/a05-only-unsafe: rc=${only_group_rc} expected=0 clean"
    exit 1
  fi
  echo "status=ok group=${group} mode=a05-only-unsafe-clean rc=${only_group_rc}"
done

timeout_dir="$root/api-timeout"
cp -a "$root/api-clean" "$timeout_dir"
timeout_out="$timeout_dir/helper.out"
timeout_rc=0
env \
  RUNNER_TEMP="$timeout_dir" \
  FORCE_SCAN_MODE=none \
  CREDENTIAL_SCAN_TIMEOUT_SECONDS=0.001 \
  GITHUB_RUN_ID=selftest \
  GITHUB_RUN_ATTEMPT=1 \
  GITHUB_JOB=scan-api-timeout \
  bash "$repo_root/scripts/ci/scan-acceptance-artifacts.sh" api \
  > "$timeout_out" 2>&1 || timeout_rc=$?
if [ "$timeout_rc" -ne 2 ]; then
  echo "::error::scan-gates api/timeout: rc=${timeout_rc} expected=2"
  exit 1
fi
if grep -Fq 'NORMAL-OPS-MARKER' "$timeout_out"; then
  echo "::error::scan-gates api/timeout: 控制台输出了日志正文"
  exit 1
fi
echo "status=ok group=api mode=timeout rc=${timeout_rc}"

missing_dir="$root/api-missing-value"
cp -a "$root/api-clean" "$missing_dir"
rm -f -- "$missing_dir/bootstrap-token"
missing_out="$missing_dir/helper.out"
missing_rc=0
env \
  RUNNER_TEMP="$missing_dir" \
  FORCE_SCAN_MODE=none \
  GITHUB_RUN_ID=selftest \
  GITHUB_RUN_ATTEMPT=1 \
  GITHUB_JOB=scan-api-missing-value \
  bash "$repo_root/scripts/ci/scan-acceptance-artifacts.sh" api \
  > "$missing_out" 2>&1 || missing_rc=$?
if [ "$missing_rc" -ne 2 ]; then
  echo "::error::scan-gates api/missing-value: rc=${missing_rc} expected=2"
  exit 1
fi
if grep -Fq 'NORMAL-OPS-MARKER' "$missing_out"; then
  echo "::error::scan-gates api/missing-value: 控制台输出了日志正文"
  exit 1
fi
echo "status=ok group=api mode=missing-value rc=${missing_rc}"

# ── 逐值脱敏 I/O 故障：只允许固定分类/计数/关联号 ────────────────────
# 复审 6148436009 阻断 1：底层读取、解析和权限异常不得把 traceback、路径、
# 原始异常消息、日志正文或凭据原值带到扫描前控制台。
io_marker="PIM-LOG-BODY-$(openssl rand -hex 8)"
io_value="PIM-VALUE-$(openssl rand -hex 16)"
io_root="$root/api-redact-io"
mkdir -p "$io_root"

assert_io_console_clean() {
  local label="$1" out="$2"
  for forbidden in \
    'Traceback' 'PermissionError' 'IsADirectoryError' 'FileNotFoundError' \
    'NotADirectoryError' 'Errno' 'Permission denied' 'Is a directory' \
    'No such file or directory' "$io_sentinel" "$io_marker" "$io_value"; do
    if grep -Fq -- "$forbidden" "$out"; then
      echo "::error::scan-gates io/${label}: 控制台出现禁止文本 ${forbidden}"
      exit 1
    fi
  done
}

# 1) 值文件不存在：固定失败，不回显路径。
missing_value_io="$io_root/missing-value-file"
mkdir -p "$missing_value_io"
printf '%s\n' "$io_marker" > "$missing_value_io/api.log"
missing_value_out="$missing_value_io/helper.out"
missing_value_rc=0
env \
  RUNNER_TEMP="$missing_value_io" \
  FORCE_SCAN_MODE=none \
  GITHUB_RUN_ID=selftest \
  GITHUB_RUN_ATTEMPT=1 \
  GITHUB_JOB=scan-api-missing-value-io \
  bash "$repo_root/scripts/ci/scan-acceptance-artifacts.sh" api \
  > "$missing_value_out" 2>&1 || missing_value_rc=$?
if [ "$missing_value_rc" -ne 2 ] \
  || ! grep -Fq '凭据值文件缺失' "$missing_value_out" \
  || ! grep -Fq '不上传工件' "$missing_value_out"; then
  echo "::error::scan-gates io/missing-value-file: rc=${missing_value_rc} expected=2"
  exit 1
fi
assert_io_console_clean missing-value-file "$missing_value_out"
echo "status=ok group=api mode=missing-value-file-io rc=${missing_value_rc}"

# 2) 值文件是目录：等价于不可读，固定失败。
directory_value="$io_root/directory-value-file"
mkdir -p "$directory_value/bootstrap-token"
printf '%s\n' "$io_marker" > "$directory_value/api.log"
directory_value_out="$directory_value/helper.out"
directory_value_rc=0
env \
  RUNNER_TEMP="$directory_value" \
  FORCE_SCAN_MODE=none \
  GITHUB_RUN_ID=selftest \
  GITHUB_RUN_ATTEMPT=1 \
  GITHUB_JOB=scan-api-directory-value \
  bash "$repo_root/scripts/ci/scan-acceptance-artifacts.sh" api \
  > "$directory_value_out" 2>&1 || directory_value_rc=$?
if [ "$directory_value_rc" -ne 2 ] \
  || ! grep -Fq '凭据值文件缺失' "$directory_value_out" \
  || ! grep -Fq '不上传工件' "$directory_value_out"; then
  echo "::error::scan-gates io/directory-value-file: rc=${directory_value_rc} expected=2"
  exit 1
fi
assert_io_console_clean directory-value-file "$directory_value_out"
echo "status=ok group=api mode=directory-value-file rc=${directory_value_rc}"

# 3) 通用脱敏目标不可读（目录）：调用方必须捕获 stderr 并输出固定分类。
artifact_directory="$io_root/artifact-is-directory"
mkdir -p "$artifact_directory/api.log"
printf '%s\n' "$io_marker" > "$artifact_directory/acceptance.log"
artifact_directory_out="$artifact_directory/helper.out"
artifact_directory_rc=0
env \
  RUNNER_TEMP="$artifact_directory" \
  FORCE_SCAN_MODE=none \
  GITHUB_RUN_ID=selftest \
  GITHUB_RUN_ATTEMPT=1 \
  GITHUB_JOB=scan-api-artifact-directory \
  bash "$repo_root/scripts/ci/scan-acceptance-artifacts.sh" api \
  > "$artifact_directory_out" 2>&1 || artifact_directory_rc=$?
if [ "$artifact_directory_rc" -ne 2 ] \
  || ! grep -Fq '通用脱敏失败（api.log）' "$artifact_directory_out" \
  || ! grep -Fq '不上传工件' "$artifact_directory_out"; then
  echo "::error::scan-gates io/artifact-is-directory: rc=${artifact_directory_rc} expected=2"
  exit 1
fi
assert_io_console_clean artifact-is-directory "$artifact_directory_out"
echo "status=ok group=api mode=artifact-is-directory rc=${artifact_directory_rc}"

# 4) 逐值脱敏器真实读取异常：目录（所有用户）或权限拒绝（非 root）。
#    异常正文含唯一哨兵目录名，必须零出现。
python_io="$io_root/python-io-failure"
mkdir -p "$python_io/$io_sentinel"
printf '%s\n' "$io_value" > "$python_io/value"
python_io_out="$python_io/helper.out"
python_io_rc=0
bash "$repo_root/scripts/ci/bootstrap-token.sh" \
  redact-value-file "$python_io/value" "$python_io/$io_sentinel" \
  > "$python_io_out" 2>&1 || python_io_rc=$?
if [ "$python_io_rc" -ne 2 ] \
  || ! grep -Fq 'scanner-error' "$python_io_out"; then
  echo "::error::scan-gates io/python-read-directory: rc=${python_io_rc} expected=2"
  exit 1
fi
assert_io_console_clean python-read-directory "$python_io_out"
echo "status=ok group=api mode=python-read-directory rc=${python_io_rc}"

permission_artifact="$python_io/$io_sentinel/artifact.jsonl"
if printf '%s\n' 'normal' > "$permission_artifact" 2>/dev/null; then
  chmod 000 "$permission_artifact" 2>/dev/null || true
  if cat -- "$permission_artifact" >/dev/null 2>&1; then
    # 以 root 运行时 000 仍可读，用目录触发同一条 Python I/O 异常路径。
    rm -f -- "$permission_artifact"
    mkdir -p "$permission_artifact"
  fi
fi
permission_out="$python_io/permission.out"
permission_rc=0
bash "$repo_root/scripts/ci/bootstrap-token.sh" \
  redact-value-file "$python_io/value" "$permission_artifact" \
  > "$permission_out" 2>&1 || permission_rc=$?
if [ "$permission_rc" -ne 2 ] \
  || ! grep -Fq 'scanner-error' "$permission_out"; then
  echo "::error::scan-gates io/permission-artifact: rc=${permission_rc} expected=2"
  exit 1
fi
assert_io_console_clean permission-artifact "$permission_out"
echo "status=ok group=api mode=permission-artifact rc=${permission_rc}"

chmod -R u+rwX "$python_io" 2>/dev/null || true

# ── 通用脱敏的 shell 打开失败：三组都必须只输出固定诊断 ─────────────
# 复审 6161313617 阻断 2：重定向在 2>/dev/null 之前打开不可读输入时，
# shell 自己会把原始路径和权限错误写到 stderr；必须在调用边界捕获。
for group in api multiprocess web; do
  shell_io="$io_root/$group-unreadable"
  mkdir -p "$shell_io"
  for name in "${value_names[@]}"; do
    printf 'V%s\n' "$(openssl rand -hex 18)" > "$shell_io/$name"
  done
  for name in "${log_names[@]}"; do
    printf '%s\n' "$io_marker" > "$shell_io/$name"
  done
  seed_a05_artifacts "$shell_io"
  case "$group" in
    api) unreadable="$shell_io/api.log" ;;
    multiprocess) unreadable="$shell_io/api-a.log" ;;
    web) unreadable="$shell_io/api.log" ;;
  esac
  chmod 000 "$unreadable"
  if cat -- "$unreadable" >/dev/null 2>&1; then
    # root 下 000 仍可读；用目录触发同一条“输入不可读”路径。
    rm -f -- "$unreadable"
    mkdir -p "$unreadable"
  fi
  shell_out="$shell_io/helper.out"
  shell_rc=0
  env \
    RUNNER_TEMP="$shell_io" \
    FORCE_SCAN_MODE=none \
    GITHUB_RUN_ID=selftest \
    GITHUB_RUN_ATTEMPT=1 \
    GITHUB_JOB="scan-$group-unreadable" \
    bash "$repo_root/scripts/ci/scan-acceptance-artifacts.sh" "$group" \
    > "$shell_out" 2>&1 || shell_rc=$?
  if [ "$shell_rc" -ne 2 ] \
    || ! grep -Fq '通用脱敏失败' "$shell_out" \
    || ! grep -Fq "selftest-1-scan-$group-unreadable" "$shell_out"; then
    echo "::error::scan-gates shell-io/${group}: rc=${shell_rc} expected=2 with correlation"
    exit 1
  fi
  for forbidden in \
    'Traceback' 'PermissionError' 'IsADirectoryError' 'Permission denied' \
    'Is a directory' 'No such file or directory' 'Errno' '权限' \
    "$shell_io" "$io_marker"; do
    if grep -Fq -- "$forbidden" "$shell_out"; then
      echo "::error::scan-gates shell-io/${group}: 控制台出现禁止文本 ${forbidden}"
      exit 1
    fi
  done
  chmod -R u+rwX "$shell_io" 2>/dev/null || true
  echo "status=ok group=${group} mode=unreadable-shell-io rc=${shell_rc}"
done

# ── A05 扫描前控制台：响应/解析/异常只允许固定类型与关联号 ──────────
run_a05_output_gate

# ── 自动回退测试：关键断言被放宽时，自检与总门禁都必须拒绝 ──────────
# 复审 6163358221：只在隔离临时副本内变异，不污染工作树或正式证据。
run_a05_mutation() {
  local mode="$1" anchor="$2" replacement="$3" expected_assertion="$4"
  local dir="$root/a05-mutation-$mode"
  mkdir -p "$dir/artifacts"
  cp "$repo_root/web/client-web/scripts/a05-directory-acceptance.mjs" \
    "$dir/a05-directory-acceptance.mjs"
  python3 - "$dir/a05-directory-acceptance.mjs" "$anchor" "$replacement" <<'PY'
import sys

path, anchor, replacement = sys.argv[1], sys.argv[2], sys.argv[3]
text = open(path, encoding="utf-8").read()
if text.count(anchor) != 1:
    raise SystemExit("mutation-anchor-not-unique")
open(path, "w", encoding="utf-8").write(text.replace(anchor, replacement))
PY

  local self_rc=0 gate_rc=0 verify_rc=0
  env \
    A05_SAFE_OUTPUT_SELF_TEST=1 \
    A05_SELF_TEST_SENTINEL="$io_sentinel" \
    A05_ARTIFACT_DIR="$dir/artifacts" \
    node "$dir/a05-directory-acceptance.mjs" \
    > "$dir/self.out" 2>&1 || self_rc=$?
  A05_GATE_SCOPE=a05-only \
    A05_SCRIPT="$dir/a05-directory-acceptance.mjs" \
    bash "$repo_root/scripts/ci/test-scan-gates.sh" \
    > "$dir/gate.out" 2>&1 || gate_rc=$?
  python3 "$a05_verifier" \
    --result "$dir/artifacts/result.json" \
    --correlation "mutation-$mode" \
    > "$dir/verify.out" 2>&1 || verify_rc=$?
  if [ "$self_rc" -eq 0 ] || [ "$gate_rc" -eq 0 ] || [ "$verify_rc" -eq 0 ]; then
    echo "::error::scan-gates a05/mutation-${mode}: self_rc=${self_rc} gate_rc=${gate_rc} verify_rc=${verify_rc} expected non-zero"
    exit 1
  fi
  if ! grep -Fq -- "$expected_assertion" "$dir/self.out"; then
    echo "::error::scan-gates a05/mutation-${mode}: 未报告预期失败断言 ${expected_assertion}"
    exit 1
  fi
  if ! grep -Fq 'a05/output-self-test' "$dir/gate.out"; then
    echo "::error::scan-gates a05/mutation-${mode}: 总门禁未输出固定失败分类"
    exit 1
  fi
  grep -E '^(A05 output self-test:|::error::A05 输出自检)' "$dir/self.out" \
    | sed -n '1,6p' || true
  grep -F '::error::scan-gates a05/output-self-test' "$dir/gate.out" \
    | sed -n '1,3p' || true
  echo "status=ok group=a05 mode=mutation-${mode} self_rc=${self_rc} gate_rc=${gate_rc} verify_rc=${verify_rc} assertion=${expected_assertion}"
}

run_a05_mutation \
  safe-check-name-accepts-unregistered \
  "  return { name: '未登记检查项', registered: false }" \
  "  return { name, registered: true }" \
  '输出自检恶意 folderId 名称被拒绝'
run_a05_mutation \
  file-index-accepts-length \
  '  if (value < 0 || value >= fileCount) return null' \
  '  if (value < 0 || value > fileCount) return null' \
  '输出自检非法 file.index 请求前失败关闭'

python3 "$repo_root/scripts/ci/acceptance_output.py" --self-test
python3 "$repo_root/scripts/ci/api-acceptance.py" --self-test
python3 "$repo_root/scripts/ci/first-admin-multiprocess-acceptance.py" --self-test
python3 "$repo_root/scripts/ci/first-admin-rate-limit-acceptance.py" --self-test
python3 "$repo_root/scripts/ci/credential-scan.py" --self-test

# Web 输出脚本不得回到“从自由文本正则抽取字段”的实现；缓存头和异常
# 只能按键类型/固定枚举输出。
web_qa="$repo_root/web/client-web/scripts/qa-first-admin.mjs"
for forbidden in 'safeDetail' 'SAFE_DETAIL' 'statusHeaders.join' 'error?.message'; do
  if grep -Fq -- "$forbidden" "$web_qa"; then
    echo "::error::Web 验收脚本仍存在自由文本诊断入口：$forbidden"
    exit 1
  fi
done
for required in 'renderFields' 'cacheControlNoStore' 'browser-exception'; do
  if ! grep -Fq -- "$required" "$web_qa"; then
    echo "::error::Web 验收脚本缺少固定字段诊断：$required"
    exit 1
  fi
done
echo "status=clean suites=3 modes=clean,unsafe,scanner-error,match,timeout,missing-value"
