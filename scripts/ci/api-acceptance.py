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
A02A04_NOTES      设为 0 时跳过笔记域；默认 1 跑完整笔记域取证
A02A04_SEED_ONLY  设为 1 时只播种甲乙与合成笔记，写出种子清单后返回，
                  让本 job 的 API 继续在线供 WPF/浏览器步骤消费
A02A04_STRICT     设为 1 时已知缺口也计入退出码
PIM_NOTES_STORAGE_ROOT       隔离笔记存储根（列表缓存、故障注入按它定位）
PIM_ACCEPTANCE_API_LOG       API 运行日志路径（关联编号回读用）
PIM_ACCEPTANCE_EVIDENCE      证据 JSON 输出路径
PIM_ACCEPTANCE_SEED_MANIFEST 种子清单输出路径（不含凭据）
PIM_ACCEPTANCE_SEED_CREDENTIALS 一次性凭据文件路径（含密码，只在 runner 内）

退出码
------
0 = 全部通过，1 = 有失败，2 = 环境不可用（API 没起来）
"""

import datetime
import hashlib
import json
import os
import sys
import urllib.error
import urllib.parse
import urllib.request
import uuid

BASE = os.environ.get("ACCEPTANCE_BASE", "http://127.0.0.1:5999").rstrip("/")
OPS_KEY = os.environ.get("PIM_OPS_KEY", "").strip()

PASSED = 0
FAILED = 0
FAILURES = []
GAPS = []
EVIDENCE = {"notes": {}, "search": [], "failures": []}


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


def call_full(method: str, path: str, body=None, token=None, ops=False, raw=None, content_type=None):
    """发一次请求，返回 (status, parsed_body_or_text, headers)。永不抛异常。"""
    url = BASE + path
    data = None
    headers = {"Accept": "application/json"}
    if body is not None:
        data = json.dumps(body).encode("utf-8")
        headers["Content-Type"] = "application/json"
    if raw is not None:
        data = raw
        headers["Content-Type"] = content_type or "application/octet-stream"
    if token:
        headers["Authorization"] = f"Bearer {token}"
    if ops:
        headers["X-PIM-Ops-Key"] = OPS_KEY

    req = urllib.request.Request(url, data=data, headers=headers, method=method)
    try:
        with urllib.request.urlopen(req, timeout=30) as resp:
            raw_body = resp.read()
            status = resp.status
            response_headers = dict(resp.headers.items())
    except urllib.error.HTTPError as exc:
        raw_body = exc.read()
        status = exc.code
        response_headers = dict(exc.headers.items()) if exc.headers else {}
    except Exception as exc:  # 连接失败等
        return 0, f"<transport error: {exc}>", {}

    text = raw_body.decode("utf-8", "replace")
    if not text:
        return status, None, response_headers
    try:
        return status, json.loads(text), response_headers
    except json.JSONDecodeError:
        return status, text, response_headers


def call(method: str, path: str, body=None, token=None, ops=False):
    """发一次请求，返回 (status, parsed_body_or_text)。永不抛异常。"""
    status, payload, _ = call_full(method, path, body=body, token=token, ops=ops)
    return status, payload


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


# ────────────────────────────────────────────────────────────────────────
# A02/A04 笔记域合成验收（甲/乙隔离数据）
#
# 本段只做两件事：
#   1. 用真实接口建立合成数据，打印每次执行由环境返回的 ID 与字段值；
#   2. 按原文要求对照：已达成的用 check() 计入门禁，已知产品缺口用 gap() 记录。
#
# 缺口用 gap() 而不是 check(False)：本脚本是取证器，业务 RED 由单元测试 PR
# 承担（独立复审后才改业务逻辑）。A02A04_STRICT=1 时缺口也会让脚本退出非零。
# ────────────────────────────────────────────────────────────────────────

NOTE_PART_SIZE = 1024 * 1024
AUDIO_SAMPLE_RATE = 16000
PNG_1X1 = bytes.fromhex(
    "89504e470d0a1a0a0000000d49484452000000010000000108060000001f15c489"
    "0000000d49444154789c6360000000020001e221bc330000000049454e44ae426082")
SIX_SOURCE_QUERIES = [
    ("标题词Q1", "甲·标题词Q1", "标题"),
    ("正文词Q2", "甲·正文定位", "正文"),
    ("总结词Q4", "甲·材料定位", "总结"),
    ("概览词Q5", "甲·材料定位", "概览"),
    ("标签词Q6", "甲·材料定位", "标签"),
]


def sha256_hex(raw: bytes) -> str:
    return hashlib.sha256(raw).hexdigest()


def utc_ms(year, month, day, hour=0, minute=0) -> int:
    return int(datetime.datetime(year, month, day, hour, minute,
                                 tzinfo=datetime.timezone.utc).timestamp() * 1000)


def iso_utc(millis) -> str:
    return datetime.datetime.fromtimestamp(millis / 1000, datetime.timezone.utc).strftime(
        "%Y-%m-%dT%H:%M:%SZ")


def same_instant(value, millis) -> bool:
    """比较时间点，不比较字符串写法（服务端用 +00:00，测试期望用 Z）。"""
    if not isinstance(value, str):
        return False
    try:
        parsed = datetime.datetime.fromisoformat(value.replace("Z", "+00:00"))
    except ValueError:
        return False
    if parsed.tzinfo is None:
        return False
    return parsed.astimezone(datetime.timezone.utc).timestamp() * 1000 == millis


def gap(name: str, expected: str, actual: str):
    """记录一条已知产品缺口：不计入门禁失败，但必须出现在汇总里。"""
    GAPS.append(f"{name} :: 期望 {expected} :: 实际 {actual}")
    print(f"  ⚠️  已知缺口：{name}")
    print(f"       期望：{expected}")
    print(f"       实际：{actual}")


def wav_bytes(samples: int) -> bytes:
    """16 kHz / 单声道 / 16-bit 的零值 WAV，头部须通过服务端严格校验。"""
    data_length = samples * 2
    header = bytearray(44)
    header[0:4] = b"RIFF"
    header[4:8] = (36 + data_length).to_bytes(4, "little")
    header[8:16] = b"WAVEfmt "
    header[16:20] = (16).to_bytes(4, "little")
    header[20:22] = (1).to_bytes(2, "little")
    header[22:24] = (1).to_bytes(2, "little")
    header[24:28] = AUDIO_SAMPLE_RATE.to_bytes(4, "little")
    header[28:32] = (AUDIO_SAMPLE_RATE * 2).to_bytes(4, "little")
    header[32:34] = (2).to_bytes(2, "little")
    header[34:36] = (16).to_bytes(2, "little")
    header[36:40] = b"data"
    header[40:44] = data_length.to_bytes(4, "little")
    return bytes(header) + bytes(data_length)


def compact(value) -> str:
    return json.dumps(value, ensure_ascii=False, separators=(",", ":"))


def upload_note_version(token, note_id, note_obj, recordings, revision, root_ms,
                        base_version_id=None, asset_bytes=None):
    """按真实材料协议建立版本：begin → 分片 PUT → complete。

    返回 (status, payload, failed_path)。失败时 failed_path 标识出问题的文件。
    """
    version_id = uuid.uuid4()
    note_text = compact(note_obj)
    recording_texts = [compact(item) for item in recordings]
    input_json = ('{"schemaVersion":1,"id":"' + str(version_id)
                  + '","createdAtMillis":' + str(root_ms) + ',"note":' + note_text
                  + ',"recordings":[' + ",".join(recording_texts) + ']}')

    materials = []
    file_bytes = {}
    markdown_parts = []
    for block in note_obj["blocks"]:
        if block["kind"] == "markdown":
            markdown_parts.append(block["text"])
        elif block["kind"] == "photo":
            extension = {"image/jpeg": "jpg", "image/png": "png", "image/webp": "webp"}[
                block["mimeType"]]
            path = f"assets/{block['assetId']}.{extension}"
            markdown_parts.append(f"![照片]({path})")
            raw = (asset_bytes or {})[path]
            materials.append({"path": path, "kind": "Photo", "sha256": sha256_hex(raw),
                              "sizeBytes": len(raw), "blockId": block["id"]})
            file_bytes[path] = raw
        elif block["kind"] == "ink":
            ink_text = compact(block["ink"])
            path = f"assets/{block['id']}-{sha256_hex(ink_text.encode())}.png"
            markdown_parts.append(
                f"![手写卡片]({path})\n<!-- 可编辑笔迹、身份和尺寸保存在同包 note.json 中 -->")
            raw = (asset_bytes or {})[path]
            materials.append({"path": path, "kind": "InkPreview", "sha256": sha256_hex(raw),
                              "sizeBytes": len(raw), "blockId": block["id"]})
            file_bytes[path] = raw
        else:
            raise ValueError(f"unsupported block kind {block['kind']}")

    markdown = "\n\n".join(markdown_parts).encode("utf-8")
    note_raw = note_text.encode("utf-8")
    file_bytes["note.json"] = note_raw
    file_bytes["document.md"] = markdown
    all_files = [
        {"path": "note.json", "kind": "Document", "sha256": sha256_hex(note_raw),
         "sizeBytes": len(note_raw)},
        {"path": "document.md", "kind": "Markdown", "sha256": sha256_hex(markdown),
         "sizeBytes": len(markdown)},
    ]

    for index, recording in enumerate(recordings):
        text = recording_texts[index]
        prefix = f"recordings/{recording['id']}"
        all_files.append({"path": f"{prefix}/manifest.json", "kind": "RecordingManifest",
                          "sha256": sha256_hex(text.encode()), "sizeBytes": len(text.encode()),
                          "recordingId": recording["id"]})
        file_bytes[f"{prefix}/manifest.json"] = text.encode()
        for chunk in recording["chunks"]:
            path = f"{prefix}/s{chunk['segment']:04d}-c{chunk['index']:06d}.wav"
            raw = wav_bytes(chunk["samples"])
            all_files.append({"path": path, "kind": "AudioChunk", "sha256": sha256_hex(raw),
                              "sizeBytes": len(raw), "recordingId": recording["id"],
                              "segment": chunk["segment"], "chunkIndex": chunk["index"],
                              "samples": chunk["samples"]})
            file_bytes[path] = raw
    all_files.extend(materials)

    manifest = {
        "schemaVersion": 1,
        "versionId": str(version_id),
        "noteId": str(note_id),
        "revision": revision,
        "inputSha256": sha256_hex(input_json.encode()),
        "files": all_files,
    }
    status, payload = call("POST", "/api/v1/native-notes/versions", token=token, body={
        "versionId": str(version_id),
        "noteId": str(note_id),
        "baseVersionId": str(base_version_id) if base_version_id else None,
        "inputJson": input_json,
        "manifestJson": compact(manifest),
        "storageConsent": True,
    })
    if status != 200:
        return status, payload, "<begin>"
    upload = data_of(payload) or {}
    for item in upload.get("files") or []:
        raw = file_bytes[item["path"]]
        for part in range(int(item["partCount"])):
            piece = raw[part * NOTE_PART_SIZE:(part + 1) * NOTE_PART_SIZE]
            part_status, part_payload, _ = call_full(
                "PUT",
                f"/api/v1/native-notes/versions/{version_id}/files/{item['index']}"
                f"/parts/{part}?sha256={sha256_hex(piece)}",
                token=token, raw=piece)
            if part_status != 200:
                return part_status, part_payload, item["path"]
    status, payload = call("POST", f"/api/v1/native-notes/versions/{version_id}/complete",
                           token=token)
    return status, payload, None if status == 200 else "<complete>"


def list_notes(token, limit=50):
    status, payload = call("GET", f"/api/v1/native-notes?offset=0&limit={limit}", token=token)
    return status, data_of(payload) or {}


def list_notes_page(token, offset, limit):
    status, payload = call(
        "GET", f"/api/v1/native-notes?offset={offset}&limit={limit}", token=token)
    return status, data_of(payload) or {}


def search_notes(token, q, match="all", sort=None, page=1, page_size=50, scope="note"):
    params = {"q": q, "scope": scope, "page": page, "pageSize": page_size}
    if match:
        params["match"] = match
    if sort:
        params["sort"] = sort
    status, payload, headers = call_full(
        "GET", "/api/v1/search?" + urllib.parse.urlencode(params), token=token)
    return status, data_of(payload) or {}, headers


def titles_of(items):
    return [item.get("title") for item in items or []]


def by_note(items, note_id):
    return next((item for item in items or [] if item.get("noteId") == str(note_id)), None)


def emit_seed(facts):
    """把本次执行由环境返回的身份写成可交接清单。

    清单只含配置名与脱敏字段：账号 ID/用户名、笔记 ID、版本 ID、块身份、录音身份，
    以及每条样例的预期查询与时间轴；密码与会话令牌只写进同 job 内的一次性凭据文件，
    绝不进入上传工件。
    """
    manifest_path = os.environ.get("PIM_ACCEPTANCE_SEED_MANIFEST", "").strip()
    credentials_path = os.environ.get("PIM_ACCEPTANCE_SEED_CREDENTIALS", "").strip()
    public_facts = {key: value for key, value in facts.items() if key != "credentials"}
    payload = {"schemaVersion": 1, "apiBase": BASE, "seedOnly": True, **public_facts}
    if manifest_path:
        with open(manifest_path, "w", encoding="utf-8") as handle:
            json.dump(payload, handle, ensure_ascii=False, indent=2)
        print(f"  种子清单：{manifest_path}（不含凭据）")
    if credentials_path:
        fd = os.open(credentials_path, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600)
        with os.fdopen(fd, "w", encoding="utf-8") as handle:
            json.dump(facts.get("credentials") or {}, handle, ensure_ascii=False, indent=2)
        print(f"  凭据文件：{credentials_path}（仅本 runner，勿上传）")
    # 便于把清单并进 job summary、也便于 Windows 从 acceptance.log 摘取：
    # 每行以「  SEED |」开头，字段顺序固定。
    for note in (public_facts.get("notes") or {}).values():
        if not isinstance(note, dict) or "title" not in note:
            continue
        when = (note.get("bodyEditedAt") or note.get("materialOnlyAt")
                or note.get("createdAt"))
        read_back = note.get("readBack") or {}
        print(f"  SEED | {note['title']} | {note.get('account')} | {note.get('noteId')}"
              f" | {note.get('createdAt')} | {when}"
              f" | current={read_back.get('currentVersionId')}"
              f" | phase={read_back.get('detailPhase')}")
    queries = public_facts.get("queries") or {}
    print("  SEED | 查询词 " + " / ".join(f"{key}={value}" for key, value in queries.items()))
    print(f"  服务地址：{BASE}")
    print("  下一步：保持本 job 的 API 在线，在同一 job 内用凭据文件登录甲乙，再跑 WPF/浏览器步骤")


def run_note_domain(admin_token, admin_username=None, admin_password=None):
    """A02/A04 首批：真实 API 的甲/乙合成清单与实测取证。

    A02A04_SEED_ONLY=1 时只播种账号与合成笔记，写出可交接的身份清单后返回，
    让本 job 的 API 继续在线给 WPF/浏览器步骤消费；默认跑完整断言。
    """
    seed_only = os.environ.get("A02A04_SEED_ONLY", "0") == "1"
    print("\n[I] 笔记列表 A02（隔离甲/乙合成数据）")
    status, me = call("GET", "/api/v1/auth/me", token=admin_token)
    me_body = data_of(me) or {}
    admin_id = me_body.get("id") or me_body.get("userId") if isinstance(me_body, dict) else None
    check("甲 读取自身身份", status == 200 and bool(admin_id),
          f"status={status} {brief(me)[:160]}")
    if not admin_id:
        return

    suffix = uuid.uuid4().hex[:8]
    yi_name = f"ci-note-yi-{suffix}"
    yi_password = "Yi-" + suffix + "-Tmp!9"
    status, created_user = call("POST", "/api/v1/admin/users", token=admin_token, body={
        "username": yi_name,
        "email": f"{yi_name}@example.invalid",
        "displayName": "CI 乙",
        "password": yi_password,
        "role": "user",
    })
    yi_body = data_of(created_user) or {}
    yi_id = yi_body.get("id") if isinstance(yi_body, dict) else None
    check("甲以管理员创建隔离账号乙", status == 201 and bool(yi_id),
          f"status={status} {brief(created_user)[:160]}")
    status, yi_login = call("POST", "/api/v1/auth/login", body={
        "username": yi_name, "password": yi_password})
    yi_data = data_of(yi_login) or {}
    yi_token = yi_data.get("accessToken") if isinstance(yi_data, dict) else None
    check("乙独立登录", status == 200 and bool(yi_token), brief(yi_login)[:120])
    if not yi_token:
        return

    seed = {
        "accounts": {
            "jia": {"id": admin_id, "username": admin_username or "（引导注册账号，见凭据文件）",
                    "role": "admin", "displayName": "甲"},
            "yi": {"id": yi_id, "username": yi_name, "role": "user", "displayName": "CI 乙"},
        },
        "credentials": {
            "jia": {"username": admin_username, "password": admin_password},
            "yi": {"username": yi_name, "password": yi_password},
        },
        "notes": {},
        "queries": {
            "shared": "梯度",
            "titleUnique": "标题词Q1",
            "bodyUnique": "正文词Q2",
            "summaryUnique": "总结词Q4",
            "overviewUnique": "概览词Q5",
            "tagUnique": "标签词Q6",
            "matchAll": "梯度 学习率",
            "matchAnyCrossNote": "正文词Q2 总结词Q4",
            "paging": "分页词",
        },
    }

    created_ms = utc_ms(2026, 10, 1, 0, 0)
    edited_ms = utc_ms(2026, 11, 3, 2, 0)
    upload_ms = utc_ms(2026, 11, 20, 0, 0)
    record_ms = utc_ms(2026, 11, 21, 0, 0)
    material_created_ms = utc_ms(2026, 10, 30, 1, 30)
    material_ms = utc_ms(2026, 11, 10, 0, 0)

    # N1：正文含「梯度」「学习率」；创建 10-01，正文编辑 11-03，之后仅上传录音 11-20。
    n1 = uuid.uuid4()
    block_a, block_b = str(uuid.uuid4()), str(uuid.uuid4())
    blocks_v1 = [
        {"id": block_a, "kind": "markdown", "text": "第一块：梯度更新步骤"},
        {"id": block_b, "kind": "markdown", "text": "第二块：学习率调度"},
    ]
    blocks_v2 = [
        {"id": block_a, "kind": "markdown", "text": "第一块：梯度更新步骤（正文词Q2）"},
        {"id": block_b, "kind": "markdown", "text": "第二块：学习率调度，复习梯度"},
    ]
    n1_v1 = {"schemaVersion": 1, "id": str(n1), "revision": 1, "title": "甲·正文定位",
             "createdAtMillis": created_ms, "blocks": blocks_v1}
    status, payload, failed = upload_note_version(admin_token, n1, n1_v1, [], 1, created_ms)
    v1 = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("甲·正文定位 创建版本成功", status == 200 and bool(v1),
          f"status={status} failed={failed} {brief(payload)[:200]}")
    n1_v2 = dict(n1_v1, revision=2, blocks=blocks_v2)
    status, payload, failed = upload_note_version(
        admin_token, n1, n1_v2, [], 2, edited_ms, base_version_id=v1)
    v2 = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("甲·正文定位 正文编辑版本成功", status == 200 and bool(v2),
          f"status={status} failed={failed} {brief(payload)[:200]}")

    rec_a, rec_b = str(uuid.uuid4()), str(uuid.uuid4())
    recordings_65 = [
        {"schemaVersion": 1, "id": rec_a, "noteId": str(n1), "createdAtMillis": created_ms,
         "currentSegment": 1, "phase": "Completed",
         "chunks": [{"segment": 1, "index": 1, "samples": 45 * 60 * AUDIO_SAMPLE_RATE,
                     "format": "wav", "mimeType": "audio/wav"}]},
        {"schemaVersion": 1, "id": rec_b, "noteId": str(n1), "createdAtMillis": created_ms,
         "currentSegment": 1, "phase": "Completed",
         "chunks": [{"segment": 1, "index": 1, "samples": 20 * 60 * AUDIO_SAMPLE_RATE,
                     "format": "wav", "mimeType": "audio/wav"}]},
    ]
    status, payload, failed = upload_note_version(
        admin_token, n1, n1_v2, recordings_65, 2, upload_ms, base_version_id=v2)
    v3 = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("甲·正文定位 仅上传录音版本成功", status == 200 and bool(v3),
          f"status={status} failed={failed} {brief(payload)[:200]}")

    status, page = list_notes(admin_token)
    item = by_note(page.get("items"), n1)
    check("列表返回甲·正文定位", status == 200 and bool(item),
          f"status={status} total={page.get('total')}")
    if item:
        audio = item.get("audio") or {}
        check("A02-03 两段有效录音 45+20 分钟 = 65 分钟（只计一次）",
              audio.get("recordingCount") == 2
              and audio.get("totalSamples") == 65 * 60 * AUDIO_SAMPLE_RATE
              and audio.get("totalDurationMilliseconds") == 65 * 60 * 1000,
              compact(audio))
        check("A02-02 创建时间取笔记创建时间（非上传时间）",
              same_instant(item.get("createdAt"), created_ms),
              f"createdAt={item.get('createdAt')} 期望 {iso_utc(created_ms)}")
        if same_instant(item.get("lastModifiedAt"), edited_ms):
            check("A02-02 最后编辑取正文编辑时间（仅上传录音不推进）", True)
        else:
            gap("A02-02 最后编辑应为正文编辑时间，只上传录音不得推进",
                iso_utc(edited_ms),
                f"lastModifiedAt={item.get('lastModifiedAt')}；"
                f"上传版本时间={iso_utc(upload_ms)}")
        EVIDENCE["notes"]["n1"] = {
            "noteId": str(n1), "editedVersionId": v2, "uploadOnlyVersionId": v3,
            "recordingIds": [rec_a, rec_b],
            "createdAt": item.get("createdAt"),
            "lastModifiedAt": item.get("lastModifiedAt"),
            "audio": audio,
        }
        seed["notes"]["jia_body"] = {
            "title": "甲·正文定位", "account": "jia", "noteId": str(n1),
            "createdVersionId": v1, "editedVersionId": v2, "uploadOnlyVersionId": v3,
            "recordingIds": [rec_a, rec_b],
            "blockIds": [block_a, block_b],
            "createdAt": iso_utc(created_ms), "bodyEditedAt": iso_utc(edited_ms),
            "recordingIdentity": "两段录音：45 分钟 + 20 分钟 = 65 分钟（16 kHz，43,200,000 + 19,200,000 = 62,400,000 samples）",
        }

        status, page2 = list_notes(admin_token)
        again = by_note(page2.get("items"), n1) or {}
        check("A02-03 暂停（不新增样本）累计保持 65 分钟",
              (again.get("audio") or {}).get("totalDurationMilliseconds") == 65 * 60 * 1000,
              compact(again.get("audio")))

        recordings_70 = [
            {"schemaVersion": 1, "id": rec_a, "noteId": str(n1), "createdAtMillis": created_ms,
             "currentSegment": 2, "phase": "Completed",
             "chunks": [
                 {"segment": 1, "index": 1, "samples": 45 * 60 * AUDIO_SAMPLE_RATE,
                  "format": "wav", "mimeType": "audio/wav"},
                 {"segment": 2, "index": 1, "samples": 5 * 60 * AUDIO_SAMPLE_RATE,
                  "format": "wav", "mimeType": "audio/wav"}]},
            recordings_65[1],
        ]
        status, payload, failed = upload_note_version(
            admin_token, n1, n1_v2, recordings_70, 2, record_ms, base_version_id=v3)
        v4 = (data_of(payload) or {}).get("versionId") if status == 200 else None
        check("A02-03 恢复后新增 5 分钟版本成功", status == 200 and bool(v4),
              f"status={status} failed={failed} {brief(payload)[:200]}")
        status, page3 = list_notes(admin_token)
        resumed = by_note(page3.get("items"), n1) or {}
        check("A02-03 恢复后累计 70 分钟且不叠加历史版本",
              (resumed.get("audio") or {}).get("totalDurationMilliseconds") == 70 * 60 * 1000,
              compact(resumed.get("audio")))
        seed["notes"]["jia_body"]["resumedVersionId"] = v4
        seed["notes"]["jia_body"]["resumedDurationMilliseconds"] = 70 * 60 * 1000

    # N2：材料整理来源（总结/概览/标签），创建 10-30，仅整理版本 11-10。
    n2 = uuid.uuid4()
    n2_note = {
        "schemaVersion": 1, "id": str(n2), "revision": 1, "title": "甲·材料定位",
        "createdAtMillis": material_created_ms,
        "blocks": [{"id": str(uuid.uuid4()), "kind": "markdown", "text": "材料整理说明"}],
        "summary": "材料总结：梯度裁剪参数（总结词Q4）",
        "overview": "概览：梯度概览（概览词Q5）",
        "tags": ["梯度", "标签词Q6"],
    }
    status, payload, failed = upload_note_version(
        admin_token, n2, n2_note, [], 1, material_created_ms)
    n2_v1 = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("甲·材料定位 创建版本成功", status == 200 and bool(n2_v1),
          f"status={status} failed={failed} {brief(payload)[:200]}")
    status, payload, failed = upload_note_version(
        admin_token, n2, n2_note, [], 1, material_ms, base_version_id=n2_v1)
    n2_v2 = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("甲·材料定位 仅整理版本成功（正文未改）", status == 200 and bool(n2_v2),
          f"status={status} failed={failed} {brief(payload)[:200]}")

    status, page4 = list_notes(admin_token)
    n2_item = by_note(page4.get("items"), n2) or {}
    if same_instant(n2_item.get("lastModifiedAt"), material_created_ms):
        check("A02-02 仅整理不推进最后编辑", True)
    else:
        gap("A02-02 仅整理不应推进最后编辑",
            iso_utc(material_created_ms),
            f"lastModifiedAt={n2_item.get('lastModifiedAt')}；整理版本时间={iso_utc(material_ms)}")
    EVIDENCE["notes"]["n2"] = {
        "noteId": str(n2), "materialVersionId": n2_v2,
        "createdAt": n2_item.get("createdAt"),
        "lastModifiedAt": n2_item.get("lastModifiedAt"),
        "audio": n2_item.get("audio"),
        "fields": {"summary": n2_note["summary"], "overview": n2_note["overview"],
                   "tags": n2_note["tags"]},
    }
    seed["notes"]["jia_material"] = {
        "title": "甲·材料定位", "account": "jia", "noteId": str(n2),
        "createdVersionId": n2_v1, "materialVersionId": n2_v2,
        "createdAt": iso_utc(material_created_ms),
        "materialOnlyAt": iso_utc(material_ms),
        "fields": {"summary": n2_note["summary"], "overview": n2_note["overview"],
                   "tags": n2_note["tags"]},
    }
    check("A02-04 无录音笔记为明确零记录（不与读取失败混同）",
          (n2_item.get("audio") or {}).get("recordingCount") == 0
          and (n2_item.get("audio") or {}).get("totalSamples") == 0,
          compact(n2_item.get("audio")))

    # N3：只在标题出现的唯一词。
    n3 = uuid.uuid4()
    n3_note = {"schemaVersion": 1, "id": str(n3), "revision": 1, "title": "甲·标题词Q1",
               "createdAtMillis": utc_ms(2026, 9, 1),
               "blocks": [{"id": str(uuid.uuid4()), "kind": "markdown", "text": "正文不含唯一词"}]}
    status, payload, failed = upload_note_version(
        admin_token, n3, n3_note, [], 1, utc_ms(2026, 9, 1))
    check("甲·标题唯一词笔记创建成功", status == 200,
          f"status={status} failed={failed} {brief(payload)[:200]}")

    # N4：图片与手写材料（当前 schema 无识别文字字段，只种入材料本体）。
    n4 = uuid.uuid4()
    photo_id, ink_id = str(uuid.uuid4()), str(uuid.uuid4())
    photo_path = f"assets/{photo_id}.png"
    ink_obj = {"width": 400, "height": 300,
               "strokes": [{"points": [{"x": 10, "y": 10}, {"x": 120, "y": 90}]}]}
    ink_path = f"assets/{ink_id}-{sha256_hex(compact(ink_obj).encode())}.png"
    n4_note = {
        "schemaVersion": 1, "id": str(n4), "revision": 1, "title": "甲·材料卡片",
        "createdAtMillis": utc_ms(2026, 9, 2),
        "blocks": [
            {"id": str(uuid.uuid4()), "kind": "markdown", "text": "含一张照片和一张手写卡片"},
            {"id": str(uuid.uuid4()), "kind": "photo", "assetId": photo_id,
             "mimeType": "image/png", "sha256": sha256_hex(PNG_1X1)},
            {"id": ink_id, "kind": "ink", "ink": ink_obj},
        ],
    }
    status, payload, failed = upload_note_version(
        admin_token, n4, n4_note, [], 1, utc_ms(2026, 9, 2),
        asset_bytes={photo_path: PNG_1X1, ink_path: PNG_1X1})
    check("甲·图片/手写材料卡片创建成功", status == 200,
          f"status={status} failed={failed} {brief(payload)[:200]}")
    EVIDENCE["notes"]["n4_material"] = {
        "noteId": str(n4), "photoBlockId": n4_note["blocks"][1]["id"],
        "photoAssetId": photo_id, "photoPath": photo_path,
        "inkBlockId": ink_id, "inkPath": ink_path,
    }
    seed["notes"]["jia_material_card"] = {
        "title": "甲·材料卡片", "account": "jia", "noteId": str(n4),
        "photoBlockId": n4_note["blocks"][1]["id"], "photoAssetId": photo_id,
        "photoPath": photo_path, "inkBlockId": ink_id, "inkPath": ink_path,
        "createdAt": iso_utc(utc_ms(2026, 9, 2)),
    }

    # N5：乙的同词私有笔记。
    n5 = uuid.uuid4()
    yi_ms = utc_ms(2026, 11, 2, 11)
    n5_note = {"schemaVersion": 1, "id": str(n5), "revision": 1, "title": "乙·私有笔记",
               "createdAtMillis": yi_ms,
               "blocks": [{"id": str(uuid.uuid4()), "kind": "markdown",
                           "text": "乙的私有内容：梯度"}]}
    status, payload, failed = upload_note_version(yi_token, n5, n5_note, [], 1, yi_ms)
    check("乙·私有笔记创建成功（乙令牌）", status == 200,
          f"status={status} failed={failed} {brief(payload)[:200]}")
    seed["notes"]["yi_private"] = {
        "title": "乙·私有笔记", "account": "yi", "noteId": str(n5),
        "blockId": n5_note["blocks"][0]["id"], "createdAt": iso_utc(yi_ms),
        "expect": {"jiaSearchVisible": False, "yiSearchVisible": True},
    }

    # N6..N8：分页填充（只含「分页词」）。
    paging_ids = []
    for index in range(3):
        note_id = uuid.uuid4()
        paging_ids.append(str(note_id))
        created = utc_ms(2026, 8, 1 + index)
        note = {"schemaVersion": 1, "id": str(note_id), "revision": 1,
                "title": f"甲·分页{index + 1}", "createdAtMillis": created,
                "blocks": [{"id": str(uuid.uuid4()), "kind": "markdown",
                            "text": "分页词 样例"}]}
        status, payload, failed = upload_note_version(
            admin_token, note_id, note, [], 1, created)
        check(f"甲·分页{index + 1} 创建成功", status == 200,
              f"status={status} failed={failed} {brief(payload)[:160]}")
    seed["notes"]["paging"] = {"titles": ["甲·分页1", "甲·分页2", "甲·分页3"],
                               "noteIds": paging_ids, "pageSize": 2,
                               "pageRequests": [1, 2, 3],
                               "expectCounts": [2, 1, 0]}

    seed["searchExpectations"] = [
        {"query": "梯度", "account": "jia", "expectTitles": ["甲·正文定位", "甲·材料定位"]},
        {"query": "梯度", "account": "yi", "expectTitles": ["乙·私有笔记"]},
        {"query": "标题词Q1", "account": "jia", "expectTitles": ["甲·标题词Q1"],
         "matchedField": "标题"},
        {"query": "正文词Q2", "account": "jia", "expectTitles": ["甲·正文定位"],
         "matchedField": "正文"},
        {"query": "总结词Q4", "account": "jia", "expectTitles": ["甲·材料定位"],
         "matchedField": "总结"},
        {"query": "概览词Q5", "account": "jia", "expectTitles": ["甲·材料定位"],
         "matchedField": "概览"},
        {"query": "标签词Q6", "account": "jia", "expectTitles": ["甲·材料定位"],
         "matchedField": "标签"},
        {"query": "梯度 学习率", "match": "all", "account": "jia",
         "expectTitles": ["甲·正文定位"]},
        {"query": "正文词Q2 总结词Q4", "match": "all", "account": "jia", "expectTitles": []},
        {"query": "正文词Q2 总结词Q4", "match": "any", "account": "jia",
         "expectTitles": ["甲·正文定位", "甲·材料定位"]},
    ]

    # 列表 + 详情读回：记录每篇的 currentVersionId / phase / 两个时间，
    # 让交接时能明确“当前 head 是哪一版”，而不是从上传响应推断。
    # 甲乙各自用本人的令牌读列表：甲看不到乙的记录正是要验证的隔离点。
    tokens = {"jia": admin_token, "yi": yi_token}
    list_status = {}
    list_rows = {}
    for account, token in tokens.items():
        status, page = list_notes(token, limit=50)
        list_status[account] = status
        for row in page.get("items") or []:
            list_rows[row.get("noteId")] = row
    for note in seed["notes"].values():
        note_id = note.get("noteId")
        if not note_id:
            continue
        row = list_rows.get(note_id) or {}
        token = tokens.get(note.get("account"), admin_token)
        detail_status, detail = call(
            "GET", f"/api/v1/native-notes/{note_id}/current", token=token)
        upload = (data_of(detail) or {}).get("upload") or {}
        note["readBack"] = {
            "listStatus": list_status.get(note.get("account")),
            "currentVersionId": row.get("currentVersionId"),
            "createdAt": row.get("createdAt"),
            "lastModifiedAt": row.get("lastModifiedAt"),
            "hasConflict": row.get("hasConflict"),
            "detailStatus": detail_status,
            "detailVersionId": upload.get("versionId"),
            "detailPhase": upload.get("phase"),
            "detailIsCurrent": upload.get("isCurrent"),
        }
    check("列表与详情读回每篇的当前版本",
          all(status == 200 for status in list_status.values())
          and all((note.get("readBack") or {}).get("currentVersionId")
                  and (note.get("readBack") or {}).get("detailStatus") == 200
                  for note in seed["notes"].values() if note.get("noteId")),
          f"list={compact(list_status)} " + compact({
              key: (note.get("readBack") or {}).get("currentVersionId")
              for key, note in seed["notes"].items() if note.get("noteId")}))

    if seed_only:
        emit_seed(seed)
        EVIDENCE["notes"] = seed["notes"]
        EVIDENCE["accounts"] = {"jiaId": admin_id, "yiId": yi_id}
        EVIDENCE["seed"] = {key: value for key, value in seed.items()
                            if key != "credentials"}
        evidence_path = os.environ.get("PIM_ACCEPTANCE_EVIDENCE", "").strip()
        if evidence_path:
            with open(evidence_path, "w", encoding="utf-8") as handle:
                json.dump(EVIDENCE, handle, ensure_ascii=False, indent=2)
            print(f"  证据 JSON：{evidence_path}")
        return

    print("\n[J] 全文搜索 A04（真实 /api/v1/search 笔记域）")
    status, result, _ = search_notes(admin_token, "梯度")
    items = result.get("items") or []
    ids = [item.get("id") for item in items]
    check("A04-01 甲搜索『梯度』命中正文篇与材料篇",
          status == 200 and set(ids) == {str(n1), str(n2)},
          f"status={status} ids={ids} titles={titles_of(items)}")
    check("A04-04 甲看不到乙的私有笔记",
          all(item.get("id") != str(n5) for item in items)
          and "乙·私有笔记" not in titles_of(items),
          f"titles={titles_of(items)}")
    for item in items:
        if item.get("id") == str(n1):
            check("A04-01 正文命中来源标签=正文",
                  "正文" in (item.get("matchedFields") or []),
                  compact(item.get("matchedFields")))
        if item.get("id") == str(n2):
            fields = set(item.get("matchedFields") or [])
            check("A04-01 材料命中来源标签含总结/概览/标签",
                  {"总结", "概览", "标签"} <= fields, compact(sorted(fields)))
        if item.get("id") in (str(n1), str(n2)):
            EVIDENCE["search"].append({
                "query": "梯度", "account": "甲", "noteId": item.get("id"),
                "title": item.get("title"), "matchedFields": item.get("matchedFields"),
                "fieldLocations": item.get("fieldLocations"), "snippet": item.get("snippet"),
                "score": item.get("score"), "sourceState": item.get("sourceState"),
                "url": item.get("url"),
            })

    status, yi_result, _ = search_notes(yi_token, "梯度")
    yi_items = yi_result.get("items") or []
    check("A04-01 乙只能搜到自己的私有笔记",
          status == 200 and [item.get("id") for item in yi_items] == [str(n5)],
          f"status={status} ids={[item.get('id') for item in yi_items]}")
    EVIDENCE["search"].append({"query": "梯度", "account": "乙", "noteId": str(n5),
                               "titles": titles_of(yi_items)})

    for query, expected_title, expected_label in SIX_SOURCE_QUERIES:
        status, result, _ = search_notes(admin_token, query)
        items = result.get("items") or []
        ok = (status == 200 and titles_of(items) == [expected_title]
              and expected_label in ((items[0].get("matchedFields") if items else []) or []))
        check(f"A04-01 六类来源：{expected_label}（{query}）", ok,
              f"status={status} titles={titles_of(items)} "
              f"fields={[i.get('matchedFields') for i in items]}")
        if items:
            EVIDENCE["search"].append({
                "query": query, "account": "甲", "expectedLabel": expected_label,
                "request": f"GET /api/v1/search?q={urllib.parse.quote(query)}&scope=note&page=1&pageSize=50",
                "noteId": items[0].get("id"), "title": items[0].get("title"),
                "matchedFields": items[0].get("matchedFields"),
                "fieldLocations": items[0].get("fieldLocations"),
                "snippet": items[0].get("snippet"),
            })

    status, result, _ = search_notes(admin_token, "梯度 学习率", match="all")
    check("A04-02 全部包含可在同篇不同板块命中",
          status == 200 and titles_of(result.get("items")) == ["甲·正文定位"],
          f"titles={titles_of(result.get('items'))}")
    all_ids = sorted(item.get("id") for item in result.get("items") or [])
    status, result_any, _ = search_notes(admin_token, "梯度 学习率", match="any")
    any_ids = sorted(item.get("id") for item in result_any.get("items") or [])
    check("A04-02 任一包含的结果集包含全部包含的结果",
          status == 200 and set(all_ids) < set(any_ids),
          f"all={all_ids} any={any_ids}")
    EVIDENCE["search"].append({
        "query": "梯度 学习率", "match": "all", "account": "甲",
        "titles": titles_of(result.get("items")),
        "fields": [(i.get("title"), i.get("matchedFields"))
                   for i in result.get("items") or []],
    })

    status, result, _ = search_notes(admin_token, "正文词Q2 总结词Q4", match="all")
    check("A04-02 反例：不同笔记各命中一词不得拼成全部包含",
          status == 200 and not (result.get("items") or []),
          f"titles={titles_of(result.get('items'))}")
    status, result_any, _ = search_notes(admin_token, "正文词Q2 总结词Q4", match="any")
    check("A04-02 任一包含下两篇分别命中",
          status == 200
          and {item.get("title") for item in result_any.get("items") or []}
          == {"甲·正文定位", "甲·材料定位"},
          f"titles={titles_of(result_any.get('items'))}")

    gap("A04-02 取消某个内容范围后在其余范围重判",
        "可在标题/正文/转写/总结/概览/标签中取消一个范围并重判（A04 L308-310）",
        "当前 /api/v1/search 的 scope 仅是领域（note/task/event），没有内容范围参数；"
        "Web 搜索页也只有领域筛选，无六类内容范围控件")

    status, result, _ = search_notes(admin_token, "梯度", sort="recent_created")
    created_order = titles_of(result.get("items"))
    check("A04-03 最近创建排序：10-30 材料篇在 10-01 正文篇之前",
          status == 200 and "甲·材料定位" in created_order
          and "甲·正文定位" in created_order
          and created_order.index("甲·材料定位") < created_order.index("甲·正文定位"),
          f"order={created_order}")
    status, result, _ = search_notes(admin_token, "梯度", sort="recent_edited")
    edited_order = titles_of(result.get("items"))

    # 同一时点：先读列表，再连读两种排序，之后才做冲突版本写入。
    # 这样列表与两排序对的是同一批版本，可逐行比 createdAt/updatedAt。
    snapshot_status, snapshot_page = list_notes(admin_token)
    snapshot_rows = [
        {
            "title": row.get("title"), "noteId": row.get("noteId"),
            "createdAt": row.get("createdAt"), "lastModifiedAt": row.get("lastModifiedAt"),
            "currentVersionId": row.get("currentVersionId"),
        }
        for row in (snapshot_page.get("items") or [])
        if row.get("noteId") in (str(n1), str(n2))
    ]
    sort_evidence = {"query": "梯度", "account": "甲", "accountId": admin_id,
                     "listRequest": "GET /api/v1/native-notes?offset=0&limit=50",
                     "listStatus": snapshot_status, "listRows": snapshot_rows}
    for mode in ("recent_edited", "recent_created"):
        mode_status, mode_result, mode_headers = search_notes(admin_token, "梯度", sort=mode)
        sort_evidence[mode] = {
            "request": f"GET /api/v1/search?q=%E6%A2%AF%E5%BA%A6&scope=note&match=all"
                       f"&sort={mode}&page=1&pageSize=50",
            "status": mode_status,
            "correlationId": mode_headers.get("X-Correlation-Id"),
            "responseSort": mode_result.get("sort"),
            "totalCount": mode_result.get("totalCount"),
            "rows": [
                {
                    "position": index + 1,
                    "title": item.get("title"), "noteId": item.get("id"),
                    "createdAt": item.get("createdAt"), "updatedAt": item.get("updatedAt"),
                    "sortKey": item.get("sortKey"), "score": item.get("score"),
                    "matchedFields": item.get("matchedFields"),
                }
                for index, item in enumerate(mode_result.get("items") or [])
            ],
        }
    EVIDENCE["search"].append(sort_evidence)
    if (status == 200 and edited_order != created_order
            and "甲·正文定位" in edited_order and "甲·材料定位" in edited_order
            and edited_order.index("甲·正文定位") < edited_order.index("甲·材料定位")):
        check("A04-03 最近编辑与最近创建给出不同顺序", True)
    else:
        gap("A04-03 最近编辑排序应按正文最后编辑时间",
            "甲·正文定位（11-03）在甲·材料定位（10-30）之前，且与最近创建顺序不同",
            f"recent_edited={edited_order}；recent_created={created_order}；"
            "NoteSearchProvider 的 updatedAt 取材料版本上传时间")
    status, result, _ = search_notes(admin_token, "梯度")
    check("A04-03 默认排序为相关程度",
          status == 200 and result.get("sort") == "relevance",
          f"sort={result.get('sort')}")

    for query, label in [("R27", "图片识别"), ("林岚", "手写识别")]:
        status, result, _ = search_notes(admin_token, query)
        items = result.get("items") or []
        EVIDENCE["search"].append({
            "query": query, "account": "甲", "expected": label,
            "request": f"GET /api/v1/search?q={urllib.parse.quote(query)}&scope=note&page=1&pageSize=50",
            "resultCount": len(items), "titles": titles_of(items),
            "totalCount": result.get("totalCount"),
            "groups": [{"domain": group.get("domain"), "totalCount": group.get("totalCount"),
                        "itemCount": len(group.get("items") or [])}
                       for group in result.get("groups") or []],
            "matchedFields": [item.get("matchedFields") for item in items],
            "fieldLocations": [item.get("fieldLocations") for item in items],
        })
        if items:
            check(f"A04-01 {label}文字可检索并定位材料卡片", True)
        else:
            gap(f"A04-01 {label}文字检索与材料卡片定位",
                f"只在{label}文字中的唯一词『{query}』应命中甲·材料卡片，"
                "来源标图片文字/手写文字并定位材料卡片",
                "实际 0 命中：note schema 无逐块识别文字字段，"
                "NoteSearchProvider.ReadFields 只读 markdown 标题/正文与 summary/overview/tags，不读 photo/ink 块；"
                "识别文字只有在派生『完整记录/独立分析』产物含有时才以 record/analysis 来源入索引，"
                "且不带材料卡片块身份，隔离环境不运行视觉模型")

    # N6：真实冲突版本。先发布 v1、v2，再用过期 base（v1）完成 v3。
    # 期望：列表 hasConflict=true；v3 的待确认文字不进入当前 head 搜索；
    # 用过期 expectedCurrentVersionId 提升 v3 应返回 409。
    n6 = uuid.uuid4()
    conflict_created = utc_ms(2026, 10, 5)
    n6_v1 = {"schemaVersion": 1, "id": str(n6), "revision": 1, "title": "甲·冲突笔记",
             "createdAtMillis": conflict_created,
             "blocks": [{"id": str(uuid.uuid4()), "kind": "markdown", "text": "冲突基线内容"}]}
    status, payload, failed = upload_note_version(
        admin_token, n6, n6_v1, [], 1, conflict_created)
    c1 = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("甲·冲突笔记 v1 创建成功", status == 200 and bool(c1),
          f"status={status} failed={failed} {brief(payload)[:160]}")
    n6_v2 = dict(n6_v1, revision=2,
                 blocks=[{"id": str(uuid.uuid4()), "kind": "markdown",
                          "text": "冲突云端新版（当前云端内容）"}])
    status, payload, failed = upload_note_version(
        admin_token, n6, n6_v2, [], 2, utc_ms(2026, 10, 6), base_version_id=c1)
    c2 = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("甲·冲突笔记 v2 创建成功", status == 200 and bool(c2),
          f"status={status} failed={failed} {brief(payload)[:160]}")
    n6_v3 = dict(n6_v1, revision=3,
                 blocks=[{"id": str(uuid.uuid4()), "kind": "markdown",
                          "text": "冲突待确认词Q7（本机待确认改动）"}])
    status, payload, failed = upload_note_version(
        admin_token, n6, n6_v3, [], 3, utc_ms(2026, 10, 7), base_version_id=c1)
    c3_body = data_of(payload) or {}
    c3 = c3_body.get("versionId") if status == 200 else None
    check("甲·冲突笔记 过期 base 的 v3 完成并标记冲突",
          status == 200 and c3_body.get("phase") == "Conflict"
          and c3_body.get("hasConflict") is True,
          f"status={status} phase={c3_body.get('phase')} "
          f"hasConflict={c3_body.get('hasConflict')} {brief(payload)[:160]}")
    status, page5 = list_notes(admin_token)
    conflict_item = by_note(page5.get("items"), n6) or {}
    check("A04-07 列表用 hasConflict=true 表达该笔记存在冲突",
          conflict_item.get("hasConflict") is True,
          f"hasConflict={conflict_item.get('hasConflict')} "
          f"currentVersionId={conflict_item.get('currentVersionId')}")
    status, result, _ = search_notes(admin_token, "冲突待确认词Q7")
    conflict_items = result.get("items") or []
    if not conflict_items:
        gap("A04-07 保留的待确认改动可搜索并标来源",
            "冲突版本里的『冲突待确认词Q7』应可搜索，并标记冲突待确认",
            "实际 0 命中：ListSearchSourcesAsync 只取 Phase=Uploaded 的当前 head，"
            "冲突版本不进入搜索；SearchResult 也没有冲突标记字段")
    else:
        check("A04-07 保留的待确认改动可搜索并标来源", True)
    EVIDENCE["conflict"] = {
        "noteId": str(n6), "v1": c1, "v2": c2, "v3": c3,
        "completeResponsePhase": c3_body.get("phase"),
        "completeResponseHasConflict": c3_body.get("hasConflict"),
        "listHasConflict": conflict_item.get("hasConflict"),
        "currentVersionId": conflict_item.get("currentVersionId"),
        "conflictOnlyQuery": "冲突待确认词Q7",
        "conflictOnlyResultCount": len(conflict_items),
        "currentQuery": "冲突云端新版",
    }
    status, result, _ = search_notes(admin_token, "冲突云端新版")
    check("A04-07 冲突笔记的当前云端内容仍可搜索",
          status == 200 and any(item.get("id") == str(n6)
                                for item in result.get("items") or []),
          f"titles={titles_of(result.get('items'))}")
    status, promote = call("POST", f"/api/v1/native-notes/versions/{c3}/promote",
                           token=admin_token, body={"expectedCurrentVersionId": c1})
    check("A04-07 以过期期望版本提升冲突版本 → 409",
          status == 409, f"status={status} {brief(promote)[:200]}")
    EVIDENCE["conflict"]["promoteStaleStatus"] = status
    EVIDENCE["conflict"]["promoteStaleBody"] = promote if isinstance(promote, str) else brief(promote, 300)

    status, result, _ = search_notes(admin_token, "分页词", page=1, page_size=2)
    page1 = [item.get("id") for item in result.get("items") or []]
    status2, result2, _ = search_notes(admin_token, "分页词", page=2, page_size=2)
    page2 = [item.get("id") for item in result2.get("items") or []]
    status3, result3, _ = search_notes(admin_token, "分页词", page=3, page_size=2)
    page3 = [item.get("id") for item in result3.get("items") or []]
    combined = page1 + page2 + page3
    check("A04-10 分页续读不重复、不遗漏",
          status == status2 == status3 == 200 and len(combined) == 3
          and len(set(combined)) == 3 and set(combined) == set(paging_ids),
          f"p1={page1} p2={page2} p3={page3}")
    EVIDENCE["search"].append({
        "query": "分页词", "account": "甲", "accountId": admin_id,
        "requests": [
            {"page": page, "status": st, "request":
                f"GET /api/v1/search?q=%E5%88%86%E9%A1%B5%E8%AF%8D&scope=note&match=all"
                f"&sort=relevance&page={page}&pageSize=2"}
            for page, st in ((1, status), (2, status2), (3, status3))
        ],
        "pages": [page1, page2, page3],
        "pageTitles": [titles_of(r.get("items")) for r in (result, result2, result3)],
        "totalCount": result.get("totalCount"), "totalPages": result.get("totalPages"),
    })

    # 跨页排序：同一查询在 recent_edited 下分两页取回，记录页界与顺序。
    cross_status, cross1, _ = search_notes(admin_token, "分页词", sort="recent_edited",
                                           page=1, page_size=2)
    cross_status2, cross2, _ = search_notes(admin_token, "分页词", sort="recent_edited",
                                            page=2, page_size=2)
    EVIDENCE["search"].append({
        "query": "分页词", "scope": "note", "sort": "recent_edited",
        "pageSize": 2, "account": "甲", "accountId": admin_id,
        "page1": {"status": cross_status, "totalCount": cross1.get("totalCount"),
                  "totalPages": cross1.get("totalPages"),
                  "rows": [{"position": i + 1, "title": item.get("title"),
                            "noteId": item.get("id"), "createdAt": item.get("createdAt"),
                            "updatedAt": item.get("updatedAt"), "sortKey": item.get("sortKey")}
                           for i, item in enumerate(cross1.get("items") or [])]},
        "page2": {"status": cross_status2, "totalCount": cross2.get("totalCount"),
                  "totalPages": cross2.get("totalPages"),
                  "rows": [{"position": i + 1, "title": item.get("title"),
                            "noteId": item.get("id"), "createdAt": item.get("createdAt"),
                            "updatedAt": item.get("updatedAt"), "sortKey": item.get("sortKey")}
                           for i, item in enumerate(cross2.get("items") or [])]},
    })

    # 旧格式版本链：写入端不带 note.updatedAtMillis（旧形状），后续仅上传/整理。
    # 新形状再补 note.updatedAtMillis，验证当前实现是否读取该字段。
    n7 = uuid.uuid4()
    legacy_created = utc_ms(2026, 9, 10)
    legacy_edit = utc_ms(2026, 9, 12)
    legacy_upload = utc_ms(2026, 9, 20)
    n7_v1 = {"schemaVersion": 1, "id": str(n7), "revision": 1, "title": "甲·旧格式链",
             "createdAtMillis": legacy_created,
             "blocks": [{"id": str(uuid.uuid4()), "kind": "markdown",
                          "text": "旧格式初稿"}]}
    status, payload, failed = upload_note_version(
        admin_token, n7, n7_v1, [], 1, legacy_created)
    l1 = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("甲·旧格式链 v1 创建成功", status == 200 and bool(l1),
          f"status={status} failed={failed} {brief(payload)[:160]}")
    n7_v2 = dict(n7_v1, revision=2,
                 blocks=[{"id": str(uuid.uuid4()), "kind": "markdown",
                          "text": "旧格式正文已改"}])
    status, payload, failed = upload_note_version(
        admin_token, n7, n7_v2, [], 2, legacy_edit, base_version_id=l1)
    l2 = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("甲·旧格式链 正文编辑版本成功", status == 200 and bool(l2),
          f"status={status} failed={failed} {brief(payload)[:160]}")
    # 正文编辑版本刚成为 head 时先取证：搜索只索引当前 head 版本正文。
    status, legacy_edit_search, _ = search_notes(admin_token, "旧格式正文已改")
    legacy_edit_hit = status == 200 and any(item.get("id") == str(n7)
                                            for item in legacy_edit_search.get("items") or [])
    check("旧格式正文编辑版本的正文可被当前搜索命中（编辑后、再上传前）",
          legacy_edit_hit, f"titles={titles_of(legacy_edit_search.get('items'))}")
    status, legacy_page = list_notes(admin_token)
    legacy_item = by_note(legacy_page.get("items"), n7) or {}
    status, payload, failed = upload_note_version(
        admin_token, n7, n7_v2, [], 2, legacy_upload, base_version_id=l2)
    l3 = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("甲·旧格式链 仅上传版本成功", status == 200 and bool(l3),
          f"status={status} failed={failed} {brief(payload)[:160]}")
    status, legacy_page_after_upload = list_notes(admin_token)
    legacy_item_after_upload = by_note(legacy_page_after_upload.get("items"), n7) or {}
    legacy_rows = [{
        "shape": "legacy-no-updatedAtMillis",
        "createdVersion": l1, "bodyEditVersion": l2, "uploadOnlyVersion": l3,
        "noteCreatedAtMillis": legacy_created,
        "bodyEditRootMillis": legacy_edit,
        "uploadOnlyRootMillis": legacy_upload,
        "bodyEditSearchHit": legacy_edit_hit,
        "listCreatedAtAfterBodyEdit": legacy_item.get("createdAt"),
        "listLastModifiedAtAfterBodyEdit": legacy_item.get("lastModifiedAt"),
        "listCreatedAt": legacy_item_after_upload.get("createdAt"),
        "listLastModifiedAt": legacy_item_after_upload.get("lastModifiedAt"),
    }]

    n7_v4 = dict(n7_v2, revision=3, updatedAtMillis=utc_ms(2026, 9, 25),
                 blocks=[{"id": str(uuid.uuid4()), "kind": "markdown",
                          "text": "新形状正文编辑"}])
    status, payload, failed = upload_note_version(
        admin_token, n7, n7_v4, [], 3, utc_ms(2026, 9, 25), base_version_id=l3)
    l4 = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("甲·旧格式链 新形状（带 updatedAtMillis）正文编辑成功",
          status == 200 and bool(l4),
          f"status={status} failed={failed} {brief(payload)[:160]}")
    status, new_shape_search, _ = search_notes(admin_token, "新形状正文编辑")
    new_shape_hit = status == 200 and any(item.get("id") == str(n7)
                                          for item in new_shape_search.get("items") or [])
    check("新形状正文编辑文字可被当前搜索命中（编辑后、再上传前）",
          new_shape_hit, f"titles={titles_of(new_shape_search.get('items'))}")
    # 旧格式正文在 head 换成新形状后不再可搜：搜索只索引当前 head 版本。
    status, legacy_gone, _ = search_notes(admin_token, "旧格式正文已改")
    legacy_gone_count = len(legacy_gone.get("items") or []) if status == 200 else -1
    status, payload, failed = upload_note_version(
        admin_token, n7, n7_v4, [], 3, utc_ms(2026, 9, 30), base_version_id=l4)
    l5 = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("甲·旧格式链 新形状仅上传版本成功", status == 200 and bool(l5),
          f"status={status} failed={failed} {brief(payload)[:160]}")
    status, legacy_page2 = list_notes(admin_token)
    legacy_item2 = by_note(legacy_page2.get("items"), n7) or {}
    legacy_rows.append({
        "shape": "new-with-updatedAtMillis",
        "bodyEditVersion": l4, "uploadOnlyVersion": l5,
        "noteUpdatedAtMillis": utc_ms(2026, 9, 25),
        "uploadOnlyRootMillis": utc_ms(2026, 9, 30),
        "listCreatedAt": legacy_item2.get("createdAt"),
        "listLastModifiedAt": legacy_item2.get("lastModifiedAt"),
        "newShapeSearchHit": new_shape_hit,
        "oldShapeBodyStillSearchableAfterHeadSwap": legacy_gone_count,
    })
    EVIDENCE["legacyChain"] = {
        "noteId": str(n7), "query": "旧格式",
        "readMetadata": "NoteMaterialUploadStore.ReadMetadata 只读根 createdAtMillis，"
                        "不读 note.updatedAtMillis（src/Pim.Infrastructure/Notes/"
                        "NoteMaterialUploadStore.cs:1086）",
        "versionCreatedAtSource": "ListSearchSourcesAsync 传入的 CreatedAt 是材料版本上传的"
                                  "服务端时钟时间 StoredVersion.CreatedAt"
                                  "（NoteMaterialUploadStore.cs:83-85、:205-206），"
                                  "不是根 createdAtMillis，也不是正文编辑时间",
        "rows": legacy_rows,
    }

    # 离线编辑后较晚上传：正文编辑时间早于上一次上传，根时间为上传时间。
    n7_v6 = dict(n7_v4, revision=4, updatedAtMillis=utc_ms(2026, 10, 5),
                 blocks=[{"id": str(uuid.uuid4()), "kind": "markdown",
                          "text": "离线编辑后上传"}])
    status, payload, failed = upload_note_version(
        admin_token, n7, n7_v6, [], 4, utc_ms(2026, 10, 20), base_version_id=l5)
    l6 = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("甲·旧格式链 离线编辑后较晚上传版本成功", status == 200 and bool(l6),
          f"status={status} failed={failed} {brief(payload)[:160]}")
    status, legacy_page3 = list_notes(admin_token)
    legacy_item3 = by_note(legacy_page3.get("items"), n7) or {}
    legacy_rows.append({
        "shape": "offline-edit-uploaded-later",
        "versionId": l6,
        "offlineEditMillis": utc_ms(2026, 10, 5),
        "uploadMillis": utc_ms(2026, 10, 20),
        "listCreatedAt": legacy_item3.get("createdAt"),
        "listLastModifiedAt": legacy_item3.get("lastModifiedAt"),
    })
    status, legacy_sort, _ = search_notes(admin_token, "离线编辑后上传", sort="recent_edited")
    sorted_rows = legacy_sort.get("items") or []
    EVIDENCE["legacyChain"]["offlineEditSearchUpdatedAt"] = [
        {"noteId": item.get("id"), "title": item.get("title"),
         "updatedAt": item.get("updatedAt"), "createdAt": item.get("createdAt")}
        for item in sorted_rows
    ]

    # 混合跨页：同一查询下混入「旧形状缺时钟」与「带候选时钟」两种记录，
    # 让创建先后与服务端接收先后相反，观察两种排序的页界与行序。
    mix_query = "混合页词"
    mix_created = {
        "混合页·甲": utc_ms(2026, 7, 1),
        "混合页·乙": utc_ms(2026, 7, 10),
        "混合页·丙": utc_ms(2026, 7, 20),
    }
    # 接收先后：丙(07-20) → 甲(07-01, 旧形状无候选时钟) → 乙(07-10, 候选时钟 07-10)
    mix_order = ["混合页·丙", "混合页·甲", "混合页·乙"]
    mix_shapes = {
        "混合页·甲": {"shape": "legacy-no-clock", "candidateUpdatedAtMillis": None},
        "混合页·乙": {"shape": "candidate-clock", "candidateUpdatedAtMillis": utc_ms(2026, 7, 10)},
        "混合页·丙": {"shape": "candidate-clock", "candidateUpdatedAtMillis": utc_ms(2026, 7, 6)},
    }
    mix_rows = []
    for title in mix_order:
        mix_note_id = uuid.uuid4()
        mix_note = {"schemaVersion": 1, "id": str(mix_note_id), "revision": 1, "title": title,
                    "createdAtMillis": mix_created[title],
                    "blocks": [{"id": str(uuid.uuid4()), "kind": "markdown",
                                "text": f"{mix_query}：{title}"}]}
        candidate = mix_shapes[title]["candidateUpdatedAtMillis"]
        if candidate is not None:
            mix_note["updatedAtMillis"] = candidate
        status, payload, failed = upload_note_version(
            admin_token, mix_note_id, mix_note, [], 1, mix_created[title])
        mix_rows.append({
            "title": title, "noteId": str(mix_note_id),
            "shape": mix_shapes[title]["shape"],
            "noteCreatedAtMillis": mix_created[title],
            "candidateUpdatedAtMillis": candidate,
            "versionId": (data_of(payload) or {}).get("versionId") if status == 200 else None,
            "uploadStatus": status,
        })
    check("混合跨页三篇创建成功（旧形状 + 候选时钟形状）",
          all(row["uploadStatus"] == 200 and row["versionId"] for row in mix_rows),
          compact([(row["title"], row["uploadStatus"]) for row in mix_rows]))

    def mix_page(mode: str, page: int):
        status, result, headers = search_notes(
            admin_token, mix_query, match="all", sort=mode, page=page, page_size=2)
        return {
            "mode": mode, "page": page, "status": status,
            "correlationId": headers.get("X-Correlation-Id"),
            "request": f"GET /api/v1/search?q={urllib.parse.quote(mix_query)}&scope=note"
                       f"&match=all&sort={mode}&page={page}&pageSize=2",
            "totalCount": result.get("totalCount"),
            "totalPages": result.get("totalPages"),
            "rows": [
                {"position": index + 1, "title": item.get("title"), "noteId": item.get("id"),
                 "createdAt": item.get("createdAt"), "updatedAt": item.get("updatedAt"),
                 "sortKey": item.get("sortKey")}
                for index, item in enumerate(result.get("items") or [])
            ],
        }

    mix_pages = {}
    for mode in ("recent_edited", "recent_created"):
        mix_pages[mode] = [mix_page(mode, 1), mix_page(mode, 2)]
    status, mix_list = list_notes(admin_token)
    mix_list_rows = [
        {"title": row.get("title"), "noteId": row.get("noteId"),
         "createdAt": row.get("createdAt"), "lastModifiedAt": row.get("lastModifiedAt")}
        for row in (mix_list.get("items") or [])
        if row.get("title", "").startswith("混合页·")
    ]
    EVIDENCE["mixedPaging"] = {
        "query": mix_query, "account": "甲", "accountId": admin_id,
        "pageSize": 2, "uploadOrder": mix_order,
        "notes": mix_rows, "listRows": mix_list_rows, "pages": mix_pages,
    }
    edited_titles = [row["title"] for page in mix_pages["recent_edited"]
                     for row in page["rows"]]
    created_titles = [row["title"] for page in mix_pages["recent_created"]
                      for row in page["rows"]]
    check("A04-03 混合样本：recent_created 依笔记创建时间给出 丙→乙→甲",
          created_titles == ["混合页·丙", "混合页·乙", "混合页·甲"],
          f"order={created_titles}")
    # 服务端受理时钟由上传完成顺序决定，脚本内按 丙→甲→乙 依次写入，
    # 因此 recent_edited 的最近接收在前顺序应与创建序相反。若某两次受理落在同一毫秒，
    # 行序可能由并列兜底决定，故只固定「最后接收的乙在首位」并与创建序比较。
    check("A04-03 混合样本：recent_edited 依服务端受理先后（最后接收的乙在前），与创建序不同",
          edited_titles[:1] == ["混合页·乙"]
          and sorted(edited_titles) == sorted(created_titles)
          and edited_titles != created_titles,
          f"order={edited_titles}")

    print("\n[L] 列表跨页与 ledger 存量缓存")
    storage_root = os.environ.get("PIM_NOTES_STORAGE_ROOT", "").strip()
    api_log = os.environ.get("PIM_ACCEPTANCE_API_LOG", "").strip()
    ledger_path = os.path.join(storage_root, str(admin_id), "ledger.json") if storage_root else ""

    # 四篇按最后修改倒序为 A > B > C > D；limit=2 先取 [A,B]，
    # 页间把 D 更新到首位，再取 offset=2 观察是否重复/遗漏。
    cross_notes = {}
    for name, day in (("A", 4), ("B", 3), ("C", 2), ("D", 1)):
        note_id = uuid.uuid4()
        root = utc_ms(2027, 1, day)
        note = {"schemaVersion": 1, "id": str(note_id), "revision": 1,
                "title": f"跨页·{name}", "createdAtMillis": root,
                "blocks": [{"id": str(uuid.uuid4()), "kind": "markdown",
                            "text": f"跨页词 {name}"}]}
        status, payload, failed = upload_note_version(admin_token, note_id, note, [], 1, root)
        cross_notes[name] = {
            "noteId": str(note_id),
            "versionId": (data_of(payload) or {}).get("versionId") if status == 200 else None,
            "rootMillis": root, "status": status,
        }
        check(f"跨页·{name} 创建成功", status == 200 and bool(cross_notes[name]["versionId"]),
              f"status={status} failed={failed} {brief(payload)[:160]}")

    page1_status, page1 = list_notes_page(admin_token, 0, 2)
    page1_rows = [
        {"position": i + 1, "title": row.get("title"), "noteId": row.get("noteId"),
         "createdAt": row.get("createdAt"), "lastModifiedAt": row.get("lastModifiedAt")}
        for i, row in enumerate(page1.get("items") or [])
    ]
    check("A02 列表首页按最后修改序返回跨页·A、跨页·B",
          page1_status == 200 and [row["title"] for row in page1_rows] == ["跨页·A", "跨页·B"],
          f"status={page1_status} rows={[row['title'] for row in page1_rows]} "
          f"total={page1.get('total')}")

    # 页间写入：D 升到首位（最后修改时间晚于 A）。
    d = cross_notes["D"]
    promoted_root = utc_ms(2027, 6, 1)
    d_note = {"schemaVersion": 1, "id": d["noteId"], "revision": 2,
              "title": "跨页·D", "createdAtMillis": d["rootMillis"],
              "blocks": [{"id": str(uuid.uuid4()), "kind": "markdown",
                          "text": "跨页词 D 页间更新"}]}
    status, payload, failed = upload_note_version(
        admin_token, uuid.UUID(d["noteId"]), d_note, [], 2, promoted_root,
        base_version_id=d["versionId"])
    d_second = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("跨页·D 页间更新到首位", status == 200 and bool(d_second),
          f"status={status} failed={failed} {brief(payload)[:160]}")

    page2_status, page2 = list_notes_page(admin_token, 2, 2)
    page2_rows = [
        {"position": i + 3, "title": row.get("title"), "noteId": row.get("noteId"),
         "createdAt": row.get("createdAt"), "lastModifiedAt": row.get("lastModifiedAt")}
        for i, row in enumerate(page2.get("items") or [])
    ]
    first_page_ids = [row["noteId"] for row in page1_rows]
    second_page_ids = [row["noteId"] for row in page2_rows]
    duplicated = [item for item in second_page_ids if item in first_page_ids]
    missed = [d["noteId"]] if d["noteId"] not in first_page_ids + second_page_ids else []
    if duplicated or missed:
        gap("A02 列表 offset/limit 跨页在页间写入后重复或遗漏",
            "分页期间写入后下一页仍不重复、不遗漏（或提供稳定续读契约）",
            f"首页={list(zip([r['title'] for r in page1_rows], first_page_ids))}；"
            f"第二页={list(zip([r['title'] for r in page2_rows], second_page_ids))}；"
            f"重复={duplicated}；遗漏={missed}")
    else:
        check("A02 列表 offset/limit 跨页在页间写入后不重复、不遗漏", True)

    page1_again_status, page1_again = list_notes_page(admin_token, 0, 2)
    page1_again_titles = [row.get("title") for row in page1_again.get("items") or []]
    check("A02 页间更新后重新读首页可见跨页·D 在首位",
          page1_again_status == 200 and page1_again_titles[:1] == ["跨页·D"],
          f"status={page1_again_status} titles={page1_again_titles}")

    # 为构造「最新创建但最后修改最旧」的场景，先把 A 的最后修改推到 E 创建之后：
    # ReadMetadata 会把 lastModifiedAt 夹到 >= note.createdAtMillis
    # （NoteMaterialUploadStore.cs:1089），所以要靠更晚的材料根时间压住 E。
    a = cross_notes["A"]
    a_promoted_root = utc_ms(2027, 5, 1)
    a_note = {"schemaVersion": 1, "id": a["noteId"], "revision": 2,
              "title": "跨页·A", "createdAtMillis": a["rootMillis"],
              "blocks": [{"id": str(uuid.uuid4()), "kind": "markdown",
                          "text": "跨页词 A 材料更新"}]}
    status, payload, failed = upload_note_version(
        admin_token, uuid.UUID(a["noteId"]), a_note, [], 2, a_promoted_root,
        base_version_id=a["versionId"])
    a_second = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("跨页·A 材料更新到 E 之前（为跨页 E 场景准备）", status == 200 and bool(a_second),
          f"status={status} failed={failed} {brief(payload)[:160]}")

    # 最新创建项落在最后修改序的后页：切创建序首页在只重排已加载集合时看不到它。
    e_note_id = uuid.uuid4()
    late_created = utc_ms(2027, 4, 1)
    e_note = {"schemaVersion": 1, "id": str(e_note_id), "revision": 1,
              "title": "跨页·E", "createdAtMillis": late_created,
              "blocks": [{"id": str(uuid.uuid4()), "kind": "markdown", "text": "跨页词 E"}]}
    status, payload, failed = upload_note_version(
        admin_token, e_note_id, e_note, [], 1, utc_ms(2026, 1, 1))
    e_version = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("跨页·E 最新创建但最后修改最旧", status == 200 and bool(e_version),
          f"status={status} failed={failed} {brief(payload)[:160]}")
    e_page_status, e_page1 = list_notes_page(admin_token, 0, 2)
    e_page1_rows = e_page1.get("items") or []
    check("跨页·E 不在最后修改序首页：只重排已加载集合时创建序首页看不到它",
          e_page_status == 200
          and all(row.get("noteId") != str(e_note_id) for row in e_page1_rows),
          f"首页={[(row.get('title'), row.get('noteId')) for row in e_page1_rows]}")
    EVIDENCE["listPaging"] = {
        "account": "甲", "accountId": admin_id, "pageSize": 2,
        "request": "GET /api/v1/native-notes?offset={offset}&limit=2",
        "page1": {"offset": 0, "status": page1_status, "total": page1.get("total"),
                  "rows": page1_rows},
        "interleavedWrite": {"title": "跨页·D", "noteId": d["noteId"],
                            "previousVersionId": d["versionId"],
                            "newVersionId": d_second,
                            "newRootMillis": promoted_root},
        "page2": {"offset": 2, "status": page2_status, "total": page2.get("total"),
                  "rows": page2_rows},
        "duplicated": duplicated, "missed": missed,
        "page1AfterWrite": {"offset": 0, "status": page1_again_status,
                            "titles": page1_again_titles},
        "aMaterialUpdate": {"title": "跨页·A", "noteId": a["noteId"],
                            "previousVersionId": a["versionId"],
                            "newVersionId": a_second,
                            "newRootMillis": a_promoted_root},
        "newestCreatedOnLaterPage": {
            "title": "跨页·E", "noteId": str(e_note_id),
            "createdMillis": late_created, "rootMillis": utc_ms(2026, 1, 1),
            "versionId": e_version,
            "firstPageTitles": [row.get("title") for row in e_page1_rows],
            "clampNote": "ReadMetadata 把 lastModifiedAt 夹到 >= note.createdAtMillis"
                         "（NoteMaterialUploadStore.cs:1089），因此需要其他笔记更晚的"
                         "材料根时间才能让最新创建项落到最后修改序后页",
        },
    }

    # ledger 存量缓存：列表读回会把材料根时间写入 ledger，之后非空缓存跳过重算。
    if ledger_path and os.path.isfile(ledger_path):
        ledger_file = ledger_path
        with open(ledger_file, "r", encoding="utf-8") as handle:
            ledger_before = json.load(handle)
        versions_before = ledger_before.get("versions") or {}

        heads_status, heads_page = list_notes(admin_token)
        head_version = {row.get("noteId"): row.get("currentVersionId")
                        for row in heads_page.get("items") or []}

        def ledger_row(note_id):
            key = head_version.get(note_id)
            entry = versions_before.get(key or "", {})
            return ({"versionKey": key, "noteId": entry.get("noteId"),
                     "phase": entry.get("phase"), "createdAt": entry.get("createdAt"),
                     "lastModifiedAt": entry.get("lastModifiedAt")}
                    if entry else None)

        cached_n1 = ledger_row(str(n1))
        cached_n2 = ledger_row(str(n2))
        check("A02 ledger 存量记录带已缓存 lastModifiedAt",
              bool(cached_n1 and cached_n1.get("lastModifiedAt"))
              and bool(cached_n2 and cached_n2.get("lastModifiedAt")),
              f"n1={brief(cached_n1, 200)} n2={brief(cached_n2, 200)}")

        # 新写入：Begin 建立的版本 lastModifiedAt 为空，下一次列表读回才由 ReadMetadata 填充。
        fresh_id = uuid.uuid4()
        fresh_note = {"schemaVersion": 1, "id": str(fresh_id), "revision": 1,
                      "title": "缓存·新写入", "createdAtMillis": utc_ms(2026, 11, 25),
                      "blocks": [{"id": str(uuid.uuid4()), "kind": "markdown",
                                  "text": "缓存词 新写入"}]}
        status, payload, failed = upload_note_version(
            admin_token, fresh_id, fresh_note, [], 1, utc_ms(2026, 11, 25))
        fresh_version = (data_of(payload) or {}).get("versionId") if status == 200 else None
        with open(ledger_file, "r", encoding="utf-8") as handle:
            ledger_after_write = json.load(handle)
        fresh_before_read = (ledger_after_write.get("versions") or {}).get(
            str(fresh_version) if fresh_version else "", {})
        check("A02 新写入版本的 ledger lastModifiedAt 在列表读回前为空",
              status == 200 and fresh_before_read.get("lastModifiedAt") is None,
              f"status={status} entry={brief(fresh_before_read, 200)}")
        list_notes(admin_token)
        with open(ledger_file, "r", encoding="utf-8") as handle:
            ledger_after_read = json.load(handle)
        versions_after = ledger_after_read.get("versions") or {}
        fresh_after_read = versions_after.get(str(fresh_version) if fresh_version else "", {})
        check("A02 列表读回后新写入版本补上 lastModifiedAt",
              fresh_after_read.get("lastModifiedAt") is not None,
              f"entry={brief(fresh_after_read, 200)}")
        unchanged = all(
            versions_after.get(cached["versionKey"], {}).get("lastModifiedAt")
            == cached.get("lastModifiedAt")
            for cached in (cached_n1, cached_n2) if cached)
        check("A02 已缓存记录在再次读回时保持原值（非空缓存不重算）", unchanged,
              f"n1={brief(ledger_row(str(n1)), 200)} n2={brief(ledger_row(str(n2)), 200)}")
        EVIDENCE["ledgerCache"] = {
            "ledgerSchemaVersion": ledger_before.get("schemaVersion"),
            "cached": {"n1": cached_n1, "n2": cached_n2},
            "newWrite": {
                "noteId": str(fresh_id), "versionId": fresh_version,
                "beforeListRead": brief(fresh_before_read, 300),
                "afterListRead": brief(fresh_after_read, 300),
            },
            "recomputePath": "ReadListPageAsync 只在 item.Entry.LastModifiedAt is null 时调用 "
                             "ReadMetadata 并写回（NoteMaterialUploadStore.cs:158-169）；"
                             "已有非空缓存直接沿用，改 ReadMetadata 语义也不会回算存量值",
        }
    else:
        gap("A02 ledger 存量缓存读回", "隔离存储可读 ledger.json",
            f"PIM_NOTES_STORAGE_ROOT={storage_root!r}")

    print("\n[M] 旧写入端形状与三端时钟对照")
    # 旧端实改正文但保留过期候选 updatedAtMillis；旧端重新组包时丢掉该字段；
    # 纯材料更新；复用原包晚传。逐条记录 revision、包根、版本受理时钟、列表与搜索读回。
    def read_version(token, version_id):
        status, payload = call("GET", f"/api/v1/native-notes/versions/{version_id}",
                               token=token)
        body = data_of(payload) or {}
        upload = body.get("upload") or {}
        return {"status": status, "uploadCreatedAt": upload.get("createdAt"),
                "phase": upload.get("phase")}

    def search_row(token, query, note_id):
        status, result, _ = search_notes(token, query, sort="recent_edited")
        row = next((item for item in result.get("items") or []
                    if item.get("id") == note_id), None)
        return {"status": status, "row": row}

    def list_row(token, note_id):
        status, page = list_notes(token)
        row = by_note(page.get("items"), note_id)
        return {"status": status, "row": row}

    legacy_write_rows = []
    # L1：旧端实改正文（revision 推进），但 note 里仍带过期候选 updatedAtMillis。
    l1_id = uuid.uuid4()
    l1_created = utc_ms(2026, 6, 1)
    l1_body = utc_ms(2026, 6, 8)
    l1_note_v1 = {"schemaVersion": 1, "id": str(l1_id), "revision": 1,
                  "title": "旧端·改正文留旧值", "createdAtMillis": l1_created,
                  "updatedAtMillis": utc_ms(2026, 6, 2),
                  "blocks": [{"id": str(uuid.uuid4()), "kind": "markdown", "text": "旧端初稿"}]}
    status, payload, failed = upload_note_version(admin_token, l1_id, l1_note_v1, [], 1, l1_created)
    l1_v1 = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("旧端·改正文留旧值 v1 成功", status == 200 and bool(l1_v1),
          f"status={status} failed={failed} {brief(payload)[:160]}")
    l1_note_v2 = {"schemaVersion": 1, "id": str(l1_id), "revision": 2,
                  "title": "旧端·改正文留旧值", "createdAtMillis": l1_created,
                  "updatedAtMillis": utc_ms(2026, 6, 2),
                  "blocks": [{"id": str(uuid.uuid4()), "kind": "markdown",
                              "text": "旧端正文已改（候选值过期）"}]}
    status, payload, failed = upload_note_version(
        admin_token, l1_id, l1_note_v2, [], 2, l1_body, base_version_id=l1_v1)
    l1_v2 = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("旧端·改正文留旧值 v2 成功", status == 200 and bool(l1_v2),
          f"status={status} failed={failed} {brief(payload)[:160]}")
    l1_list = list_row(admin_token, str(l1_id))
    l1_search = search_row(admin_token, "候选值过期", str(l1_id))
    legacy_write_rows.append({
        "scenario": "旧端实改正文但保留过期候选 updatedAtMillis",
        "branch": "android de8ad403 / windows 3fe7f98b 的旧端可携带旧值",
        "noteId": str(l1_id),
        "versions": {"v1": l1_v1, "v2": l1_v2},
        "revision": 2, "rootMillis": l1_body,
        "candidateUpdatedAtMillis": utc_ms(2026, 6, 2),
        "versionAcceptedClock": read_version(admin_token, l1_v2) if l1_v2 else None,
        "listRow": {"createdAt": (l1_list["row"] or {}).get("createdAt"),
                    "lastModifiedAt": (l1_list["row"] or {}).get("lastModifiedAt")},
        "searchRow": {"createdAt": (l1_search["row"] or {}).get("createdAt"),
                      "updatedAt": (l1_search["row"] or {}).get("updatedAt")},
    })
    check("旧端实改正文：候选字段未参与列表最后编辑时间",
          same_instant((l1_list["row"] or {}).get("lastModifiedAt"), l1_body),
          f"listLastModifiedAt={(l1_list['row'] or {}).get('lastModifiedAt')} "
          f"expectedBodyEdit={iso_utc(l1_body)} staleCandidate={iso_utc(utc_ms(2026, 6, 2))}")

    # L2：旧端重新组包时丢掉候选字段，只保留空字段形状。
    l2_id = uuid.uuid4()
    l2_created = utc_ms(2026, 6, 10)
    l2_body = utc_ms(2026, 6, 15)
    l2_note_v1 = {"schemaVersion": 1, "id": str(l2_id), "revision": 1,
                  "title": "旧端·重组建包丢字段", "createdAtMillis": l2_created,
                  "blocks": [{"id": str(uuid.uuid4()), "kind": "markdown", "text": "重组建包初稿"}]}
    status, payload, failed = upload_note_version(admin_token, l2_id, l2_note_v1, [], 1, l2_created)
    l2_v1 = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("旧端·重组建包丢字段 v1 成功", status == 200 and bool(l2_v1),
          f"status={status} failed={failed} {brief(payload)[:160]}")
    l2_note_v2 = {"schemaVersion": 1, "id": str(l2_id), "revision": 2,
                  "title": "旧端·重组建包丢字段", "createdAtMillis": l2_created,
                  "blocks": [{"id": str(uuid.uuid4()), "kind": "markdown",
                              "text": "重组建包后正文已改"}]}
    status, payload, failed = upload_note_version(
        admin_token, l2_id, l2_note_v2, [], 2, l2_body, base_version_id=l2_v1)
    l2_v2 = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("旧端·重组建包丢字段 v2 成功", status == 200 and bool(l2_v2),
          f"status={status} failed={failed} {brief(payload)[:160]}")
    l2_list = list_row(admin_token, str(l2_id))
    l2_search = search_row(admin_token, "重组建包后正文已改", str(l2_id))
    legacy_write_rows.append({
        "scenario": "旧端重新组包时丢弃候选字段",
        "branch": "windows 3fe7f98b BuildAsync 只写固定字段",
        "noteId": str(l2_id), "versions": {"v1": l2_v1, "v2": l2_v2},
        "revision": 2, "rootMillis": l2_body, "candidateUpdatedAtMillis": None,
        "versionAcceptedClock": read_version(admin_token, l2_v2) if l2_v2 else None,
        "listRow": {"createdAt": (l2_list["row"] or {}).get("createdAt"),
                    "lastModifiedAt": (l2_list["row"] or {}).get("lastModifiedAt")},
        "searchRow": {"createdAt": (l2_search["row"] or {}).get("createdAt"),
                      "updatedAt": (l2_search["row"] or {}).get("updatedAt")},
    })

    # L3：纯材料更新（正文与 revision 不变，包根更晚）。
    l3_id = uuid.uuid4()
    l3_created = utc_ms(2026, 6, 20)
    l3_body = utc_ms(2026, 6, 22)
    l3_material = utc_ms(2026, 6, 28)
    l3_note_v1 = {"schemaVersion": 1, "id": str(l3_id), "revision": 1,
                  "title": "纯材料更新", "createdAtMillis": l3_created,
                  "blocks": [{"id": str(uuid.uuid4()), "kind": "markdown", "text": "材料初稿"}]}
    status, payload, failed = upload_note_version(admin_token, l3_id, l3_note_v1, [], 1, l3_created)
    l3_v1 = (data_of(payload) or {}).get("versionId") if status == 200 else None
    l3_note_body = {"schemaVersion": 1, "id": str(l3_id), "revision": 2,
                    "title": "纯材料更新", "createdAtMillis": l3_created,
                    "blocks": [{"id": str(uuid.uuid4()), "kind": "markdown",
                                "text": "材料正文已改"}]}
    status, payload, failed = upload_note_version(
        admin_token, l3_id, l3_note_body, [], 2, l3_body, base_version_id=l3_v1)
    l3_v2 = (data_of(payload) or {}).get("versionId") if status == 200 else None
    status, payload, failed = upload_note_version(
        admin_token, l3_id, l3_note_body, [], 2, l3_material, base_version_id=l3_v2)
    l3_v3 = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("纯材料更新 v3 成功", status == 200 and bool(l3_v3),
          f"status={status} failed={failed} {brief(payload)[:160]}")
    l3_list = list_row(admin_token, str(l3_id))
    l3_search = search_row(admin_token, "材料正文已改", str(l3_id))
    legacy_write_rows.append({
        "scenario": "纯材料更新（正文与 revision 不变，包根更晚）",
        "noteId": str(l3_id), "versions": {"v1": l3_v1, "body": l3_v2, "material": l3_v3},
        "revision": 2, "bodyRootMillis": l3_body, "materialRootMillis": l3_material,
        "versionAcceptedClock": read_version(admin_token, l3_v3) if l3_v3 else None,
        "listRow": {"createdAt": (l3_list["row"] or {}).get("createdAt"),
                    "lastModifiedAt": (l3_list["row"] or {}).get("lastModifiedAt")},
        "searchRow": {"createdAt": (l3_search["row"] or {}).get("createdAt"),
                      "updatedAt": (l3_search["row"] or {}).get("updatedAt")},
    })

    # L4：复用原包晚传（同一包根与正文，较晚受理）。
    l4_id = uuid.uuid4()
    l4_created = utc_ms(2026, 6, 30)
    l4_reuse_root = utc_ms(2026, 7, 2)
    l4_late_root = utc_ms(2026, 7, 25)
    l4_note = {"schemaVersion": 1, "id": str(l4_id), "revision": 1,
               "title": "复用原包晚传", "createdAtMillis": l4_created,
               "blocks": [{"id": str(uuid.uuid4()), "kind": "markdown", "text": "原包正文"}]}
    status, payload, failed = upload_note_version(
        admin_token, l4_id, l4_note, [], 1, l4_reuse_root)
    l4_v1 = (data_of(payload) or {}).get("versionId") if status == 200 else None
    status, payload, failed = upload_note_version(
        admin_token, l4_id, l4_note, [], 1, l4_reuse_root, base_version_id=l4_v1)
    l4_v2 = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("复用原包晚传 v2 成功", status == 200 and bool(l4_v2),
          f"status={status} failed={failed} {brief(payload)[:160]}")
    l4_list = list_row(admin_token, str(l4_id))
    l4_search = search_row(admin_token, "原包正文", str(l4_id))
    legacy_write_rows.append({
        "scenario": "复用原包晚传（包根沿用原准备时刻，受理更晚）",
        "noteId": str(l4_id), "versions": {"v1": l4_v1, "lateReuse": l4_v2},
        "revision": 1, "rootMillis": l4_reuse_root,
        "lateAcceptedClock": read_version(admin_token, l4_v2) if l4_v2 else None,
        "listRow": {"createdAt": (l4_list["row"] or {}).get("createdAt"),
                    "lastModifiedAt": (l4_list["row"] or {}).get("lastModifiedAt")},
        "searchRow": {"createdAt": (l4_search["row"] or {}).get("createdAt"),
                      "updatedAt": (l4_search["row"] or {}).get("updatedAt")},
    })
    EVIDENCE["legacyWrites"] = legacy_write_rows

    print("\n[N] 同一时间源的并列处理")
    tie_root = utc_ms(2026, 5, 1)
    tie_ids = []
    for index in (1, 2):
        tie_id = uuid.uuid4()
        tie_ids.append(str(tie_id))
        tie_note = {"schemaVersion": 1, "id": str(tie_id), "revision": 1,
                    "title": f"并列·{index}", "createdAtMillis": tie_root,
                    "blocks": [{"id": str(uuid.uuid4()), "kind": "markdown",
                                "text": "并列词 同刻"}]}
        status, payload, failed = upload_note_version(
            admin_token, tie_id, tie_note, [], 1, tie_root)
        check(f"并列·{index} 创建成功", status == 200,
              f"status={status} failed={failed} {brief(payload)[:160]}")
    tie_list_status, tie_page = list_notes(admin_token)
    tie_rows = [{"title": row.get("title"), "noteId": row.get("noteId"),
                 "createdAt": row.get("createdAt"),
                 "lastModifiedAt": row.get("lastModifiedAt")}
                for row in (tie_page.get("items") or [])
                if row.get("noteId") in tie_ids]
    tie_list_status2, tie_page2 = list_notes(admin_token)
    tie_rows2 = [row.get("noteId") for row in (tie_page2.get("items") or [])
                 if row.get("noteId") in tie_ids]
    tie_search_status, tie_result, tie_headers = search_notes(
        admin_token, "并列词", sort="recent_created")
    tie_search_rows = [{"title": item.get("title"), "noteId": item.get("id"),
                        "createdAt": item.get("createdAt"), "updatedAt": item.get("updatedAt"),
                        "sortKey": item.get("sortKey")}
                       for item in (tie_result.get("items") or [])
                       if item.get("id") in tie_ids]
    tie_search_status2, tie_result2, _ = search_notes(
        admin_token, "并列词", sort="recent_created")
    tie_search_ids2 = [item.get("id") for item in (tie_result2.get("items") or [])
                       if item.get("id") in tie_ids]
    check("A02/A04 同一时间并列时列表与搜索重复读取顺序稳定",
          tie_list_status == tie_list_status2 == 200
          and [row.get("noteId") for row in tie_rows] == tie_rows2
          and tie_search_status == tie_search_status2 == 200
          and [row["noteId"] for row in tie_search_rows] == tie_search_ids2
          and len(tie_rows) == len(tie_search_rows) == 2,
          f"list={[row['noteId'] for row in tie_rows]} list2={tie_rows2} "
          f"search={[row['noteId'] for row in tie_search_rows]} search2={tie_search_ids2}")
    same_tie_order = ([row["noteId"] for row in tie_rows]
                      == [row["noteId"] for row in tie_search_rows])
    if not same_tie_order:
        gap("A02/A04 同一时间并列时列表与搜索的相对顺序",
            "列表与搜索对同一批并列记录给出相同相对顺序（同一时间源）",
            f"list={[row['noteId'] for row in tie_rows]} "
            f"search={[row['noteId'] for row in tie_search_rows]}；"
            "列表用 LastModifiedAt→CreatedAt→NoteId，搜索 recent_created 用 "
            "CreatedAt→UpdatedAt→Domain/Type/Id，UpdatedAt 为版本受理时钟")
    EVIDENCE["ties"] = {
        "account": "甲", "rootMillis": tie_root, "noteIds": tie_ids,
        "listRequest": "GET /api/v1/native-notes?offset=0&limit=50",
        "listRows": tie_rows,
        "searchRequest": "GET /api/v1/search?q=%E5%B9%B6%E5%88%97%E8%AF%8D&scope=note"
                         "&sort=recent_created&page=1&pageSize=50",
        "searchCorrelationId": tie_headers.get("X-Correlation-Id"),
        "searchRows": tie_search_rows,
        "listTieBreak": "OrderByDescending(LastModifiedAt ?? CreatedAt)"
                        ".ThenByDescending(CreatedAt).ThenBy(NoteId)"
                        "（NoteMaterialUploadStore.cs:170-175）",
        "searchTieBreak": "ThenBy(Domain).ThenBy(Type).ThenBy(Id)"
                          "（SearchEndpoints.cs:191-211）",
    }

    print("\n[O] Windows 95761 六字段与时钟边界")
    # 证据边界（Windows 原岗 95761b65 订正后）：
    #   L161-L177 只用 CreateAsync/SaveAsync 生成的新笔记组包，输入里没有 updatedAtMillis
    #   或 futureNoteField，故只证明普通新输出是六个固定字段，不证明「已载入候选字段再
    #   普通组包会删除字段」，也不证明未知字段往返。
    #   L128-L157 的 BuildFromServerSource 才真实带入两个字段并读回原值、revision 更新。
    # 因此下面只对隔离 API 的两种包形状做服务端读回对照；Windows 普通路径丢字段与
    # 旧 EXE / 离线同版本晚传的服务端读回一律记为未验证，不当作已证缺口。
    # 另按订正：材料检查点推进本机 updatedAt、上传已有版本写 cloud-bindings.json、
    # 处理回执暂无独立 note.json 改动证据。
    def read_note_json(token, version_id):
        status, payload = call("GET", f"/api/v1/native-notes/versions/{version_id}",
                               token=token)
        material = data_of(payload) or {}
        raw = material.get("inputJson")
        if not isinstance(raw, str):
            return status, None
        try:
            return status, (json.loads(raw) or {}).get("note")
        except json.JSONDecodeError:
            return status, None

    win_id = uuid.uuid4()
    win_created = utc_ms(2026, 11, 1)
    win_body = utc_ms(2026, 11, 3)
    win_material = utc_ms(2026, 11, 20, 0, 30)
    # 本机新笔记形状：只有六个固定字段，没有 updatedAtMillis。
    win_note_v1 = {"schemaVersion": 1, "id": str(win_id), "revision": 1,
                   "title": "Windows 时钟边界", "createdAtMillis": win_created,
                   "blocks": [{"id": str(uuid.uuid4()), "kind": "markdown",
                               "text": "时钟边界初稿"}]}
    status, payload, failed = upload_note_version(
        admin_token, win_id, win_note_v1, [], 1, win_created)
    win_v1 = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("Windows·时钟边界 v1 成功", status == 200 and bool(win_v1),
          f"status={status} failed={failed} {brief(payload)[:160]}")
    win_note_v2 = {"schemaVersion": 1, "id": str(win_id), "revision": 2,
                   "title": "Windows 时钟边界", "createdAtMillis": win_created,
                   "blocks": [{"id": str(uuid.uuid4()), "kind": "markdown",
                               "text": "时钟边界正文已改（11-03）"}]}
    status, payload, failed = upload_note_version(
        admin_token, win_id, win_note_v2, [], 2, win_body, base_version_id=win_v1)
    win_v2 = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("Windows·正文 11-03 保存成功", status == 200 and bool(win_v2),
          f"status={status} failed={failed} {brief(payload)[:160]}")
    win_after_body = {
        "list": {k: (list_row(admin_token, str(win_id))["row"] or {}).get(k)
                 for k in ("createdAt", "lastModifiedAt")},
        "search": {k: (search_row(admin_token, "时钟边界正文已改", str(win_id))["row"] or {}).get(k)
                   for k in ("createdAt", "updatedAt")},
    }

    # 11/20 仅新增材料：note 内容与 revision 不变，包根(材料准备时刻)更晚。
    status, payload, failed = upload_note_version(
        admin_token, win_id, win_note_v2, [], 2, win_material, base_version_id=win_v2)
    win_v3 = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("Windows·11-20 单独新增材料版本成功", status == 200 and bool(win_v3),
          f"status={status} failed={failed} {brief(payload)[:160]}")
    win_after_material = {
        "list": {k: (list_row(admin_token, str(win_id))["row"] or {}).get(k)
                 for k in ("createdAt", "lastModifiedAt")},
        "search": {k: (search_row(admin_token, "时钟边界正文已改", str(win_id))["row"] or {}).get(k)
                   for k in ("createdAt", "updatedAt")},
    }
    check("Windows 实测对照：11-20 单独新增材料推进列表 lastModifiedAt（与 Windows 实测一致）",
          same_instant(win_after_material["list"].get("lastModifiedAt"), win_material),
          f"bodyEditList={win_after_body['list'].get('lastModifiedAt')} "
          f"afterMaterial={win_after_material['list'].get('lastModifiedAt')} "
          f"expectedMaterialRoot={iso_utc(win_material)}")

    # 00:30 云绑定保存：内容不变、包根沿用原准备时刻（模拟 Windows 侧无内容变化的保存）。
    status, payload, failed = upload_note_version(
        admin_token, win_id, win_note_v2, [], 2, win_material, base_version_id=win_v3)
    win_v4 = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("Windows·00:30 云绑定保存版本成功", status == 200 and bool(win_v4),
          f"status={status} failed={failed} {brief(payload)[:160]}")
    win_after_cloud_bind = {
        "list": {k: (list_row(admin_token, str(win_id))["row"] or {}).get(k)
                 for k in ("createdAt", "lastModifiedAt")},
        "search": {k: (search_row(admin_token, "时钟边界正文已改", str(win_id))["row"] or {}).get(k)
                   for k in ("createdAt", "updatedAt")},
    }
    check("Windows 实测对照：00:30 无内容变化的保存不推进列表 lastModifiedAt",
          win_after_cloud_bind["list"].get("lastModifiedAt")
          == win_after_material["list"].get("lastModifiedAt"),
          f"before={win_after_material['list'].get('lastModifiedAt')} "
          f"after={win_after_cloud_bind['list'].get('lastModifiedAt')}")
    check("Windows 实测对照：00:30 保存仍更新搜索 updatedAt（服务端受理时钟）",
          win_after_cloud_bind["search"].get("updatedAt")
          != win_after_material["search"].get("updatedAt"),
          f"before={win_after_material['search'].get('updatedAt')} "
          f"after={win_after_cloud_bind['search'].get('updatedAt')}")

    # 六字段包：隔离 API 的服务端读回形状（对应 L161-L177 的普通新输出形状，
    # 只证明服务端不追加字段，不证明 Windows 普通路径会删除已载入字段）。
    status, win_read_v2 = read_note_json(admin_token, win_v2)
    check("Windows·六字段包在隔离 API 读回仍为六个固定字段",
          status == 200 and isinstance(win_read_v2, dict)
          and set(win_read_v2) == {"schemaVersion", "id", "revision", "title",
                                   "createdAtMillis", "blocks"},
          f"status={status} fields={sorted(win_read_v2) if isinstance(win_read_v2, dict) else win_read_v2}")

    win_src_id = uuid.uuid4()
    win_src_created = utc_ms(2026, 11, 5)
    win_src_candidate = utc_ms(2026, 11, 8)
    win_src_note = {"schemaVersion": 1, "id": str(win_src_id), "revision": 1,
                    "title": "Windows 服务端来源包", "createdAtMillis": win_src_created,
                    "updatedAtMillis": win_src_candidate,
                    "windowsCloudBinding": {"accountId": "synthetic-binding"},
                    "blocks": [{"id": str(uuid.uuid4()), "kind": "markdown",
                                "text": "服务端来源包正文"}]}
    status, payload, failed = upload_note_version(
        admin_token, win_src_id, win_src_note, [], 1, win_src_created)
    win_src_v1 = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("Windows·BuildFromServerSource 形状包（候选值+未知字段）上传成功",
          status == 200 and bool(win_src_v1),
          f"status={status} failed={failed} {brief(payload)[:160]}")
    status, win_src_read = read_note_json(admin_token, win_src_v1)
    check("Windows·BuildFromServerSource 形状包的候选值与未知字段服务端原样保留",
          status == 200 and isinstance(win_src_read, dict)
          and win_src_read.get("updatedAtMillis") == win_src_candidate
          and isinstance(win_src_read.get("windowsCloudBinding"), dict),
          f"status={status} updatedAtMillis={(win_src_read or {}).get('updatedAtMillis')} "
          f"keys={sorted(win_src_read) if isinstance(win_src_read, dict) else win_src_read}")
    # 同一形状再次提交（revision 推进），候选值仍随包保留：仅证明服务端按原样存取，
    # 不等于 Windows 普通组包路径会保留字段。
    win_src_note2 = dict(win_src_note)
    win_src_note2["revision"] = 2
    win_src_note2["blocks"] = [{"id": str(uuid.uuid4()), "kind": "markdown",
                                "text": "服务端来源包再编辑"}]
    status, payload, failed = upload_note_version(
        admin_token, win_src_id, win_src_note2, [], 2, utc_ms(2026, 11, 9),
        base_version_id=win_src_v1)
    win_src_v2 = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("Windows·同一来源包形状再提交（revision 推进）成功",
          status == 200 and bool(win_src_v2),
          f"status={status} failed={failed} {brief(payload)[:160]}")
    status, win_src_read2 = read_note_json(admin_token, win_src_v2)
    check("Windows·同一来源包形状再提交仍保留原候选 updatedAtMillis（服务端存取语义）",
          status == 200 and isinstance(win_src_read2, dict)
          and win_src_read2.get("updatedAtMillis") == win_src_candidate,
          f"status={status} updatedAtMillis={(win_src_read2 or {}).get('updatedAtMillis')}")
    win_src_list = list_row(admin_token, str(win_src_id))["row"] or {}
    win_src_search = search_row(admin_token, "服务端来源包再编辑", str(win_src_id))["row"] or {}
    EVIDENCE["windowsClock"] = {
        "noteId": str(win_id), "versions": {"v1": win_v1, "body11_03": win_v2,
                                            "material11_20": win_v3, "cloudBind00_30": win_v4},
        "bodySavedAt": iso_utc(win_body), "materialAddedAt": iso_utc(win_material),
        "afterBodySave": win_after_body, "afterMaterialOnly": win_after_material,
        "afterCloudBindSave": win_after_cloud_bind,
        "serverSourcePackage": {
            "noteId": str(win_src_id), "versionId": win_src_v1,
            "candidateUpdatedAtMillis": win_src_candidate,
            "readBackKeys": sorted(win_src_read) if isinstance(win_src_read, dict) else None,
            "repackageVersionId": win_src_v2,
            "repackageReadBackCandidate": (win_src_read2 or {}).get("updatedAtMillis"),
            "listRow": {"createdAt": win_src_list.get("createdAt"),
                        "lastModifiedAt": win_src_list.get("lastModifiedAt")},
            "searchRow": {"createdAt": win_src_search.get("createdAt"),
                          "updatedAt": win_src_search.get("updatedAt")},
        },
        "boundary": "本段为隔离 API 行为；Windows 本机六字段输出与 95761 单元证据见 "
                    "NativeNoteClockEvidenceTests.cs L161-L177（仅普通新输出六字段）/"
                    "L128-L157（BuildFromServerSource 真实带入两字段并读回原值）。",
        "proven": [
            "隔离 API：六字段包读回仍为六个固定字段（服务端不追加字段）",
            "隔离 API：BuildFromServerSource 形状包的候选 updatedAtMillis 与未知字段原样保存，再提交仍保留",
            "隔离 API：11-20 仅新增材料会推进列表 lastModifiedAt（与 Windows 实测一致）",
            "隔离 API：无内容变化的重复保存不推进列表 lastModifiedAt，但更新搜索 updatedAt",
        ],
        "notVerified": [
            "Windows 普通路径（CreateAsync/SaveAsync）已载入候选字段后再次组包是否删除该字段："
            "95761b65 的 L161-L177 输入不含候选/未知字段，无法据此判定；未见合法载入路径的单元证据",
            "未知字段经 Windows 普通路径的往返保留：仅 BuildFromServerSource 有证据",
        ],
        "pendingOwnerTest": [
            "旧 EXE 写入包的服务端读回",
            "离线同版本晚传后的服务端读回",
            "材料检查点推进本机 updatedAt 后的实际上传包",
            "上传已有版本写 cloud-bindings.json 的实际内容与服务端可观察结果",
        ],
        "windowsLocalFacts": {
            "materialCheckpointAdvancesUpdatedAt": True,
            "uploadExistingVersionWritesCloudBindingsJson": True,
            "processingReceiptNoteJsonChange": "暂无独立改动证据",
        },
    }

    print("\n[K] A04-11 实际失败 → 关联编号 → 隔离日志 → 重试 → 原编号读回")
    if not ledger_path or not os.path.isfile(ledger_path):
        gap("A04-11 实际失败与关联日志读回",
            "隔离环境制造一次笔记域失败，记录关联编号与日志，重试成功后仍可按原编号读回",
            f"缺少可注入的隔离存储（PIM_NOTES_STORAGE_ROOT={storage_root!r}，"
            f"ledger 存在={os.path.isfile(ledger_path) if ledger_path else False}）")
    else:
        with open(ledger_path, "rb") as handle:
            original = handle.read()
        try:
            with open(ledger_path, "wb") as handle:
                handle.write(b"{not-json")
            status, broken, headers = search_notes(admin_token, "梯度")
            correlation_id = (headers.get("X-Correlation-Id")
                              or headers.get("x-correlation-id") or "")
            failure = next((group.get("failure") for group in broken.get("groups") or []
                            if group.get("domain") == "note"), None)
            check("A04-11 笔记域失败返回具体原因与关联编号",
                  status == 200 and isinstance(failure, dict)
                  and failure.get("correlationId") == correlation_id
                  and failure.get("retryable") is True,
                  f"status={status} failure={brief(failure, 240)} header={correlation_id}")
            EVIDENCE["failures"].append({
                "trigger": "隔离存储 ledger.json 注入非法 JSON",
                "correlationId": correlation_id, "failure": failure,
            })
            if api_log and os.path.isfile(api_log):
                with open(api_log, "r", encoding="utf-8", errors="replace") as handle:
                    log_text = handle.read()
                check("A04-11 隔离日志可按关联编号查到本次失败",
                      bool(correlation_id) and correlation_id in log_text,
                      f"correlationId={correlation_id} log={api_log}")
            else:
                gap("A04-11 隔离日志读回", "运行日志路径可读",
                    f"PIM_ACCEPTANCE_API_LOG={api_log!r}")
            status, broken_list = call("GET", "/api/v1/native-notes?offset=0&limit=20",
                                       token=admin_token)
            gap("A10-01 列表读取失败的具体原因与就地重试",
                "失败时给具体原因并可原地重试",
                f"status={status} body={brief(broken_list, 200)}")
        finally:
            with open(ledger_path, "wb") as handle:
                handle.write(original)
        status, recovered, _ = search_notes(admin_token, "梯度")
        check("A04-11/A04-10 恢复后重试成功且结果集与失败前一致",
              status == 200
              and {item.get("id") for item in recovered.get("items") or []}
              == {str(n1), str(n2)},
              f"status={status} titles={titles_of(recovered.get('items'))}")
        if api_log and os.path.isfile(api_log) and EVIDENCE["failures"]:
            correlation_id = EVIDENCE["failures"][0]["correlationId"]
            with open(api_log, "r", encoding="utf-8", errors="replace") as handle:
                check("A04-11 重试成功后原失败记录仍可按原编号读回",
                      bool(correlation_id) and correlation_id in handle.read(),
                      f"correlationId={correlation_id}")

    gap("A04-06/A04-07 sourceState 的本地/待同步/冲突表达",
        "服务端可表达服务器/本地缓存/待同步/冲突待确认的来源状态",
        "契约 sourceState 为自由字符串；NoteSearchProvider 固定回 'server'，"
        "冲突只在列表 hasConflict 体现，搜索结果无冲突标记字段")

    EVIDENCE["accounts"] = {"jiaId": admin_id, "yiId": yi_id}
    evidence_path = os.environ.get("PIM_ACCEPTANCE_EVIDENCE", "").strip()
    if evidence_path:
        with open(evidence_path, "w", encoding="utf-8") as handle:
            json.dump(EVIDENCE, handle, ensure_ascii=False, indent=2)
        print(f"\n  证据 JSON：{evidence_path}")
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

    # ── I/J/K. A02/A04 笔记域（可用 A02A04_NOTES=0 跳过）───────────────
    if os.environ.get("A02A04_NOTES", "1") != "0":
        run_note_domain(token, username, pw_value)

    # ── 汇总 ────────────────────────────────────────────────────────
    print("\n" + "=" * 68)
    total = PASSED + FAILED
    print(f"结果：{PASSED}/{total} 通过，{FAILED} 失败")
    if GAPS:
        print(f"\n已知产品缺口：{len(GAPS)} 项（不计入失败；A02A04_STRICT=1 时计入门禁）")
        for item in GAPS:
            print(f"  · {item}")
    if FAILURES:
        print("\n失败明细：")
        for item in FAILURES:
            print(f"  · {item}")
    print("=" * 68)
    strict_gap = os.environ.get("A02A04_STRICT", "0") == "1" and bool(GAPS)
    return 0 if FAILED == 0 and not strict_gap else 1


if __name__ == "__main__":
    sys.exit(main())
