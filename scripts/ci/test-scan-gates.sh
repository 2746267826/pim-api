#!/usr/bin/env bash
# Q01 复审阻断 2 的负向回归：三组扫描在 clean / match / scanner-error /
# timeout 下返回明确状态，任何输出都不得包含合成凭据或日志正文。
set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
root="$(mktemp -d "${RUNNER_TEMP:-/tmp}/pim-scan-gates.XXXXXX")"
trap 'rm -rf -- "$root"' EXIT

value_names=(
  bootstrap-token acceptance-password
  bootstrap-token-a bootstrap-token-b first-admin-password
  bootstrap-token-rate-a bootstrap-token-rate-b rate-limit-password
)
log_names=(
  api.log acceptance.log
  api-a.log api-b.log first-admin-acceptance.log
  api-rate-a.log api-rate-b.log rate-limit-acceptance.log
  fake-ai.log preview.log
)

for group in api multiprocess web; do
  case "$group" in
    api) file_count=3; value_count=2 ;;
    multiprocess) file_count=6; value_count=6 ;;
    web) file_count=3; value_count=2 ;;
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
