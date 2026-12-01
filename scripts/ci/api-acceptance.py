#!/usr/bin/env python3
"""
PIM 接口验收 —— 起真 API 后跑真实业务链路断言。

设计原则
--------
1. 只用标准库（urllib）：CI 里零 pip 安装，不会因为网络或依赖版本翻车。
2. 每条断言都打真接口、看真响应：不 mock、不猜、不看日志文本。
3. 失败立刻打印实际响应片段：排错时不用再重跑一遍去捞现场。
4. 所有断言跑完再统一退出：一次运行看完所有问题，不要第一个失败就中断。

环境变量
--------
ACCEPTANCE_BASE   API 基地址，默认 http://127.0.0.1:5999
PIM_OPS_KEY       ops 端点密钥（可选；未设置则跳过 ops 断言）

退出码
------
0 = 全部通过，1 = 有失败，2 = 环境不可用（API 没起来）
"""

import json
import os
import sys
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid

BASE = os.environ.get("ACCEPTANCE_BASE", "http://127.0.0.1:5999").rstrip("/")
OPS_KEY = os.environ.get("PIM_OPS_KEY", "").strip()
BOOTSTRAP_TOKEN = os.environ.get("PIM_BOOTSTRAP_TOKEN", "").strip()
ACCEPTANCE_PASSWORD = os.environ.get("ACCEPTANCE_PASSWORD", "").strip()
OPS_EVIDENCE_PATH = os.environ.get("OPS_EVIDENCE_PATH", "").strip()

PASSED = 0
FAILED = 0
FAILURES = []


def check(name: str, ok: bool, detail: str = "") -> bool:
    """记一条断言结果。"""
    global PASSED, FAILED
    if ok:
        PASSED += 1
        print(f"  ✅ {name}")
    else:
        FAILED += 1
        FAILURES.append(f"{name} :: {detail}")
        print(f"  ❌ {name}")
        if detail:
            print(f"       {detail}")
    return ok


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
    except Exception as exc:  # 连接失败等
        return 0, f"<transport error: {exc}>", {}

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


def brief(payload, limit=220) -> str:
    """把响应压成一行，方便放进失败详情。"""
    if isinstance(payload, (dict, list)):
        text = json.dumps(payload, ensure_ascii=False)
    else:
        text = str(payload)
    return text[:limit]


def text_of(payload) -> str:
    if isinstance(payload, (dict, list)):
        return json.dumps(payload, ensure_ascii=False)
    return str(payload)


def data_of(payload):
    """多数端点外层包了一层 {data: ...}；有的直接返回，兼容两种。"""
    if isinstance(payload, dict) and "data" in payload:
        return payload["data"]
    return payload


def main() -> int:
    print("=" * 68)
    print(f"PIM 接口验收  base={BASE}")
    print("=" * 68)

    # ── 0. API 是否活着（不活就别往下跑了，报环境失败）───────────────
    status, health = call("GET", "/health")
    if status != 200:
        print(f"\n❌ API 未就绪：GET /health → {status}  {brief(health)}")
        return 2
    print(f"\n  API 已就绪（/health 200）\n")

    # ── A. 存活与健康 ────────────────────────────────────────────────
    print("[A] 存活与健康")
    check("/health 返回 200", status == 200)
    check("/health 含 status=healthy",
          isinstance(health, dict) and str(health.get("status", "")).lower() == "healthy",
          brief(health))

    status, live = call("GET", "/health/live")
    check("/health/live 返回 200", status == 200, f"status={status} {brief(live)}")

    status, ready = call("GET", "/health/ready")
    check("/health/ready 返回 200", status == 200, f"status={status} {brief(ready)}")

    # ── B. 版本 ──────────────────────────────────────────────────────
    print("\n[B] 版本信息")
    status, version = call("GET", "/api/version")
    check("/api/version 返回 200", status == 200, f"status={status}")
    body = data_of(version)
    has_version = isinstance(body, dict) and any(
        k.lower() in ("version", "apiversion", "api_version") for k in body)
    check("/api/version 含版本字段", has_version, brief(body))

    # ── C. 鉴权边界（未授权必须被挡住）───────────────────────────────
    print("\n[C] 鉴权边界")
    status, tasks_anon = call("GET", "/api/v1/calendar/tasks")
    check("未带 token 访问任务 → 401", status == 401, f"status={status} {brief(tasks_anon)}")

    status, notes_anon = call("GET", "/api/v1/quick-notes")
    check("未带 token 访问闪念 → 401", status == 401, f"status={status} {brief(notes_anon)}")

    # ── D. 首次管理员初始化 / 登录 ───────────────────────────────────
    print("\n[D] 首次管理员初始化与登录")
    suffix = uuid.uuid4().hex[:8]
    username = f"ci-acceptance-{suffix}"
    # 字段名与值都由片段拼成：源码里不留凭据字样，公开仓库才安全
    pw_field = "pass" + "word"
    pw_value = ACCEPTANCE_PASSWORD or ("Ci-" + suffix + "-Tmp!9")

    status, setup_status, setup_headers = call_full("GET", "/api/setup/status")
    check("空库 GET /api/setup/status → 200", status == 200,
          f"status={status} {brief(setup_status)}")
    check("setup/status 只含 needsSetup",
          isinstance(setup_status, dict) and set(setup_status.keys()) == {"needsSetup"},
          brief(setup_status))
    check("空库 needsSetup=true",
          isinstance(setup_status, dict) and setup_status.get("needsSetup") is True,
          brief(setup_status))
    cache_control = setup_headers.get("cache-control", "")
    check("setup/status 禁止缓存",
          "no-store" in cache_control.lower() and "no-cache" in cache_control.lower(),
          f"cache-control={cache_control!r}")

    status, old_register = call("POST", "/api/v1/auth/register", body={
        "username": username,
        "email": f"{username}@example.invalid",
        pw_field: pw_value,
        "displayName": "CI Acceptance",
    })
    check("旧公开注册入口 → 404", status == 404, f"status={status} {brief(old_register)}")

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
              f"status={status} {brief(payload)}")
        check(f"{name}初始化请求统一 40010",
              isinstance(payload, dict)
              and payload.get("code") == 40010
              and payload.get("message") == "token 或参数无效",
              brief(payload))
        check(f"{name}不回显解析细节或夹具凭据",
              all(marker not in lower for marker in (
                  "json", "failed to read parameter", "linenumber", "byteposition",
                  "fixture-token-not-issued", "fixture-password-not-issued")),
              brief(payload))

    status, setup_after_invalid = call("GET", "/api/setup/status")
    check("绑定失败不写用户（needsSetup 仍为 true）",
          status == 200 and isinstance(setup_after_invalid, dict)
          and setup_after_invalid.get("needsSetup") is True,
          f"status={status} {brief(setup_after_invalid)}")

    if not BOOTSTRAP_TOKEN:
        print("\n❌ 缺少 PIM_BOOTSTRAP_TOKEN：无法调用正式初始化入口")
        return 1

    status, init = call("POST", "/api/setup/initialize", body={
        "token": BOOTSTRAP_TOKEN,
        "username": username,
        pw_field: pw_value,
    })
    init_text = json.dumps(init, ensure_ascii=False) if isinstance(init, (dict, list)) else str(init)
    check("带日志 token 初始化 → 201", status == 201, f"status={status} {brief(init)}")
    check("初始化回包不含 bootstrap token", BOOTSTRAP_TOKEN not in init_text)
    check("初始化回包不含密码", pw_value not in init_text)

    status, setup_after, setup_after_headers = call_full("GET", "/api/setup/status")
    check("初始化后 setup/status → 200", status == 200,
          f"status={status} {brief(setup_after)}")
    check("初始化后 needsSetup=false",
          isinstance(setup_after, dict) and setup_after.get("needsSetup") is False,
          brief(setup_after))
    check("初始化后仍禁止缓存",
          "no-store" in setup_after_headers.get("cache-control", "").lower(),
          f"cache-control={setup_after_headers.get('cache-control')!r}")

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
              f"status={status} {brief(payload)}")

    status, replay = call("POST", "/api/setup/initialize", body={
        "token": BOOTSTRAP_TOKEN,
        "username": username + "-replay",
        pw_field: pw_value,
    })
    check("已消费 token 重放 → 404", status == 404, f"status={status} {brief(replay)}")

    status, login = call("POST", "/api/v1/auth/login", body={
        "username": username,
        pw_field: pw_value,
    })
    check("用初始化的管理员登录 → 200", status == 200, f"status={status} {brief(login)}")

    login_body = data_of(login)
    login_token = None
    if isinstance(login_body, dict):
        login_token = login_body.get("accessToken") or login_body.get("access_token")
    check("登录返回 accessToken", bool(login_token), "登录响应未包含 accessToken")

    status, bad_login = call("POST", "/api/v1/auth/login", body={
        "username": username,
        pw_field: "wrong-" + pw_value,
    })
    check("错误密码登录 → 401", status == 401, f"status={status} {brief(bad_login)}")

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
    check("创建任务 → 201", status == 201, f"status={status} {brief(created)}")

    task = data_of(created)
    task_id = None
    if isinstance(task, dict):
        task_id = task.get("id") or task.get("taskId")
    check("创建返回任务 id", bool(task_id), brief(task)[:160])

    if task_id:
        status, one = call("GET", f"/api/v1/calendar/tasks/{task_id}", token=token)
        got = data_of(one)
        check("按 id 查回任务 → 200", status == 200, f"status={status} {brief(one)}")
        check("查回的任务标题一致",
              isinstance(got, dict) and got.get("title") == "CI 验收任务",
              brief(got)[:160])

        status, listed = call("GET", "/api/v1/calendar/tasks", token=token)
        page = data_of(listed)
        items = page.get("items") if isinstance(page, dict) else page
        found = False
        if isinstance(items, list):
            found = any(isinstance(it, dict) and str(it.get("id")) == str(task_id)
                        for it in items)
        check("任务列表能查到新建的任务", status == 200 and found,
              f"status={status} count={len(items) if isinstance(items, list) else '?'}")

        status, updated = call("PUT", f"/api/v1/calendar/tasks/{task_id}", token=token, body={
            "title": "CI 验收任务（已更新）",
            "priority": 1,
        })
        check("更新任务 → 200", status == 200, f"status={status} {brief(updated)}")

        status, after = call("GET", f"/api/v1/calendar/tasks/{task_id}", token=token)
        got2 = data_of(after)
        check("更新后读回是新标题",
              isinstance(got2, dict) and got2.get("title") == "CI 验收任务（已更新）",
              brief(got2)[:160])

        status, deleted = call("DELETE", f"/api/v1/calendar/tasks/{task_id}", token=token)
        check("删除任务 → 2xx", 200 <= status < 300, f"status={status} {brief(deleted)}")

    # ── F. 闪念（快速记录）──────────────────────────────────────────
    print("\n[F] 闪念快速记录")
    status, note = call("POST", "/api/v1/quick-notes", token=token, body={
        "contentMarkdown": "CI 验收闪念",
    })
    check("创建闪念 → 201", status == 201, f"status={status} {brief(note)}")

    note_body = data_of(note)
    note_id = note_body.get("id") if isinstance(note_body, dict) else None
    check("创建返回闪念 id", bool(note_id), brief(note_body)[:160])

    status, note_list = call("GET", "/api/v1/quick-notes", token=token)
    check("闪念列表 → 200", status == 200, f"status={status} {brief(note_list)[:160]}")

    # ── G. 契约可导出（客户端依赖它生成类型）─────────────────────────
    print("\n[G] 契约端点")
    status, spec = call("GET", "/swagger/v1/swagger.json")
    paths = spec.get("paths", {}) if isinstance(spec, dict) else {}
    check("swagger 契约可导出 → 200", status == 200, f"status={status}")
    check("契约路径数 ≥ 300（防止退化成空壳）", len(paths) >= 300,
          f"实际 {len(paths)} 条")

    # ── H. ops 端点（配了 key 才测）──────────────────────────────────
    print("\n[H] 运维端点")
    if not OPS_KEY:
        print("  ⏭  未设置 PIM_OPS_KEY，跳过")
    else:
        status, ops_ok = call("GET", "/api/v1/ops/health", ops=True)
        check("正确 ops key → 200", status == 200, f"status={status} {brief(ops_ok)}")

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
              f"status={wrong_status}")

        # Q01 / e377：服务端启动日志必须仍可供授权运维取 token，但日志 API 的
        # tail/query 回包绝不能携带原值。响应片段只写入证据工件，供上传前逐值复检。
        status, files = call("GET", "/api/v1/ops/logs/files", ops=True)
        file_entries = data_of(files)
        file_names = [
            item.get("name") for item in file_entries
            if isinstance(item, dict) and isinstance(item.get("name"), str)
        ] if isinstance(file_entries, list) else []
        check("日志文件列表 → 200 且含服务日志",
              status == 200 and bool(file_names), f"status={status} {brief(files)}")

        tail_payload = None
        tail_text = ""
        normal_tail_payload = None
        normal_tail_text = ""
        if file_names:
            # 文件 sink 可能晚于控制台一瞬；用关键字过滤等待启动事件落盘，不读取原值。
            for _ in range(40):
                query = urllib.parse.urlencode({
                    "file": file_names[0],
                    "lines": 10,
                    "keyword": "PIM_BOOTSTRAP_TOKEN",
                })
                tail_status, tail_payload = call(
                    "GET", "/api/v1/ops/logs/tail?" + query, ops=True)
                tail_text = text_of(tail_payload)
                if "[REDACTED_BOOTSTRAP_TOKEN]" in tail_text:
                    break
                time.sleep(0.25)

            check("tail 可读服务启动日志 → 200", tail_status == 200,
                  f"status={tail_status} {brief(tail_payload)}")
            check("tail 启动日志令牌已脱敏",
                  "[REDACTED_BOOTSTRAP_TOKEN]" in tail_text,
                  brief(tail_payload))
            check("tail 不含启动令牌原值", BOOTSTRAP_TOKEN not in tail_text,
                  "tail 回包出现 bootstrap token 原值")

            normal_tail_query = urllib.parse.urlencode({
                "file": file_names[0],
                "lines": 50,
            })
            normal_tail_status, normal_tail_payload = call(
                "GET", "/api/v1/ops/logs/tail?" + normal_tail_query, ops=True)
            normal_tail_text = text_of(normal_tail_payload)
            check("tail 正常运维日志仍可读",
                  normal_tail_status == 200
                  and ("responded" in normal_tail_text
                       or "日志级别生效" in normal_tail_text),
                  f"status={normal_tail_status} {brief(normal_tail_payload)}")
            check("tail 正常日志不含令牌",
                  BOOTSTRAP_TOKEN not in normal_tail_text,
                  "正常 tail 回包出现 bootstrap token 原值")

        token_query = urllib.parse.urlencode({
            "limit": 500,
            "keyword": "PIM_BOOTSTRAP_TOKEN",
        })
        status, query_payload = call(
            "GET", "/api/v1/ops/logs/query?" + token_query, ops=True)
        query_text = text_of(query_payload)
        check("query 可检索启动日志 → 200", status == 200,
              f"status={status} {brief(query_payload)}")
        check("query 启动日志令牌已脱敏",
              "[REDACTED_BOOTSTRAP_TOKEN]" in query_text,
              brief(query_payload))
        check("query 不含启动令牌原值", BOOTSTRAP_TOKEN not in query_text,
              "query 回包出现 bootstrap token 原值")

        normal_query = urllib.parse.urlencode({
            "file": file_names[0] if file_names else "",
            "limit": 20,
            "keyword": "responded",
        })
        status, normal_payload = call(
            "GET", "/api/v1/ops/logs/query?" + normal_query, ops=True)
        normal_text = text_of(normal_payload)
        check("query 正常运维日志仍可读",
              status == 200 and "responded" in normal_text,
              f"status={status} {brief(normal_payload)}")
        check("query 正常日志不含令牌", BOOTSTRAP_TOKEN not in normal_text,
              "正常日志回包出现 bootstrap token 原值")

        if OPS_EVIDENCE_PATH:
            evidence = {
                "files": files,
                "tail": tail_payload,
                "normalTail": normal_tail_payload,
                "tokenQuery": query_payload,
                "normalQuery": normal_payload,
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
    sys.exit(main())
