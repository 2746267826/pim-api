#!/usr/bin/env python3
"""Q01 / e377：静态断言 api-acceptance 工作流的出件门禁。

硬规则：
1. 三个上传步骤都必须带 `if: always() && steps.scan.outputs.safe == 'true'`；
2. 三个扫描步骤必须有 `id: scan`，失败分支先写 `safe=false` 和
   `scan_status=scanner-error`，成功才写 `scan_status=clean` / `safe=true`，
   并受 `force_scan_mode` 控制；
3. 诊断不得直接 tail/cat 业务日志，也不得让 grep 回显完整日志行；
4. 扫描步骤必须调用统一扫描器并受超时控制，上传步骤必须位于扫描之后，
   且没有文件时不得静默成功。

用法：
  python3 scripts/ci/check-upload-gates.py .github/workflows/api-acceptance.yml
  python3 scripts/ci/check-upload-gates.py --self-test .github/workflows/api-acceptance.yml
"""

from __future__ import annotations

import re
import sys
from pathlib import Path


STEP_START = re.compile(r"^      - name: (.+)$")
UPLOAD_GATE = "if: always() && steps.scan.outputs.safe == 'true'"
SCAN_INIT_OUTPUTS = (
    'echo "safe=false" >> "$GITHUB_OUTPUT"\n'
    '          echo "scan_status=scanner-error" >> "$GITHUB_OUTPUT"'
)
SCAN_INIT = (
    SCAN_INIT_OUTPUTS + "\n"
    "          set -euo pipefail"
)
FORBIDDEN_PATTERNS = [
    (re.compile(r"^\s*tail\s+-", re.MULTILINE), "禁止 tail 业务日志"),
    (re.compile(
        r"cat\s+\"?\$RUNNER_TEMP/(?:api|first-admin|rate-limit|acceptance|preview|fake-ai)"
        r"[^\s\"']*\.log"),
     "禁止 cat 业务日志"),
    (re.compile(r"grep\s+-aE\s+'Bad HTTP", re.MULTILINE),
     "错误信封检查必须 -q，禁止回显完整日志行"),
    (re.compile(r"grep\s+-aE\s+'Bad", re.MULTILINE),
     "错误信封检查必须 -q，禁止回显完整日志行"),
    (re.compile(r"\$\{RESP"), "冒烟诊断禁止引用上游响应正文"),
    (re.compile(r'(?:ok|bad)\s+"[^"]*\$(?:ASSET|HTML|FH|CODE)'),
     "冒烟诊断禁止引用上游/响应变量"),
]
FAILURE_BRANCH = 'if [ "$SCAN_RC" -ne 0 ]; then'
SAFE_TRUE = 'echo "safe=true" >> "$GITHUB_OUTPUT"'


def split_steps(text: str) -> list[tuple[str, str]]:
    lines = text.splitlines(keepends=True)
    starts: list[tuple[int, str]] = []
    for index, line in enumerate(lines):
        match = STEP_START.match(line.rstrip("\n"))
        if match:
            starts.append((index, match.group(1).strip()))
    steps: list[tuple[str, str]] = []
    for position, (start, name) in enumerate(starts):
        end = starts[position + 1][0] if position + 1 < len(starts) else len(lines)
        steps.append((name, "".join(lines[start:end])))
    return steps


def validate(text: str) -> list[str]:
    errors: list[str] = []
    steps = split_steps(text)

    scans = [(index, step) for index, (name, step) in enumerate(steps) if "id: scan" in step]
    uploads = [
        (index, name, step)
        for index, (name, step) in enumerate(steps)
        if "uses: actions/upload-artifact@" in step
    ]

    if len(scans) != 3:
        errors.append(f"扫描步骤应为 3 个，实际 {len(scans)} 个")
    if len(uploads) != 3:
        errors.append(f"上传步骤应为 3 个，实际 {len(uploads)} 个")

    for index, step in scans:
        if "if: always()" not in step:
            errors.append(f"扫描步骤 #{index} 缺少 if: always()")
        if SCAN_INIT not in step:
            errors.append(f"扫描步骤 #{index} 未先写 safe=false/scan_status=scanner-error")
        if SAFE_TRUE not in step:
            errors.append(f"扫描步骤 #{index} 未在成功时写 safe=true")
        if 'echo "scan_status=clean" >> "$GITHUB_OUTPUT"' not in step:
            errors.append(f"扫描步骤 #{index} 未在成功时写 scan_status=clean")
        if "force_scan_mode" not in step:
            errors.append(f"扫描步骤 #{index} 未接线 force_scan_mode")
        if "timeout 300 bash scripts/ci/scan-acceptance-artifacts.sh" not in step:
            errors.append(f"扫描步骤 #{index} 未调用统一扫描器或缺少超时")
        if "set -euo pipefail" not in step:
            errors.append(f"扫描步骤 #{index} 缺少 set -euo pipefail")
        if FAILURE_BRANCH not in step:
            errors.append(f"扫描步骤 #{index} 缺少扫描失败分支")
        elif SAFE_TRUE in step:
            failure_at = step.index(FAILURE_BRANCH)
            success_at = step.index(SAFE_TRUE)
            if failure_at > success_at:
                errors.append(f"扫描步骤 #{index} 失败分支位于 safe=true 之后")
            elif "exit 1" not in step[failure_at:success_at]:
                errors.append(f"扫描步骤 #{index} 失败分支未在 safe=true 前退出")

    for upload_index, name, step in uploads:
        if UPLOAD_GATE not in step:
            errors.append(f"上传步骤「{name}」缺少扫描成功硬门禁")
        if "if-no-files-found: error" not in step:
            errors.append(f"上传步骤「{name}」未禁止空工件静默成功")
        if not any(scan_index < upload_index for scan_index, _ in scans):
            errors.append(f"上传步骤「{name}」之前没有扫描步骤")

    for pattern, message in FORBIDDEN_PATTERNS:
        if pattern.search(text):
            errors.append(message)

    if not re.search(r"(?m)^      force_scan_mode:\s*$", text):
        errors.append("workflow_dispatch 未声明 force_scan_mode 输入")
    if not re.search(r"(?m)^          - mixed$", text):
        errors.append("force_scan_mode 缺少 mixed 演练选项")
    if 'bad "模拟上游响应异常（固定分类，不回显正文）"' not in text:
        errors.append("冒烟失败未使用固定分类文案")
    if 'bad "构建产物不可访问（http_status=$HTTP_STATUS）"' not in text:
        errors.append("构建产物失败诊断未使用固定分类和数字状态")

    return errors


def self_test(text: str) -> list[str]:
    errors: list[str] = []
    if validate(text):
        errors.append("基线工作流本身未通过检查")

    mutations = [
        (
            "unconditional upload",
            text.replace(UPLOAD_GATE, "if: always()", 1),
        ),
        (
            "missing safe=false",
            text.replace(
                SCAN_INIT_OUTPUTS,
                '          echo "scan_status=scanner-error" >> "$GITHUB_OUTPUT"',
                1),
        ),
        (
            "raw tail diagnostic",
            text.replace(
                '"API 未在 180s 内就绪" "$RUNNER_TEMP/api.log"',
                '"API 未在 180s 内就绪" "$RUNNER_TEMP/api.log"\n'
                '            tail -80 "$RUNNER_TEMP/api.log"',
                1),
        ),
        (
            "missing force input",
            text.replace("      force_scan_mode:\n", "      removed_input:\n", 1),
        ),
        (
            "missing scanner-error output",
            text.replace(
                SCAN_INIT_OUTPUTS,
                '          echo "safe=false" >> "$GITHUB_OUTPUT"',
                1),
        ),
        (
            "warn on missing artifact",
            text.replace("if-no-files-found: error", "if-no-files-found: warn", 1),
        ),
        (
            "upstream response in smoke failure",
            text.replace(
                'bad "模拟上游响应异常（固定分类，不回显正文）"',
                'bad "模拟上游响应异常：${RESP:0:120}"',
                1),
        ),
        (
            "asset path in smoke success",
            text.replace(
                'ok "构建产物可访问"',
                'ok "构建产物可访问（$ASSET）"',
                1),
        ),
        (
            "scan failure keeps safe=true",
            text.replace("exit 1", "exit 0"),
        ),
    ]
    for label, mutated in mutations:
        if mutated == text:
            errors.append(f"自测变异「{label}」未生效（检查锚点）")
        elif not validate(mutated):
            errors.append(f"自测变异「{label}」未被检出")
    return errors


def main(argv: list[str]) -> int:
    selftest = False
    args = argv[1:]
    if args and args[0] == "--self-test":
        selftest = True
        args = args[1:]
    if len(args) != 1:
        print(__doc__)
        return 2

    path = Path(args[0])
    text = path.read_text(encoding="utf-8")
    errors = validate(text)
    if selftest:
        errors.extend(self_test(text))

    if errors:
        for error in errors:
            print(f"::error::上传门禁静态检查失败：{error}")
        return 1

    print(f"✅ 上传门禁静态检查通过：{path}（3 个扫描步骤、3 个硬门禁上传、诊断无完整日志行）")
    if selftest:
        print("✅ 检查器自测通过：9 个变异均被检出")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
