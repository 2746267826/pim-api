#!/usr/bin/env python3
"""
Q01 / e377：真实 PostgreSQL + 两个 API 进程的首次管理员验收。

覆盖：
  - 空库两个进程都返回 needsSetup=true；
  - 第二个进程启动后轮换 token，第一个进程日志里的旧 token 立即失效；
  - 同一新 token 在两个进程上并发初始化，只创建一个管理员；
  - 初始化成功后两个进程都关闭入口，token 重放 404；
  - 初始化成功后坏 JSON、字段类型错误、空请求体也在正文解析前 404；
  - 初始化出的管理员可登录，JWT 在共享同库的另一个进程上可用；
  - 旧的 /api/v1/auth/register 不存在。

环境变量：
  FIRST_ADMIN_BASE_A / FIRST_ADMIN_BASE_B  两个进程的基地址
  PIM_BOOTSTRAP_TOKEN_A / _B               分别从两个进程启动日志提取的 token
  FIRST_ADMIN_USERNAME / FIRST_ADMIN_PASSWORD

退出码：0 全部通过，1 有断言失败，2 环境缺失。
"""

import json
import os
import sys
import urllib.error
import urllib.request
from concurrent.futures import ThreadPoolExecutor

from acceptance_output import safe_detail, safe_payload_summary, transport_error

BASE_A = os.environ.get("FIRST_ADMIN_BASE_A", "").rstrip("/")
BASE_B = os.environ.get("FIRST_ADMIN_BASE_B", "").rstrip("/")
TOKEN_A = os.environ.get("PIM_BOOTSTRAP_TOKEN_A", "").strip()
TOKEN_B = os.environ.get("PIM_BOOTSTRAP_TOKEN_B", "").strip()
USERNAME = os.environ.get("FIRST_ADMIN_USERNAME", "ci-first-admin").strip()
PASSWORD = os.environ.get("FIRST_ADMIN_PASSWORD", "").strip()

PASSED = 0
FAILED = 0


def check(name: str, ok: bool, detail: str = "") -> bool:
    global PASSED, FAILED
    if ok:
        PASSED += 1
        print(f"  ✅ {name}")
    else:
        FAILED += 1
        print(f"  ❌ {name}")
        safe = safe_detail(detail)
        if safe:
            print(f"       {safe}")
    return ok


def call_full(base: str, method: str, path: str, body=None, token=None, raw_body=None):
    url = base + path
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
    except Exception as exc:
        # 只保留异常类型，不输出消息/URL/响应片段。
        return 0, transport_error(exc), {}

    text = raw.decode("utf-8", "replace")
    if not text:
        return status, None, response_headers
    try:
        return status, json.loads(text), response_headers
    except json.JSONDecodeError:
        return status, text, response_headers


def call(base: str, method: str, path: str, body=None, token=None):
    status, payload, _ = call_full(base, method, path, body=body, token=token)
    return status, payload


def data_of(payload):
    if isinstance(payload, dict) and "data" in payload:
        return payload["data"]
    return payload


def brief(payload, limit=180) -> str:
    """失败详情只保留白名单状态/计数，不截取响应正文。"""
    summary = safe_payload_summary(payload, limit=8)
    return summary[:limit]


def text_of(payload) -> str:
    """只在内存中做逐值断言，不把结果写进控制台。"""
    if isinstance(payload, (dict, list)):
        return json.dumps(payload, ensure_ascii=False)
    return str(payload)


def main() -> int:
    if not BASE_A or not BASE_B or not TOKEN_A or not TOKEN_B or not PASSWORD:
        print("缺少 FIRST_ADMIN_BASE_A/B、PIM_BOOTSTRAP_TOKEN_A/B 或 FIRST_ADMIN_PASSWORD")
        return 2

    print("=" * 68)
    print("Q01 首次管理员：真实 PostgreSQL + 双进程验收")
    print("=" * 68)

    print("\n[A] 两个进程共享空库")
    for label, base in (("A", BASE_A), ("B", BASE_B)):
        status, body, headers = call_full(base, "GET", "/api/setup/status")
        check(f"进程 {label} setup/status → 200", status == 200,
              f"status={status} {brief(body)}")
        check(f"进程 {label} 只返回 needsSetup",
              isinstance(body, dict) and set(body.keys()) == {"needsSetup"},
              brief(body))
        check(f"进程 {label} needsSetup=true",
              isinstance(body, dict) and body.get("needsSetup") is True,
              brief(body))
        check(f"进程 {label} 禁止缓存",
              "no-store" in headers.get("cache-control", "").lower(),
              f"cache-control={headers.get('cache-control')!r}")

    print("\n[B] 重启轮换：旧 token 失效")
    status, stale = call(BASE_A, "POST", "/api/setup/initialize", body={
        "token": TOKEN_A,
        "username": USERNAME + "-stale",
        "password": PASSWORD,
    })
    stale_body = stale if isinstance(stale, dict) else {}
    check("旧 token → 400", status == 400, f"status={status} {brief(stale)}")
    check("旧 token 失败文案统一",
          stale_body.get("code") == 40010 and stale_body.get("message") == "token 或参数无效",
          brief(stale))

    print("\n[C] 双进程并发初始化：只产生一个管理员")
    def initialize(index: int):
        base = BASE_A if index % 2 == 0 else BASE_B
        return base, call(base, "POST", "/api/setup/initialize", body={
            "token": TOKEN_B,
            "username": USERNAME,
            "password": PASSWORD,
        })

    with ThreadPoolExecutor(max_workers=8) as pool:
        results = list(pool.map(initialize, range(8)))

    created = [
        (base, payload) for base, (status, payload) in results if status == 201
    ]
    check("并发 8 次初始化只有 1 次 201", len(created) == 1,
          f"201={len(created)} statuses={[status for _, (status, _) in results]}")
    for _, (status, payload) in results:
        if status != 201:
            check("落败请求返回 400/404", status in (400, 404),
                  f"status={status} {brief(payload)}")
    if created:
        _, winner = created[0]
        winner_text = json.dumps(winner, ensure_ascii=False)
        check("初始化回包不含 bootstrap token", TOKEN_B not in winner_text)
        check("初始化回包不含密码", PASSWORD not in winner_text)

    print("\n[D] 初始化后入口关闭")
    closed_bodies = [
        (
            "JSON 损坏",
            b'{"token":"fixture-token-not-issued","username":"broken-body"',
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
    for label, base in (("A", BASE_A), ("B", BASE_B)):
        status, body, headers = call_full(base, "GET", "/api/setup/status")
        check(f"进程 {label} needsSetup=false",
              status == 200 and isinstance(body, dict) and body.get("needsSetup") is False,
              f"status={status} {brief(body)}")
        for name, raw_body in closed_bodies:
            status, payload, _ = call_full(
                base, "POST", "/api/setup/initialize", raw_body=raw_body)
            raw_detail = text_of(payload)
            detail = brief(payload)
            check(f"进程 {label} 初始化后{name} → 404", status == 404,
                  f"status={status} {detail}")
            check(f"进程 {label} 初始化后{name}不回显凭据",
                  "fixture-token-not-issued" not in raw_detail
                  and "fixture-password-not-issued" not in raw_detail,
                  detail)
        status, replay = call(base, "POST", "/api/setup/initialize", body={
            "token": TOKEN_B,
            "username": USERNAME + "-replay",
            "password": PASSWORD,
        })
        check(f"进程 {label} token 重放 → 404", status == 404,
              f"status={status} {brief(replay)}")
        status, after_body = call(base, "GET", "/api/setup/status")
        check(f"进程 {label} 关闭尝试后 needsSetup 仍为 false",
              status == 200 and isinstance(after_body, dict)
              and after_body.get("needsSetup") is False,
              f"status={status} {brief(after_body)}")

    print("\n[E] 管理员登录与跨进程会话")
    status, login = call(BASE_A, "POST", "/api/v1/auth/login", body={
        "username": USERNAME,
        "password": PASSWORD,
    })
    login_body = data_of(login)
    access = login_body.get("accessToken") if isinstance(login_body, dict) else None
    check("初始化管理员登录 → 200", status == 200, f"status={status} {brief(login)}")
    check("登录返回 accessToken", bool(access), "登录响应未包含 accessToken")

    if access:
        status, me = call(BASE_B, "GET", "/api/v1/auth/me", token=access)
        me_body = data_of(me)
        check("同一 JWT 在共享同库的另一进程可用",
              status == 200 and isinstance(me_body, dict)
              and me_body.get("username") == USERNAME,
              f"status={status} {brief(me)}")

        status, users = call(BASE_A, "GET", "/api/v1/admin/users", token=access)
        user_list = data_of(users)
        admins = []
        if isinstance(user_list, list):
            admins = [u for u in user_list if u.get("role") == "admin"]
        check("库中只有初始化出的一个管理员",
              status == 200 and len(user_list or []) == 1 and len(admins) == 1,
              f"status={status} users={brief(user_list)}")

    status, register = call(BASE_A, "POST", "/api/v1/auth/register", body={
        "username": USERNAME + "-self",
        "email": USERNAME + "-self@example.invalid",
        "password": PASSWORD,
    })
    check("旧公开注册入口 → 404", status == 404, f"status={status} {brief(register)}")

    print("\n" + "=" * 68)
    print(f"结果：{PASSED} passed, {FAILED} failed")
    return 0 if FAILED == 0 else 1


if __name__ == "__main__":
    try:
        sys.exit(main())
    except Exception as exc:
        print(f"::error::multiprocess-aborted code={type(exc).__name__}")
        sys.exit(2)
