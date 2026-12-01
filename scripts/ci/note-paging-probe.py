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


def call(method, path, body=None, token=None, raw=None):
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
    except urllib.error.HTTPError as error:
        payload = error.read()
        status = error.code
    except Exception as error:  # transport
        return 0, {"transport": str(error)}
    if not payload:
        return status, None
    try:
        return status, json.loads(payload.decode("utf-8", "replace"))
    except json.JSONDecodeError:
        return status, payload.decode("utf-8", "replace")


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
    status, payload = call("GET", "/api/v1/native-notes?" + urllib.parse.urlencode(params),
                           token=token)
    body = data_of(payload)
    return status, body if isinstance(body, dict) else {}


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
        gap("offset 续读在页间写入后重复/遗漏",
            f"首页={titles(page1)} 次页={titles(page2)} 重复={duplicated} 遗漏={missed}")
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

    if static_cursor:
        # 向前移动：把仍在本轮后页的 C 真改正文并给一个仍在本轮时窗内的候选（早于受理、
        # 晚于 C 现有编辑），核它在本轮不被重放。夹具时刻一律早于受理时刻，避免落入
        # 「候选超出 now+24h 按未知处理」的规则而把这条连续性断言变成夹具失败。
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
        _, c_list_body = page(bing_token, 0, 50, sort="recent_edited")
        c_row = next((row for row in rows_of(c_list_body)
                      if row["noteId"] == c["noteId"]), None)
        check("页间前移后 C 的当前版本身份为新版本",
              c_row is not None and c_row["versionId"] == str(forward_version),
              f"row={c_row} expected={forward_version}")
        status_tail, tail_rows, tail_pages, tail_cursor = walk_round(static_cursor)
        EVIDENCE["pages"]["cursorAfterForwardMove"] = {
            "status": status_tail, "rows": tail_rows, "pages": tail_pages,
            "nextCursor": tail_cursor,
        }
        check("页间前移后旧游标整轮不重复已读行",
              status_tail == 200 and not (set(ids(head_rows)) & set(ids(tail_rows))),
              f"head={titles(head_rows)} tail={titles(tail_rows)}")
        check("前移后的本轮剩余页在末页以 nextCursor=null 结束",
              status_tail == 200 and tail_cursor is None,
              f"nextCursor={tail_cursor!r} pages={len(tail_pages)}")
        check("前移到游标之前的 C 不在本轮重放",
              status_tail == 200 and c["noteId"] not in (set(ids(tail_rows)) | set(ids(head_rows))),
              f"tail={titles(tail_rows)}")

        # 向后反例：本轮首页 [D,A] 已读后，让 A 的正文真实改变但走旧形状省略 updatedAtMillis。
        # A 读回 lastModifiedAt=null（未知），比较键落到笔记创建值，已读的 A 会按创建时间
        # 落回游标之后而被同一轮续读重新带回。这里不把它当通过项，如实登记为需要显式重开。
        a = by_name["A"]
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
              status_unknown == 200 and unknown_row is not None
              and unknown_row["lastModifiedAt"] is None
              and unknown_row["versionId"] == str(backward_version),
              f"row={unknown_row}")
        status_back, back_rows, back_pages, back_cursor = walk_round(static_cursor)
        EVIDENCE["pages"]["backwardTail"] = {
            "status": status_back, "rows": back_rows, "pages": back_pages,
            "noteId": a["noteId"], "currentVersionId": a.get("newVersionId"),
            "nextCursor": back_cursor,
        }
        returned_unknown = a["noteId"] in ids(back_rows)
        returned_row = next((row for row in back_rows if row["noteId"] == a["noteId"]), None)
        if status_back != 200:
            gap("向后反例：旧游标续读被拒绝", f"status={status_back} rows={titles(back_rows)}")
        elif returned_unknown:
            gap("编辑转未知的已读行被同一轮游标重新带回（按 noteId 去重或显式重开）",
                f"head={titles(head_rows)} tail={titles(back_rows)} pages={len(back_pages)} "
                f"noteId={a['noteId']} currentVersionId={a.get('newVersionId')}")
            check("被重新带回的 A 使用页间新版本身份",
                  returned_row is not None
                  and returned_row["versionId"] == str(backward_version),
                  f"row={returned_row} expected={backward_version}")
        else:
            check("编辑转未知的已读行未被同一轮游标带回", True)

        # 显式从首页重新开始 = 新一轮：顺序由最新写入决定且完整不重复。
        all_ids = [note["noteId"] for note in notes] + tie_ids
        restart_rows, cursor = [], None
        for _ in range(len(all_ids) + 1):
            status_r, body_r = page(bing_token, 0, 2, sort="recent_edited", cursor=cursor)
            if status_r != 200:
                break
            restart_rows.extend(rows_of(body_r, start=len(restart_rows) + 1))
            cursor = body_r.get("nextCursor")
            if not cursor:
                break
        EVIDENCE["pages"]["cursorRestart"] = {"rows": restart_rows, "expectedCount": len(all_ids)}
        restart_ids = ids(restart_rows)
        current_versions = {note["noteId"]: note.get("newVersionId", note["versionId"])
                            for note in notes}
        current_versions[tie_a["noteId"]] = tie_a["versionId"]
        current_versions[tie_b["noteId"]] = tie_b["versionId"]
        check("显式从首页重新开始得到完整且不重复的一轮",
              len(restart_ids) == len(set(restart_ids)) == len(all_ids)
              and set(restart_ids) == set(all_ids)
              and titles(restart_rows)[:2] == [d["title"], c["title"]],
              f"round={titles(restart_rows)} expected={len(all_ids)}")
        check("显式重开按当前版本身份完整读取",
              all(row["versionId"] == current_versions.get(row["noteId"])
                  for row in restart_rows),
              f"rows={[(row['title'], row['versionId']) for row in restart_rows]}")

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
            "mode": "非快照；严格取当前排序下位于游标行之后的记录",
            "replay": "已读行的排序键后移（例如编辑时间转未知回落创建时刻）会在同一轮再次出现",
            "skip": "尚未读的行前移会被本轮跳过",
            "recovery": "弃游标从首页显式重开新一轮；客户端按 noteId 去重",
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
