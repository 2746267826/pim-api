#!/usr/bin/env python3
"""Q01 复审：只输出计数/错误码的凭据扫描器。

规则：
  * 每个输入必须是可读的普通文件；缺失、目录、读取失败、超限或空值文件
    都算 scanner-error（退出码 2），绝不能当成“无命中”；
  * 命中任何逐值或通用模式 → 退出码 1；
  * 全部干净 → 退出码 0；
  * stdout / --json-out 只允许出现状态、计数、错误码和关联信息，
    绝不输出匹配值、文件内容或原始异常消息。

用法：
  python3 scripts/ci/credential-scan.py \
    --value-file /tmp/bootstrap-token --value-file /tmp/password \
    --file /tmp/api.log --file /tmp/acceptance.log
  python3 scripts/ci/credential-scan.py --self-test
"""

from __future__ import annotations

import argparse
import json
import os
import re
import secrets
import stat
import sys

EXIT_CLEAN = 0
EXIT_MATCH = 1
EXIT_ERROR = 2
DEFAULT_MAX_BYTES = 64 * 1024 * 1024

PATTERNS = (
    ("bootstrap_text", re.compile(rb"PIM_BOOTSTRAP_TOKEN=[A-Za-z0-9_-]{20,128}")),
    (
        "bootstrap_json",
        re.compile(
            rb'"BootstrapToken"\s*:\s*"'
            rb'(?!\[REDACTED(?:_BOOTSTRAP_TOKEN)?\])[^"]{8,}"'
        ),
    ),
    ("fixture_token", re.compile(rb"fixture-token-not-issued")),
    ("fixture_password", re.compile(rb"fixture-password-not-issued")),
    ("synthetic_token", re.compile(rb"synthetic-A{32}")),
    ("temp_password", re.compile(rb"Ci-[0-9a-f]{16}-Tmp!9")),
    (
        "jwt_like",
        re.compile(
            rb"eyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}"
        ),
    ),
)


class ScanError(Exception):
    def __init__(self, code: str):
        super().__init__(code)
        self.code = code


def read_bytes(path: str, max_bytes: int) -> bytes:
    try:
        info = os.stat(path)
    except FileNotFoundError as exc:
        raise ScanError("file-missing") from exc
    except OSError as exc:
        raise ScanError("file-stat-error") from exc

    if not stat.S_ISREG(info.st_mode):
        raise ScanError("file-not-regular")
    if info.st_size > max_bytes:
        raise ScanError("file-too-large")

    try:
        with open(path, "rb") as handle:
            return handle.read()
    except OSError as exc:
        raise ScanError("file-read-error") from exc


def read_value(path: str) -> bytes:
    raw = read_bytes(path, 4096).rstrip(b"\r\n")
    if not raw:
        raise ScanError("value-file-empty")
    if b"\n" in raw or b"\r" in raw:
        raise ScanError("value-file-multiline")
    return raw


def scan_files(
    files: list[str], value_files: list[str], max_bytes: int
) -> tuple[int, dict[str, int]]:
    if not files:
        raise ScanError("no-files")
    if not value_files:
        raise ScanError("no-value-files")

    values = [read_value(path) for path in value_files]
    matches = 0
    kinds: dict[str, int] = {}

    for path in files:
        data = read_bytes(path, max_bytes)
        for index, value in enumerate(values, start=1):
            count = data.count(value)
            if count:
                matches += count
                kinds[f"value{index}"] = kinds.get(f"value{index}", 0) + count
        for name, pattern in PATTERNS:
            count = len(pattern.findall(data))
            if count:
                matches += count
                kinds[name] = kinds.get(name, 0) + count

    return matches, kinds


def emit(
    *,
    files: int,
    value_files: int,
    status: str,
    matches: int = 0,
    kinds: dict[str, int] | None = None,
    error_code: str | None = None,
    json_out: str | None = None,
) -> bool:
    payload = {
        "scanner": "credential-scan",
        "status": status,
        "files": files,
        "valueFiles": value_files,
        "matches": matches,
        "kinds": kinds or {},
        "errorCode": error_code,
    }
    print(f"scanner={payload['scanner']}")
    print(f"status={payload['status']}")
    print(f"files={files}")
    print(f"valueFiles={value_files}")
    print(f"matches={matches}")
    if kinds:
        print("kinds=" + ",".join(f"{k}:{v}" for k, v in sorted(kinds.items())))
    if error_code:
        print(f"errorCode={error_code}")
    if json_out:
        try:
            with open(json_out, "w", encoding="utf-8") as handle:
                json.dump(payload, handle, ensure_ascii=False, sort_keys=True)
                handle.write("\n")
        except OSError:
            print("errorCode=json-out-error")
            return False
    return True


def validate_result_file(
    path: str,
    expected_files: int,
    expected_value_files: int,
) -> None:
    try:
        with open(path, "rb") as handle:
            payload = json.loads(handle.read())
    except FileNotFoundError as exc:
        raise ScanError("result-missing") from exc
    except (OSError, ValueError) as exc:
        raise ScanError("result-unreadable") from exc

    if not isinstance(payload, dict):
        raise ScanError("result-shape")
    if payload.get("scanner") != "credential-scan":
        raise ScanError("result-scanner")
    if payload.get("status") != "clean":
        raise ScanError("result-status")
    if payload.get("errorCode") is not None:
        raise ScanError("result-error-code")
    if payload.get("matches") != 0 or payload.get("kinds") not in ({}, None):
        raise ScanError("result-match")
    if payload.get("files") != expected_files:
        raise ScanError("result-files")
    if payload.get("valueFiles") != expected_value_files:
        raise ScanError("result-value-files")


def self_test() -> int:
    root = os.path.join(
        os.environ.get("RUNNER_TEMP", "/tmp"),
        "credential-scan-selftest-" + secrets.token_hex(8),
    )
    os.makedirs(root, exist_ok=True)
    sentinel = "SYNTHETIC-SENTINEL-" + secrets.token_hex(16)
    clean = os.path.join(root, "clean.log")
    redacted = os.path.join(root, "redacted.log")
    secret = os.path.join(root, "secret.log")
    value = os.path.join(root, "value")
    empty = os.path.join(root, "empty")
    missing = os.path.join(root, "missing.log")
    oversized = os.path.join(root, "oversized.log")
    valid_result = os.path.join(root, "valid-result.json")
    malformed_result = os.path.join(root, "malformed-result.json")
    error_result = os.path.join(root, "error-result.json")
    mismatch_result = os.path.join(root, "mismatch-result.json")

    with open(clean, "w", encoding="utf-8") as handle:
        handle.write('{"@t":"2026-12-02T00:00:00Z","@m":"normal"}\n')
    with open(redacted, "w", encoding="utf-8") as handle:
        handle.write(
            '{"@m":"PIM_BOOTSTRAP_TOKEN=[REDACTED_BOOTSTRAP_TOKEN]",'
            '"BootstrapToken":"[REDACTED_BOOTSTRAP_TOKEN]"}\n'
        )
    with open(secret, "w", encoding="utf-8") as handle:
        handle.write(f'{{"@m":"{sentinel}"}}\n')
    with open(value, "w", encoding="utf-8") as handle:
        handle.write(sentinel)
    with open(empty, "w", encoding="utf-8") as handle:
        handle.write("")
    with open(oversized, "w", encoding="utf-8") as handle:
        handle.write("x" * 32)
    with open(valid_result, "w", encoding="utf-8") as handle:
        json.dump(
            {
                "scanner": "credential-scan",
                "status": "clean",
                "files": 1,
                "valueFiles": 1,
                "matches": 0,
                "kinds": {},
                "errorCode": None,
            },
            handle,
        )
    with open(malformed_result, "w", encoding="utf-8") as handle:
        handle.write("{")
    with open(error_result, "w", encoding="utf-8") as handle:
        json.dump(
            {
                "scanner": "credential-scan",
                "status": "scanner-error",
                "files": 1,
                "valueFiles": 1,
                "matches": 0,
                "kinds": {},
                "errorCode": "file-read-error",
            },
            handle,
        )
    with open(mismatch_result, "w", encoding="utf-8") as handle:
        json.dump(
            {
                "scanner": "credential-scan",
                "status": "clean",
                "files": 2,
                "valueFiles": 1,
                "matches": 0,
                "kinds": {},
                "errorCode": None,
            },
            handle,
        )

    def run(files: list[str], values: list[str], max_bytes: int = DEFAULT_MAX_BYTES):
        import io
        from contextlib import redirect_stdout

        buffer = io.StringIO()
        try:
            with redirect_stdout(buffer):
                matches, kinds = scan_files(files, values, max_bytes)
                status, rc = "clean", EXIT_CLEAN
                if matches:
                    status, rc = "match", EXIT_MATCH
                if not emit(
                    files=len(files),
                    value_files=len(values),
                    status=status,
                    matches=matches,
                    kinds=kinds,
                ):
                    rc = EXIT_ERROR
        except ScanError as exc:
            with redirect_stdout(buffer):
                if not emit(
                    files=len(files),
                    value_files=len(values),
                    status="scanner-error",
                    error_code=exc.code,
                ):
                    rc = EXIT_ERROR
            rc = EXIT_ERROR
        return rc, buffer.getvalue()

    def run_validation(path: str, files: int = 1, value_files: int = 1) -> int:
        try:
            validate_result_file(path, files, value_files)
            return EXIT_CLEAN
        except ScanError:
            return EXIT_ERROR

    cases = [
        ("clean", run([clean], [value]), EXIT_CLEAN),
        ("redacted", run([redacted], [value]), EXIT_CLEAN),
        ("match", run([secret], [value]), EXIT_MATCH),
        ("missing", run([missing], [value]), EXIT_ERROR),
        ("directory", run([root], [value]), EXIT_ERROR),
        ("oversized", run([oversized], [value], max_bytes=4), EXIT_ERROR),
        ("empty-value", run([clean], [empty]), EXIT_ERROR),
        ("valid-result", (run_validation(valid_result), ""), EXIT_CLEAN),
        ("malformed-result", (run_validation(malformed_result), ""), EXIT_ERROR),
        ("error-result", (run_validation(error_result), ""), EXIT_ERROR),
        ("mismatch-result", (run_validation(mismatch_result), ""), EXIT_ERROR),
        ("missing-result", (run_validation(missing), ""), EXIT_ERROR),
    ]

    failed = False
    for name, (rc, output), expected in cases:
        if rc != expected:
            print(f"::error::credential-scan self-test {name}: rc={rc} expected={expected}")
            failed = True
        if sentinel in output:
            print(f"::error::credential-scan self-test {name}: 输出泄露合成凭据")
            failed = True

    if failed:
        return EXIT_ERROR
    print(
        "✅ credential-scan self-test：clean=0 match=1 missing=2 directory=2 "
        "oversized=2 empty-value=2 redacted=0 result-errors=2；输出不含合成凭据"
    )
    return EXIT_CLEAN


def main(argv: list[str]) -> int:
    parser = argparse.ArgumentParser(add_help=True)
    parser.add_argument("--file", action="append", default=[])
    parser.add_argument("--value-file", action="append", default=[])
    parser.add_argument("--max-bytes", type=int, default=DEFAULT_MAX_BYTES)
    parser.add_argument("--json-out", default=None)
    parser.add_argument("--validate-result", default=None)
    parser.add_argument("--expect-files", type=int, default=None)
    parser.add_argument("--expect-value-files", type=int, default=None)
    parser.add_argument("--self-test", action="store_true")
    args = parser.parse_args(argv[1:])

    if args.self_test:
        return self_test()

    if args.validate_result:
        if args.expect_files is None or args.expect_value_files is None:
            print("status=scanner-error errorCode=result-expectation-missing")
            return EXIT_ERROR
        try:
            validate_result_file(
                args.validate_result,
                args.expect_files,
                args.expect_value_files,
            )
        except ScanError as exc:
            print(f"status=scanner-error errorCode={exc.code}")
            return EXIT_ERROR
        print("status=clean")
        return EXIT_CLEAN

    try:
        matches, kinds = scan_files(args.file, args.value_file, args.max_bytes)
    except ScanError as exc:
        emit(
            files=len(args.file),
            value_files=len(args.value_file),
            status="scanner-error",
            error_code=exc.code,
            json_out=args.json_out,
        )
        return EXIT_ERROR
    except Exception:
        emit(
            files=len(args.file),
            value_files=len(args.value_file),
            status="scanner-error",
            error_code="scanner-exception",
            json_out=args.json_out,
        )
        return EXIT_ERROR

    if matches:
        emitted = emit(
            files=len(args.file),
            value_files=len(args.value_file),
            status="match",
            matches=matches,
            kinds=kinds,
            json_out=args.json_out,
        )
        if not emitted:
            return EXIT_ERROR
        return EXIT_MATCH

    emitted = emit(
        files=len(args.file),
        value_files=len(args.value_file),
        status="clean",
        json_out=args.json_out,
    )
    return EXIT_CLEAN if emitted else EXIT_ERROR


if __name__ == "__main__":
    sys.exit(main(sys.argv))
