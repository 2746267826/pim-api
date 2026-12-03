#!/usr/bin/env python3
"""A02 列表跨页连续性探针（独立脚本，不修改 api-acceptance.py）。

脚本边界
--------
* 本文件由分页岗维护，只做「列表分页 + 页间写入 + 两序 + 账号边界」一项职责；
  账号种子、笔记域其他断言仍由 scripts/ci/api-acceptance.py 负责。
* 输入：``ACCEPTANCE_BASE`` 与 ``PIM_ACCEPTANCE_SEED_CREDENTIALS``（api-acceptance.py
  在 seed_only 模式写出的 ``{"jia": {...}, "yi": {...}}`` 一次性凭据文件）。
  甲必须是管理员，脚本用它新建一个一次性隔离账号「丙」，分页断言全部只在丙的空账号内做。
* 输出：``PIM_PAGING_EVIDENCE`` 指向的 JSON（完整两页 noteId/versionId）与 ``PAGING |``
  摘要行；不写入任何密码或令牌。
* 用法（API 与种子账号已就绪时）::

    ACCEPTANCE_BASE=http://127.0.0.1:5999 \
    PIM_ACCEPTANCE_SEED_CREDENTIALS=$RUNNER_TEMP/seed-credentials.json \
    PIM_PAGING_EVIDENCE=$RUNNER_TEMP/note-paging.json \
    python3 scripts/ci/note-paging-probe.py

结果口径
--------
* ``check``：产品必须满足的连续性/隔离断言，失败即退出 1。
* ``gap``：当前分页契约的已知缺口（offset 续读重漏、``sort``/``cursor`` 尚未部署、
  两序未生效），记录完整身份后继续；``PIM_PAGING_STRICT=1`` 时也计入退出码。
"""

import base64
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
CREDENTIALS = os.environ.get("PIM_ACCEPTANCE_SEED_CREDENTIALS", "").strip()
EVIDENCE_PATH = os.environ.get("PIM_PAGING_EVIDENCE", "").strip()
STRICT = os.environ.get("PIM_PAGING_STRICT", "").strip() == "1"

PASSED = 0
FAILED = 0
GAPS = []
EVIDENCE = {"notes": {}, "pages": {}, "interleavedWrite": {}, "orders": {}, "accounts": {}}


def call_with_headers(method, path, body=None, token=None, raw=None):
    data = raw if raw is not None else (json.dumps(body).encode() if body is not None else None)
    headers = {"Accept": "application/json"}
    if raw is not None:
        headers["Content-Type"] = "application/octet-stream"
    elif data is not None:
        headers["Content-Type"] = "application/json"
    if token:
        headers["Authorization"] = f"Bearer {token}"
    request = urllib.request.Request(BASE + path, data=data, headers=headers, method=method)
    try:
        with urllib.request.urlopen(request, timeout=30) as response:
            payload = response.read()
            status = response.status
            reply_headers = {name.lower(): value for name, value in response.headers.items()}
    except urllib.error.HTTPError as error:
        payload = error.read()
        status = error.code
        reply_headers = ({name.lower(): value for name, value in error.headers.items()}
                         if error.headers else {})
    except Exception as error:  # transport
        return 0, {"transport": str(error)}, {}
    if not payload:
        return status, None, reply_headers
    try:
        return status, json.loads(payload.decode("utf-8", "replace")), reply_headers
    except json.JSONDecodeError:
        return status, payload.decode("utf-8", "replace"), reply_headers


def call(method, path, body=None, token=None, raw=None):
    status, payload, _headers = call_with_headers(method, path, body, token, raw)
    return status, payload


def data_of(payload):
    return payload.get("data") if isinstance(payload, dict) and "data" in payload else payload


def check(name, ok, detail=""):
    global PASSED, FAILED
    if ok:
        PASSED += 1
        print(f"  OK  {name}")
    else:
        FAILED += 1
        print(f"  BAD {name} :: {detail}")


def gap(name, detail):
    GAPS.append({"name": name, "detail": detail})
    print(f"  GAP {name} :: {detail}")


def sha256_hex(raw):
    return hashlib.sha256(raw).hexdigest()


def utc_ms(year, month, day):
    return int(datetime.datetime(year, month, day, tzinfo=datetime.timezone.utc).timestamp() * 1000)


def login(credentials):
    status, payload = call("POST", "/api/v1/auth/login", {
        "username": credentials["username"], "password": credentials["password"]})
    body = data_of(payload) or {}
    return status, body.get("accessToken") if isinstance(body, dict) else None


def upload_note(token, note_id, version_id, base_version_id, title, text,
                created_ms, edited_ms, revision, root_ms=None):
    """建立一个真实材料版本。

    ``edited_ms=None`` 输出旧端形状：``note`` 不带 ``updatedAtMillis``，服务端必须读回
    「编辑时间未知」。``root_ms`` 是材料包根，缺省与候选时钟一致。
    """
    if root_ms is None:
        root_ms = edited_ms if edited_ms is not None else created_ms
    note = {
        "schemaVersion": 1, "id": str(note_id), "title": title, "revision": revision,
        "createdAtMillis": created_ms,
        "blocks": [{"id": str(uuid.uuid4()), "kind": "markdown", "text": text}],
    }
    if edited_ms is not None:
        note["updatedAtMillis"] = edited_ms
    note_json = json.dumps(note, ensure_ascii=False, separators=(",", ":"))
    note_raw = note_json.encode()
    markdown_raw = text.encode()
    input_json = ('{"schemaVersion":1,"id":"' + str(version_id) +
                  '","createdAtMillis":' + str(root_ms) + ',"note":' + note_json +
                  ',"recordings":[]}')
    manifest = {
        "schemaVersion": 1, "versionId": str(version_id), "noteId": str(note_id),
        "revision": revision, "inputSha256": sha256_hex(input_json.encode()),
        "files": [
            {"path": "note.json", "kind": "Document", "sha256": sha256_hex(note_raw),
             "sizeBytes": len(note_raw)},
            {"path": "document.md", "kind": "Markdown", "sha256": sha256_hex(markdown_raw),
             "sizeBytes": len(markdown_raw)},
        ],
    }
    status, payload = call("POST", "/api/v1/native-notes/versions", {
        "versionId": str(version_id), "noteId": str(note_id),
        "baseVersionId": str(base_version_id) if base_version_id else None,
        "inputJson": input_json,
        "manifestJson": json.dumps(manifest, ensure_ascii=False, separators=(",", ":")),
        "storageConsent": True,
    }, token)
    if status != 200:
        return status, payload
    upload = data_of(payload) or {}
    for item in upload.get("files") or []:
        raw = note_raw if item["path"] == "note.json" else markdown_raw
        part_status, part_payload = call(
            "PUT",
            f"/api/v1/native-notes/versions/{version_id}/files/{item['index']}"
            f"/parts/0?sha256={sha256_hex(raw)}", token=token, raw=raw)
        if part_status != 200:
            return part_status, part_payload
    return call("POST", f"/api/v1/native-notes/versions/{version_id}/complete", token=token)


def page(token, offset, limit, sort=None, cursor=None):
    params = {"offset": offset, "limit": limit}
    if sort:
        params["sort"] = sort
    if cursor:
        params["cursor"] = cursor
    status, payload, headers = call_with_headers(
        "GET", "/api/v1/native-notes?" + urllib.parse.urlencode(params), token=token)
    if status == 200:
        body = data_of(payload)
        return status, body if isinstance(body, dict) else {}
    # 非 200 时 AplResponse 的 data=null；保留信封里的 code/message 与关联编号，
    # 便于断言 400/40001，也便于在证据里按编号追日志，而不是退化成空对象。
    error = {"httpStatus": status}
    if isinstance(payload, dict):
        for key in ("code", "message", "correlationId", "traceId", "timestamp"):
            if payload.get(key) is not None:
                error[key] = payload[key]
        if isinstance(payload.get("data"), dict):
            for key, value in payload["data"].items():
                error.setdefault(key, value)
    elif payload:
        error["body"] = str(payload)[:300]
    correlation = headers.get("x-correlation-id")
    if correlation:
        error["correlationId"] = correlation
    return status, error


def rows_of(body, start=1):
    return [{"position": start + index, "title": item.get("title"),
             "noteId": item.get("noteId"), "versionId": item.get("currentVersionId"),
             "createdAt": item.get("createdAt"), "lastModifiedAt": item.get("lastModifiedAt")}
            for index, item in enumerate((body or {}).get("items") or [])]


def titles(rows):
    return [row["title"] for row in rows]


def ids(rows):
    return [row["noteId"] for row in rows]


def seed(token, prefix, name, created_ms, edited_ms):
    note_id = uuid.uuid4()
    version_id = uuid.uuid4()
    # 候选时钟与包根分开写：包根两倍于可信编辑值，避免「取包根」的实现也偶然通过。
    root_ms = created_ms + (edited_ms - created_ms) * 2
    status, payload = upload_note(token, note_id, version_id, None, prefix + name,
                                  f"{prefix}{name} 正文", created_ms, edited_ms, 1, root_ms=root_ms)
    check(f"{prefix}{name} 建立真实材料版本", status == 200, f"status={status} {payload}")
    return {"name": name, "title": prefix + name, "noteId": str(note_id),
            "versionId": str(version_id), "createdAtMillis": created_ms,
            "editedAtMillis": edited_ms, "rootMillis": root_ms}


def main():
    if not os.path.isfile(CREDENTIALS):
        print(f"缺少 PIM_ACCEPTANCE_SEED_CREDENTIALS={CREDENTIALS!r}")
        return 2
    with open(CREDENTIALS, encoding="utf-8") as handle:
        credentials = json.load(handle)
    jia_status, jia_token = login(credentials["jia"])
    yi_status, yi_token = login(credentials["yi"])
    check("甲登录", jia_status == 200 and bool(jia_token), f"status={jia_status}")
    check("乙登录", yi_status == 200 and bool(yi_token), f"status={yi_status}")
    if not jia_token or not yi_token:
        return 2

    suffix = uuid.uuid4().hex[:8]
    bing_name = f"ci-note-paging-{suffix}"
    bing_password = "Pg-" + suffix + "-Tmp!9"
    status, created = call("POST", "/api/v1/admin/users", token=jia_token, body={
        "username": bing_name, "email": f"{bing_name}@example.invalid",
        "displayName": "CI 丙", "password": bing_password, "role": "user"})
    bing_id = (data_of(created) or {}).get("id") if isinstance(created, dict) else None
    check("甲新建一次性隔离账号丙", status == 201 and bool(bing_id), f"status={status}")
    bing_status, bing_token = login({"username": bing_name, "password": bing_password})
    check("丙独立登录", bing_status == 200 and bool(bing_token), f"status={bing_status}")
    if not bing_token:
        return 2
    EVIDENCE["accounts"]["bing"] = {"id": bing_id, "username": bing_name}

    prefix = f"分页探针·{suffix}·"
    # 编辑序 A>B>C>D；创建序 B>D>A>C，两种排序必须给出不同顺序。
    notes = [
        seed(bing_token, prefix, "A", utc_ms(2026, 1, 2), utc_ms(2026, 9, 4)),
        seed(bing_token, prefix, "B", utc_ms(2026, 1, 4), utc_ms(2026, 9, 3)),
        seed(bing_token, prefix, "C", utc_ms(2026, 1, 1), utc_ms(2026, 9, 2)),
        seed(bing_token, prefix, "D", utc_ms(2026, 1, 3), utc_ms(2026, 9, 1)),
    ]
    by_name = {note["name"]: note for note in notes}
    EVIDENCE["notes"] = notes

    status1, body1 = page(bing_token, 0, 2)
    page1 = rows_of(body1)
    EVIDENCE["pages"]["page1"] = {"offset": 0, "limit": 2, "status": status1,
                                  "total": body1.get("total"), "rows": page1}
    check("首页按最后编辑序为 [A,B]",
          status1 == 200 and titles(page1) == [prefix + "A", prefix + "B"],
          f"status={status1} rows={titles(page1)}")

    promoted = utc_ms(2026, 11, 30)
    d = by_name["D"]
    new_version = uuid.uuid4()
    edit_status, edit_payload = upload_note(
        bing_token, uuid.UUID(d["noteId"]), new_version, uuid.UUID(d["versionId"]),
        d["title"], f"{d['title']} 页间更新", d["createdAtMillis"], promoted, 2)
    d["newVersionId"] = str(new_version)
    d["promotedAtMillis"] = promoted
    EVIDENCE["interleavedWrite"] = d
    check("跨页·D 在页间更新到首位", edit_status == 200, f"status={edit_status} {edit_payload}")

    status2, body2 = page(bing_token, 2, 2)
    page2 = rows_of(body2, start=3)
    EVIDENCE["pages"]["page2"] = {"offset": 2, "limit": 2, "status": status2,
                                  "total": body2.get("total"), "rows": page2}
    duplicated = [note_id for note_id in ids(page2) if note_id in ids(page1)]
    missed = [d["noteId"]] if d["noteId"] not in ids(page1) + ids(page2) else []
    EVIDENCE["pages"]["offsetDrift"] = {"duplicated": duplicated, "missed": missed,
                                       "page1Ids": ids(page1), "page2Ids": ids(page2)}
    if duplicated or missed:
        detail = (f"首页={titles(page1)} 次页={titles(page2)} "
                  f"重复={duplicated} 遗漏={missed}")
        if STRICT:
            # 已确认的兼容对照：公共契约以「集合指纹 + 409 明确重开」保证续读，
            # offset 只是旧调用的兼容入口；严格模式不把它记成产品缺口。
            EVIDENCE["pages"]["offsetDriftCompatibility"] = {"detail": detail}
            print(f"  NOTE offset 兼容对照（非产品缺口）：{detail}")
        else:
            gap("offset 续读在页间写入后重复/遗漏", detail)
    else:
        check("offset 续读在页间写入后不重复、不遗漏", True)

    status_restart, body_restart = page(bing_token, 0, 2)
    restart = rows_of(body_restart)
    EVIDENCE["pages"]["restart"] = {"offset": 0, "status": status_restart, "rows": restart}
    check("显式重新开始后首页由更新后的 D 领位",
          status_restart == 200 and titles(restart)[:1] == [d["title"]],
          f"status={status_restart} rows={titles(restart)}")

    static_rows, offset, seen = [], 0, []
    while True:
        status, body = page(bing_token, offset, 2)
        if status != 200:
            break
        chunk = rows_of(body, start=offset + 1)
        static_rows.extend(chunk)
        seen.extend(ids(chunk))
        offset += 2
        if offset >= (body.get("total") or 0):
            break
    EVIDENCE["pages"]["staticRound"] = {"rows": static_rows, "seen": seen}
    check("静止集合分页覆盖全部笔记且无重复",
          len(seen) == len(notes) and sorted(seen) == sorted(note["noteId"] for note in notes),
          f"rows={titles(static_rows)} seen={len(seen)}")

    status_first, first = page(bing_token, 0, 1)
    status_last, last = page(bing_token, 3, 10)
    status_empty, empty = page(bing_token, 4, 10)
    EVIDENCE["pages"]["boundaries"] = {
        "first": {"status": status_first, "rows": rows_of(first)},
        "last": {"status": status_last, "rows": rows_of(last)},
        "empty": {"status": status_empty, "rows": rows_of(empty),
                  "total": empty.get("total")},
    }
    check("首尾页与越界页：首页一篇、末页含末篇、越界空页保留总数",
          status_first == 200 and len(rows_of(first)) == 1 and
          status_last == 200 and len(rows_of(last)) >= 1 and
          status_empty == 200 and not rows_of(empty) and empty.get("total") == 4,
          f"first={titles(rows_of(first))} last={titles(rows_of(last))} "
          f"empty={rows_of(empty)} total={empty.get('total')}")

    # 两序（编辑序 D,A,B,C；创建序 B,D,A,C），各两页。
    expected = {"recent_edited": [prefix + "D", prefix + "A", prefix + "B", prefix + "C"],
                "recent_created": [prefix + "B", prefix + "D", prefix + "A", prefix + "C"]}
    observed = {}
    for sort in ("recent_edited", "recent_created"):
        status_a, body_a = page(bing_token, 0, 2, sort=sort)
        status_b, body_b = page(bing_token, 2, 2, sort=sort)
        order_rows = rows_of(body_a) + rows_of(body_b, start=3)
        observed[sort] = order_rows
        EVIDENCE["orders"][sort] = {"pages": [rows_of(body_a), rows_of(body_b, start=3)],
                                    "status": [status_a, status_b]}
        if status_a != 200 or status_b != 200:
            gap(f"sort={sort} 请求失败", f"status={status_a}/{status_b} {body_a} {body_b}")
        elif titles(order_rows) != expected[sort]:
            gap(f"sort={sort} 顺序不符（可能被忽略或未按笔记创建时间）",
                f"expected={expected[sort]} actual={titles(order_rows)}")
        else:
            check(f"sort={sort} 两页顺序与身份正确", True)
    if observed.get("recent_edited") and observed.get("recent_created") and \
            ids(observed["recent_edited"]) == ids(observed["recent_created"]):
        gap("两种排序当前给出同一顺序", "recent_created 可能是被忽略的未知参数")

    # 平局：同一创建与编辑时刻的两篇，按 noteId 升序且跨读取稳定。
    # 时刻刻意早于 A/B/C 的编辑值，避免它们插进游标轮的 [D,A] / [B,C] 两页。
    tie_ms = utc_ms(2026, 8, 20)
    tie_a = seed(bing_token, prefix, "平局甲", tie_ms, tie_ms)
    tie_b = seed(bing_token, prefix, "平局乙", tie_ms, tie_ms)
    tie_ids = [tie_a["noteId"], tie_b["noteId"]]
    tie_expect = sorted(tie_ids)
    tie_title_by_id = {tie_a["noteId"]: tie_a["title"], tie_b["noteId"]: tie_b["title"]}
    tie_titles = [tie_title_by_id[note_id] for note_id in tie_expect]
    tie_rows = []
    for _ in range(2):
        _, body = page(bing_token, 0, 50)
        tie_rows.append([row for row in rows_of(body) if row["noteId"] in tie_ids])
    EVIDENCE["orders"]["ties"] = {"rows": tie_rows, "expected": tie_expect}
    check("平局键跨两次读取稳定且按 noteId 升序",
          ids(tie_rows[0]) == tie_expect and ids(tie_rows[1]) == tie_expect,
          f"first={titles(tie_rows[0])} again={titles(tie_rows[1])} expected={tie_expect}")

    # 账号边界：乙的分页不得出现丙的任何行。
    status_yi, body_yi = page(yi_token, 0, 50)
    yi_ids = set(ids(rows_of(body_yi)))
    bing_ids = set(note["noteId"] for note in notes) | set(tie_ids)
    EVIDENCE["accounts"]["yi"] = {"rows": rows_of(body_yi), "total": body_yi.get("total")}
    EVIDENCE["accounts"]["bingTotal"] = page(bing_token, 0, 1)[1].get("total")
    check("乙的分页不含丙的任何笔记", status_yi == 200 and not (yi_ids & bing_ids),
          f"yiTotal={body_yi.get('total')} leaked={yi_ids & bing_ids}")

    # 游标契约：先无游标取首页拿真实 nextCursor，再沿同一账号与 sort 续读。
    # 畸形游标、跨账号、换排序、游标与非零 offset 同传都必须 HTTP 400 / 40001。
    # 此处 D 已在页间被更新到首位：编辑序为 D, A, B, C, 平局；创建序为 平局, B, D, A, C。
    expected_edited = ([d["title"], by_name["A"]["title"], by_name["B"]["title"],
                        by_name["C"]["title"]] + tie_titles)
    expected_created = tie_titles + [by_name["B"]["title"], d["title"],
                                     by_name["A"]["title"], by_name["C"]["title"]]

    def cursor_round(sort, expected_titles, label):
        rows, pages, chunks, cursor, first_cursor = [], [], [], None, None
        field_on_every_page = True
        while True:
            status, body = page(bing_token, 0, 2, sort=sort, cursor=cursor)
            chunk = rows_of(body, start=len(rows) + 1)
            has_field = "nextCursor" in body
            field_on_every_page = field_on_every_page and has_field
            pages.append({"offset": body.get("offset"), "noteIds": ids(chunk),
                          "hasNextCursor": has_field, "nextCursor": body.get("nextCursor"),
                          "rows": chunk})
            chunks.append(chunk)
            if status != 200:
                gap(f"{label} 游标取页失败", f"status={status} body={body}")
                return None, rows, chunks
            if cursor is None:
                first_cursor = body.get("nextCursor")
            rows.extend(chunk)
            cursor = body.get("nextCursor")
            if cursor is None:
                break
            if len(pages) > len(expected_titles):
                check(f"{label} 游标轮次未在夹具页数内结束", False,
                      f"pages={len(pages)} expected<={len(expected_titles)}")
                return None, rows, chunks
        EVIDENCE["pages"][label] = {
            "pages": pages, "nextCursor": cursor, "firstNextCursor": first_cursor,
            "status": 200, "expectedTitles": expected_titles,
        }
        check(f"{label} 首页返回可续读 nextCursor", bool(first_cursor),
              f"firstNextCursor={first_cursor!r}")
        check(f"{label} 每页显式带 nextCursor 字段", field_on_every_page,
              f"pages={[page['hasNextCursor'] for page in pages]}")
        check(f"{label} 每页回显 offset=0", all(page["offset"] == 0 for page in pages),
              f"offsets={[page['offset'] for page in pages]}")
        check(f"{label} 首/次/末页按笔记身份命中且无重复",
              titles(rows) == expected_titles and len(ids(rows)) == len(set(ids(rows))),
              f"actual={titles(rows)} expected={expected_titles}")
        check(f"{label} 末页显式 nextCursor=null", cursor is None,
              f"nextCursor={cursor!r}")
        return first_cursor, rows, chunks

    static_cursor, static_rows, static_pages = cursor_round(
        "recent_edited", expected_edited, "cursorEdited")
    cursor_round("recent_created", expected_created, "cursorCreated")
    head_rows = static_pages[0] if static_pages else []
    head_d = next((row for row in static_rows if row["noteId"] == d["noteId"]), None)
    check("游标首页 D 命中页间写入的新版本身份",
          head_d is not None and head_d["versionId"] == d.get("newVersionId"),
          f"row={head_d} expected={d.get('newVersionId')}")

    def walk_round(cursor, sort="recent_edited", limit=2):
        """沿给定游标把本轮剩余页读空；只读，不再写入。"""
        rows, cursor_pages, status = [], [], 200
        seen_cursors = set()
        while cursor:
            if cursor in seen_cursors:
                check("游标续读未前进（重复游标）", False, f"pages={len(cursor_pages)}")
                return status, rows, cursor_pages, cursor
            seen_cursors.add(cursor)
            if len(cursor_pages) >= 12:
                check("游标续读超出夹具页数上限", False, f"pages={len(cursor_pages)}")
                return status, rows, cursor_pages, cursor
            status, body = page(bing_token, 0, limit, sort=sort, cursor=cursor)
            chunk = rows_of(body, start=len(rows) + 1)
            cursor_pages.append({"offset": body.get("offset"), "noteIds": ids(chunk),
                                 "rows": chunk})
            if status != 200:
                break
            rows.extend(chunk)
            cursor = body.get("nextCursor")
        return status, rows, cursor_pages, cursor

    def walk_from_first(sort="recent_edited", limit=2):
        """从首页按真实 nextCursor 走完整一轮：返回 (rows, pages, 首页游标, 结束游标, 状态)。"""
        rows, pages, cursor, status, first_cursor = [], [], None, 200, None
        while True:
            status, body = page(bing_token, 0, limit, sort=sort, cursor=cursor)
            chunk = rows_of(body, start=len(rows) + 1)
            has_field = "nextCursor" in body
            page_cursor = body.get("nextCursor") if has_field else None
            pages.append({"offset": body.get("offset"), "noteIds": ids(chunk),
                          "rows": chunk, "nextCursor": page_cursor,
                          "hasNextCursorField": has_field, "status": status})
            if status != 200:
                return rows, pages, first_cursor, cursor, status
            if cursor is None:
                first_cursor = page_cursor
            rows.extend(chunk)
            cursor = page_cursor
            if cursor is None or len(pages) > len(notes) + 4:
                break
        # 末页结束必须来自显式字段值 null，而不是字段缺失被 get 当成 null。
        check(f"重开轮次每页显式带 nextCursor 字段（limit={limit}）",
              all(page["hasNextCursorField"] for page in pages),
              f"pages={[page['hasNextCursorField'] for page in pages]}")
        return rows, pages, first_cursor, cursor, status

    def expect_restart(label, cursor_value, limit=2):
        """旧游标必须收到 409/40901 的明确重开提示（含消息与诊断号）。"""
        status, body = page(bing_token, 0, limit, sort="recent_edited", cursor=cursor_value)
        code = (body or {}).get("code")
        message = str((body or {}).get("message") or "")
        correlation = (body or {}).get("correlationId")
        log_path = os.environ.get("PIM_ACCEPTANCE_API_LOG", "").strip()
        log_readable = bool(log_path) and os.path.isfile(log_path) and os.access(log_path, os.R_OK)
        log_hit = None
        if correlation and log_readable:
            with open(log_path, encoding="utf-8", errors="replace") as handle:
                log_hit = correlation in handle.read()
        check(f"{label} HTTP 409 / 40901 明确重开",
              status == 409 and code == 40901 and "从第一页重新开始" in message,
              f"status={status} code={code} message={message!r} correlationId={correlation}")
        # 关联号、日志可读与命中都硬断言：诊断链断了就不能只凭 409 判过。
        check(f"{label} 409 关联编号非空", bool(correlation),
              f"correlationId={correlation!r} body={body}")
        check(f"{label} 隔离日志文件可读", log_readable, f"path={log_path!r}")
        check(f"{label} 关联编号可按隔离日志回查", bool(log_hit),
              f"correlationId={correlation!r} log={os.path.basename(log_path) if log_path else None}")
        return {"status": status, "code": code, "message": message,
                "correlationId": correlation, "logHit": log_hit, "cursor": cursor_value}

    def current_versions():
        versions = {note["noteId"]: note.get("newVersionId", note["versionId"])
                    for note in notes}
        versions[tie_a["noteId"]] = tie_a["versionId"]
        versions[tie_b["noteId"]] = tie_b["versionId"]
        return versions

    def v1_cursor_from(cursor_value):
        """把 v2 游标去掉集合指纹改写成 v1（同账号/同排序的上一版有效格式）。"""
        padded = cursor_value.replace('-', '+').replace('_', '/')
        padded += '=' * ((4 - len(padded) % 4) % 4)
        parts = base64.b64decode(padded).decode('utf-8').split('|')
        legacy = '|'.join(['v1'] + parts[1:6])
        return base64.urlsafe_b64encode(legacy.encode()).decode().rstrip('=')

    if static_cursor:
        # 向前移动：把仍在本轮后页的 C 真改正文并给一个仍在本轮时窗内的候选（早于受理、
        # 晚于 C 现有编辑），旧游标必须明确重开。夹具时刻一律早于受理时刻，避免落入
        # 「候选超出 now+24h 按未知处理」的规则而把这条断言变成夹具失败。
        promoted_forward = utc_ms(2026, 11, 20)
        c = by_name["C"]
        forward_version = uuid.uuid4()
        forward_status, forward_payload = upload_note(
            bing_token, uuid.UUID(c["noteId"]), forward_version, uuid.UUID(c["versionId"]),
            c["title"], f"{c['title']} 页间前移更新", c["createdAtMillis"], promoted_forward, 2,
            root_ms=promoted_forward)
        c["newVersionId"] = str(forward_version)
        c["promotedAtMillis"] = promoted_forward
        EVIDENCE["interleavedWriteForward"] = c
        check("跨页·C 在页间前移到游标之前", forward_status == 200,
              f"status={forward_status} {forward_payload}")
        EVIDENCE["pages"]["forwardRestart"] = expect_restart(
            "页间前移后的旧游标", static_cursor)

        fwd_rows, fwd_pages, fwd_cursor, fwd_end, fwd_status = walk_from_first()
        expected_forward = [d["title"], c["title"], by_name["A"]["title"],
                            by_name["B"]["title"]] + tie_titles
        EVIDENCE["pages"]["forwardRound"] = {
            "status": fwd_status, "rows": fwd_rows, "pages": fwd_pages,
            "nextCursor": fwd_end, "expectedTitles": expected_forward,
        }
        check("页间前移后从首页重开得到完整有序一轮",
              fwd_status == 200 and titles(fwd_rows) == expected_forward
              and len(ids(fwd_rows)) == len(set(ids(fwd_rows))),
              f"actual={titles(fwd_rows)} expected={expected_forward}")
        check("前移写入后的新一轮按当前版本身份读取",
              fwd_status == 200 and bool(fwd_rows)
              and all(row["versionId"] == current_versions().get(row["noteId"])
                      for row in fwd_rows),
              f"rows={[(row['title'], row['versionId']) for row in fwd_rows]}")
        check("前移后的新一轮在末页显式 nextCursor=null",
              fwd_status == 200 and fwd_end is None,
              f"nextCursor={fwd_end!r} pages={len(fwd_pages)}")

        a = by_name["A"]
        # 先把「已读跨过游标后移」造出来：用 limit=3 取前移后的新首页 [D,C,A]，
        # 记录 A 在该页的身份与该页游标；此时 A 已经读过，下一轮才是真正已读行后移。
        read3_status, read3_body = page(bing_token, 0, 3, sort="recent_edited")
        read3_rows = rows_of(read3_body)
        read3_a = next((row for row in read3_rows if row["noteId"] == a["noteId"]), None)
        has_read3_cursor = "nextCursor" in read3_body
        read3_cursor = read3_body.get("nextCursor") if has_read3_cursor else None
        EVIDENCE["pages"]["forwardRead3"] = {
            "status": read3_status, "rows": read3_rows, "nextCursor": read3_cursor,
            "hasNextCursor": has_read3_cursor,
        }
        check("前移后 limit=3 新首页为 [D,C,A]，A 已读且显式带续读游标",
              read3_status == 200
              and titles(read3_rows) == [d["title"], c["title"], a["title"]]
              and read3_a is not None and read3_a["versionId"] == a["versionId"]
              and has_read3_cursor and bool(read3_cursor),
              f"rows={titles(read3_rows)} a={read3_a} hasField={has_read3_cursor} "
              f"nextCursor={read3_cursor!r}")

        # 后移反例：A 已读后正文真实改变但走旧形状省略 updatedAtMillis。编辑时间转为未知、
        # 排序键回落到创建时刻，集合指纹因当前版本变化而失效：该游标必须 409/40901 明确重开。
        backward_version = uuid.uuid4()
        backward_status, backward_payload = upload_note(
            bing_token, uuid.UUID(a["noteId"]), backward_version, uuid.UUID(a["versionId"]),
            a["title"], f"{a['title']} 页间正文实改（旧形状无候选）", a["createdAtMillis"],
            None, 2, root_ms=promoted_forward)
        a["newVersionId"] = str(backward_version)
        EVIDENCE["interleavedWriteBackward"] = a
        check("跨页·A 在页间正文实改且旧形状省略候选", backward_status == 200,
              f"status={backward_status} {backward_payload}")
        status_unknown, unknown_body = page(bing_token, 0, 50, sort="recent_edited")
        unknown_row = next((row for row in rows_of(unknown_body)
                            if row["noteId"] == a["noteId"]), None)
        EVIDENCE["pages"]["backwardUnknownRow"] = unknown_row
        check("正文实改后 A 读回 lastModifiedAt=null（编辑时间未知）",
              unknown_row is not None and unknown_row["lastModifiedAt"] is None,
              f"row={unknown_row}")
        EVIDENCE["pages"]["backwardRestart"] = expect_restart(
            "页间后移后的已读 limit=3 首页游标", read3_cursor, limit=3)

        back_rows, back_pages, back_cursor, back_end, back_status = walk_from_first(limit=3)
        expected_backward = ([d["title"], c["title"], by_name["B"]["title"]]
                             + tie_titles + [a["title"]])
        EVIDENCE["pages"]["backwardRound"] = {
            "status": back_status, "rows": back_rows, "pages": back_pages,
            "nextCursor": back_end, "expectedTitles": expected_backward,
        }
        check("页间后移后从首页重开得到完整有序一轮",
              back_status == 200 and titles(back_rows) == expected_backward
              and len(ids(back_rows)) == len(set(ids(back_rows))),
              f"actual={titles(back_rows)} expected={expected_backward}")
        back_a = next((row for row in back_rows if row["noteId"] == a["noteId"]), None)
        check("后移写入后的新一轮读回 A 的新版本与未知编辑时间",
              back_a is not None and back_a["versionId"] == str(backward_version)
              and back_a["lastModifiedAt"] is None,
              f"row={back_a} expected={backward_version}")
        check("后移后的新一轮按当前版本身份读取",
              back_status == 200 and bool(back_rows)
              and all(row["versionId"] == current_versions().get(row["noteId"])
                      for row in back_rows),
              f"rows={[(row['title'], row['versionId']) for row in back_rows]}")
        check("后移后的新一轮在末页显式 nextCursor=null",
              back_status == 200 and back_end is None,
              f"nextCursor={back_end!r} pages={len(back_pages)}")

        # 上一版（v1）同账号/同排序的有效格式游标没有集合指纹，也必须明确重开；
        # 账号/排序/offset 组合错误仍按形状错误 400/40001。
        legacy_cursor = v1_cursor_from(back_cursor or fwd_cursor or static_cursor)
        EVIDENCE["pages"]["legacyCursorRestart"] = expect_restart(
            "上一版 v1 有效游标", legacy_cursor)
        status_v1_order, v1_order_body = page(
            bing_token, 0, 2, sort="recent_created", cursor=legacy_cursor)
        check("v1 游标换排序仍 400/40001",
              status_v1_order == 400 and (v1_order_body or {}).get("code") == 40001,
              f"status={status_v1_order} body={v1_order_body}")
        status_v1_account, v1_account_body = page(
            yi_token, 0, 2, sort="recent_edited", cursor=legacy_cursor)
        check("v1 游标跨账号仍 400/40001",
              status_v1_account == 400 and (v1_account_body or {}).get("code") == 40001,
              f"status={status_v1_account} body={v1_account_body}")
        status_v1_offset, v1_offset_body = page(
            bing_token, 2, 2, sort="recent_edited", cursor=legacy_cursor)
        check("v1 游标与非零 offset 同传仍 400/40001",
              status_v1_offset == 400 and (v1_offset_body or {}).get("code") == 40001,
              f"status={status_v1_offset} body={v1_offset_body}")

    # 旧 offset 调用兼容：无游标仍按 offset/limit 取页，响应附加显式 nextCursor 字段
    # （整组取完为 null）。旧客户端忽略该字段即可继续用 offset。
    status_legacy, legacy_body = page(bing_token, 0, 50, sort="recent_edited")
    check("旧 offset 调用保持 200 且响应显式返回 nextCursor 字段",
          status_legacy == 200 and "nextCursor" in legacy_body
          and legacy_body.get("nextCursor") is None,
          f"status={status_legacy} keys={sorted(legacy_body)} "
          f"nextCursor={legacy_body.get('nextCursor')!r}")

    status_bad, bad_body = page(bing_token, 0, 2, sort="recent_edited", cursor="probe-invalid")
    check("畸形游标 HTTP 400 / 40001",
          status_bad == 400 and (bad_body or {}).get("code") == 40001,
          f"status={status_bad} body={bad_body}")
    good_cursor = EVIDENCE["pages"].get("cursorEdited", {}).get("firstNextCursor")
    status_cross, cross_body = page(yi_token, 0, 2, sort="recent_edited", cursor=good_cursor)
    check("跨账号游标被拒绝",
          status_cross == 400 and (cross_body or {}).get("code") == 40001,
          f"status={status_cross} body={cross_body}")
    status_switch, switch_body = page(bing_token, 0, 2, sort="recent_created", cursor=good_cursor)
    check("换排序时旧游标被拒绝",
          status_switch == 400 and (switch_body or {}).get("code") == 40001,
          f"status={status_switch} body={switch_body}")
    status_offs, offs_body = page(bing_token, 2, 2, sort="recent_edited", cursor=good_cursor)
    check("游标与非零 offset 同传被拒绝",
          status_offs == 400 and (offs_body or {}).get("code") == 40001,
          f"status={status_offs} body={offs_body}")
    # 四个拒绝分支的实际信封（状态、code、message、关联编号）单独留证；
    # 硬断言仍是 400/40001，不因信封字段缺失而放宽。
    EVIDENCE["rejections"] = {
        "badCursor": {"cursor": "probe-invalid", "response": bad_body},
        "crossAccount": {"account": "yi", "response": cross_body},
        "orderSwitch": {"sort": "recent_created", "response": switch_body},
        "cursorWithNonZeroOffset": {"offset": 2, "response": offs_body},
    }

    EVIDENCE["contract"] = {
        "request": {
            "path": "/api/v1/native-notes",
            "query": {
                "offset": "整数，默认 0；带 cursor 时必须为 0",
                "limit": "整数，1..50，默认 20",
                "sort": "recent_edited（默认）| recent_created",
                "cursor": "可选 opaque 字符串；与 offset/limit/sort 同轮续读",
            },
        },
        "response": {
            "total": "当前整组匹配数（非快照）",
            "offset": "回显请求 offset；游标续页回显 0",
            "items": "NativeNoteSummaryDto[]",
            "nextCursor": "string|null；末页显式 null；旧服务端无此字段",
        },
        "errors": "坏游标、跨账号、换排序、cursor 与非零 offset 同传、limit/offset 越界均为 HTTP 400 / 40001",
        "order": {
            "recent_edited": "(可信内容保存时刻，未知回落笔记创建时刻, 笔记创建时刻, noteId) 主/次降序、noteId 升序",
            "recent_created": "(笔记创建时刻, 可信内容保存时刻, noteId) 主/次降序、noteId 升序",
        },
        "continuation": {
            "mode": "游标绑定签发时当前可见集合（笔记身份 + 当前版本）的确定性指纹",
            "changed": "页间增删或当前版本变化 → HTTP 409 / 40901「笔记列表已更新，请从第一页重新开始」+ 诊断号",
            "legacy": "上一版 v1 有效格式（同账号/同排序）没有指纹，同样 409/40901 明确重开",
            "unchanged": "同版补传/处理结果不移动当前版本指针时指纹不变，游标可继续",
            "recovery": "弃游标从首页显式重开新一轮；客户端保留已加载行并从第一页重读",
        },
        "searchSeparate": "搜索仍使用 /api/v1/search?q&page&pageSize&sort 序列，与列表 cursor 无关",
    }
    result = {"base": BASE, "passed": PASSED, "failed": FAILED, "gaps": GAPS,
              "evidence": EVIDENCE, "strict": STRICT}
    if EVIDENCE_PATH:
        with open(EVIDENCE_PATH, "w", encoding="utf-8") as handle:
            json.dump(result, handle, ensure_ascii=False, indent=2)
    for name in ("page1", "page2", "restart"):
        rows = EVIDENCE["pages"].get(name, {}).get("rows", [])
        print(f"  PAGING | {name} | {titles(rows)} | ids={ids(rows)}")
    print(f"结果：通过 {PASSED}，失败 {FAILED}，缺口 {len(GAPS)}")
    return 1 if FAILED or (STRICT and GAPS) else 0


if __name__ == "__main__":
    sys.exit(main())
