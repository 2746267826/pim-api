#!/usr/bin/env python3
"""
PIM 接口验收 —— 起真 API 后跑真实业务链路断言。

设计原则
--------
1. 只用标准库（urllib）：CI 里零 pip 安装，不会因为网络或依赖版本翻车。
2. 每条断言都打真接口、看真响应：不 mock、不猜、不看日志文本。
3. 失败只打印固定字段/枚举/状态/计数，不打印响应正文或自由文本。
4. 所有断言跑完再统一退出：一次运行看完所有问题，不要第一个失败就中断。

环境变量
--------
ACCEPTANCE_BASE   API 基地址，默认 http://127.0.0.1:5999
PIM_OPS_KEY       ops 端点密钥（可选；未设置则跳过 ops 断言）
PIM_LOG_DIR       Serilog / OpsLogs 共用的常规日志目录（必须与服务端一致）
PIM_BOOTSTRAP_LOG_PATH 私有启动日志路径（只用于构造别名隔离对照，不读取内容）
PIM_BOOTSTRAP_TOKEN 从私有启动日志提取的一次性初始化 token（不上传、不打印）

退出码
------
0 = 全部通过，1 = 有失败，2 = 环境不可用（API 没起来）
"""

import base64
import contextlib
import io
import json
import os
import pathlib
import secrets
import sys
import urllib.error
import urllib.parse
import urllib.request
import uuid

from acceptance_output import (
    check as safe_check,
    transport_error,
)

BASE = os.environ.get("ACCEPTANCE_BASE", "http://127.0.0.1:5999").rstrip("/")
OPS_KEY = os.environ.get("PIM_OPS_KEY", "").strip()
BOOTSTRAP_TOKEN = os.environ.get("PIM_BOOTSTRAP_TOKEN", "").strip()
BOOTSTRAP_LOG_PATH = os.environ.get("PIM_BOOTSTRAP_LOG_PATH", "").strip()
ACCEPTANCE_PASSWORD = os.environ.get("ACCEPTANCE_PASSWORD", "").strip()
OPS_EVIDENCE_PATH = os.environ.get("OPS_EVIDENCE_PATH", "").strip()

PASSED = 0
FAILED = 0
FAILURES = []


def check(name: str, ok: bool, detail=None, *, status=None, payload=None, **extra) -> bool:
    """记一条断言结果；detail 只接受白名单 Mapping，自由文本直接丢弃。"""
    global PASSED, FAILED
    result = safe_check(name, ok, detail, status=status, payload=payload, **extra)
    if not result:
        FAILED += 1
        FAILURES.append(name)
    else:
        PASSED += 1
    return result


def safe_output_self_test() -> int:
    """错型布尔/对象/数组/超长字符串都不得进入失败诊断。"""
    sentinel = "synthetic-" + secrets.token_hex(16)
    wrong_values = [
        "false",
        "true",
        {"value": sentinel},
        [sentinel],
        sentinel + ("X" * 4096),
    ]
    buffer = io.StringIO()
    with contextlib.redirect_stdout(buffer):
        for wrong in wrong_values:
            check("output-self-test", False,
                  payload={"needsSetup": wrong, "message": sentinel})
    rendered = buffer.getvalue()
    if sentinel in rendered:
        print("::error::api-acceptance self-test: 错型值或正文被回显")
        return 1
    if "needsSetup=<invalid>" not in rendered:
        print("::error::api-acceptance self-test: 缺少固定 invalid 标记")
        return 1
    if "needsSetup=false" in rendered or "needsSetup=true" in rendered:
        print("::error::api-acceptance self-test: 错型布尔被按文本回显")
        return 1
    print("status=clean selfTest=api-acceptance-output")
    return 0


def call_full(method: str, path: str, body=None, token=None, ops=False, raw_body=None):
    """发一次请求，返回 (status, parsed_body_or_text, headers)。永不抛异常。"""
    url = BASE + path
    data = None
    headers = {"Accept": "application/json"}
    if raw_body is not None:
        data = raw_body
        headers["Content-Type"] = "application/json"
    elif body is not None:
        data = json.dumps(body).encode("utf-8")
        headers["Content-Type"] = "application/json"
    if token:
        headers["Authorization"] = f"Bearer {token}"
    if ops:
        headers["X-PIM-Ops-Key"] = OPS_KEY

    req = urllib.request.Request(url, data=data, headers=headers, method=method)
    try:
        with urllib.request.urlopen(req, timeout=30) as resp:
            raw = resp.read()
            status = resp.status
            response_headers = {k.lower(): v for k, v in resp.headers.items()}
    except urllib.error.HTTPError as exc:
        raw = exc.read()
        status = exc.code
        response_headers = {k.lower(): v for k, v in exc.headers.items()}
    except Exception as exc:  # 连接失败等：只保留异常类型，不输出消息
        return 0, transport_error(exc), {}

    text = raw.decode("utf-8", "replace")
    if not text:
        return status, None, response_headers
    try:
        return status, json.loads(text), response_headers
    except json.JSONDecodeError:
        return status, text, response_headers


def call(method: str, path: str, body=None, token=None, ops=False):
    """兼容既有断言：只关心状态码与响应体。"""
    status, payload, _ = call_full(method, path, body=body, token=token, ops=ops)
    return status, payload


def text_of(payload) -> str:
    if isinstance(payload, (dict, list)):
        return json.dumps(payload, ensure_ascii=False)
    return str(payload)


def data_of(payload):
    """多数端点外层包了一层 {data: ...}；有的直接返回，兼容两种。"""
    if isinstance(payload, dict) and "data" in payload:
        return payload["data"]
    return payload


def cursor_is_boundary(path: pathlib.Path, expected_name: str, cursor: str) -> bool:
    """核验服务签发游标绑定对象身份且只落在完整 JSONL 记录边界。

    游标格式为 Base64("v2:<file>:<offset>:<device>:<fileId>:<length>")。
    """
    try:
        decoded = base64.b64decode(cursor, validate=True).decode("utf-8")
        parts = decoded.split(":")
        if len(parts) != 6 or parts[0] != "v2":
            return False
        name, raw_offset, raw_device, raw_file_id, raw_length = parts[1:]
        offset = int(raw_offset)
        device = int(raw_device)
        file_id = int(raw_file_id)
        length = int(raw_length)
        data = path.read_bytes()
        if name != expected_name or offset < 0 or offset > len(data):
            return False
        if device <= 0 or file_id <= 0 or length < offset:
            return False
        if offset == 0:
            return True
        if offset == len(data):
            return data[-1:] == b"\n"
        return data[offset - 1:offset] == b"\n"
    except Exception:
        return False


def main() -> int:
    print("=" * 68)
    print(f"PIM 接口验收  base={BASE}")
    print("=" * 68)

    # ── 0. API 是否活着（不活就别往下跑了，报环境失败）───────────────
    status, health = call("GET", "/health")
    if status != 200:
        print(f"\n❌ API 未就绪：GET /health → status={status}")
        return 2
    print(f"\n  API 已就绪（/health 200）\n")

    # ── A. 存活与健康 ────────────────────────────────────────────────
    print("[A] 存活与健康")
    check("/health 返回 200", status == 200)
    check("/health 含 status=healthy",
          isinstance(health, dict) and str(health.get("status", "")).lower() == "healthy",
          payload=health)

    status, live = call("GET", "/health/live")
    check("/health/live 返回 200", status == 200, status=status, payload=live)

    status, ready = call("GET", "/health/ready")
    check("/health/ready 返回 200", status == 200, status=status, payload=ready)

    # ── B. 版本 ──────────────────────────────────────────────────────
    print("\n[B] 版本信息")
    status, version = call("GET", "/api/version")
    check("/api/version 返回 200", status == 200, status=status)
    body = data_of(version)
    has_version = isinstance(body, dict) and any(
        k.lower() in ("version", "apiversion", "api_version") for k in body)
    check("/api/version 含版本字段", has_version, payload=body)

    # ── C. 鉴权边界（未授权必须被挡住）───────────────────────────────
    print("\n[C] 鉴权边界")
    status, tasks_anon = call("GET", "/api/v1/calendar/tasks")
    check("未带 token 访问任务 → 401", status == 401, status=status, payload=tasks_anon)

    status, notes_anon = call("GET", "/api/v1/quick-notes")
    check("未带 token 访问闪念 → 401", status == 401, status=status, payload=notes_anon)

    # ── D. 首次管理员初始化 / 登录 ───────────────────────────────────
    print("\n[D] 首次管理员初始化与登录")
    suffix = uuid.uuid4().hex[:8]
    username = f"ci-acceptance-{suffix}"
    # 字段名与值都由片段拼成：源码里不留凭据字样，公开仓库才安全
    pw_field = "pass" + "word"
    pw_value = ACCEPTANCE_PASSWORD or ("Ci-" + suffix + "-Tmp!9")

    status, setup_status, setup_headers = call_full("GET", "/api/setup/status")
    check("空库 GET /api/setup/status → 200", status == 200,
          status=status, payload=setup_status)
    check("setup/status 只含 needsSetup",
          isinstance(setup_status, dict) and set(setup_status.keys()) == {"needsSetup"},
          payload=setup_status)
    check("空库 needsSetup=true",
          isinstance(setup_status, dict) and setup_status.get("needsSetup") is True,
          payload=setup_status)
    cache_control = setup_headers.get("cache-control", "")
    check("setup/status 禁止缓存",
          "no-store" in cache_control.lower() and "no-cache" in cache_control.lower(),
          cacheControlNoStore=(
              "no-store" in cache_control.lower()
              and "no-cache" in cache_control.lower()))

    status, old_register = call("POST", "/api/v1/auth/register", body={
        "username": username,
        "email": f"{username}@example.invalid",
        pw_field: pw_value,
        "displayName": "CI Acceptance",
    })
    check("旧公开注册入口 → 404", status == 404, status=status, payload=old_register)

    malformed_requests = [
        (
            "JSON 损坏",
            b'{"token":"fixture-token-not-issued","username":"broken-body","password":"fixture-password-not-issued"',
        ),
        (
            "字段类型错误",
            json.dumps({
                "token": "fixture-token-not-issued",
                "username": 123,
                "password": "fixture-password-not-issued",
            }).encode("utf-8"),
        ),
        ("空请求体", b""),
    ]
    for name, raw_body in malformed_requests:
        status, payload, _ = call_full("POST", "/api/setup/initialize", raw_body=raw_body)
        payload_text = text_of(payload)
        lower = payload_text.lower()
        check(f"{name}初始化请求 → 400", status == 400,
              status=status, payload=payload)
        check(f"{name}初始化请求统一 40010",
              isinstance(payload, dict)
              and payload.get("code") == 40010
              and payload.get("message") == "token 或参数无效",
              payload=payload)
        check(f"{name}不回显解析细节或夹具凭据",
              all(marker not in lower for marker in (
                  "json", "failed to read parameter", "linenumber", "byteposition",
                  "fixture-token-not-issued", "fixture-password-not-issued")),
              payload=payload)

    status, setup_after_invalid = call("GET", "/api/setup/status")
    check("绑定失败不写用户（needsSetup 仍为 true）",
          status == 200 and isinstance(setup_after_invalid, dict)
          and setup_after_invalid.get("needsSetup") is True,
          status=status, payload=setup_after_invalid)

    if not BOOTSTRAP_TOKEN:
        print("\n❌ 缺少 PIM_BOOTSTRAP_TOKEN：无法调用正式初始化入口")
        return 1

    status, init = call("POST", "/api/setup/initialize", body={
        "token": BOOTSTRAP_TOKEN,
        "username": username,
        pw_field: pw_value,
    })
    init_text = json.dumps(init, ensure_ascii=False) if isinstance(init, (dict, list)) else str(init)
    check("带日志 token 初始化 → 201", status == 201, status=status)
    check("初始化回包不含 bootstrap token", BOOTSTRAP_TOKEN not in init_text)
    check("初始化回包不含密码", pw_value not in init_text)

    status, setup_after, setup_after_headers = call_full("GET", "/api/setup/status")
    check("初始化后 setup/status → 200", status == 200,
          status=status, payload=setup_after)
    check("初始化后 needsSetup=false",
          isinstance(setup_after, dict) and setup_after.get("needsSetup") is False,
          payload=setup_after)
    check("初始化后仍禁止缓存",
          "no-store" in setup_after_headers.get("cache-control", "").lower(),
          cacheControlNoStore=(
              "no-store" in setup_after_headers.get("cache-control", "").lower()))

    closed_requests = [
        (
            "初始化后 JSON 损坏",
            b'{"token":"fixture-token-not-issued","username":"broken-body"',
        ),
        (
            "初始化后字段类型错误",
            json.dumps({
                "token": "fixture-token-not-issued",
                "username": 123,
                "password": "fixture-password-not-issued",
            }).encode("utf-8"),
        ),
        ("初始化后空请求体", b""),
    ]
    for name, raw_body in closed_requests:
        status, payload, _ = call_full("POST", "/api/setup/initialize", raw_body=raw_body)
        check(f"{name} → 404", status == 404,
              status=status, payload=payload)

    status, replay = call("POST", "/api/setup/initialize", body={
        "token": BOOTSTRAP_TOKEN,
        "username": username + "-replay",
        pw_field: pw_value,
    })
    check("已消费 token 重放 → 404", status == 404, status=status, payload=replay)

    status, login = call("POST", "/api/v1/auth/login", body={
        "username": username,
        pw_field: pw_value,
    })
    check("用初始化的管理员登录 → 200", status == 200, status=status, payload=login)

    login_body = data_of(login)
    login_token = None
    if isinstance(login_body, dict):
        login_token = login_body.get("accessToken") or login_body.get("access_token")
    check("登录返回 accessToken", bool(login_token), error="missing-access-token")

    status, bad_login = call("POST", "/api/v1/auth/login", body={
        "username": username,
        pw_field: "wrong-" + pw_value,
    })
    check("错误密码登录 → 401", status == 401, status=status, payload=bad_login)

    if not login_token:
        print("\n❌ 拿不到 token，后续业务断言无法进行")
        return 1
    token = login_token

    # ── E. 任务全链路 CRUD ──────────────────────────────────────────
    print("\n[E] 任务 CRUD 全链路")
    status, created = call("POST", "/api/v1/calendar/tasks", token=token, body={
        "title": "CI 验收任务",
        "priority": 3,
    })
    check("创建任务 → 201", status == 201, status=status, payload=created)

    task = data_of(created)
    task_id = None
    if isinstance(task, dict):
        task_id = task.get("id") or task.get("taskId")
    check("创建返回任务 id", bool(task_id), payload=task)

    if task_id:
        status, one = call("GET", f"/api/v1/calendar/tasks/{task_id}", token=token)
        got = data_of(one)
        check("按 id 查回任务 → 200", status == 200, status=status, payload=one)
        check("查回的任务标题一致",
              isinstance(got, dict) and got.get("title") == "CI 验收任务",
              payload=got)

        status, listed = call("GET", "/api/v1/calendar/tasks", token=token)
        page = data_of(listed)
        items = page.get("items") if isinstance(page, dict) else page
        found = False
        if isinstance(items, list):
            found = any(isinstance(it, dict) and str(it.get("id")) == str(task_id)
                        for it in items)
        check("任务列表能查到新建的任务", status == 200 and found,
              status=status,
              count=len(items) if isinstance(items, list) else None)

        status, updated = call("PUT", f"/api/v1/calendar/tasks/{task_id}", token=token, body={
            "title": "CI 验收任务（已更新）",
            "priority": 1,
        })
        check("更新任务 → 200", status == 200, status=status, payload=updated)

        status, after = call("GET", f"/api/v1/calendar/tasks/{task_id}", token=token)
        got2 = data_of(after)
        check("更新后读回是新标题",
              isinstance(got2, dict) and got2.get("title") == "CI 验收任务（已更新）",
              payload=got2)

        status, deleted = call("DELETE", f"/api/v1/calendar/tasks/{task_id}", token=token)
        check("删除任务 → 2xx", 200 <= status < 300, status=status, payload=deleted)

    # ── F. 闪念（快速记录）──────────────────────────────────────────
    print("\n[F] 闪念快速记录")
    status, note = call("POST", "/api/v1/quick-notes", token=token, body={
        "contentMarkdown": "CI 验收闪念",
    })
    check("创建闪念 → 201", status == 201, status=status, payload=note)

    note_body = data_of(note)
    note_id = note_body.get("id") if isinstance(note_body, dict) else None
    check("创建返回闪念 id", bool(note_id), payload=note_body)

    status, note_list = call("GET", "/api/v1/quick-notes", token=token)
    check("闪念列表 → 200", status == 200, status=status, payload=note_list)

    # ── G. 契约可导出（客户端依赖它生成类型）─────────────────────────
    print("\n[G] 契约端点")
    status, spec = call("GET", "/swagger/v1/swagger.json")
    paths = spec.get("paths", {}) if isinstance(spec, dict) else {}
    check("swagger 契约可导出 → 200", status == 200, status=status)
    check("契约路径数 ≥ 300（防止退化成空壳）", len(paths) >= 300,
          count=len(paths))

    # ── H. ops 端点（配了 key 才测）──────────────────────────────────
    print("\n[H] 运维端点")
    if not OPS_KEY:
        print("  ⏭  未设置 PIM_OPS_KEY，跳过")
    else:
        status, ops_ok = call("GET", "/api/v1/ops/health", ops=True)
        check("正确 ops key → 200", status == 200, status=status, payload=ops_ok)

        url = BASE + "/api/v1/ops/health"
        req = urllib.request.Request(url, headers={"X-PIM-Ops-Key": "wrong-ops-key"})
        try:
            with urllib.request.urlopen(req, timeout=15) as resp:
                wrong_status = resp.status
        except urllib.error.HTTPError as exc:
            wrong_status = exc.code
        except Exception as exc:
            wrong_status = 0
        check("错误 ops key → 401/403", wrong_status in (401, 403),
              status=wrong_status)

        # Q01 / e377：启动 token 只写私有启动日志；OpsLogs 可读文件、tail/query
        # 回包与 stdout 都不得携带原值。证据只记状态/计数/布尔标记，不写原始响应。
        status, files = call("GET", "/api/v1/ops/logs/files", ops=True)
        file_list_status = status
        file_entries = data_of(files)
        file_names = [
            item.get("name") for item in file_entries
            if isinstance(item, dict) and isinstance(item.get("name"), str)
        ] if isinstance(file_entries, list) else []
        check("日志文件列表 → 200 且含服务日志",
              status == 200 and bool(file_names), status=status, payload=files)

        log_dir = os.environ.get("PIM_LOG_DIR", "").strip()
        api_readable_files = []
        leaks = 0
        if log_dir:
            api_readable_files = sorted(pathlib.Path(log_dir).glob("*.jsonl"))
            if BOOTSTRAP_TOKEN:
                for item in api_readable_files:
                    try:
                        if BOOTSTRAP_TOKEN.encode("utf-8") in item.read_bytes():
                            leaks += 1
                    except OSError:
                        pass
                check("API 可读日志文件不含本轮 token",
                      leaks == 0,
                      files=len(api_readable_files), tokenLeaks=leaks)
            else:
                check("本轮 token 可用于逐值检查", False,
                      error="env-missing")
        else:
            check("PIM_LOG_DIR 可用于日志隔离验收", False, error="env-missing")

        # 真实文件系统别名对照：在 OpsLogs 可读目录里放一个指向私有启动日志的
        # 符号链接。若只按路径字符串判断，list/tail/query 会读到私有文件；
        # 服务必须按真实路径排除。只记录状态，不读取/输出文件内容。
        private_bootstrap_name = (
            pathlib.Path(BOOTSTRAP_LOG_PATH).name
            if BOOTSTRAP_LOG_PATH else "pim-api-bootstrap.jsonl")
        alias_name = "pim-api-private-alias.jsonl"
        alias_path = pathlib.Path(log_dir) / alias_name if log_dir else None
        alias_listed = True
        alias_tail_status = None
        alias_query_status = None
        try:
            private_path = (
                pathlib.Path(BOOTSTRAP_LOG_PATH)
                if BOOTSTRAP_LOG_PATH else None)
            if log_dir and private_path is not None and private_path.exists():
                if alias_path is not None:
                    alias_path.unlink(missing_ok=True)
                    alias_path.symlink_to(private_path)
                status, alias_files = call(
                    "GET", "/api/v1/ops/logs/files", ops=True)
                alias_entries = data_of(alias_files)
                alias_names = [
                    item.get("name") for item in alias_entries
                    if isinstance(item, dict)
                    and isinstance(item.get("name"), str)
                ] if isinstance(alias_entries, list) else []
                alias_listed = (
                    status != 200
                    or alias_name in alias_names
                    or private_bootstrap_name in alias_names)
                check("OpsLogs 文件列表按真实路径排除私有启动日志",
                      status == 200
                      and alias_name not in alias_names
                      and private_bootstrap_name not in alias_names,
                      status=status, count=len(alias_names))

                alias_tail_query = urllib.parse.urlencode({
                    "file": alias_name,
                    "lines": 10,
                })
                alias_tail_status, _ = call(
                    "GET", "/api/v1/ops/logs/tail?" + alias_tail_query,
                    ops=True)
                check("OpsLogs tail 无法读取私有启动日志别名 → 404",
                      alias_tail_status == 404,
                      status=alias_tail_status)

                alias_query = urllib.parse.urlencode({
                    "file": alias_name,
                    "limit": 10,
                })
                alias_query_status, _ = call(
                    "GET", "/api/v1/ops/logs/query?" + alias_query,
                    ops=True)
                check("OpsLogs query 无法读取私有启动日志别名 → 404",
                      alias_query_status == 404,
                      status=alias_query_status)
            else:
                check("私有启动日志别名隔离可验收", False,
                      error="env-missing")
        finally:
            if alias_path is not None:
                try:
                    alias_path.unlink(missing_ok=True)
                except OSError:
                    pass

        # 硬链接与符号链接不同：路径字符串和真实路径都指向 OpsLogs 目录内的
        # 新文件名，只有打开后的设备/文件 ID 能证明它与私有启动日志是同一对象。
        # 只记录状态，不读取/输出硬链接内容。
        hardlink_name = "pim-api-private-hardlink.jsonl"
        hardlink_path = pathlib.Path(log_dir) / hardlink_name if log_dir else None
        hardlink_created = False
        hardlink_listed = True
        hardlink_tail_status = None
        hardlink_query_status = None
        try:
            private_path = (
                pathlib.Path(BOOTSTRAP_LOG_PATH)
                if BOOTSTRAP_LOG_PATH else None)
            if log_dir and private_path is not None and private_path.exists():
                if hardlink_path is not None:
                    hardlink_path.unlink(missing_ok=True)
                    os.link(private_path, hardlink_path)
                    hardlink_created = True
                status, hardlink_files = call(
                    "GET", "/api/v1/ops/logs/files", ops=True)
                hardlink_entries = data_of(hardlink_files)
                hardlink_names = [
                    item.get("name") for item in hardlink_entries
                    if isinstance(item, dict)
                    and isinstance(item.get("name"), str)
                ] if isinstance(hardlink_entries, list) else []
                hardlink_listed = (
                    status != 200
                    or hardlink_name in hardlink_names
                    or private_bootstrap_name in hardlink_names)
                check("OpsLogs 文件列表按句柄身份排除私有启动日志硬链接",
                      status == 200
                      and hardlink_name not in hardlink_names
                      and private_bootstrap_name not in hardlink_names,
                      status=status, count=len(hardlink_names))

                hardlink_tail_query = urllib.parse.urlencode({
                    "file": hardlink_name,
                    "lines": 10,
                })
                hardlink_tail_status, _ = call(
                    "GET", "/api/v1/ops/logs/tail?" + hardlink_tail_query,
                    ops=True)
                check("OpsLogs tail 无法读取私有启动日志硬链接 → 404",
                      hardlink_tail_status == 404,
                      status=hardlink_tail_status)

                hardlink_query = urllib.parse.urlencode({
                    "file": hardlink_name,
                    "limit": 10,
                })
                hardlink_query_status, _ = call(
                    "GET", "/api/v1/ops/logs/query?" + hardlink_query,
                    ops=True)
                check("OpsLogs query 无法读取私有启动日志硬链接 → 404",
                      hardlink_query_status == 404,
                      status=hardlink_query_status)
            else:
                check("私有启动日志硬链接隔离可验收", False,
                      error="env-missing")
        except OSError:
            check("私有启动日志硬链接隔离可验收", False,
                  error="hardlink-setup")
        finally:
            if hardlink_path is not None:
                try:
                    hardlink_path.unlink(missing_ok=True)
                except OSError:
                    pass

        normal_tail_payload = None
        normal_tail_text = ""
        startup_lines = []
        startup_tail_payload = None
        startup_tail_text = ""
        startup_tail_status = None
        normal_tail_status = None
        normal_tail_readable = False
        startup_query_lines = None
        if file_names:
            # 真实启动令牌不应进入 OpsLogs 可读日志；该关键字检索应为空。
            startup_tail_query = urllib.parse.urlencode({
                "file": file_names[0],
                "lines": 10,
                "keyword": "PIM_BOOTSTRAP_TOKEN",
            })
            startup_tail_status, startup_tail_payload = call(
                "GET", "/api/v1/ops/logs/tail?" + startup_tail_query, ops=True)
            startup_tail_text = text_of(startup_tail_payload)
            tail_data = data_of(startup_tail_payload)
            startup_lines = tail_data.get("lines") if isinstance(tail_data, dict) else []
            check("API 可读 tail 无启动令牌事件",
                  startup_tail_status == 200
                  and "PIM_BOOTSTRAP_TOKEN" not in startup_tail_text,
                  status=startup_tail_status, lines=len(startup_lines or []))

            normal_tail_query = urllib.parse.urlencode({
                "file": file_names[0],
                "lines": 50,
            })
            normal_tail_status, normal_tail_payload = call(
                "GET", "/api/v1/ops/logs/tail?" + normal_tail_query, ops=True)
            normal_tail_text = text_of(normal_tail_payload)
            normal_tail_readable = (
                normal_tail_status == 200
                and ("responded" in normal_tail_text
                     or "日志级别生效" in normal_tail_text))
            check("tail 正常运维日志仍可读",
                  normal_tail_readable,
                  status=normal_tail_status, payload=normal_tail_payload)
            check("tail 正常日志不含令牌",
                  BOOTSTRAP_TOKEN not in normal_tail_text,
                  error="token-leak")

        startup_query = urllib.parse.urlencode({
            "limit": 500,
            "keyword": "PIM_BOOTSTRAP_TOKEN",
        })
        startup_status, startup_query_payload = call(
            "GET", "/api/v1/ops/logs/query?" + startup_query, ops=True)
        startup_query_text = text_of(startup_query_payload)
        startup_query_data = data_of(startup_query_payload)
        startup_query_lines = (
            startup_query_data.get("lines")
            if isinstance(startup_query_data, dict) else None)
        check("API 可读 query 无启动令牌事件",
              startup_status == 200 and not startup_query_lines,
              status=startup_status, lines=len(startup_query_lines or []))
        check("API 可读 query 不含本轮 token",
              BOOTSTRAP_TOKEN not in startup_query_text,
              error="token-leak")

        normal_query = urllib.parse.urlencode({
            "file": file_names[0] if file_names else "",
            "limit": 20,
            "keyword": "responded",
        })
        status, normal_payload = call(
            "GET", "/api/v1/ops/logs/query?" + normal_query, ops=True)
        normal_query_status = status
        normal_text = text_of(normal_payload)
        normal_query_readable = (
            status == 200 and "responded" in normal_text)
        check("query 正常运维日志仍可读",
              normal_query_readable,
              status=status, payload=normal_payload)
        check("query 正常日志不含令牌", BOOTSTRAP_TOKEN not in normal_text,
              error="token-leak")

        synthetic = None
        if log_dir:
            # 用合成一次性凭据 + 正常记录覆盖 tail、无游标 query、连续页、
            # 无效游标和正常日志可读；合成值只用于断言，不写入证据。
            synthetic_token = "synthetic-" + ("A" * 32)
            synthetic_name = f"pim-api-synthetic-{suffix}.jsonl"
            synthetic_path = pathlib.Path(log_dir) / synthetic_name
            synthetic_records = [
                {
                    "@t": f"2026-12-02T00:00:0{i}Z",
                    "@l": "Information",
                    "@m": f"synthetic-normal-{i}",
                }
                for i in range(5)
            ]
            synthetic_records.insert(2, {
                "@t": "2026-12-02T00:00:02Z",
                "@l": "Warning",
                "@mt": "PIM_BOOTSTRAP_TOKEN={BootstrapToken}",
                "BootstrapToken": synthetic_token,
                "Service": "pim-api",
            })

            try:
                with synthetic_path.open("w", encoding="utf-8") as fh:
                    for record in synthetic_records:
                        fh.write(json.dumps(record, ensure_ascii=False) + "\n")

                tail_query = urllib.parse.urlencode({
                    "file": synthetic_name,
                    "lines": 10,
                })
                status, payload = call(
                    "GET", "/api/v1/ops/logs/tail?" + tail_query, ops=True)
                text = text_of(payload)
                check("合成 tail 可读完整记录 → 200", status == 200,
                      status=status)
                check("合成 tail 启动事件已脱敏",
                      "[REDACTED_BOOTSTRAP_TOKEN]" in text,
                      error="redaction-marker-missing")
                check("合成 tail 不含合成凭据原值",
                      synthetic_token not in text,
                      error="token-leak")
                check("合成 tail 正常记录可读",
                      "synthetic-normal-0" in text,
                      error="normal-record-missing")

                query_params = urllib.parse.urlencode({
                    "file": synthetic_name,
                    "limit": 10,
                })
                status, payload = call(
                    "GET", "/api/v1/ops/logs/query?" + query_params, ops=True)
                text = text_of(payload)
                check("合成 query 无游标可读 → 200", status == 200,
                      status=status)
                check("合成 query 启动事件已脱敏",
                      "[REDACTED_BOOTSTRAP_TOKEN]" in text,
                      error="redaction-marker-missing")
                check("合成 query 不含合成凭据原值",
                      synthetic_token not in text,
                      error="token-leak")
                check("合成 query 不含本轮 token",
                      BOOTSTRAP_TOKEN not in text,
                      error="token-leak")
                check("合成 query 正常记录可读",
                      "synthetic-normal-0" in text,
                      error="normal-record-missing")

                by_value = urllib.parse.urlencode({
                    "file": synthetic_name,
                    "limit": 10,
                    "keyword": synthetic_token,
                })
                status, payload = call(
                    "GET", "/api/v1/ops/logs/query?" + by_value, ops=True)
                by_value_data = data_of(payload)
                check("按合成原值检索不命中",
                      status == 200
                      and isinstance(by_value_data, dict)
                      and not by_value_data.get("lines"),
                      status=status)

                collected = []
                pages = 0
                cursor = None
                first_cursor = None
                boundary_ok = True
                while pages < 10:
                    page_params = {
                        "file": synthetic_name,
                        "limit": 2,
                    }
                    if cursor:
                        page_params["cursor"] = cursor
                    status, payload = call(
                        "GET",
                        "/api/v1/ops/logs/query?"
                        + urllib.parse.urlencode(page_params),
                        ops=True)
                    page_data = data_of(payload)
                    page_lines = (
                        page_data.get("lines")
                        if isinstance(page_data, dict) else None)
                    if status not in (200, 206) or not isinstance(page_lines, list):
                        break
                    collected.extend(page_lines)
                    pages += 1
                    next_cursor = page_data.get("nextCursor")
                    if next_cursor:
                        if first_cursor is None:
                            first_cursor = next_cursor
                        boundary_ok = (
                            boundary_ok
                            and cursor_is_boundary(
                                synthetic_path, synthetic_name, next_cursor))
                    if not next_cursor:
                        break
                    cursor = next_cursor

                page_text = "\n".join(collected)
                check("服务签发连续页覆盖全部合成记录",
                      len(collected) == len(synthetic_records) and pages >= 2,
                      pages=pages, records=len(collected))
                check("服务签发游标均指向完整记录边界",
                      boundary_ok, pages=pages)
                check("连续页含启动事件脱敏标记",
                      "[REDACTED_BOOTSTRAP_TOKEN]" in page_text,
                      error="redaction-marker-missing")
                check("连续页不含合成凭据原值",
                      synthetic_token not in page_text,
                      error="token-leak")
                check("连续页不含本轮 token",
                      BOOTSTRAP_TOKEN not in page_text,
                      error="token-leak")
                check("连续页正常记录可读",
                      "synthetic-normal-3" in page_text,
                      error="normal-record-missing")

                invalid_cursors = [
                    ("非 base64", "not-base64"),
                    ("旧格式无对象身份", base64.b64encode(
                        f"{synthetic_name}:0".encode()).decode()),
                    ("记录中间偏移", base64.b64encode(
                        f"{synthetic_name}:1".encode()).decode()),
                    ("越过 EOF", base64.b64encode(
                        f"{synthetic_name}:999999".encode()).decode()),
                    ("文件不匹配", base64.b64encode(
                        b"other.jsonl:0").decode()),
                ]
                invalid_ok = 0
                for label, bad_cursor in invalid_cursors:
                    bad_params = urllib.parse.urlencode({
                        "file": synthetic_name,
                        "limit": 2,
                        "cursor": bad_cursor,
                    })
                    status, payload = call(
                        "GET", "/api/v1/ops/logs/query?" + bad_params, ops=True)
                    code = payload.get("code") if isinstance(payload, dict) else None
                    if status == 400 and code == 40002:
                        invalid_ok += 1
                    else:
                        check(f"无效游标拒绝：{label}", False,
                              status=status)
                check("无效游标全部拒绝",
                      invalid_ok == len(invalid_cursors),
                      rejected=invalid_ok, total=len(invalid_cursors))

                # 篡改游标里的对象身份（设备号）必须拒绝；否则同名换代
                # 可以通过重签偏移绕过身份绑定。
                forged_ok = False
                try:
                    forged_parts = base64.b64decode(
                        first_cursor or "", validate=True).decode(
                            "utf-8").split(":")
                    if len(forged_parts) == 6 and forged_parts[0] == "v2":
                        forged_parts[3] = str(int(forged_parts[3]) + 1)
                        forged_cursor = base64.b64encode(
                            ":".join(forged_parts).encode()).decode()
                        forged_params = urllib.parse.urlencode({
                            "file": synthetic_name,
                            "limit": 2,
                            "cursor": forged_cursor,
                        })
                        forged_status, forged_payload = call(
                            "GET",
                            "/api/v1/ops/logs/query?" + forged_params,
                            ops=True)
                        forged_code = (
                            forged_payload.get("code")
                            if isinstance(forged_payload, dict) else None)
                        forged_ok = (
                            forged_status == 400 and forged_code == 40002)
                except Exception:
                    forged_ok = False
                check("篡改对象身份的游标被拒绝",
                      forged_ok,
                      error="forged-cursor-accepted")

                # 跨文件分页：三份 .jsonl 中中间一份不可读（悬空链接），
                # 首页只能包含前后两份健康文件；服务签发的下一页游标必须
                # 指向已通过同一打开/身份判定的健康文件，不能是中间坏文件。
                cross_marker = f"crossfile-{suffix}"
                cross_first_name = f"pim-api-cross-a-{suffix}.jsonl"
                cross_middle_name = f"pim-api-cross-b-{suffix}.jsonl"
                cross_last_name = f"pim-api-cross-c-{suffix}.jsonl"
                cross_first_path = pathlib.Path(log_dir) / cross_first_name
                cross_middle_path = pathlib.Path(log_dir) / cross_middle_name
                cross_last_path = pathlib.Path(log_dir) / cross_last_name
                cross_first_records = [
                    {"@t": "2026-12-02T01:00:00Z", "@l": "Information",
                     "@m": f"{cross_marker}-first-0"},
                    {"@t": "2026-12-02T01:00:01Z", "@l": "Information",
                     "@m": f"{cross_marker}-first-1"},
                ]
                cross_last_records = [
                    {"@t": "2026-12-02T01:01:00Z", "@l": "Information",
                     "@m": f"{cross_marker}-last-0"},
                    {"@t": "2026-12-02T01:01:01Z", "@l": "Information",
                     "@m": f"{cross_marker}-last-1"},
                ]

                def write_records(path: pathlib.Path, records) -> None:
                    with path.open("w", encoding="utf-8") as fh:
                        for record in records:
                            fh.write(json.dumps(record, ensure_ascii=False) + "\n")

                try:
                    write_records(cross_first_path, cross_first_records)
                    write_records(cross_last_path, cross_last_records)
                    cross_middle_path.symlink_to(
                        pathlib.Path(log_dir) / "missing-cross-target.jsonl")

                    cross_params = urllib.parse.urlencode({
                        "limit": 3,
                        "keyword": cross_marker,
                    })
                    cross_page1_status, cross_page1 = call(
                        "GET", "/api/v1/ops/logs/query?" + cross_params,
                        ops=True)
                    cross_page1_data = data_of(cross_page1)
                    cross_page1_lines = (
                        cross_page1_data.get("lines")
                        if isinstance(cross_page1_data, dict) else None)
                    cross_page1_text = "\n".join(cross_page1_lines or [])
                    cross_cursor = (
                        cross_page1_data.get("nextCursor")
                        if isinstance(cross_page1_data, dict) else None)
                    cross_cursor_name = ""
                    cross_cursor_offset = -1
                    try:
                        cross_decoded = base64.b64decode(
                            cross_cursor or "", validate=True).decode("utf-8")
                        cross_parts = cross_decoded.split(":")
                        if len(cross_parts) == 6 and cross_parts[0] == "v2":
                            cross_cursor_name = cross_parts[1]
                            cross_cursor_offset = int(cross_parts[2])
                    except Exception:
                        pass

                    check("跨文件首屏跳过不可读中间文件",
                          cross_page1_status == 200
                          and len(cross_page1_lines or []) == 3
                          and f"{cross_marker}-first-0" in cross_page1_text
                          and f"{cross_marker}-last-0" in cross_page1_text,
                          status=cross_page1_status,
                          count=len(cross_page1_lines or []))
                    check("跨文件首屏游标指向健康尾文件",
                          cross_cursor_name == cross_last_name
                          and cross_cursor_offset >= 0,
                          hasNextCursor=bool(cross_cursor))

                    cross_params2 = urllib.parse.urlencode({
                        "limit": 3,
                        "keyword": cross_marker,
                        "cursor": cross_cursor or "",
                    })
                    cross_page2_status, cross_page2 = call(
                        "GET", "/api/v1/ops/logs/query?" + cross_params2,
                        ops=True)
                    cross_page2_data = data_of(cross_page2)
                    cross_page2_lines = (
                        cross_page2_data.get("lines")
                        if isinstance(cross_page2_data, dict) else None)
                    cross_page2_text = "\n".join(cross_page2_lines or [])
                    cross_page2_code = (
                        cross_page2.get("code")
                        if isinstance(cross_page2, dict) else None)
                    check("跨文件第二页可续读且无 40002",
                          cross_page2_status == 200
                          and cross_page2_code != 40002
                          and f"{cross_marker}-last-1" in cross_page2_text,
                          status=cross_page2_status, code=cross_page2_code)

                    cross_collected = (cross_page1_lines or []) + (
                        cross_page2_lines or [])
                    check("跨文件连续页无重复无漏行",
                          len(cross_collected) == 4
                          and len(set(cross_collected)) == 4
                          and f"{cross_marker}-last-1" in "\n".join(cross_collected),
                          records=len(cross_collected))

                    cross_files_status, cross_files = call(
                        "GET", "/api/v1/ops/logs/files", ops=True)
                    cross_file_names = [
                        entry.get("name")
                        for entry in (data_of(cross_files) or [])
                        if isinstance(entry, dict)
                    ] if isinstance(data_of(cross_files), list) else []
                    check("跨文件坏中间文件被文件列表排除",
                          cross_files_status == 200
                          and cross_first_name in cross_file_names
                          and cross_last_name in cross_file_names
                          and cross_middle_name not in cross_file_names,
                          status=cross_files_status,
                          count=len(cross_file_names))

                    cross_file = {
                        "firstPageRecords": len(cross_page1_lines or []),
                        "cursorTargetsHealthyFile": (
                            cross_cursor_name == cross_last_name
                            and cross_cursor_offset >= 0),
                        "secondPageStatus": cross_page2_status,
                        "secondPageRecords": len(cross_page2_lines or []),
                        "totalRecords": len(cross_collected),
                        "uniqueRecords": len(set(cross_collected)),
                        "middleFileExcluded": (
                            cross_middle_name not in cross_file_names),
                    }
                finally:
                    for cross_path in (
                            cross_first_path, cross_middle_path, cross_last_path):
                        try:
                            cross_path.unlink(missing_ok=True)
                        except OSError:
                            pass

                synthetic = {
                    "records": len(synthetic_records),
                    "pages": pages,
                    "boundaryCursorsValid": boundary_ok,
                    "redactionMarkerPresent": (
                        "[REDACTED_BOOTSTRAP_TOKEN]" in page_text),
                    "invalidCursorsRejected": invalid_ok,
                    "crossFile": cross_file,
                }
            finally:
                synthetic_path.unlink(missing_ok=True)

        if OPS_EVIDENCE_PATH:
            evidence = {
                "fileList": {"status": file_list_status, "count": len(file_names)},
                "apiReadableFiles": len(api_readable_files),
                "apiReadableTokenLeaks": leaks,
                "privateBootstrapAlias": {
                    "name": alias_name,
                    "listed": alias_listed,
                    "tailStatus": alias_tail_status,
                    "queryStatus": alias_query_status,
                },
                "privateBootstrapHardlink": {
                    "name": hardlink_name,
                    "created": hardlink_created,
                    "listed": hardlink_listed,
                    "tailStatus": hardlink_tail_status,
                    "queryStatus": hardlink_query_status,
                },
                "startupTail": {
                    "status": startup_tail_status,
                    "lines": len(startup_lines or []),
                    "containsStartupEvent": bool(startup_lines),
                    "containsToken": (
                        bool(BOOTSTRAP_TOKEN)
                        and BOOTSTRAP_TOKEN in startup_tail_text),
                },
                "startupQuery": {
                    "status": startup_status,
                    "lines": len(startup_query_lines or []),
                    "containsToken": (
                        bool(BOOTSTRAP_TOKEN)
                        and BOOTSTRAP_TOKEN in startup_query_text),
                },
                "normalTail": {
                    "status": normal_tail_status,
                    "readable": normal_tail_readable,
                    "containsToken": (
                        bool(BOOTSTRAP_TOKEN)
                        and BOOTSTRAP_TOKEN in normal_tail_text),
                },
                "normalQuery": {
                    "status": normal_query_status,
                    "readable": normal_query_readable,
                    "containsToken": (
                        bool(BOOTSTRAP_TOKEN)
                        and BOOTSTRAP_TOKEN in normal_text),
                },
                "synthetic": synthetic,
            }
            with open(OPS_EVIDENCE_PATH, "w", encoding="utf-8") as fh:
                json.dump(evidence, fh, ensure_ascii=False, indent=2)

    # ── 汇总 ────────────────────────────────────────────────────────
    print("\n" + "=" * 68)
    total = PASSED + FAILED
    print(f"结果：{PASSED}/{total} 通过，{FAILED} 失败")
    if FAILURES:
        print("\n失败明细：")
        for item in FAILURES:
            print(f"  · {item}")
    print("=" * 68)
    return 0 if FAILED == 0 else 1


if __name__ == "__main__":
    try:
        if sys.argv[1:] == ["--self-test"]:
            sys.exit(safe_output_self_test())
        sys.exit(main())
    except Exception:
        print("::error::acceptance-aborted code=unexpected")
        sys.exit(2)
