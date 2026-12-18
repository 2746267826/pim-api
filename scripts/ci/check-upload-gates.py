#!/usr/bin/env python3
"""Q01 / e377：静态断言 api-acceptance 工作流的出件门禁。

硬规则：
1. 三个上传步骤都必须带扫描成功硬门禁；Web 上传还必须同时要求
   A05 专用扫描 `steps.a05scan.outputs.safe == 'true'`；
2. 四个扫描步骤必须有 `id: scan` 或 `id: a05scan`，失败分支先写 `safe=false` 和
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
UPLOAD_GATE = (
    "if: always() && steps.scan.outputs.safe == 'true'"
    " && steps.setup-log-gate.outputs.safe == 'true'"
    " && steps.setup-log-gate.outcome == 'success'"
)
A05_UPLOAD_GATE = UPLOAD_GATE + " && steps.a05scan.outputs.safe == 'true'"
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
SCAN_ID_RE = re.compile(r"(?m)^\s*id: scan\s*$")
A05_SCAN_ID_RE = re.compile(r"(?m)^\s*id: a05scan\s*$")
SETUP_GATE_ID_RE = re.compile(r"(?m)^\s*id: setup-log-gate\s*$")
SETUP_GATE_SAFE = "steps.setup-log-gate.outputs.safe == 'true'"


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

    scans = [
        (index, step)
        for index, (name, step) in enumerate(steps)
        if SCAN_ID_RE.search(step) or A05_SCAN_ID_RE.search(step)
    ]
    uploads = [
        (index, name, step)
        for index, (name, step) in enumerate(steps)
        if "uses: actions/upload-artifact@" in step
    ]

    if len(scans) != 4:
        errors.append(f"扫描步骤应为 4 个（3 组 + A05 专用），实际 {len(scans)} 个")
    if len(uploads) != 3:
        errors.append(f"上传步骤应为 3 个，实际 {len(uploads)} 个")

    setup_gates = [
        (index, step)
        for index, (name, step) in enumerate(steps)
        if SETUP_GATE_ID_RE.search(step)
    ]
    if len(setup_gates) != 3:
        errors.append(f"初始化日志门禁步骤应为 3 个，实际 {len(setup_gates)} 个")
    for index, step in setup_gates:
        if "if: always()" not in step:
            errors.append(f"初始化日志门禁步骤 #{index} 缺少 if: always()")
        if 'echo "safe=false" >> "$GITHUB_OUTPUT"' not in step:
            errors.append(f"初始化日志门禁步骤 #{index} 未先写 safe=false")
        if 'echo "safe=true" >> "$GITHUB_OUTPUT"' not in step:
            errors.append(f"初始化日志门禁步骤 #{index} 未在成功时写 safe=true")
        if "scripts/ci/setup_log_gate.py" not in step:
            errors.append(f"初始化日志门禁步骤 #{index} 未调用统一分类器")
        if "setup-parse-leak" not in step:
            errors.append(f"初始化日志门禁步骤 #{index} 未接线 setup-parse-leak 演练")
        if "set -euo pipefail" not in step:
            errors.append(f"初始化日志门禁步骤 #{index} 缺少 set -euo pipefail")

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

    a05_scans = [(index, step) for index, step in scans if A05_SCAN_ID_RE.search(step)]
    if len(a05_scans) != 1:
        errors.append(f"A05 专用扫描步骤应恰好 1 个，实际 {len(a05_scans)} 个")
    else:
        a05_index, a05_step = a05_scans[0]
        if "scan-acceptance-artifacts.sh a05" not in a05_step:
            errors.append("A05 专用扫描步骤未调用 scan-acceptance-artifacts.sh a05")
        if "FORCE_A05_SCAN_MODE" not in a05_step:
            errors.append("A05 专用扫描步骤未接线 FORCE_A05_SCAN_MODE")
        if "a05-unsafe" not in a05_step:
            errors.append("A05 专用扫描步骤未处理 a05-unsafe 演练模式")
        if "a05-only-unsafe" not in a05_step:
            errors.append("A05 专用扫描步骤未处理 a05-only-unsafe 演练模式")
        if "FORCE_SCAN_MODE=none" not in a05_step:
            errors.append("A05 专用扫描步骤未把普通扫描保持为 none")

    group_scans = [(index, step) for index, step in scans if SCAN_ID_RE.search(step)]
    if len(group_scans) != 3:
        errors.append(f"组扫描步骤应为 3 个，实际 {len(group_scans)} 个")
    for index, step in group_scans:
        if "a05-unsafe" not in step:
            errors.append(f"组扫描步骤 #{index} 未把 a05-unsafe 映射为强制失败")
        if 'if [ "$FORCE_SCAN_MODE" = "a05-only-unsafe" ]; then' not in step:
            errors.append(f"组扫描步骤 #{index} 未处理 a05-only-unsafe 归一")
        elif "FORCE_SCAN_MODE=none" not in step:
            errors.append(f"组扫描步骤 #{index} 的 a05-only-unsafe 未归一为 none")

    for upload_index, name, step in uploads:
        is_web = "name: web-acceptance-" in step
        expected_gate = A05_UPLOAD_GATE if is_web else UPLOAD_GATE
        if expected_gate not in step:
            errors.append(f"上传步骤「{name}」缺少扫描成功硬门禁")
        if SETUP_GATE_SAFE not in step:
            errors.append(f"上传步骤「{name}」缺少初始化日志门禁硬门禁")
        if is_web:
            if "${{ runner.temp }}/a05-directory-browser.log" not in step:
                errors.append("Web 上传未包含 A05 日志")
            if not re.search(
                    r"(?m)^\s*\$\{\{ runner\.temp \}\}/a05-directory-browser\s*$",
                    step):
                errors.append("Web 上传未包含 A05 工件目录")
            if not a05_scans:
                errors.append("Web 上传没有 A05 专用扫描前置")
            elif not any(scan_index < upload_index for scan_index, _ in a05_scans):
                errors.append("A05 专用扫描未位于 Web 上传之前")
        if "if-no-files-found: error" not in step:
            errors.append(f"上传步骤「{name}」未禁止空工件静默成功")
        if not any(scan_index < upload_index for scan_index, _ in scans):
            errors.append(f"上传步骤「{name}」之前没有扫描步骤")

    for pattern, message in FORBIDDEN_PATTERNS:
        if pattern.search(text):
            errors.append(message)

    if 'request_path.startswith("/api/setup")' in text:
        errors.append("工作流仍在用大小写敏感的前缀分类初始化路径")
    if not re.search(r"(?m)^      force_scan_mode:\s*$", text):
        errors.append("workflow_dispatch 未声明 force_scan_mode 输入")
    if not re.search(r"(?m)^          - mixed$", text):
        errors.append("force_scan_mode 缺少 mixed 演练选项")
    if not re.search(r"(?m)^          - a05-unsafe$", text):
        errors.append("force_scan_mode 缺少 a05-unsafe 演练选项")
    if not re.search(r"(?m)^          - a05-only-unsafe$", text):
        errors.append("force_scan_mode 缺少 a05-only-unsafe 演练选项")
    if not re.search(r"(?m)^          - setup-parse-leak$", text):
        errors.append("force_scan_mode 缺少 setup-parse-leak 演练选项")
    if 'bad "模拟上游响应异常（固定分类，不回显正文）"' not in text:
        errors.append("冒烟失败未使用固定分类文案")
    if 'bad "构建产物不可访问（http_status=$HTTP_STATUS）"' not in text:
        errors.append("构建产物失败诊断未使用固定分类和数字状态")

    return errors


def self_test(text: str) -> tuple[list[str], int]:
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
        (
            "web upload missing a05 gate",
            text.replace(A05_UPLOAD_GATE, UPLOAD_GATE, 1),
        ),
        (
            "a05 scan removed",
            text.replace("id: a05scan", "id: a05scan-removed", 1),
        ),
        (
            "a05 scan failure keeps safe=true",
            text.replace(
                '不上传任何 Web 工件"\n            exit 1',
                '不上传任何 Web 工件"\n            exit 0',
                1),
        ),
        (
            "web upload omits a05 artifact",
            text.replace(
                "            ${{ runner.temp }}/a05-directory-browser\n",
                "",
                1),
        ),
        (
            "a05 scan missing forced mode",
            text.replace("FORCE_A05_SCAN_MODE", "REMOVED_A05_MODE"),
        ),
        (
            "group scans do not map a05-unsafe",
            text.replace(
                'if [ "$FORCE_SCAN_MODE" = "a05-unsafe" ]; then',
                'if false; then'),
        ),
        (
            "missing a05-unsafe option",
            text.replace("          - a05-unsafe\n", ""),
        ),
        (
            "missing a05-only-unsafe option",
            text.replace("          - a05-only-unsafe\n", ""),
        ),
        (
            "group scans force a05-only-unsafe unsafe",
            text.replace(
                'if [ "$FORCE_SCAN_MODE" = "a05-only-unsafe" ]; then\n'
                '            FORCE_SCAN_MODE=none',
                'if [ "$FORCE_SCAN_MODE" = "a05-only-unsafe" ]; then\n'
                '            FORCE_SCAN_MODE=unsafe',
                1),
        ),
        (
            "a05 scan ignores a05-only-unsafe",
            text.replace(
                'if [ "$FORCE_SCAN_MODE" = "a05-unsafe" ] || '
                '[ "$FORCE_SCAN_MODE" = "a05-only-unsafe" ]; then',
                'if [ "$FORCE_SCAN_MODE" = "a05-unsafe" ]; then',
                1),
        ),
        (
            "upload missing setup log gate",
            text.replace(" && steps.setup-log-gate.outputs.safe == 'true'", "", 1),
        ),
        (
            "upload missing setup log outcome",
            text.replace(" && steps.setup-log-gate.outcome == 'success'", "", 1),
        ),
        (
            "setup log gate removed",
            text.replace("id: setup-log-gate", "id: setup-log-gate-removed", 1),
        ),
        (
            "setup log gate call removed",
            text.replace("scripts/ci/setup_log_gate.py", "true", 1),
        ),
        (
            "legacy setup path classifier restored",
            text + '\nrequest_path.startswith("/api/setup")\n',
        ),
        (
            "missing setup-parse-leak option",
            text.replace("          - setup-parse-leak\n", "", 1),
        ),
    ]
    for label, mutated in mutations:
        if mutated == text:
            errors.append(f"自测变异「{label}」未生效（检查锚点）")
        elif not validate(mutated):
            errors.append(f"自测变异「{label}」未被检出")
    return errors, len(mutations)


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
    mutation_count = 0
    if selftest:
        mutation_errors, mutation_count = self_test(text)
        errors.extend(mutation_errors)

    if errors:
        for error in errors:
            print(f"::error::上传门禁静态检查失败：{error}")
        return 1

    print(f"✅ 上传门禁静态检查通过：{path}（4 个扫描步骤、3 个硬门禁上传、A05 独立门禁、诊断无完整日志行）")
    if selftest:
        print(f"✅ 检查器自测通过：{mutation_count} 个变异均被检出")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
