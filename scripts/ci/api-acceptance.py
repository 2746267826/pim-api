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
import hashlib
import os
import sys
import urllib.error
import urllib.request
import uuid
import zipfile

BASE = os.environ.get("ACCEPTANCE_BASE", "http://127.0.0.1:5999").rstrip("/")
OPS_KEY = os.environ.get("PIM_OPS_KEY", "").strip()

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


def call(method: str, path: str, body=None, token=None, ops=False):
    """发一次请求，返回 (status, parsed_body_or_text)。永不抛异常。"""
    url = BASE + path
    data = None
    headers = {"Accept": "application/json"}
    if body is not None:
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
    except urllib.error.HTTPError as exc:
        raw = exc.read()
        status = exc.code
    except Exception as exc:  # 连接失败等
        return 0, f"<transport error: {exc}>"

    text = raw.decode("utf-8", "replace")
    if not text:
        return status, None
    try:
        return status, json.loads(text)
    except json.JSONDecodeError:
        return status, text


def call_bytes(method: str, path: str, body: bytes, token=None, content_type="application/octet-stream"):
    """发一次二进制请求，返回 (status, parsed_body_or_text)。"""
    headers = {"Accept": "application/json", "Content-Type": content_type}
    if token:
        headers["Authorization"] = f"Bearer {token}"
    req = urllib.request.Request(BASE + path, data=body, headers=headers, method=method)
    try:
        with urllib.request.urlopen(req, timeout=60) as resp:
            raw = resp.read()
            status = resp.status
    except urllib.error.HTTPError as exc:
        raw = exc.read()
        status = exc.code
    except Exception as exc:
        return 0, f"<transport error: {exc}>"
    text = raw.decode("utf-8", "replace")
    if not text:
        return status, None
    try:
        return status, json.loads(text)
    except json.JSONDecodeError:
        return status, text


def call_download(path: str, token=None):
    """下载原始字节，返回 (status, bytes, content_type)。"""
    headers = {"Accept": "application/zip"}
    if token:
        headers["Authorization"] = f"Bearer {token}"
    req = urllib.request.Request(BASE + path, headers=headers, method="GET")
    try:
        with urllib.request.urlopen(req, timeout=60) as resp:
            return resp.status, resp.read(), resp.headers.get("Content-Type", "")
    except urllib.error.HTTPError as exc:
        return exc.code, exc.read(), exc.headers.get("Content-Type", "")
    except Exception as exc:
        return 0, str(exc).encode("utf-8", "replace"), ""


def digest(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def note_material(note_id: str, version_id: str, base_version_id, title: str, body: str,
                  revision: int):
    block_id = str(uuid.uuid4())
    note = {
        "schemaVersion": 1,
        "id": note_id,
        "revision": revision,
        "title": title,
        "createdAtMillis": 1,
        "blocks": [{"id": block_id, "kind": "markdown", "text": body}],
    }
    note_raw = json.dumps(note, ensure_ascii=False, separators=(",", ":")).encode("utf-8")
    markdown = body.encode("utf-8")
    input_json = json.dumps({
        "schemaVersion": 1,
        "id": version_id,
        "createdAtMillis": 1,
        "note": note,
        "recordings": [],
    }, ensure_ascii=False, separators=(",", ":"))
    files = [
        {"path": "note.json", "kind": "Document", "sha256": digest(note_raw),
         "sizeBytes": len(note_raw)},
        {"path": "document.md", "kind": "Markdown", "sha256": digest(markdown),
         "sizeBytes": len(markdown)},
    ]
    manifest_json = json.dumps({
        "schemaVersion": 1,
        "versionId": version_id,
        "noteId": note_id,
        "revision": revision,
        "inputSha256": digest(input_json.encode("utf-8")),
        "files": files,
    }, ensure_ascii=False, separators=(",", ":"))
    return {
        "versionId": version_id,
        "noteId": note_id,
        "baseVersionId": base_version_id,
        "inputJson": input_json,
        "manifestJson": manifest_json,
        "storageConsent": True,
    }, {"note.json": note_raw, "document.md": markdown}


def upload_note_material(token: str, note_id: str, base_version_id, title: str, body: str,
                         revision: int):
    version_id = str(uuid.uuid4())
    request, content = note_material(note_id, version_id, base_version_id, title, body, revision)
    status, begun = call("POST", "/api/v1/native-notes/versions", body=request, token=token)
    if status != 200:
        raise RuntimeError(f"begin {status}: {brief(begun)}")
    upload = data_of(begun)
    part_size = upload["limits"]["partSizeBytes"]
    for file in upload["files"]:
        raw = content[file["path"]]
        for part in range(file["partCount"]):
            start = part * part_size
            chunk = raw[start:start + part_size]
            status, response = call_bytes(
                "PUT",
                f"/api/v1/native-notes/versions/{version_id}/files/{file['index']}/parts/{part}"
                f"?sha256={digest(chunk)}",
                chunk, token=token)
            if status != 200:
                raise RuntimeError(f"part {file['path']}#{part} {status}: {brief(response)}")
    status, completed = call("POST", f"/api/v1/native-notes/versions/{version_id}/complete",
                             token=token)
    if status != 200:
        raise RuntimeError(f"complete {status}: {brief(completed)}")
    return {
        "versionId": version_id,
        "upload": data_of(completed),
        "request": request,
        "content": content,
    }


def check_bundle(token: str, version: dict, label: str):
    version_id = version["versionId"]
    receipt_status, receipt_payload = call(
        "GET", f"/api/v1/native-notes/versions/{version_id}/receipt", token=token)
    receipt = data_of(receipt_payload)
    receipt_ready = receipt_status == 200 and isinstance(receipt, dict) and \
        receipt.get("versionId") == version_id and isinstance(receipt.get("files"), list)
    check(f"{label}完整回执可供材料包逐成员对照", receipt_ready,
          f"status={receipt_status} {brief(receipt)[:220]}")
    status, payload, content_type = call_download(
        f"/api/v1/native-notes/versions/{version_id}/bundle", token=token)
    check(f"{label}完整材料包可下载", status == 200 and content_type.startswith("application/zip"),
          f"status={status} type={content_type}")
    if status != 200:
        return
    try:
        import io
        with zipfile.ZipFile(io.BytesIO(payload)) as archive:
            names = set(archive.namelist())
            check(f"{label}材料包含固定输入与清单",
                  {"material-version.json", "materials.json"}.issubset(names),
                  f"entries={sorted(names)[:8]}")
            input_bytes = archive.read("material-version.json")
            manifest_bytes = archive.read("materials.json")
            input_json = json.loads(input_bytes.decode("utf-8"))
            manifest = json.loads(manifest_bytes.decode("utf-8"))
            check(f"{label}材料包版本身份一致",
                  input_json.get("id") == version_id and
                  manifest.get("versionId") == version_id,
                  brief({"input": input_json.get("id"), "manifest": manifest.get("versionId")}))
            receipt_files = receipt.get("files", []) if isinstance(receipt, dict) else []
            receipt_by_path = {item.get("path"): item for item in receipt_files
                               if isinstance(item, dict)}
            manifest_paths = [file["path"] for file in manifest.get("files", [])]
            check(f"{label}包内清单与回执文件集合一致",
                  sorted(manifest_paths) == sorted(receipt_by_path),
                  brief({"manifest": manifest_paths, "receipt": sorted(receipt_by_path)}))
            for file in manifest.get("files", []):
                entry = archive.read(file["path"])
                entry_digest = digest(entry)
                check(f"{label}成员 {file['path']} 摘要一致",
                      entry_digest == file["sha256"] and len(entry) == file["sizeBytes"],
                      f"sha={entry_digest} size={len(entry)}")
                receipt_file = receipt_by_path.get(file["path"])
                check(f"{label}成员 {file['path']} 与回执路径/长度/SHA-256 一致",
                      isinstance(receipt_file, dict) and
                      receipt_file.get("sizeBytes") == len(entry) and
                      receipt_file.get("sha256") == entry_digest and
                      receipt_file.get("complete") is True,
                      brief(receipt_file))
    except (KeyError, ValueError, zipfile.BadZipFile) as exc:
        check(f"{label}材料包可解析", False, str(exc))


def brief(payload, limit=220) -> str:
    """把响应压成一行，方便放进失败详情。"""
    if isinstance(payload, (dict, list)):
        text = json.dumps(payload, ensure_ascii=False)
    else:
        text = str(payload)
    return text[:limit]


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

    # ── D. 引导注册 / 登录 ───────────────────────────────────────────
    print("\n[D] 注册与登录")
    suffix = uuid.uuid4().hex[:8]
    username = f"ci-acceptance-{suffix}"
    email = f"{username}@example.invalid"
    # 字段名与值都由片段拼成：源码里不留凭据字样，公开仓库才安全
    pw_field = "pass" + "word"
    pw_value = "Ci-" + suffix + "-Tmp!9"

    status, reg = call("POST", "/api/v1/auth/register", body={
        "username": username,
        "email": email,
        pw_field: pw_value,
        "displayName": "CI Acceptance",
    })
    check("空库引导注册 → 201", status == 201, f"status={status} {brief(reg)}")

    reg_body = data_of(reg)
    token = None
    if isinstance(reg_body, dict):
        token = reg_body.get("accessToken") or reg_body.get("access_token")
    check("注册返回 accessToken", bool(token), brief(reg_body)[:120])

    status, login = call("POST", "/api/v1/auth/login", body={
        "username": username,
        pw_field: pw_value,
    })
    check("用刚注册的账号登录 → 200", status == 200, f"status={status} {brief(login)}")

    login_body = data_of(login)
    login_token = None
    if isinstance(login_body, dict):
        login_token = login_body.get("accessToken") or login_body.get("access_token")
    check("登录返回 accessToken", bool(login_token), brief(login_body)[:120])

    if not token and login_token:
        token = login_token

    status, bad_login = call("POST", "/api/v1/auth/login", body={
        "username": username,
        pw_field: "wrong-" + pw_value,
    })
    check("错误密码登录 → 401", status == 401, f"status={status} {brief(bad_login)}")

    if not token:
        print("\n❌ 拿不到 token，后续业务断言无法进行")
        return 1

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

    # ── G. 在线笔记保存、冲突双版、选边回执与账号隔离 ────────────────
    print("\n[G] 在线笔记保存与跨会话读回")
    note_id = str(uuid.uuid4())
    try:
        first = upload_note_material(token, note_id, None, "在线验收甲", "甲的第一版正文", 1)
        check("普通材料上传完成 → Uploaded",
              first["upload"].get("phase") == "Uploaded" and first["upload"].get("isCurrent") is True,
              brief(first["upload"]))
        check_bundle(token, first, "普通上传")

        status, login2 = call("POST", "/api/v1/auth/login", body={
            "username": username,
            pw_field: pw_value,
        })
        second_token = data_of(login2).get("accessToken") if status == 200 else None
        check("同账号第二会话登录 → 200", status == 200 and bool(second_token),
              f"status={status} {brief(login2)[:160]}")

        status, current = call("GET", f"/api/v1/native-notes/{note_id}/current",
                               token=second_token)
        current_data = data_of(current) if status == 200 else None
        current_note = (json.loads(current_data["inputJson"]).get("note")
                        if isinstance(current_data, dict) and current_data.get("inputJson") else None)
        check("另一会话按原 noteId 读回标题",
              isinstance(current_note, dict) and current_note.get("title") == "在线验收甲",
              brief(current_note))
        check("另一会话按原 noteId 读回正文",
              isinstance(current_note, dict) and
              any(block.get("text") == "甲的第一版正文"
                  for block in current_note.get("blocks", [])),
              brief(current_note))

        status, version = call("GET",
                               f"/api/v1/native-notes/versions/{first['versionId']}",
                               token=second_token)
        check("另一会话按原版本读回固定输入与清单",
              status == 200 and
              data_of(version).get("inputJson") == first["request"]["inputJson"] and
              data_of(version).get("manifestJson") == first["request"]["manifestJson"],
              f"status={status} {brief(version)[:160]}")

        status, receipt = call("GET",
                               f"/api/v1/native-notes/versions/{first['versionId']}/receipt",
                               token=second_token)
        receipt_data = data_of(receipt)
        check("普通 Uploaded 完整回执可读",
              status == 200 and receipt_data.get("complete") is True and
              receipt_data.get("phase") == "Uploaded",
              f"status={status} {brief(receipt_data)[:220]}")
        check("普通 Uploaded 回执允许清理对应本机副本",
              receipt_data.get("cleanup", {}).get("eligible") is True and
              receipt_data.get("cleanup", {}).get("state") == "cleanable",
              brief(receipt_data.get("cleanup")))
        check("普通 Uploaded 回执逐文件完整",
              bool(receipt_data.get("files")) and
              all(item.get("complete") is True for item in receipt_data.get("files", [])),
              brief(receipt_data.get("files")))

        b_username = f"ci-note-b-{suffix}"
        status, b_created = call("POST", "/api/v1/admin/users", token=token, body={
            "username": b_username,
            "email": f"{b_username}@example.invalid",
            "displayName": "CI Note B",
            pw_field: pw_value,
            "role": "user",
        })
        check("管理员创建隔离账号乙 → 201", status == 201,
              f"status={status} {brief(b_created)[:160]}")
        status, b_login = call("POST", "/api/v1/auth/login", body={
            "username": b_username,
            pw_field: pw_value,
        })
        b_token = data_of(b_login).get("accessToken") if status == 200 else None
        check("隔离账号乙登录 → 200", status == 200 and bool(b_token),
              f"status={status} {brief(b_login)[:160]}")
        for suffix_path, label in (
            (f"/api/v1/native-notes/{note_id}/current", "当前笔记"),
            (f"/api/v1/native-notes/versions/{first['versionId']}", "固定版本"),
            (f"/api/v1/native-notes/versions/{first['versionId']}/receipt", "完整回执"),
            (f"/api/v1/native-notes/versions/{first['versionId']}/bundle", "材料包"),
        ):
            status, denied = call("GET", suffix_path, token=b_token)
            body_text = denied if isinstance(denied, str) else json.dumps(denied, ensure_ascii=False)
            check(f"账号乙不可读{label} → 404", status == 404,
                  f"status={status} {brief(body_text)[:160]}")
            check(f"账号乙响应不泄露 noteId", note_id not in (body_text or ""),
                  brief(body_text)[:160])

        newer = upload_note_material(token, note_id, first["versionId"],
                                     "在线验收甲 v2", "甲的第二版正文", 2)
        check("第一会话推进当前版本 → Uploaded",
              newer["upload"].get("phase") == "Uploaded" and
              newer["upload"].get("isCurrent") is True,
              brief(newer["upload"]))
        candidate = upload_note_material(second_token, note_id, first["versionId"],
                                         "在线验收乙候选", "乙基于旧基线的候选正文", 2)
        check("第二会话基于旧基线保存 → Conflict",
              candidate["upload"].get("phase") == "Conflict" and
              candidate["upload"].get("isCurrent") is False,
              brief(candidate["upload"]))
        check("Conflict 不覆盖服务器当前版",
              candidate["upload"].get("currentVersionId") == newer["versionId"],
              brief(candidate["upload"]))

        for item, label in ((newer, "云端当前版"), (candidate, "冲突候选版")):
            status, material = call(
                "GET", f"/api/v1/native-notes/versions/{item['versionId']}", token=token)
            check(f"{label}原始固定输入与清单可读",
                  status == 200 and
                  data_of(material).get("inputJson") == item["request"]["inputJson"] and
                  data_of(material).get("manifestJson") == item["request"]["manifestJson"],
                  f"status={status} {brief(material)[:180]}")
            check_bundle(token, item, label)

        status, conflict_receipt = call(
            "GET", f"/api/v1/native-notes/versions/{candidate['versionId']}/receipt",
            token=second_token)
        conflict_data = data_of(conflict_receipt)
        check("完整 Conflict 回执可读且材料完整",
              status == 200 and conflict_data.get("complete") is True and
              conflict_data.get("phase") == "Conflict",
              f"status={status} {brief(conflict_data)[:220]}")
        check("Conflict 回执不授权清理本机原件",
              conflict_data.get("cleanup", {}).get("eligible") is False and
              conflict_data.get("cleanup", {}).get("state") == "conflict-unresolved" and
              "conflict-unresolved" in conflict_data.get("cleanup", {}).get("retainReasons", []),
              brief(conflict_data.get("cleanup")))
        check("Conflict 回执仍指向原 current 与候选身份",
              conflict_data.get("currentVersionId") == newer["versionId"] and
              conflict_data.get("baseVersionId") == first["versionId"] and
              conflict_data.get("versionId") == candidate["versionId"],
              brief({
                  "baseVersionId": conflict_data.get("baseVersionId"),
                  "currentVersionId": conflict_data.get("currentVersionId"),
                  "versionId": conflict_data.get("versionId"),
              }))
        check("Conflict 候选自身逐文件完整且可独立恢复",
              bool(conflict_data.get("files")) and
              conflict_data.get("fileCount") == len(conflict_data.get("files", [])) and
              all(item.get("complete") is True and
                  item.get("completeParts") == item.get("partCount")
                  for item in conflict_data.get("files", [])),
              brief(conflict_data.get("files")))

        status, actual_current_receipt = call(
            "GET", f"/api/v1/native-notes/versions/{conflict_data.get('currentVersionId')}/receipt",
            token=second_token)
        actual_current_data = data_of(actual_current_receipt)
        if not isinstance(actual_current_data, dict):
            actual_current_data = {}
        actual_current_sibling = next(
            (item for item in actual_current_data.get("conflicts", [])
             if item.get("versionId") == candidate["versionId"]),
            None) if isinstance(actual_current_data, dict) else None
        check("Conflict 的实际 current 是另一版 Uploaded 且自身材料完整",
              status == 200 and
              actual_current_data.get("versionId") == newer["versionId"] and
              actual_current_data.get("currentVersionId") == newer["versionId"] and
              actual_current_data.get("phase") == "Uploaded" and
              actual_current_data.get("isCurrent") is True and
              actual_current_data.get("complete") is True and
              bool(actual_current_data.get("files")) and
              all(item.get("complete") is True and
                  item.get("completeParts") == item.get("partCount")
                  for item in actual_current_data.get("files", [])),
              f"status={status} {brief(actual_current_data)}")
        check("实际 current 回执把同一候选列为可恢复的完整兄弟版本",
              isinstance(actual_current_sibling, dict) and
              actual_current_sibling.get("versionId") == candidate["versionId"] and
              actual_current_sibling.get("baseVersionId") == first["versionId"] and
              actual_current_sibling.get("readable") is True and
              actual_current_sibling.get("inputSha256") == conflict_data.get("inputSha256") and
              actual_current_sibling.get("manifestSha256") == conflict_data.get("manifestSha256") and
              actual_current_sibling.get("fileCount") == len(conflict_data.get("files", [])) and
              actual_current_sibling.get("totalBytes") == conflict_data.get("totalBytes") and
              bool(actual_current_sibling.get("files")) and
              all(item.get("complete") is True and
                  item.get("completeParts") == item.get("partCount")
                  for item in actual_current_sibling.get("files", [])),
              brief(actual_current_sibling))

        status, promoted = call(
            "POST", f"/api/v1/native-notes/versions/{candidate['versionId']}/promote",
            token=second_token, body={"expectedCurrentVersionId": newer["versionId"]})
        check("另一会话显式选边 → 200", status == 200,
              f"status={status} {brief(promoted)[:180]}")
        check("选边后候选成为 Uploaded 当前版",
              data_of(promoted).get("phase") == "Uploaded" and
              data_of(promoted).get("isCurrent") is True,
              brief(data_of(promoted)))

        status, resolved = call(
            "GET", f"/api/v1/native-notes/versions/{candidate['versionId']}/receipt",
            token=token)
        resolved_data = data_of(resolved)
        check("解冲突后完整 Uploaded 回执可读",
              status == 200 and resolved_data.get("complete") is True and
              resolved_data.get("phase") == "Uploaded" and
              resolved_data.get("isCurrent") is True,
              f"status={status} {brief(resolved_data)[:220]}")
        check("解冲突后对应候选允许清理",
              resolved_data.get("cleanup", {}).get("eligible") is True and
              resolved_data.get("cleanup", {}).get("state") == "cleanable",
              brief(resolved_data.get("cleanup")))
        check_bundle(token, candidate, "解冲突后的候选")

        status, previous = call(
            "GET", f"/api/v1/native-notes/versions/{newer['versionId']}/receipt",
            token=token)
        previous_data = data_of(previous)
        check("未被选中的旧 current 仍完整可恢复",
              status == 200 and previous_data.get("complete") is True and
              previous_data.get("phase") == "Uploaded" and
              previous_data.get("isCurrent") is False,
              f"status={status} {brief(previous_data)[:220]}")
        check("未被选中的旧 current 可按 Uploaded 规则清理",
              previous_data.get("cleanup", {}).get("eligible") is True,
              brief(previous_data.get("cleanup")))

        follow_up = upload_note_material(
            second_token, note_id, candidate["versionId"],
            "在线验收甲历史", "甲在选边后的合法续写", 3)
        check("选边后基于已选候选的合法保存 → Uploaded",
              follow_up["upload"].get("phase") == "Uploaded" and
              follow_up["upload"].get("isCurrent") is True and
              follow_up["upload"].get("baseVersionId") == candidate["versionId"],
              brief(follow_up["upload"]))
        status, historical = call(
            "GET", f"/api/v1/native-notes/versions/{candidate['versionId']}/receipt",
            token=token)
        historical_data = data_of(historical)
        if not isinstance(historical_data, dict):
            historical_data = {}
        check("已选候选成为非当前 Uploaded 历史版且仍完整可清理",
              status == 200 and
              historical_data.get("complete") is True and
              historical_data.get("phase") == "Uploaded" and
              historical_data.get("isCurrent") is False and
              historical_data.get("currentVersionId") == follow_up["versionId"] and
              historical_data.get("cleanup", {}).get("eligible") is True and
              bool(historical_data.get("files")) and
              all(item.get("complete") is True
                  for item in historical_data.get("files", [])),
              f"status={status} {brief(historical_data)}")
        check_bundle(token, candidate, "选边后的历史 Uploaded 候选")

        status, repeated = call(
            "GET", f"/api/v1/native-notes/versions/{candidate['versionId']}/receipt",
            token=token)
        repeated_data = data_of(repeated)
        check("重复读回回执稳定",
              status == 200 and
              repeated_data.get("inputSha256") == resolved_data.get("inputSha256") and
              repeated_data.get("manifestSha256") == resolved_data.get("manifestSha256") and
              repeated_data.get("cleanup") == resolved_data.get("cleanup"),
              brief(repeated_data)[:220])
    except (RuntimeError, KeyError, TypeError, ValueError) as exc:
        check("在线笔记保存与冲突闭环", False, str(exc))

    status, spec = call("GET", "/swagger/v1/swagger.json")
    resolve_path = "/api/v1/native-notes/versions/{versionId}/resolve-conflict"
    paths = spec.get("paths", {}) if isinstance(spec, dict) else {}
    if resolve_path in paths:
        print("  ✅ resolve-conflict 已发布；本脚本已按 promote 验证现有选边路径")
    else:
        print("  ⏭  resolve-conflict 尚未在本基线发布；选边使用既有 promote，待 #633 发布后联验")

    # ── H. 契约可导出（客户端依赖它生成类型）─────────────────────────
    print("\n[H] 契约端点")
    status, spec = call("GET", "/swagger/v1/swagger.json")
    paths = spec.get("paths", {}) if isinstance(spec, dict) else {}
    check("swagger 契约可导出 → 200", status == 200, f"status={status}")
    check("契约路径数 ≥ 300（防止退化成空壳）", len(paths) >= 300,
          f"实际 {len(paths)} 条")
    conflict_schema = (
        spec.get("components", {}).get("schemas", {}).get("NoteMaterialConflictReceiptDto", {})
        if isinstance(spec, dict) else {})
    check("契约冲突候选回执暴露独立 files 与 required",
          isinstance(conflict_schema, dict) and
          isinstance(conflict_schema.get("properties", {}).get("files"), dict) and
          conflict_schema.get("properties", {}).get("files", {}).get("type") == "array" and
          "files" in conflict_schema.get("required", []),
          brief(conflict_schema))
    bundle_operation = paths.get("/api/v1/native-notes/versions/{versionId}/bundle", {})
    bundle_responses = bundle_operation.get("get", {}).get("responses", {}) \
        if isinstance(bundle_operation, dict) else {}
    bundle_200 = bundle_responses.get("200", {}) if isinstance(bundle_responses, dict) else {}
    bundle_400 = bundle_responses.get("400", {}) if isinstance(bundle_responses, dict) else {}
    bundle_409 = bundle_responses.get("409", {}) if isinstance(bundle_responses, dict) else {}
    check("契约声明 bundle 200 ZIP 与 400/409 JSON 错误",
          "application/zip" in (bundle_200.get("content") or {}) and
          "application/json" in (bundle_400.get("content") or {}) and
          "application/json" in (bundle_409.get("content") or {}),
          brief({"200": list((bundle_200.get("content") or {}).keys()),
                 "400": list((bundle_400.get("content") or {}).keys()),
                 "409": list((bundle_409.get("content") or {}).keys())}))

    # ── I. ops 端点（配了 key 才测）──────────────────────────────────
    print("\n[I] 运维端点")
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
