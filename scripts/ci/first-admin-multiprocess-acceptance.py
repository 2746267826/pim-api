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
  - 首管在另一进程给第二账号授 admin 并停用，停用后登录被拒；
  - 普通第二账号的 JWT 在 admin 端点为 403，匿名无 token 为 401；
  - 普通用户与停用账号都没有自助注册路径（register 与 initialize 均 404）；
  - 旧的 /api/v1/auth/register 不存在。

环境变量：
  FIRST_ADMIN_BASE_A / FIRST_ADMIN_BASE_B  两个进程的基地址
  PIM_BOOTSTRAP_TOKEN_A / _B               分别从两个进程启动日志提取的 token
  FIRST_ADMIN_USERNAME / FIRST_ADMIN_PASSWORD
  FIRST_ADMIN_MEMBER_USERNAME / FIRST_ADMIN_MEMBER_PASSWORD
      第二账号用户名（默认 <FIRST_ADMIN_USERNAME>-member）与密码（默认同首管密码）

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
from concurrent.futures import ThreadPoolExecutor

from acceptance_output import (
    check as safe_check,
    transport_error,
)

BASE_A = os.environ.get("FIRST_ADMIN_BASE_A", "").rstrip("/")
BASE_B = os.environ.get("FIRST_ADMIN_BASE_B", "").rstrip("/")
TOKEN_A = os.environ.get("PIM_BOOTSTRAP_TOKEN_A", "").strip()
TOKEN_B = os.environ.get("PIM_BOOTSTRAP_TOKEN_B", "").strip()
USERNAME = os.environ.get("FIRST_ADMIN_USERNAME", "ci-first-admin").strip()
PASSWORD = os.environ.get("FIRST_ADMIN_PASSWORD", "").strip()
MEMBER_USERNAME = os.environ.get("FIRST_ADMIN_MEMBER_USERNAME", "").strip() or f"{USERNAME}-member"
MEMBER_EMAIL = f"{MEMBER_USERNAME}@example.invalid"
MEMBER_PASSWORD = os.environ.get("FIRST_ADMIN_MEMBER_PASSWORD", "").strip() or PASSWORD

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
        print("::error::multiprocess self-test: 错型值或正文被回显")
        return 1
    if "needsSetup=<invalid>" not in rendered:
        print("::error::multiprocess self-test: 缺少固定 invalid 标记")
        return 1
    if "needsSetup=false" in rendered or "needsSetup=true" in rendered:
        print("::error::multiprocess self-test: 错型布尔被按文本回显")
        return 1
    print("status=clean selfTest=multiprocess-output")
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


def find_user(users, username):
    """只在内存中按用户名定位用户对象；不把 id 或正文写进控制台。"""
    if not isinstance(users, list):
        return None
    for user in users:
        if isinstance(user, dict) and user.get("username") == username:
            return user
    return None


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
              status=status, payload=body)
        check(f"进程 {label} 只返回 needsSetup",
              isinstance(body, dict) and set(body.keys()) == {"needsSetup"},
              payload=body)
        check(f"进程 {label} needsSetup=true",
              isinstance(body, dict) and body.get("needsSetup") is True,
              payload=body)
        check(f"进程 {label} 禁止缓存",
              "no-store" in headers.get("cache-control", "").lower(),
              cacheControlNoStore=(
                  "no-store" in headers.get("cache-control", "").lower()))

    print("\n[B] 重启轮换：旧 token 失效")
    status, stale = call(BASE_A, "POST", "/api/setup/initialize", body={
        "token": TOKEN_A,
        "username": USERNAME + "-stale",
        "password": PASSWORD,
    })
    stale_body = stale if isinstance(stale, dict) else {}
    check("旧 token → 400", status == 400, status=status, payload=stale)
    check("旧 token 失败文案统一",
          stale_body.get("code") == 40010 and stale_body.get("message") == "token 或参数无效",
          payload=stale)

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
          count=len(created),
          status201Count=sum(1 for _, (status, _) in results if status == 201),
          status400Count=sum(1 for _, (status, _) in results if status == 400),
          status404Count=sum(1 for _, (status, _) in results if status == 404))
    for _, (status, payload) in results:
        if status != 201:
            check("落败请求返回 400/404", status in (400, 404),
                  status=status, payload=payload)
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
              status=status, payload=body)
        for name, raw_body in closed_bodies:
            status, payload, _ = call_full(
                base, "POST", "/api/setup/initialize", raw_body=raw_body)
            raw_detail = text_of(payload)
            check(f"进程 {label} 初始化后{name} → 404", status == 404,
                  status=status, payload=payload)
            check(f"进程 {label} 初始化后{name}不回显凭据",
                  "fixture-token-not-issued" not in raw_detail
                  and "fixture-password-not-issued" not in raw_detail,
                  payload=payload)
        status, replay = call(base, "POST", "/api/setup/initialize", body={
            "token": TOKEN_B,
            "username": USERNAME + "-replay",
            "password": PASSWORD,
        })
        check(f"进程 {label} token 重放 → 404", status == 404,
              status=status, payload=replay)
        status, after_body = call(base, "GET", "/api/setup/status")
        check(f"进程 {label} 关闭尝试后 needsSetup 仍为 false",
              status == 200 and isinstance(after_body, dict)
              and after_body.get("needsSetup") is False,
              status=status, payload=after_body)

    print("\n[E] 管理员登录与跨进程会话")
    status, login = call(BASE_A, "POST", "/api/v1/auth/login", body={
        "username": USERNAME,
        "password": PASSWORD,
    })
    login_body = data_of(login)
    access = login_body.get("accessToken") if isinstance(login_body, dict) else None
    check("初始化管理员登录 → 200", status == 200, status=status, payload=login)
    check("登录返回 accessToken", bool(access), error="missing-access-token")

    if access:
        status, me = call(BASE_B, "GET", "/api/v1/auth/me", token=access)
        me_body = data_of(me)
        check("同一 JWT 在共享同库的另一进程可用",
              status == 200 and isinstance(me_body, dict)
              and me_body.get("username") == USERNAME,
              status=status, payload=me)

        status, users = call(BASE_A, "GET", "/api/v1/admin/users", token=access)
        user_list = data_of(users)
        admins = []
        if isinstance(user_list, list):
            admins = [u for u in user_list if u.get("role") == "admin"]
        check("库中只有初始化出的一个管理员",
              status == 200 and len(user_list or []) == 1 and len(admins) == 1,
              status=status, users=len(user_list or []))

    status, register = call(BASE_A, "POST", "/api/v1/auth/register", body={
        "username": USERNAME + "-self",
        "email": USERNAME + "-self@example.invalid",
        "password": PASSWORD,
    })
    check("旧公开注册入口 → 404", status == 404, status=status, payload=register)

    print("\n[F] 第二账号管理：建号、改角色、停用与普通用户受限")
    if access:
        # 在进程 B（首管 JWT 所在进程之外）建第二账号，证明管理端点跨进程可用。
        status, created_member = call(BASE_B, "POST", "/api/v1/admin/users", token=access, body={
            "username": MEMBER_USERNAME,
            "email": MEMBER_EMAIL,
            "password": MEMBER_PASSWORD,
            "role": "user",
        })
        created_data = data_of(created_member)
        check("首管在另一进程新增第二账号 → 201", status == 201,
              status=status, payload=created_member)
        check("第二账号新建为普通用户",
              isinstance(created_data, dict)
              and created_data.get("role") == "user"
              and created_data.get("isActive") is True,
              payload=created_member)

        status, member_login = call(BASE_B, "POST", "/api/v1/auth/login", body={
            "username": MEMBER_USERNAME,
            "password": MEMBER_PASSWORD,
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
                "password": MEMBER_PASSWORD,
                "role": "admin",
            })
            check("普通用户不能自建管理员 → 403", status == 403,
                  status=status, payload=member_create)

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
        status, member_register = call(BASE_B, "POST", "/api/v1/auth/register", token=member_access, body={
            "username": MEMBER_USERNAME + "-self",
            "email": MEMBER_USERNAME + "-self@example.invalid",
            "password": MEMBER_PASSWORD,
        })
        check("普通用户 POST register → 404", status == 404,
              status=status, payload=member_register)
        status, member_init = call(BASE_B, "POST", "/api/setup/initialize", token=member_access, body={
            "token": TOKEN_B,
            "username": MEMBER_USERNAME + "-init",
            "password": MEMBER_PASSWORD,
        })
        check("普通用户调用 initialize → 404", status == 404,
              status=status, payload=member_init)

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
            check("首管在另一进程停用第二账号 → 200",
                  status == 200 and isinstance(disabled_data, dict)
                  and disabled_data.get("isActive") is False,
                  status=status, payload=disabled)
            status, disabled_login = call(BASE_B, "POST", "/api/v1/auth/login", body={
                "username": MEMBER_USERNAME,
                "password": MEMBER_PASSWORD,
            })
            check("停用第二账号登录被拒 → 403", status == 403,
                  status=status, payload=disabled_login)
            status, final_users = call(BASE_A, "GET", "/api/v1/admin/users", token=access)
            final_list = data_of(final_users)
            final_admins = [
                u for u in final_list
                if isinstance(u, dict) and u.get("role") == "admin"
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
        print("::error::multiprocess-aborted code=unexpected")
        sys.exit(2)
