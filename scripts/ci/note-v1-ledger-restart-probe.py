#!/usr/bin/env python3
"""在隔离接口验收作业里真实重启 API，核对旧 v1 笔记账本的迁移读回。

边界
----
* ``prepare`` 在完整接口验收、处理时钟探针之后运行：用甲的真实令牌读一遍
  列表两序、每篇当前版本、列表续读和搜索续读，然后把临时存储里的
  ``ledger.json`` 降成 v1 形状（无内容时钟字段、包根冒充 lastModifiedAt）。
* 工作流随后停掉旧 API、用同一数据库、同一 JWT/DataProtection 与同一存储根
  重新启动，并写出进程证据（旧/新 PID、日志行号、监听标记、库与存储指纹）。
* ``verify`` 用同一个账号再读一遍完全相同的接口，断言逐篇身份、两序顺序、
  当前版本、分页/搜索续读和同步/处理状态都不变，且磁盘账本已完成 v2 迁移。

输入
----
``ACCEPTANCE_BASE``                   隔离 API 基地址
``PIM_NOTES_STORAGE_ROOT``            本次运行的笔记存储根
``PIM_ACCEPTANCE_SEED_CREDENTIALS``   api-acceptance.py 写出的一次性甲/乙凭据
``PIM_V1_LEDGER_EVIDENCE``            本探针证据 JSON（prepare 写入，verify 追加）
``PIM_V1_LEDGER_PROCESS_EVIDENCE``    verify 时读取的重启进程证据
``PIM_TEST_CONN``                     作业内临时 PostgreSQL 连接串（只记录脱敏指纹）

证据只写身份、状态、时间和散列；不写密码、令牌或连接串原文。
"""

import hashlib
import importlib.util
import json
import os
import re
import sys
import time
import urllib.parse
import uuid
from pathlib import Path


HERE = Path(__file__).resolve().parent
spec = importlib.util.spec_from_file_location("api_acceptance", HERE / "api-acceptance.py")
api = importlib.util.module_from_spec(spec)
spec.loader.exec_module(api)

STORAGE_ROOT = os.environ.get("PIM_NOTES_STORAGE_ROOT", "").strip()
CREDENTIALS = os.environ.get("PIM_ACCEPTANCE_SEED_CREDENTIALS", "").strip()
EVIDENCE_PATH = os.environ.get("PIM_V1_LEDGER_EVIDENCE", "").strip()
PROCESS_EVIDENCE = os.environ.get("PIM_V1_LEDGER_PROCESS_EVIDENCE", "").strip()

V1_BOGUS_LAST_MODIFIED = "2001-01-01T00:00:00+00:00"
RESUMED_SAVED_MS = api.utc_ms(2026, 11, 21)
V1_DROPPED_FIELDS = (
    "contentSavedAtMillis",
    "contentFingerprint",
    "contentClockResolved",
    "noteCreatedAtMillis",
)
PROCESSING_SCALARS = (
    "uploadPhase",
    "state",
    "transcriptionState",
    "organizationState",
)
AUDIO_SCALARS = (
    "recordingCount",
    "totalSamples",
    "sampleRate",
    "totalDurationMilliseconds",
)

PASSED = 0
FAILED = []
CHECKS = []


def check(name, ok, detail=""):
    global PASSED
    CHECKS.append({"name": name, "ok": bool(ok), "detail": detail})
    if ok:
        PASSED += 1
        print(f"  OK  {name}")
    else:
        FAILED.append(f"{name} :: {detail}")
        print(f"  BAD {name} :: {detail}")
    return bool(ok)


def require(condition, message):
    if not condition:
        raise ValueError(message)


def response_error(status, payload, headers):
    body = payload if isinstance(payload, dict) else {}
    return {
        "status": status,
        "code": body.get("code"),
        "message": body.get("message"),
        "correlationId": next(
            (value for name, value in headers.items()
             if name.lower() == "x-correlation-id"),
            body.get("correlationId"),
        ),
    }


def request(method, path, token=None, body=None):
    status, payload, headers = api.call_full(method, path, token=token, body=body)
    if status != 200:
        raise ValueError(f"{method} {path} -> {response_error(status, payload, headers)}")
    return api.data_of(payload) or {}


def login():
    credentials = json.loads(Path(CREDENTIALS).read_text(encoding="utf-8"))["jia"]
    status, payload = api.call(
        "POST", "/api/v1/auth/login", {
            "username": credentials["username"],
            "password": credentials["password"],
        })
    body = api.data_of(payload) or {}
    token = body.get("accessToken") if isinstance(body, dict) else None
    require(status == 200 and token, f"甲登录失败：status={status} body={api.brief(payload, 160)}")
    me = request("GET", "/api/v1/auth/me", token=token)
    admin_id = me.get("id") or me.get("userId")
    require(admin_id, f"/api/v1/auth/me 缺账号身份：{api.brief(me, 160)}")
    return token, str(uuid.UUID(str(admin_id)))


def database_fingerprint():
    connection = os.environ.get("PIM_TEST_CONN", "").strip()
    if not connection:
        return None
    sanitized = re.sub(r"(?i)(^|;)password=[^;]*", r"\1", connection)
    return {
        "sha256": hashlib.sha256(sanitized.encode("utf-8")).hexdigest(),
        "sanitized": sanitized,
    }


def summary_row(row):
    audio = row.get("audio") or {}
    processing = row.get("processing") or {}
    return {
        "noteId": row.get("noteId"),
        "title": row.get("title"),
        "currentVersionId": row.get("currentVersionId"),
        "createdAt": row.get("createdAt"),
        "lastModifiedAt": row.get("lastModifiedAt"),
        "hasConflict": row.get("hasConflict"),
        "audio": {key: audio.get(key) for key in AUDIO_SCALARS},
        "processing": {key: processing.get(key) for key in PROCESSING_SCALARS},
        "processingTimestamps": {
            "uploadCreatedAt": processing.get("uploadCreatedAt"),
            "transcriptionUpdatedAt": processing.get("transcriptionUpdatedAt"),
            "organizationUpdatedAt": processing.get("organizationUpdatedAt"),
        },
    }


def read_list(token, sort, limit=50):
    query = urllib.parse.urlencode({"offset": 0, "limit": limit, "sort": sort})
    status, payload, headers = api.call_full("GET", f"/api/v1/native-notes?{query}", token=token)
    body = api.data_of(payload) or {}
    require(status == 200, f"列表 {sort} 读取失败：{response_error(status, payload, headers)}")
    return {
        "sort": sort,
        "status": status,
        "total": body.get("total"),
        "offset": body.get("offset"),
        "nextCursorPresent": "nextCursor" in body,
        "nextCursor": body.get("nextCursor"),
        "items": [summary_row(row) for row in body.get("items") or []],
    }


def list_items(page):
    return page["items"]


def walk_list(token, sort, page_size=3):
    """按真实 nextCursor 续读到显式 null，并逐页核对字段存在性。"""
    pages = []
    ordered = []
    totals = set()
    cursor = None
    seen = set()
    for index in range(40):
        params = {"offset": 0, "limit": page_size, "sort": sort}
        if cursor is not None:
            params["cursor"] = cursor
        path = "/api/v1/native-notes?" + urllib.parse.urlencode(params)
        status, payload, headers = api.call_full("GET", path, token=token)
        body = api.data_of(payload) or {}
        require(status == 200, f"列表续读 {sort} 第 {index + 1} 页失败："
                               f"{response_error(status, payload, headers)}")
        present = "nextCursor" in body
        next_cursor = body.get("nextCursor")
        ids = [row.get("noteId") for row in body.get("items") or []]
        server_total = body.get("total")
        if isinstance(server_total, int):
            totals.add(server_total)
        pages.append({
            "page": index + 1,
            "request": {key: value for key, value in params.items()},
            "status": status,
            "returned": len(ids),
            "noteIds": ids,
            "serverTotal": server_total,
            "nextCursorPresent": present,
            "nextCursor": next_cursor,
        })
        require(len(ids) == len(set(ids)), f"列表续读 {sort} 第 {index + 1} 页内出现重复 noteId")
        ordered.extend(ids)
        require(present, f"列表续读 {sort} 第 {index + 1} 页未返回 nextCursor 字段")
        if next_cursor is None:
            require(len(ordered) == len(set(ordered)),
                    f"列表续读 {sort} 跨页出现重复 noteId")
            require(len(totals) <= 1, f"列表续读 {sort} 的 total 在页间变化：{sorted(totals)}")
            if totals:
                require(len(ordered) == next(iter(totals)),
                        f"列表续读 {sort} 行数 {len(ordered)} 与服务端 total {next(iter(totals))} 不一致")
            return {"sort": sort, "pages": pages, "orderedNoteIds": ordered,
                    "unique": True, "serverTotal": next(iter(totals)) if totals else None,
                    "complete": True, "lastPageExplicitNull": True}
        require(isinstance(next_cursor, str) and next_cursor not in seen,
                f"列表续读 {sort} 出现重复或非法游标：{next_cursor!r}")
        seen.add(next_cursor)
        cursor = next_cursor
    raise ValueError(f"列表续读 {sort} 超过 40 页仍未结束")


def search_page(token, query, page, revision=None, page_size=2):
    params = {
        "q": query, "scope": "note", "sort": "recent_created",
        "page": page, "pageSize": page_size, "match": "all",
    }
    if revision is not None:
        params["resultSetRevision"] = revision
    path = "/api/v1/search?" + urllib.parse.urlencode(params)
    status, payload, headers = api.call_full("GET", path, token=token)
    body = api.data_of(payload) or {}
    require(status == 200, f"搜索第 {page} 页失败：{response_error(status, payload, headers)}")
    return {
        "page": page,
        "request": params,
        "revision": body.get("resultSetRevision"),
        "totalPages": body.get("totalPages"),
        "totalCount": body.get("totalCount"),
        "noteFields": body.get("noteFields"),
        "ids": [item.get("id") for item in body.get("items") or []],
        "items": [{
            "id": item.get("id"),
            "title": item.get("title"),
            "createdAt": item.get("createdAt"),
            "updatedAt": item.get("updatedAt"),
        } for item in body.get("items") or []],
    }


def walk_search(token, query="梯度"):
    first = search_page(token, query, 1)
    require(first["revision"], "搜索首页未返回 resultSetRevision")
    require(isinstance(first["totalPages"], int) and first["totalPages"] >= 1,
            f"搜索 totalPages 非法：{first['totalPages']!r}")
    pages = [first]
    totals = set()
    if isinstance(first["totalCount"], int):
        totals.add(first["totalCount"])
    for page_number in range(2, first["totalPages"] + 1):
        page = search_page(token, query, page_number, revision=first["revision"])
        require(page["revision"] == first["revision"],
                f"搜索第 {page_number} 页 resultSetRevision 变化："
                f"{first['revision']} -> {page['revision']}")
        if isinstance(page["totalCount"], int):
            totals.add(page["totalCount"])
        pages.append(page)
    ordered = [note_id for page in pages for note_id in page["ids"]]
    require(len(ordered) == len(set(ordered)), "搜索续读跨页出现重复 noteId")
    require(len(totals) <= 1, f"搜索续读的 totalCount 在页间变化：{sorted(totals)}")
    if totals:
        require(len(ordered) == next(iter(totals)),
                f"搜索续读行数 {len(ordered)} 与服务端 totalCount {next(iter(totals))} 不一致")
    return {
        "query": query,
        "revision": first["revision"],
        "totalPages": first["totalPages"],
        "totalCount": next(iter(totals)) if totals else None,
        "pages": pages,
        "orderedNoteIds": ordered,
        "unique": True,
        "complete": True,
    }


def read_current(token, note_id):
    status, payload, headers = api.call_full(
        "GET", f"/api/v1/native-notes/{note_id}/current", token=token)
    body = api.data_of(payload) or {}
    upload = body.get("upload") or {}
    try:
        source = json.loads(body.get("inputJson") or "{}")
    except (TypeError, ValueError):
        source = {}
    note = source.get("note") or {}
    return {
        "noteId": str(note_id),
        "status": status,
        "versionId": upload.get("versionId"),
        "phase": upload.get("phase"),
        "isCurrent": upload.get("isCurrent"),
        "inputRevision": note.get("revision"),
        "inputCreatedAtMillis": note.get("createdAtMillis"),
        "inputUpdatedAtMillis": note.get("updatedAtMillis"),
        "error": None if status == 200 else response_error(status, payload, headers),
    }


def find_ledger(admin_id):
    require(STORAGE_ROOT, "缺少 PIM_NOTES_STORAGE_ROOT")
    root = Path(STORAGE_ROOT)
    direct = root / admin_id / "ledger.json"
    if direct.is_file():
        return direct
    for candidate in root.glob("*/ledger.json"):
        if candidate.parent.name.lower() == admin_id.lower():
            return candidate
    raise ValueError(f"存储根 {root} 下找不到 {admin_id} 的 ledger.json")


def read_json(path):
    return json.loads(path.read_text(encoding="utf-8"))


def clock_matches(value, millis):
    if value is None or millis is None:
        return value is None and millis is None
    return api.same_instant(value, millis)


def ledger_shape(document):
    versions = document.get("versions") or {}
    heads = document.get("heads") or {}
    return {
        "schemaVersion": document.get("schemaVersion"),
        "versions": len(versions),
        "heads": len(heads),
        "versionKeys": sorted(versions),
        "headKeys": sorted(heads),
    }


def read_snapshot(token):
    edited = read_list(token, "recent_edited")
    created = read_list(token, "recent_created")
    require(isinstance(edited.get("total"), int) and edited["total"] == len(edited["items"]),
            f"最近编辑列表总数 {edited.get('total')} 超过单页快照 {len(edited['items'])}")
    require(isinstance(created.get("total"), int) and created["total"] == len(created["items"]),
            f"最近创建列表总数 {created.get('total')} 超过单页快照 {len(created['items'])}")
    items = list_items(edited)
    currents = [read_current(token, row["noteId"]) for row in items]
    return {
        "list": {"recent_edited": edited, "recent_created": created},
        "current": currents,
        "continuation": {
            "recent_edited": walk_list(token, "recent_edited"),
            "recent_created": walk_list(token, "recent_created"),
            "search": walk_search(token, "梯度"),
        },
    }


def current_version_mismatches(snapshot):
    rows = list_items(snapshot["list"]["recent_edited"])
    currents = {item["noteId"]: item for item in snapshot["current"]}
    mismatches = []
    for row in rows:
        item = currents.get(row["noteId"])
        if not item:
            mismatches.append({"noteId": row["noteId"], "error": "missing /current read"})
            continue
        if item.get("status") != 200:
            mismatches.append({"noteId": row["noteId"], "error": item.get("error")})
            continue
        if item.get("versionId") != row.get("currentVersionId"):
            mismatches.append({
                "noteId": row["noteId"],
                "listCurrentVersionId": row.get("currentVersionId"),
                "currentReadVersionId": item.get("versionId"),
            })
    return mismatches


def per_note_status(snapshot):
    statuses = []
    for row in list_items(snapshot["list"]["recent_edited"]):
        statuses.append({
            "noteId": row["noteId"],
            "title": row["title"],
            "currentVersionId": row["currentVersionId"],
            "createdAt": row["createdAt"],
            "lastModifiedAt": row["lastModifiedAt"],
            "hasConflict": row["hasConflict"],
            "recordingCount": row["audio"]["recordingCount"],
            "totalDurationMilliseconds": row["audio"]["totalDurationMilliseconds"],
            "processing": row["processing"],
            "processingTimestamps": row["processingTimestamps"],
        })
    return statuses


def resumed_edit_clock(snapshot):
    row = next((item for item in list_items(snapshot["list"]["recent_edited"])
                if item.get("title") == "甲·正文定位"), None)
    if not row:
        return {"title": "甲·正文定位", "status": "missing"}
    search = next((item
                   for page in snapshot["continuation"]["search"]["pages"]
                   for item in page["items"]
                   if item.get("id") == row["noteId"]), None)
    current = next((item for item in snapshot.get("current") or []
                    if item.get("noteId") == row["noteId"]), None) or {}
    verified = (
        api.same_instant(row.get("lastModifiedAt"), RESUMED_SAVED_MS)
        and api.same_instant((search or {}).get("updatedAt"), RESUMED_SAVED_MS)
        and current.get("status") == 200
        and current.get("versionId") == row.get("currentVersionId")
        and current.get("isCurrent") is True
        and current.get("inputUpdatedAtMillis") == RESUMED_SAVED_MS
    )
    return {
        "title": row["title"],
        "noteId": row["noteId"],
        "currentVersionId": row["currentVersionId"],
        "listLastModifiedAt": row["lastModifiedAt"],
        "searchUpdatedAt": (search or {}).get("updatedAt"),
        "currentInputUpdatedAtMillis": current.get("inputUpdatedAtMillis"),
        "expectedSavedAt": api.iso_utc(RESUMED_SAVED_MS),
        "status": "verified" if verified else "mismatch",
    }


def recording_state_not_verified(snapshot):
    row = next((item for item in list_items(snapshot["list"]["recent_edited"])
                if (item.get("audio") or {}).get("recordingCount", 0) > 0), None)
    fields = sorted((row.get("audio") or {}).keys()) if row else []
    return {
        "name": "录音进行中/暂停状态的公共来源",
        "status": "NOT_VERIFIED",
        "observedAudioFields": fields,
        "detail": "公共列表与 /current 没有 recordingState、paused 或 isRecording 字段；"
                  "实际录制/暂停状态只在客户端本机，本探针不能把缺失字段当作通过。",
    }


def write_evidence(payload):
    path = Path(EVIDENCE_PATH)
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(payload, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(f"  证据 JSON：{path}")


def load_evidence():
    path = Path(EVIDENCE_PATH)
    require(path.is_file(), f"缺少 prepare 证据：{path}")
    return read_json(path)


def prepare():
    require(EVIDENCE_PATH, "缺少 PIM_V1_LEDGER_EVIDENCE")
    token, admin_id = login()
    ledger_path = find_ledger(admin_id)
    raw_before = ledger_path.read_bytes()
    ledger_before = json.loads(raw_before.decode("utf-8"))
    before = read_snapshot(token)

    versions = ledger_before.get("versions") or {}
    heads = ledger_before.get("heads") or {}
    require(versions and heads, "账本为空，无法构造旧 v1 迁移证据")
    for note_id, version_id in heads.items():
        require(version_id in versions, f"账本 head {note_id} 指向不存在的版本 {version_id}")

    downgraded = json.loads(raw_before.decode("utf-8"))
    for entry in (downgraded.get("versions") or {}).values():
        entry["lastModifiedAt"] = V1_BOGUS_LAST_MODIFIED
        for field in V1_DROPPED_FIELDS:
            entry.pop(field, None)
    downgraded["schemaVersion"] = 1
    raw_downgraded = json.dumps(downgraded, ensure_ascii=False, separators=(",", ":")).encode("utf-8")
    ledger_path.write_bytes(raw_downgraded)

    evidence = {
        "schemaVersion": 1,
        "generatedAt": api.iso_utc(int(time.time() * 1000)),
        "apiBase": api.BASE,
        "adminId": admin_id,
        "storageRoot": str(Path(STORAGE_ROOT).resolve()),
        "ledgerPath": str(ledger_path),
        "database": database_fingerprint(),
        "ledger": {
            "before": ledger_shape(ledger_before),
            "sha256Before": hashlib.sha256(raw_before).hexdigest(),
            "downgraded": {
                "schemaVersion": 1,
                "bogusLastModifiedAt": V1_BOGUS_LAST_MODIFIED,
                "droppedFields": list(V1_DROPPED_FIELDS),
                "versions": len(downgraded.get("versions") or {}),
                "heads": len(downgraded.get("heads") or {}),
            },
            "sha256Downgraded": hashlib.sha256(raw_downgraded).hexdigest(),
        },
        "preRestart": before,
        "perNoteStatus": per_note_status(before),
        "resumedEditClock": resumed_edit_clock(before),
        "currentReadFailures": [
            item for item in before["current"] if item.get("status") != 200
        ],
        "currentVersionMismatches": current_version_mismatches(before),
        "notVerified": [recording_state_not_verified(before)],
        "readFailureCoverage": {
            "listStorageFailure": "由 scripts/ci/api-acceptance.py [K] A10-01 在真实隔离存储上"
                                   "注入坏账本，覆盖 503/50301、关联编号、同一请求重试和恢复后原顺序。",
            "perNoteCurrent": "本探针在重启前后逐篇读取 /current，全部要求 200；"
                              "无录音笔记必须返回 recordingCount=0，不与读取失败混同。",
            "noRecordingNoteIds": [
                row["noteId"] for row in before["list"]["recent_edited"]["items"]
                if (row.get("audio") or {}).get("recordingCount") == 0
            ],
            "withRecordingNoteIds": [
                row["noteId"] for row in before["list"]["recent_edited"]["items"]
                if (row.get("audio") or {}).get("recordingCount", 0) > 0
            ],
        },
        "continuationContracts": {
            "listRecentEdited": "limit=3 的 nextCursor 逐页续读到显式 null",
            "listRecentCreated": "limit=3 的 nextCursor 逐页续读到显式 null",
            "search": "page/pageSize 配合同一 resultSetRevision 跨页续读",
        },
    }
    write_evidence(evidence)

    check("v1 准备：真实账本已写入旧形状", ledger_path.is_file()
          and read_json(ledger_path).get("schemaVersion") == 1
          and all(field not in entry for entry in read_json(ledger_path)["versions"].values()
                  for field in V1_DROPPED_FIELDS),
          f"ledger={ledger_path}")
    check("v1 准备：两序与逐篇当前版本可读回",
          all(row.get("noteId") and row.get("currentVersionId")
              for row in before["list"]["recent_edited"]["items"])
          and all(item["status"] == 200 for item in before["current"]),
          f"notes={len(before['list']['recent_edited']['items'])} "
          f"current={[(item['noteId'], item['status']) for item in before['current']]}")
    mismatches = current_version_mismatches(before)
    check("v1 准备：列表 currentVersionId 与逐篇 /current 精确一致",
          not mismatches, api.brief(mismatches, 480))
    resumed = evidence["resumedEditClock"]
    check("v1 准备：续录保存时钟在 /current、列表与搜索均为 11-21 保存时刻",
          resumed.get("status") == "verified", api.brief(resumed, 420))
    check("v1 准备：无录音为 recordingCount=0，读取失败单独留证",
          not evidence["currentReadFailures"]
          and all(row["audio"]["recordingCount"] is not None
                  for row in before["list"]["recent_edited"]["items"]),
          f"readFailures={api.brief(evidence['currentReadFailures'], 300)} "
          f"noRecording={len(evidence['readFailureCoverage']['noRecordingNoteIds'])} "
          f"withRecording={len(evidence['readFailureCoverage']['withRecordingNoteIds'])}")
    check("v1 准备：列表两序续读至显式 null，搜索按 resultSetRevision 续读",
          before["continuation"]["recent_edited"]["lastPageExplicitNull"]
          and before["continuation"]["recent_created"]["lastPageExplicitNull"]
          and before["continuation"]["search"]["complete"],
          f"editedPages={len(before['continuation']['recent_edited']['pages'])} "
          f"createdPages={len(before['continuation']['recent_created']['pages'])} "
          f"searchPages={before['continuation']['search']['totalPages']}")

    print(f"  PREPARED ledger={ledger_path} schema=v1 versions={len(versions)} heads={len(heads)}")
    return 0 if not FAILED else 1


def compare_pages(before, after, label):
    ok = (before["orderedNoteIds"] == after["orderedNoteIds"]
          and before["pages"][-1]["nextCursorPresent"]
          and before["pages"][-1]["nextCursor"] is None
          and after["pages"][-1]["nextCursorPresent"]
          and after["pages"][-1]["nextCursor"] is None)
    check(f"真实重启后 {label} 续读顺序与末页显式 null 不变", ok,
          f"before={before.get('orderedNoteIds')} after={after.get('orderedNoteIds')}")
    return ok


def first_item_diff(before, after):
    for index, (left, right) in enumerate(zip(before, after)):
        if left != right:
            return {
                "index": index,
                "noteId": left.get("noteId"),
                "fields": {key: [left.get(key), right.get(key)]
                           for key in left if left.get(key) != right.get(key)},
            }
    if len(before) != len(after):
        return {"length": [len(before), len(after)],
                "extraBefore": before[len(after):][:3],
                "extraAfter": after[len(before):][:3]}
    return None


def compare_snapshots(before, after):
    before_edited = before["list"]["recent_edited"]
    after_edited = after["list"]["recent_edited"]
    before_created = before["list"]["recent_created"]
    after_created = after["list"]["recent_created"]
    check("真实重启后两种排序的逐篇身份、版本与时间不变",
          len(before_edited["items"]) == len(after_edited["items"])
          and len(before_created["items"]) == len(after_created["items"])
          and before_edited["items"] == after_edited["items"]
          and before_created["items"] == after_created["items"],
          "firstDiff=" + api.brief(
              first_item_diff(before_edited["items"], after_edited["items"]), 360))
    check("真实重启后每篇 /current 读回同一当前版本",
          before["current"] == after["current"],
          api.brief([{left.get("noteId"): [left.get("versionId"), right.get("versionId"),
                                           left.get("status"), right.get("status")]}
                     for left, right in zip(before["current"], after["current"])
                     if left != right], 360))
    compare_pages(before["continuation"]["recent_edited"],
                  after["continuation"]["recent_edited"], "最近编辑")
    compare_pages(before["continuation"]["recent_created"],
                  after["continuation"]["recent_created"], "最近创建")
    before_search = before["continuation"]["search"]
    after_search = after["continuation"]["search"]
    check("真实重启后搜索续读身份、修订号与页序不变",
          before_search["orderedNoteIds"] == after_search["orderedNoteIds"]
          and before_search["revision"] == after_search["revision"]
          and before_search["totalPages"] == after_search["totalPages"],
          f"before={before_search['orderedNoteIds']} after={after_search['orderedNoteIds']} "
          f"revision={before_search['revision']}->{after_search['revision']}")


def verify_process(evidence):
    require(PROCESS_EVIDENCE and Path(PROCESS_EVIDENCE).is_file(),
            f"缺少重启进程证据：{PROCESS_EVIDENCE!r}")
    process = read_json(Path(PROCESS_EVIDENCE))
    new_pid = int(process.get("newPid") or 0)
    old_pid = int(process.get("oldPid") or 0)
    try:
        os.kill(new_pid, 0)
        new_alive = True
    except OSError:
        new_alive = False
    try:
        os.kill(old_pid, 0)
        old_alive = True
    except OSError:
        old_alive = False
    cmdline = ""
    if new_alive:
        try:
            cmdline = Path(f"/proc/{new_pid}/cmdline").read_text(
                encoding="utf-8", errors="replace").replace("\x00", " ")
        except OSError:
            cmdline = ""
    check("真实重启：旧/新 PID 不同，旧进程已退出，新进程仍在服务",
          old_pid > 0 and new_pid > 0 and old_pid != new_pid
          and not old_alive and new_alive,
          f"old={old_pid} alive={old_alive} new={new_pid} alive={new_alive} "
          f"cmdline={cmdline[:160]}")
    check("真实重启：新进程日志出现监听与启动完成标记",
          bool(process.get("newLogHasListening"))
          and bool(process.get("newLogHasApplicationStarted")),
          f"log={process.get('apiLog')} oldLines={process.get('oldLogLines')} "
          f"newLines={process.get('newLogLines')} "
          f"startLine={process.get('newLogStartLine')}")
    check("真实重启：数据库与存储根与重启前一致",
          process.get("database", {}).get("sha256")
          == (evidence.get("database") or {}).get("sha256")
          and process.get("storageRoot") == evidence.get("storageRoot"),
          f"db={api.brief(process.get('database'), 140)} "
          f"storage={process.get('storageRoot')} expected={evidence.get('storageRoot')}")

    after = evidence.get("afterRestart") or {}
    before_status = {item["noteId"]: item for item in evidence.get("perNoteStatus") or []}
    after_status = {item["noteId"]: item for item in after.get("perNoteStatus") or []}
    status_diff = next(
        ({key: [before_status[key], after_status.get(key)]}
         for key in before_status
         if before_status.get(key) != after_status.get(key)),
        None,
    )
    check("真实重启后逐篇同步/处理状态保持（无录音仍为零记录，所有 /current 可读）",
          before_status.keys() == after_status.keys()
          and all((before_status[key].get("processing") == after_status[key].get("processing"))
                  and (before_status[key].get("recordingCount")
                       == after_status[key].get("recordingCount"))
                  and (before_status[key].get("lastModifiedAt")
                       == after_status[key].get("lastModifiedAt"))
                  for key in before_status)
          and all(item.get("status") == 200 for item in after.get("current") or []),
          "firstDiff=" + api.brief(status_diff, 400))
    return process


def verify():
    evidence = load_evidence()
    token, admin_id = login()
    require(admin_id == evidence.get("adminId"),
            f"重启前后账号不一致：{evidence.get('adminId')} -> {admin_id}")
    after = read_snapshot(token)
    evidence["afterRestart"] = after
    evidence["afterRestart"]["perNoteStatus"] = per_note_status(after)
    evidence["afterRestart"]["currentReadFailures"] = [
        item for item in after["current"] if item.get("status") != 200
    ]
    evidence["afterRestart"]["currentVersionMismatches"] = current_version_mismatches(after)
    evidence["afterRestart"]["ledger"] = {}

    ledger_path = Path(evidence["ledgerPath"])
    require(ledger_path.is_file(), f"重启后账本不存在：{ledger_path}")
    raw_after = ledger_path.read_bytes()
    ledger_after = json.loads(raw_after.decode("utf-8"))
    evidence["afterRestart"]["ledger"] = {
        "shape": ledger_shape(ledger_after),
        "sha256": hashlib.sha256(raw_after).hexdigest(),
    }

    compare_snapshots(evidence["preRestart"], after)
    check("真实重启后列表 currentVersionId 仍与逐篇 /current 精确一致",
          not evidence["afterRestart"]["currentVersionMismatches"],
          api.brief(evidence["afterRestart"]["currentVersionMismatches"], 480))

    versions = ledger_after.get("versions") or {}
    heads = ledger_after.get("heads") or {}
    check("迁移后账本为 v2，旧 v1 缓存字段已清除",
          ledger_after.get("schemaVersion") == 2
          and all(entry.get("lastModifiedAt") is None for entry in versions.values()),
          f"schema={ledger_after.get('schemaVersion')} "
          f"lastModified={sorted({str(entry.get('lastModifiedAt')) for entry in versions.values()})}")

    before_rows = {row["noteId"]: row for row in list_items(evidence["preRestart"]["list"]["recent_edited"])}
    clock_ok = True
    clock_diff = []
    for note_id, row in before_rows.items():
        version_id = heads.get(note_id)
        entry = versions.get(version_id) if version_id else None
        if not entry:
            clock_ok = False
            clock_diff.append({note_id: "head-version-missing"})
            continue
        actual_created = entry.get("noteCreatedAtMillis")
        actual_modified = entry.get("contentSavedAtMillis")
        if (not clock_matches(row.get("createdAt"), actual_created)
                or not clock_matches(row.get("lastModifiedAt"), actual_modified)
                or entry.get("contentClockResolved") is not True
                or entry.get("lastModifiedAt") is not None):
            clock_ok = False
            clock_diff.append({
                note_id: {
                    "expectedCreated": row.get("createdAt"),
                    "actualCreated": actual_created,
                    "expectedModified": row.get("lastModifiedAt"),
                    "actualModified": actual_modified,
                    "resolved": entry.get("contentClockResolved"),
                    "lastModifiedAt": entry.get("lastModifiedAt"),
                },
            })
    check("迁移后每个当前版本从真实包内容重算可信/未知编辑时钟",
          clock_ok, api.brief(clock_diff[:8], 480))

    expected_resumed = evidence.get("resumedEditClock") or {}
    observed_resumed = resumed_edit_clock(after)
    check("真实重启后续录编辑时钟仍取 11-21 保存时刻（/current、列表、搜索）",
          expected_resumed.get("status") == "verified"
          and observed_resumed == expected_resumed,
          api.brief({"expected": expected_resumed, "observed": observed_resumed}, 520))
    print("  NOT-VERIFIED 录音进行中/暂停状态没有公共 API 字段，保留为缺口")

    process = verify_process(evidence)
    evidence["process"] = process
    evidence["verification"] = {
        "passed": PASSED,
        "failed": list(FAILED),
        "checks": CHECKS,
        "notVerified": evidence.get("notVerified") or [],
    }
    write_evidence(evidence)
    print(f"  VERIFIED passed={PASSED} failed={len(FAILED)}")
    return 0 if not FAILED else 1


def main():
    mode = sys.argv[1] if len(sys.argv) > 1 else ""
    if mode not in ("prepare", "verify"):
        print("usage: note-v1-ledger-restart-probe.py prepare|verify", file=sys.stderr)
        return 2
    try:
        return prepare() if mode == "prepare" else verify()
    except (OSError, ValueError, KeyError, TypeError) as error:
        print(f"  BAD {mode} :: {error}", file=sys.stderr)
        if EVIDENCE_PATH:
            try:
                payload = load_evidence() if Path(EVIDENCE_PATH).is_file() else {
                    "schemaVersion": 1,
                    "generatedAt": api.iso_utc(int(time.time() * 1000)),
                }
                payload.setdefault("verification", {})["crashed"] = str(error)
                payload["verification"]["failed"] = list(FAILED) + [str(error)]
                write_evidence(payload)
            except Exception:
                pass
        return 1


if __name__ == "__main__":
    sys.exit(main())
