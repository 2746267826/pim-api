#!/usr/bin/env python3
"""
Q01 / e377：初始化关闭优先于限流与正文绑定（真实 PostgreSQL、双进程）。

场景（同一 API 进程 = 同一限流分区）：
  - 空库时持续错误初始化，直到该分区配额耗尽并返回 429；
  - 配额耗尽后仍是空库，合法 token 也必须是 429；
  - 另一个共享同库的进程完成初始化；
  - 原进程即使配额耗尽，坏 JSON / 错类型 / 空体 / 合法重放也必须回到 404；
  - 全库仍只有一个管理员，token 与密码不进入响应。
  - 初始化后首管可建第二账号，普通用户 admin 端点 403、匿名 401，
    无自助注册（register/initialize 均 404），停用后登录被拒。

环境变量：
  FIRST_ADMIN_RATE_BASE_A / _B       两个进程的基地址
  PIM_BOOTSTRAP_TOKEN_A / _B         分别从两个进程启动日志提取的 token
  FIRST_ADMIN_RATE_USERNAME / PASSWORD
  FIRST_ADMIN_RATE_MEMBER_USERNAME      第二账号用户名（默认 <FIRST_ADMIN_RATE_USERNAME>-member）
  FIRST_ADMIN_RATE_PROBE_MAX         探测 429 的最大请求数（默认 20）

退出码：0 全部通过，1 有断言失败，2 环境缺失。
"""

import contextlib
import io
import json
import os
import secrets
import sys
import urllib.error
import urllib.request

from acceptance_output import (
    check as safe_check,
    transport_error,
)

BASE_A = os.environ.get("FIRST_ADMIN_RATE_BASE_A", "").rstrip("/")
BASE_B = os.environ.get("FIRST_ADMIN_RATE_BASE_B", "").rstrip("/")
TOKEN_A = os.environ.get("PIM_BOOTSTRAP_TOKEN_A", "").strip()
TOKEN_B = os.environ.get("PIM_BOOTSTRAP_TOKEN_B", "").strip()
USERNAME = os.environ.get("FIRST_ADMIN_RATE_USERNAME", "ci-rate-admin").strip()
PASSWORD = os.environ.get("FIRST_ADMIN_RATE_PASSWORD", "").strip()
MEMBER_USERNAME = os.environ.get("FIRST_ADMIN_RATE_MEMBER_USERNAME", "").strip() or f"{USERNAME}-member"
MEMBER_EMAIL = f"{MEMBER_USERNAME}@example.invalid"
PROBE_MAX = int(os.environ.get("FIRST_ADMIN_RATE_PROBE_MAX", "20"))

FIXTURE_TOKEN = "fixture-token-not-issued"
FIXTURE_PASSWORD = "fixture-password-not-issued"

PASSED = 0
FAILED = 0


def check(name: str, ok: bool, detail=None, *, status=None, payload=None, **extra) -> bool:
    global PASSED, FAILED
    result = safe_check(name, ok, detail, status=status, payload=payload, **extra)
    if not result:
        FAILED += 1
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
        print("::error::rate-limit self-test: 错型值或正文被回显")
        return 1
    if "needsSetup=<invalid>" not in rendered:
        print("::error::rate-limit self-test: 缺少固定 invalid 标记")
        return 1
    if "needsSetup=false" in rendered or "needsSetup=true" in rendered:
        print("::error::rate-limit self-test: 错型布尔被按文本回显")
        return 1
    print("status=clean selfTest=rate-limit-output")
    return 0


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


def text_of(payload) -> str:
    if isinstance(payload, (dict, list)):
        return json.dumps(payload, ensure_ascii=False)
    return str(payload)


def status_needs_setup(base: str, expected: bool, label: str) -> bool:
    status, body, headers = call_full(base, "GET", "/api/setup/status")
    check(f"{label} setup/status → 200", status == 200,
          status=status, payload=body)
    check(f"{label} 只返回 needsSetup",
          isinstance(body, dict) and set(body.keys()) == {"needsSetup"},
          payload=body)
    check(f"{label} needsSetup={str(expected).lower()}",
          isinstance(body, dict) and body.get("needsSetup") is expected,
          payload=body)
    check(f"{label} 禁止缓存",
          "no-store" in headers.get("cache-control", "").lower(),
          cacheControlNoStore=(
              "no-store" in headers.get("cache-control", "").lower()))
    return status == 200 and isinstance(body, dict) and body.get("needsSetup") is expected


def find_user(users, username):
    """只在内存中按用户名定位用户对象；不把 id 或正文写进控制台。"""
    if not isinstance(users, list):
        return None
    for user in users:
        if isinstance(user, dict) and user.get("username") == username:
            return user
    return None


def main() -> int:
    if not BASE_A or not BASE_B or not TOKEN_A or not TOKEN_B or not PASSWORD:
        print("缺少 FIRST_ADMIN_RATE_BASE_A/B、PIM_BOOTSTRAP_TOKEN_A/B "
              "或 FIRST_ADMIN_RATE_PASSWORD")
        return 2

    print("=" * 68)
    print("Q01 初始化关闭优先级：真实 PostgreSQL + 双进程 + 限流分区")
    print("=" * 68)

    print("\n[A] 两进程共享空库，先耗尽进程 A 的限流分区")
    status_needs_setup(BASE_A, True, "进程 A")
    status_needs_setup(BASE_B, True, "进程 B")

    # A 的启动 token 已被后启动的 B 轮换；这次请求同时占用 A 的限流配额。
    status, stale, _ = call_full(BASE_A, "POST", "/api/setup/initialize", body={
        "token": TOKEN_A,
        "username": USERNAME + "-stale",
        "password": PASSWORD,
    })
    stale_body = stale if isinstance(stale, dict) else {}
    check("旧 token → 400", status == 400, status=status, payload=stale)
    check("旧 token 失败文案统一",
          stale_body.get("code") == 40010
          and stale_body.get("message") == "token 或参数无效",
          payload=stale)

    statuses = []
    limited_headers = {}
    limited_body = None
    for _ in range(PROBE_MAX):
        status, payload, headers = call_full(
            BASE_A, "POST", "/api/setup/initialize", body={
                "token": FIXTURE_TOKEN,
                "username": "rate-probe",
                "password": FIXTURE_PASSWORD,
            })
        statuses.append(status)
        if status == 429:
            limited_headers = headers
            limited_body = payload
            break
        if status != 400:
            break

    check("空库超限前业务失败统一 400",
          bool(statuses) and all(s == 400 for s in statuses[:-1]),
          status400Count=sum(1 for s in statuses if s == 400),
          status429Count=sum(1 for s in statuses if s == 429))
    check("空库同一限流分区超限 → 429",
          bool(statuses) and statuses[-1] == 429,
          status=statuses[-1] if statuses else None,
          payload=limited_body,
          status400Count=sum(1 for s in statuses if s == 400),
          status429Count=sum(1 for s in statuses if s == 429))
    check("429 带 Retry-After",
          bool(limited_headers.get("retry-after")),
          retryAfter=bool(limited_headers.get("retry-after")))

    check("超限后库仍为空",
          status_needs_setup(BASE_A, True, "进程 A（超限后）"))

    # 空库状态未被关闭，因此合法 token 仍然先被限流器挡住。
    status, still_limited = call(BASE_A, "POST", "/api/setup/initialize", body={
        "token": TOKEN_B,
        "username": USERNAME + "-before-close",
        "password": PASSWORD,
    })
    check("空库超限后合法请求仍为 429", status == 429,
          status=status, payload=still_limited)

    print("\n[B] 另一进程初始化，全库只建一个管理员")
    status, created = call(BASE_B, "POST", "/api/setup/initialize", body={
        "token": TOKEN_B,
        "username": USERNAME,
        "password": PASSWORD,
    })
    created_text = text_of(created)
    check("进程 B 初始化 → 201", status == 201,
          status=status, payload=created)
    check("初始化回包不含 bootstrap token", TOKEN_B not in created_text)
    check("初始化回包不含密码", PASSWORD not in created_text)

    print("\n[C] 进程 A 配额仍耗尽，但关闭必须先于限流与正文绑定")
    closed_bodies = [
        ("合法重放", None),
        (
            "JSON 损坏",
            b'{"token":"fixture-token-not-issued","username":"broken-body"',
        ),
        (
            "字段类型错误",
            json.dumps({
                "token": FIXTURE_TOKEN,
                "username": 123,
                "password": FIXTURE_PASSWORD,
            }).encode("utf-8"),
        ),
        ("空请求体", b""),
    ]
    for name, raw_body in closed_bodies:
        if raw_body is None:
            status, payload, _ = call_full(BASE_A, "POST", "/api/setup/initialize", body={
                "token": TOKEN_B,
                "username": USERNAME + "-late",
                "password": PASSWORD,
            })
        else:
            status, payload, _ = call_full(
                BASE_A, "POST", "/api/setup/initialize", raw_body=raw_body)
        raw_detail = text_of(payload)
        check(f"进程 A 关闭后{name} → 404", status == 404,
              status=status, payload=payload)
        check(f"进程 A 关闭后{name}不回显凭据",
              TOKEN_B not in raw_detail and PASSWORD not in raw_detail
              and FIXTURE_TOKEN not in raw_detail and FIXTURE_PASSWORD not in raw_detail,
              payload=payload)

    for name, raw_body in closed_bodies:
        if raw_body is None:
            status, payload, _ = call_full(BASE_B, "POST", "/api/setup/initialize", body={
                "token": TOKEN_B,
                "username": USERNAME + "-late-b",
                "password": PASSWORD,
            })
        else:
            status, payload, _ = call_full(
                BASE_B, "POST", "/api/setup/initialize", raw_body=raw_body)
        check(f"进程 B 关闭后{name} → 404", status == 404,
              status=status, payload=payload)

    check("初始化后进程 A needsSetup=false",
          status_needs_setup(BASE_A, False, "进程 A（初始化后）"))
    check("初始化后进程 B needsSetup=false",
          status_needs_setup(BASE_B, False, "进程 B（初始化后）"))

    print("\n[D] 唯一管理员、登录与旧入口")
    status, login = call(BASE_A, "POST", "/api/v1/auth/login", body={
        "username": USERNAME,
        "password": PASSWORD,
    })
    login_body = data_of(login)
    access = login_body.get("accessToken") if isinstance(login_body, dict) else None
    check("初始化管理员登录 → 200", status == 200,
          status=status, payload=login)
    check("登录返回 accessToken", bool(access), error="missing-access-token")

    if access:
        status, users = call(BASE_B, "GET", "/api/v1/admin/users", token=access)
        user_list = data_of(users)
        admins = [
            user for user in user_list
            if isinstance(user, dict) and user.get("role") == "admin"
        ] if isinstance(user_list, list) else []
        check("全库只有初始化出的一个管理员",
              status == 200 and isinstance(user_list, list)
              and len(user_list) == 1 and len(admins) == 1,
              status=status, users=len(user_list or []))

    status, register = call(BASE_A, "POST", "/api/v1/auth/register", body={
        "username": USERNAME + "-self",
        "email": USERNAME + "-self@example.invalid",
        "password": PASSWORD,
    })
    check("旧公开注册入口 → 404", status == 404,
          status=status, payload=register)

    print("\n[E] 第二账号管理：建号、改角色、停用与普通用户受限")
    if access:
        # 进程 A 的初始化限流分区已耗尽，管理端点不在初始化限额内，仍须可用。
        status, created_member = call(BASE_A, "POST", "/api/v1/admin/users", token=access, body={
            "username": MEMBER_USERNAME,
            "email": MEMBER_EMAIL,
            "password": PASSWORD,
            "role": "user",
        })
        created_data = data_of(created_member)
        check("首管新增第二账号 → 201", status == 201,
              status=status, payload=created_member)
        check("第二账号新建为普通用户",
              isinstance(created_data, dict)
              and created_data.get("role") == "user"
              and created_data.get("isActive") is True,
              payload=created_member)

        status, member_login = call(BASE_B, "POST", "/api/v1/auth/login", body={
            "username": MEMBER_USERNAME,
            "password": PASSWORD,
        })
        member_body = data_of(member_login)
        member_access = member_body.get("accessToken") if isinstance(member_body, dict) else None
        check("第二账号登录 → 200", status == 200, status=status, payload=member_login)
        check("第二账号返回 accessToken", bool(member_access), error="missing-access-token")

        if member_access:
            status, member_users = call(BASE_B, "GET", "/api/v1/admin/users", token=member_access)
            check("普通用户访问 admin 用户列表 → 403", status == 403,
                  status=status, payload=member_users)
            status, member_create = call(BASE_B, "POST", "/api/v1/admin/users", token=member_access, body={
                "username": MEMBER_USERNAME + "-evil",
                "email": MEMBER_USERNAME + "-evil@example.invalid",
                "password": PASSWORD,
                "role": "admin",
            })
            check("普通用户不能自建管理员 → 403", status == 403,
                  status=status, payload=member_create)
            status, member_register = call(BASE_B, "POST", "/api/v1/auth/register", token=member_access, body={
                "username": MEMBER_USERNAME + "-self",
                "email": MEMBER_USERNAME + "-self@example.invalid",
                "password": PASSWORD,
            })
            check("普通用户 POST register → 404", status == 404,
                  status=status, payload=member_register)
            status, member_init = call(BASE_A, "POST", "/api/setup/initialize", token=member_access, body={
                "token": TOKEN_B,
                "username": MEMBER_USERNAME + "-init",
                "password": PASSWORD,
            })
            check("普通用户调用 initialize → 404", status == 404,
                  status=status, payload=member_init)

        status, anon_users = call(BASE_B, "GET", "/api/v1/admin/users")
        check("匿名无 token 访问 admin 用户列表 → 401", status == 401,
              status=status, payload=anon_users)

        status, user_list = call(BASE_A, "GET", "/api/v1/admin/users", token=access)
        users = data_of(user_list)
        member = find_user(users, MEMBER_USERNAME)
        member_id = member.get("id") if isinstance(member, dict) else None
        check("管理员回读到第二账号普通用户",
              status == 200 and member is not None and member.get("role") == "user",
              status=status, payload=user_list)

        if member_id:
            status, promoted = call(BASE_A, "POST", f"/api/v1/admin/users/{member_id}/role",
                                    token=access, body={"role": "admin"})
            promoted_data = data_of(promoted)
            check("首管把第二账号设为管理员 → 200",
                  status == 200 and isinstance(promoted_data, dict)
                  and promoted_data.get("role") == "admin",
                  status=status, payload=promoted)
            status, demoted = call(BASE_A, "POST", f"/api/v1/admin/users/{member_id}/role",
                                   token=access, body={"role": "user"})
            demoted_data = data_of(demoted)
            check("首管把第二账号降为普通用户 → 200",
                  status == 200 and isinstance(demoted_data, dict)
                  and demoted_data.get("role") == "user",
                  status=status, payload=demoted)
            status, disabled = call(BASE_B, "POST", f"/api/v1/admin/users/{member_id}/status",
                                    token=access, body={"isActive": False})
            disabled_data = data_of(disabled)
            check("首管停用第二账号 → 200",
                  status == 200 and isinstance(disabled_data, dict)
                  and disabled_data.get("isActive") is False,
                  status=status, payload=disabled)
            status, disabled_login = call(BASE_B, "POST", "/api/v1/auth/login", body={
                "username": MEMBER_USERNAME,
                "password": PASSWORD,
            })
            check("停用第二账号登录被拒 → 403", status == 403,
                  status=status, payload=disabled_login)
            status, final_users = call(BASE_A, "GET", "/api/v1/admin/users", token=access)
            final_list = data_of(final_users)
            final_admins = [
                user for user in final_list
                if isinstance(user, dict) and user.get("role") == "admin"
            ] if isinstance(final_list, list) else []
            final_member = find_user(final_list, MEMBER_USERNAME)
            check("收尾全库仅首管一名管理员且第二账号已停用",
                  status == 200 and isinstance(final_list, list)
                  and len(final_list) == 2 and len(final_admins) == 1
                  and final_member is not None
                  and final_member.get("isActive") is False,
                  status=status, users=len(final_list or []),
                  memberCount=1 if final_member is not None else 0)

    print("\n" + "=" * 68)
    print(f"结果：{PASSED} passed, {FAILED} failed")
    return 0 if FAILED == 0 else 1


if __name__ == "__main__":
    try:
        if sys.argv[1:] == ["--self-test"]:
            sys.exit(safe_output_self_test())
        sys.exit(main())
    except Exception:
        print("::error::rate-limit-aborted code=unexpected")
        sys.exit(2)
