#!/usr/bin/env python3
"""Q08 task/event search independent probe.

Runs against a real PIM API and a disposable database. It seeds one isolated
account, then checks task checklist/task-book hits, recurring event
location/attendee hits, occurrence identity, domain failure isolation and the
legacy/new /api/v1/search parameter surfaces.

Environment:
  Q08_BASE        API base URL (default http://127.0.0.1:5999)
  Q08_NOTE_ROOT   Native note storage root used by the API process
                  (default /tmp/q08-verify/notes)
  Q08_OUT         JSON evidence output path
                  (default /tmp/q08-verify/q08-evidence.json)
  Q08_USERNAME    Optional fixed isolated account username (default random)
  Q08_PASSWORD    Optional fixed isolated account password (default random)

The isolated API instance must allow either the first bootstrap account or
`Auth:AllowPublicRegistration=true`; after the first account exists the public
registration gate closes. No production database is contacted.

The probe only creates a fresh random account and new objects. It never
deletes data and never prints the temporary password.
"""

from __future__ import annotations

import hashlib
import json
import os
import sys
import time
import urllib.error
import urllib.request
import uuid
from pathlib import Path

BASE = os.environ.get("Q08_BASE", "http://127.0.0.1:5999").rstrip("/")
NOTE_ROOT = Path(os.environ.get("Q08_NOTE_ROOT", "/tmp/q08-verify/notes"))
OUT = Path(os.environ.get("Q08_OUT", "/tmp/q08-verify/q08-evidence.json"))

passed = 0
failed = 0
checks: list[dict[str, object]] = []


def check(name: str, ok: bool, detail: str = "") -> bool:
    global passed, failed
    if ok:
        passed += 1
        print(f"  ✅ {name}")
    else:
        failed += 1
        print(f"  ❌ {name}")
        if detail:
            print(f"       {detail}")
    checks.append({"name": name, "ok": ok, "detail": detail})
    return ok


def call(
    method: str,
    path: str,
    body=None,
    token: str | None = None,
    raw: bytes | None = None,
    content_type: str | None = None,
) -> tuple[int, dict[str, str], object]:
    url = BASE + path
    data = raw
    headers = {"Accept": "application/json"}
    if body is not None:
        data = json.dumps(body, ensure_ascii=False).encode("utf-8")
        headers["Content-Type"] = "application/json"
    if content_type:
        headers["Content-Type"] = content_type
    if token:
        headers["Authorization"] = f"Bearer {token}"
    req = urllib.request.Request(url, data=data, headers=headers, method=method)
    try:
        with urllib.request.urlopen(req, timeout=60) as resp:
            status = resp.status
            response_headers = {k.lower(): v for k, v in resp.headers.items()}
            payload = resp.read()
    except urllib.error.HTTPError as exc:
        status = exc.code
        response_headers = {k.lower(): v for k, v in exc.headers.items()}
        payload = exc.read()
    text = payload.decode("utf-8", "replace")
    parsed: object
    if not text:
        parsed = None
    else:
        try:
            parsed = json.loads(text)
        except json.JSONDecodeError:
            parsed = text
    return status, response_headers, parsed


def data_of(payload: object) -> object:
    if isinstance(payload, dict) and "data" in payload:
        return payload["data"]
    return payload


def brief(payload: object, limit: int = 400) -> str:
    text = json.dumps(payload, ensure_ascii=False) if isinstance(payload, (dict, list)) else str(payload)
    return text[:limit]


def sha256_text(value: str) -> str:
    return hashlib.sha256(value.encode("utf-8")).hexdigest()


def sha256_bytes(value: bytes) -> str:
    return hashlib.sha256(value).hexdigest()


def upload_note(token: str, user_id: str, title: str, body_text: str) -> dict:
    note_id = uuid.uuid4()
    version_id = uuid.uuid4()
    block_id = uuid.uuid4()
    created_at_millis = int(time.time() * 1000)
    note = {
        "schemaVersion": 1,
        "id": str(note_id),
        "title": title,
        "revision": 1,
        "createdAtMillis": created_at_millis,
        "blocks": [
            {
                "id": str(block_id),
                "kind": "markdown",
                "text": body_text,
            }
        ],
    }
    note_json = json.dumps(note, ensure_ascii=False, separators=(",", ":"))
    document_md = body_text
    input_json = json.dumps(
        {
            "schemaVersion": 1,
            "id": str(version_id),
            "createdAtMillis": created_at_millis,
            "note": note,
            "recordings": [],
        },
        ensure_ascii=False,
        separators=(",", ":"),
    )
    manifest_json = json.dumps(
        {
            "schemaVersion": 1,
            "versionId": str(version_id),
            "noteId": str(note_id),
            "revision": 1,
            "inputSha256": sha256_text(input_json),
            "files": [
                {
                    "path": "note.json",
                    "kind": "Document",
                    "sha256": sha256_text(note_json),
                    "sizeBytes": len(note_json.encode("utf-8")),
                },
                {
                    "path": "document.md",
                    "kind": "Markdown",
                    "sha256": sha256_text(document_md),
                    "sizeBytes": len(document_md.encode("utf-8")),
                },
            ],
        },
        ensure_ascii=False,
        separators=(",", ":"),
    )
    status, _, payload = call(
        "POST",
        "/api/v1/native-notes/versions",
        body={
            "versionId": str(version_id),
            "noteId": str(note_id),
            "baseVersionId": None,
            "inputJson": input_json,
            "manifestJson": manifest_json,
            "storageConsent": True,
        },
        token=token,
    )
    if status != 200:
        raise RuntimeError(f"note begin failed: {status} {brief(payload)}")
    data = data_of(payload)
    files = data.get("files", []) if isinstance(data, dict) else []
    uploads = [
        (0, note_json.encode("utf-8"), sha256_text(note_json)),
        (1, document_md.encode("utf-8"), sha256_text(document_md)),
    ]
    for index, raw, digest in uploads:
        status, _, payload = call(
            "PUT",
            f"/api/v1/native-notes/versions/{version_id}/files/{index}/parts/0?sha256={digest}",
            raw=raw,
            token=token,
            content_type="application/octet-stream",
        )
        if status != 200:
            raise RuntimeError(f"note part {index} failed: {status} {brief(payload)}")
    status, _, payload = call(
        "POST",
        f"/api/v1/native-notes/versions/{version_id}/complete",
        token=token,
    )
    if status != 200:
        raise RuntimeError(f"note complete failed: {status} {brief(payload)}")
    return {
        "noteId": str(note_id),
        "versionId": str(version_id),
        "files": files,
        "requestPath": str(NOTE_ROOT / str(user_id) / str(version_id) / "request.json"),
    }


def search(token: str, query: str, **params) -> tuple[int, dict[str, str], object]:
    pairs = [("q", query)]
    for key, value in params.items():
        if value is not None:
            pairs.append((key, str(value)))
    import urllib.parse

    return call("GET", "/api/v1/search?" + urllib.parse.urlencode(pairs), token=token)


def group_of(payload: object, domain: str) -> dict | None:
    data = data_of(payload)
    if not isinstance(data, dict):
        return None
    for group in data.get("groups", []):
        if group.get("domain") == domain:
            return group
    return None


def items_of(payload: object, domain: str | None = None) -> list[dict]:
    data = data_of(payload)
    if not isinstance(data, dict):
        return []
    items = data.get("items", [])
    if domain is None:
        return list(items)
    return [item for item in items if item.get("domain") == domain]


def field_location(item: dict, field: str) -> dict | None:
    for location in item.get("fieldLocations") or []:
        if location.get("field") == field:
            return location
    return None


def main() -> int:
    OUT.parent.mkdir(parents=True, exist_ok=True)
    suffix = uuid.uuid4().hex[:8]
    username = os.environ.get("Q08_USERNAME") or f"q08-probe-{suffix}"
    password = os.environ.get("Q08_PASSWORD") or f"Q08-{uuid.uuid4().hex[:12]}-Tmp!9"
    evidence: dict[str, object] = {
        "base": BASE,
        "startedAt": time.strftime("%Y-%m-%dT%H:%M:%S%z"),
        "account": {"username": username},
        "checks": checks,
    }
    observations: dict[str, object] = {}

    print("=" * 72)
    print(f"Q08 task/event search probe  base={BASE}")
    print("=" * 72)

    status, _, health = call("GET", "/health")
    check("API /health 200", status == 200, brief(health))
    if status != 200:
        return 2

    status, _, registration = call(
        "POST",
        "/api/v1/auth/register",
        body={
            "username": username,
            "email": f"{username}@example.invalid",
            "password": password,
            "displayName": "Q08 Probe",
        },
    )
    check("隔离账号注册 201", status == 201, brief(registration))
    data = data_of(registration)
    token = data.get("accessToken") if isinstance(data, dict) else None
    user_id = data.get("user", {}).get("id") if isinstance(data, dict) else None
    check("注册返回 accessToken", bool(token))
    if not token:
        return 1

    status, _, books = call("GET", "/api/v1/calendar/task-books", token=token)
    check("读取任务本 200", status == 200, brief(books))
    status, _, created_book = call(
        "POST",
        "/api/v1/calendar/task-books",
        body={"name": "Q08 研究任务本"},
        token=token,
    )
    book = data_of(created_book)
    book_id = book.get("id") if isinstance(book, dict) else None
    check("创建任务本 201", status == 201 and bool(book_id), brief(created_book))

    status, _, created_task = call(
        "POST",
        "/api/v1/calendar/tasks",
        body={
            "title": "Q08 课程作业",
            "description": "普通任务描述，不含检索词",
            "priority": 3,
            "taskBookId": book_id,
        },
        token=token,
    )
    task = data_of(created_task)
    task_id = task.get("id") if isinstance(task, dict) else None
    check("创建任务 201", status == 201 and bool(task_id), brief(created_task))

    checklist_ids: list[str] = []
    for title_text, sort_order in (("准备材料", 1), ("核对清单专用词Q08A", 2)):
        status, _, created_item = call(
            "POST",
            f"/api/v1/calendar/tasks/{task_id}/checklist",
            body={"title": title_text, "sortOrder": sort_order},
            token=token,
        )
        item = data_of(created_item)
        item_id = item.get("id") if isinstance(item, dict) else None
        checklist_ids.append(item_id)
        check(f"创建清单项 {sort_order} 201", status == 201 and bool(item_id), brief(created_item))

    status, _, calendars = call("GET", "/api/v1/calendar/calendars", token=token)
    calendar_items = data_of(calendars)
    calendar_items = calendar_items.get("items", calendar_items) if isinstance(calendar_items, dict) else calendar_items
    calendar_id = calendar_items[0].get("id") if isinstance(calendar_items, list) and calendar_items else None
    if not calendar_id:
        status, _, created_calendar = call(
            "POST",
            "/api/v1/calendar/calendars",
            body={"name": "Q08 日历", "color": "#3366ff"},
            token=token,
        )
        calendar = data_of(created_calendar)
        calendar_id = calendar.get("id") if isinstance(calendar, dict) else None
        check("创建日历 201", status == 201 and bool(calendar_id), brief(created_calendar))
    else:
        check("使用已有默认日历", True)

    master_body = {
        "calendarId": calendar_id,
        "title": "Q08 周会",
        "description": "普通日程描述",
        "location": "东楼 101",
        "dtStart": "2026-12-01T10:00:00Z",
        "dtEnd": "2026-12-01T11:00:00Z",
        "rRule": "FREQ=WEEKLY;COUNT=3",
        "attendees": [
            {"name": "张老师", "email": "zhang@example.invalid", "type": "required"}
        ],
        "organizer": {"name": "王组织", "email": "wang@example.invalid"},
    }
    status, _, created_master = call(
        "POST", "/api/v1/calendar/events", body=master_body, token=token
    )
    master = data_of(created_master)
    master_id = master.get("id") if isinstance(master, dict) else None
    check("创建重复日程主记录 201", status == 201 and bool(master_id), brief(created_master))
    check(
        "主记录标记为重复系列",
        isinstance(master, dict) and master.get("isSeriesMaster") is True,
        brief(master),
    )

    exception_body = {
        "calendarId": calendar_id,
        "title": "Q08 周会（单次调整）",
        "description": "普通调整描述",
        "location": "西楼 308",
        "dtStart": "2026-12-15T10:00:00Z",
        "dtEnd": "2026-12-15T11:00:00Z",
        "isException": True,
        "seriesMasterId": master_id,
        "recurrenceId": "2026-12-15T10:00:00Z",
        "attendees": [
            {"name": "李四", "email": "li@example.invalid", "type": "required"}
        ],
    }
    status, _, created_exception = call(
        "POST", "/api/v1/calendar/events", body=exception_body, token=token
    )
    exception = data_of(created_exception)
    exception_id = exception.get("id") if isinstance(exception, dict) else None
    check("创建重复日程例外发生项 201", status == 201 and bool(exception_id), brief(created_exception))
    check(
        "例外发生项绑定主记录",
        isinstance(exception, dict)
        and exception.get("seriesMasterId") == master_id
        and str(exception.get("recurrenceId", "")).startswith("2026-12-15T10:00:00"),
        brief(exception),
    )

    note = upload_note(token, user_id, "Q08 笔记", "课堂正文，不含测试检索词")
    check("上传原生笔记并完成 200", bool(note.get("noteId")), brief(note))

    # ── 1. 任务字段定位 ────────────────────────────────────────────────
    status, _, result = search(token, "Q08A", scope="task", pageSize=20)
    task_hits = items_of(result, "task")
    checklist_hit = next((item for item in task_hits if item.get("id") == task_id), None)
    location = field_location(checklist_hit, "checklist") if checklist_hit else None
    check(
        "清单词只命中清单字段且定位到第 2 项",
        status == 200
        and bool(checklist_hit)
        and "清单" in (checklist_hit.get("matchedFields") or [])
        and isinstance(location, dict)
        and location.get("index") == 2,
        brief(result),
    )
    observations["checklistHit"] = checklist_hit
    check("清单命中摘要含检索词", bool(checklist_hit) and "Q08A" in (checklist_hit.get("snippet") or ""), brief(checklist_hit))

    status, _, task_detail = call("GET", f"/api/v1/calendar/tasks/{task_id}", token=token)
    task_data = data_of(task_detail)
    check(
        "任务详情绑定同一任务本",
        status == 200 and isinstance(task_data, dict) and task_data.get("taskBookId") == book_id,
        brief(task_detail),
    )
    status, _, checklist_detail = call(
        "GET", f"/api/v1/calendar/tasks/{task_id}/checklist", token=token
    )
    checklist_data = data_of(checklist_detail)
    second_item = None
    if isinstance(checklist_data, list):
        second_item = next(
            (item for item in checklist_data if item.get("title") == "核对清单专用词Q08A"),
            None,
        )
    check(
        "任务详情清单第 2 项含同一检索词",
        status == 200 and isinstance(second_item, dict),
        brief(checklist_detail),
    )
    check(
        "任务标题/描述不含清单检索词",
        isinstance(task_data, dict)
        and "Q08A" not in (task_data.get("title") or "")
        and "Q08A" not in (task_data.get("description") or ""),
        brief(task_data),
    )

    status, _, result = search(token, "研究任务本", scope="task", pageSize=20)
    book_hit = next((item for item in items_of(result, "task") if item.get("id") == task_id), None)
    book_location = field_location(book_hit, "taskBook") if book_hit else None
    check(
        "任务本词只命中任务本字段",
        status == 200
        and bool(book_hit)
        and "任务本" in (book_hit.get("matchedFields") or [])
        and isinstance(book_location, dict),
        brief(result),
    )
    observations["taskBookHit"] = book_hit
    status, _, book_detail = call("GET", "/api/v1/calendar/task-books", token=token)
    book_data = data_of(book_detail)
    matched_book = None
    if isinstance(book_data, list):
        matched_book = next((item for item in book_data if item.get("id") == book_id), None)
    check(
        "任务本详情名称与搜索一致",
        status == 200 and isinstance(matched_book, dict) and matched_book.get("name") == "Q08 研究任务本",
        brief(book_detail),
    )

    # ── 2. 日程地点/参与人/发生项 ─────────────────────────────────────
    status, _, result = search(token, "东楼", scope="event", pageSize=20)
    master_hit = next((item for item in items_of(result, "event") if item.get("id") == master_id), None)
    master_location = field_location(master_hit, "location") if master_hit else None
    master_occ = master_hit.get("eventOccurrence") if master_hit else None
    check(
        "主日程地点词命中地点字段",
        status == 200
        and bool(master_hit)
        and "地点" in (master_hit.get("matchedFields") or [])
        and isinstance(master_location, dict),
        brief(result),
    )
    observations["eventMasterLocationHit"] = master_hit
    check(
        "主日程返回 eventId/seriesMasterId，但 recurrenceId 为空（Q08 缺口）",
        isinstance(master_occ, dict)
        and master_occ.get("eventId") == master_id
        and master_occ.get("seriesMasterId") == master_id
        and master_occ.get("recurrenceId") is None,
        brief(master_occ),
    )

    status, _, result = search(token, "张老师", scope="event", pageSize=20)
    attendee_hit = next((item for item in items_of(result, "event") if item.get("id") == master_id), None)
    check(
        "参与人显示名命中参与人字段",
        status == 200
        and bool(attendee_hit)
        and "参与人" in (attendee_hit.get("matchedFields") or [])
        and isinstance(field_location(attendee_hit, "participants"), dict),
        brief(result),
    )
    observations["eventAttendeeHit"] = attendee_hit
    status, _, event_detail = call("GET", f"/api/v1/calendar/events/{master_id}", token=token)
    master_detail = data_of(event_detail)
    check(
        "主日程详情地点/参与人与搜索一致",
        status == 200
        and isinstance(master_detail, dict)
        and master_detail.get("location") == "东楼 101"
        and any(
            (attendee.get("name") or "") == "张老师"
            for attendee in (master_detail.get("attendees") or [])
        ),
        brief(event_detail),
    )

    status, _, result = search(token, "西楼", scope="event", pageSize=20)
    exception_hit = next(
        (item for item in items_of(result, "event") if item.get("id") == exception_id),
        None,
    )
    exception_location = field_location(exception_hit, "location") if exception_hit else None
    exception_occ = exception_hit.get("eventOccurrence") if exception_hit else None
    check(
        "例外地点词命中地点字段",
        status == 200
        and bool(exception_hit)
        and "地点" in (exception_hit.get("matchedFields") or [])
        and isinstance(exception_location, dict),
        brief(result),
    )
    observations["eventExceptionHit"] = exception_hit
    check(
        "例外发生项携带 eventId+recurrenceId+seriesMasterId",
        isinstance(exception_occ, dict)
        and exception_occ.get("eventId") == exception_id
        and str(exception_occ.get("recurrenceId", "")).startswith("2026-12-15T10:00:00")
        and exception_occ.get("seriesMasterId") == master_id,
        brief(exception_occ),
    )
    status, _, event_detail = call(
        "GET", f"/api/v1/calendar/events/{exception_id}", token=token
    )
    exception_detail = data_of(event_detail)
    check(
        "例外详情地点与发生项身份一致",
        status == 200
        and isinstance(exception_detail, dict)
        and exception_detail.get("location") == "西楼 308"
        and exception_detail.get("seriesMasterId") == master_id
        and str(exception_detail.get("recurrenceId", "")).startswith("2026-12-15T10:00:00"),
        brief(event_detail),
    )

    status, _, expanded = call(
        "GET",
        "/api/v1/calendar/events?start=2026-12-01T00:00:00Z&end=2026-12-20T00:00:00Z&pageSize=50",
        token=token,
    )
    expanded_data = data_of(expanded)
    expanded_items = expanded_data.get("items", []) if isinstance(expanded_data, dict) else []
    exception_occurrence = next(
        (item for item in expanded_items if item.get("id") == exception_id),
        None,
    )
    normal_occurrence = next(
        (
            item
            for item in expanded_items
            if item.get("originalEventId") == master_id
            and item.get("id") != exception_id
        ),
        None,
    )
    check(
        "展开列表含例外发生项且身份与搜索结果一致",
        status == 200
        and isinstance(exception_occurrence, dict)
        and exception_occurrence.get("seriesMasterId") == master_id
        and str(exception_occurrence.get("recurrenceId", "")).startswith("2026-12-15T10:00:00")
        and exception_occurrence.get("location") == "西楼 308",
        brief(exception_occurrence),
    )
    check(
        "普通发生项 ID 为派生发生项而非主记录 ID（对照缺口）",
        isinstance(normal_occurrence, dict)
        and normal_occurrence.get("id") != master_id
        and normal_occurrence.get("seriesMasterId") == master_id,
        brief(normal_occurrence),
    )
    observations["expandedExceptionOccurrence"] = exception_occurrence
    observations["expandedNormalOccurrence"] = normal_occurrence

    # ── 3. provider 失败隔离与领域重试 ────────────────────────────────
    request_path = Path(note["requestPath"])
    backup = request_path.read_bytes()
    try:
        request_path.write_text("{broken-note-material", encoding="utf-8")
        status, headers, failed_result = search(token, "Q08", page=1, pageSize=50)
        failed_note_group = group_of(failed_result, "note")
        failed_task_group = group_of(failed_result, "task")
        failed_event_group = group_of(failed_result, "event")
        correlation = headers.get("x-correlation-id", "")
        note_failure = (failed_note_group or {}).get("failure") or {}
    finally:
        request_path.write_bytes(backup)
    check(
        "单领域失败时任务/日程仍返回 200",
        status == 200
        and (failed_task_group or {}).get("failure") is None
        and len((failed_task_group or {}).get("items") or []) > 0
        and (failed_event_group or {}).get("failure") is None
        and len((failed_event_group or {}).get("items") or []) > 0,
        brief(failed_result),
    )
    observations["providerFailure"] = {
        "correlationHeader": correlation,
        "noteGroup": failed_note_group,
        "taskGroupSummary": {
            "totalCount": (failed_task_group or {}).get("totalCount"),
            "itemIds": [item.get("id") for item in (failed_task_group or {}).get("items") or []],
            "failure": (failed_task_group or {}).get("failure"),
        },
        "eventGroupSummary": {
            "totalCount": (failed_event_group or {}).get("totalCount"),
            "itemIds": [item.get("id") for item in (failed_event_group or {}).get("items") or []],
            "failure": (failed_event_group or {}).get("failure"),
        },
    }
    check(
        "失败领域返回错误码/关联编号/可重试",
        note_failure.get("code") == "50001"
        and note_failure.get("retryable") is True
        and bool(note_failure.get("correlationId"))
        and note_failure.get("correlationId") == correlation,
        brief(note_failure),
    )
    status, _, task_only = search(token, "Q08", scope="task", pageSize=20)
    check(
        "笔记失败时单独任务领域仍可用",
        status == 200 and len(items_of(task_only, "task")) > 0,
        brief(task_only),
    )
    status, _, event_only = search(token, "Q08", scope="event", pageSize=20)
    check(
        "笔记失败时单独日程领域仍可用",
        status == 200 and len(items_of(event_only, "event")) > 0,
        brief(event_only),
    )
    status, _, recovered = search(token, "Q08", page=1, pageSize=50)
    recovered_note_group = group_of(recovered, "note")
    recovered_task_group = group_of(recovered, "task")
    check(
        "恢复后只更新笔记领域且其他领域保留",
        status == 200
        and (recovered_note_group or {}).get("failure") is None
        and len((recovered_note_group or {}).get("items") or []) > 0
        and len((recovered_task_group or {}).get("items") or []) > 0,
        brief(recovered),
    )

    # ── 4. status/reindex 与索引持久化实况 ────────────────────────────
    status, _, status_payload = call("GET", "/api/v1/search/status", token=token)
    check("GET /api/v1/search/status 当前未实现（记录实际状态）", status == 404, f"status={status} {brief(status_payload)}")
    observations["searchStatus"] = {"status": status, "body": status_payload}
    status, _, reindex_payload = call(
        "POST",
        "/api/v1/search/reindex",
        body={"domain": "task", "mode": "incremental"},
        token=token,
    )
    check("POST /api/v1/search/reindex 当前未实现（记录实际状态）", status == 404, f"status={status} {brief(reindex_payload)}")
    observations["searchReindex"] = {"status": status, "body": reindex_payload}
    status, _, system_status = call("GET", "/api/v1/status", token=token)
    status_text = json.dumps(system_status, ensure_ascii=False).lower()
    check(
        "/api/v1/status 无 search-index 组件",
        status == 200 and "search-index" not in status_text and "searchindex" not in status_text,
        brief(system_status),
    )
    status, _, status_summary = call("GET", "/api/v1/status/summary", token=token)
    summary_text = json.dumps(status_summary, ensure_ascii=False).lower()
    check(
        "/api/v1/status/summary 无 search-index 组件",
        status == 200 and "search-index" not in summary_text and "searchindex" not in summary_text,
        brief(status_summary),
    )

    status, _, updated = call(
        "PUT",
        f"/api/v1/calendar/tasks/{task_id}/checklist/{checklist_ids[1]}",
        body={"title": "核对清单专用词Q08B", "isDone": False},
        token=token,
    )
    check("更新清单项 200", status == 200, brief(updated))
    status, _, old_term = search(token, "Q08A", scope="task", pageSize=20)
    status_b, _, new_term = search(token, "Q08B", scope="task", pageSize=20)
    check(
        "搜索为实时直查：旧词立即消失、新词立即命中（无旧索引滞留）",
        status == 200
        and len(items_of(old_term, "task")) == 0
        and status_b == 200
        and any(item.get("id") == task_id for item in items_of(new_term, "task")),
        f"old={brief(old_term)} new={brief(new_term)}",
    )

    # ── 5. 旧参数兼容与当前契约面 ─────────────────────────────────────
    status, _, legacy_task = call(
        "GET", "/api/v1/search?q=Q08&type=task&limit=1", token=token
    )
    legacy_task_data = data_of(legacy_task)
    check(
        "旧参数 type=task&limit=1 仍可用",
        status == 200
        and isinstance(legacy_task_data, dict)
        and legacy_task_data.get("page") == 1
        and legacy_task_data.get("pageSize") == 1
        and all(item.get("domain") == "task" for item in legacy_task_data.get("items", [])),
        brief(legacy_task),
    )
    observations["legacyTypeTask"] = legacy_task
    status, _, legacy_calendar = call(
        "GET", "/api/v1/search?q=Q08&type=calendar&limit=20", token=token
    )
    legacy_calendar_items = items_of(legacy_calendar)
    check(
        "旧参数 type=calendar 返回 task+event 且不含 note",
        status == 200
        and any(item.get("domain") == "task" for item in legacy_calendar_items)
        and any(item.get("domain") == "event" for item in legacy_calendar_items)
        and all(item.get("domain") != "note" for item in legacy_calendar_items),
        brief(legacy_calendar),
    )
    observations["legacyTypeCalendar"] = {
        "status": status,
        "itemDomains": [item.get("domain") for item in legacy_calendar_items],
    }
    status, _, legacy_file = call(
        "GET", "/api/v1/search?q=Q08&type=file&limit=20", token=token
    )
    check(
        "旧参数 type=file 仍返回 200 空结果",
        status == 200 and len(items_of(legacy_file)) == 0,
        brief(legacy_file),
    )
    status, _, new_contract = search(
        token, "Q08", scope="all", match="all", sort="relevance", page=1, pageSize=20
    )
    new_data = data_of(new_contract)
    check(
        "新参数 scope/match/sort/page/pageSize 可用",
        status == 200
        and isinstance(new_data, dict)
        and new_data.get("scope") == "all"
        and new_data.get("match") == "all"
        and new_data.get("sort") == "relevance"
        and new_data.get("page") == 1
        and new_data.get("pageSize") == 20,
        brief(new_contract),
    )
    observations["newContract"] = new_data

    evidence.update(
        {
            "finishedAt": time.strftime("%Y-%m-%dT%H:%M:%S%z"),
            "ids": {
                "userId": user_id,
                "taskBookId": book_id,
                "taskId": task_id,
                "checklistItemIds": checklist_ids,
                "masterEventId": master_id,
                "exceptionEventId": exception_id,
                "noteId": note.get("noteId"),
                "noteVersionId": note.get("versionId"),
            },
            "passed": passed,
            "failed": failed,
            "observations": observations,
            "gaps": [
                {
                    "id": "series-master-occurrence-identity",
                    "status": "OPEN",
                    "evidence": observations.get("eventMasterLocationHit"),
                    "q08Ref": "Q08-全局搜索.md:162,240",
                    "detail": (
                        "重复日程主记录的搜索命中 eventOccurrence.recurrenceId 为空；"
                        "展开列表中的普通发生项使用派生 OccurrenceId，无法由搜索结果直接定位到具体发生项。"
                    ),
                },
                {
                    "id": "search-status-reindex-missing",
                    "status": "OPEN",
                    "evidence": {
                        "status": observations.get("searchStatus"),
                        "reindex": observations.get("searchReindex"),
                    },
                    "q08Ref": "Q08-全局搜索.md:243-245",
                    "detail": "GET /api/v1/search/status 与 POST /api/v1/search/reindex 当前均为 404，/api/v1/status 无 search-index 组件。",
                },
                {
                    "id": "legacy-parameter-compatibility",
                    "status": "OPEN",
                    "evidence": observations.get("legacyTypeTask"),
                    "q08Ref": "Q08-全局搜索.md:269,278",
                    "detail": "当前 /api/v1/search 仍接受旧 type/limit 参数并保留旧 type=file 空结果行为，与第八层“直接移除、不保留兼容期”不一致。",
                },
            ],
        }
    )
    OUT.write_text(json.dumps(evidence, ensure_ascii=False, indent=2), encoding="utf-8")
    print("-" * 72)
    print(f"结果：{passed} passed, {failed} failed; evidence={OUT}")
    return 0 if failed == 0 else 1


if __name__ == "__main__":
    sys.exit(main())
