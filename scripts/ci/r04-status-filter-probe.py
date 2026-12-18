#!/usr/bin/env python3
"""R04 multi-status acceptance probe against an isolated running API.

No third-party dependencies. Every case records the exact request and response.
"""
import json
import os
import sys
import urllib.error
import urllib.parse
import urllib.request
import uuid

BASE = os.environ.get("R04_BASE", "http://127.0.0.1:5858").rstrip("/")
ART = os.environ["R04_ART"]
PASSWORD = os.environ.get("R04_PASSWORD", "")
if not PASSWORD:
    sys.exit("R04_PASSWORD is required (isolated test account password)")

# Optional hook for future requirements that are intentionally red. The fixed
# R04 baseline expects every case to pass; R04_STRICT=1 still fails closed if a
# known gap is ever added back here.
KNOWN_GAPS = set()
results = []


def call(method, path, body=None, token=None, accept="application/json"):
    url = BASE + path
    data = None
    headers = {"Accept": accept}
    if body is not None:
        data = json.dumps(body).encode()
        headers["Content-Type"] = "application/json"
    if token:
        headers["Authorization"] = f"Bearer {token}"
    req = urllib.request.Request(url, data=data, headers=headers, method=method)
    try:
        with urllib.request.urlopen(req, timeout=60) as r:
            raw = r.read().decode("utf-8", "replace")
            status = r.status
    except urllib.error.HTTPError as e:
        raw = e.read().decode("utf-8", "replace")
        status = e.code
    try:
        parsed = json.loads(raw) if raw else None
    except json.JSONDecodeError:
        parsed = raw
    return status, parsed, raw


def record(case, ok, detail, request, status, payload):
    result = "PASS" if ok else ("FAIL-KNOWN-GAP" if case in KNOWN_GAPS else "FAIL")
    results.append((case, result, detail))
    print(f"{result}  {case}  {detail}")
    path = os.path.join(ART, case.replace("/", "_") + ".json")
    with open(path, "w", encoding="utf-8") as f:
        json.dump({"request": request, "httpStatus": status, "response": payload}, f,
                  ensure_ascii=False, indent=2)


def data(payload):
    return payload.get("data") if isinstance(payload, dict) and "data" in payload else payload


def register(username):
    status, payload, _ = call("POST", "/api/v1/auth/register", {
        "username": username,
        "email": f"{username}@example.invalid",
        "password": PASSWORD,
        "displayName": username,
    })
    assert status == 201, (status, payload)
    return data(payload)["accessToken"], data(payload)["user"]["id"] if "user" in data(payload) else None


def login(username):
    status, payload, _ = call("POST", "/api/v1/auth/login", {"username": username, "password": PASSWORD})
    assert status == 200, (status, payload)
    return data(payload)["accessToken"]


def create_book(token, name):
    status, payload, _ = call("POST", "/api/v1/calendar/task-books", {"name": name}, token)
    assert status == 201, (status, payload)
    return data(payload)["id"]


def create_calendar(token, name):
    status, payload, _ = call("POST", "/api/v1/calendar/calendars", {
        "name": name,
        "color": "#336699",
        "kind": "calendar",
    }, token)
    assert status == 201, (status, payload)
    return data(payload)["id"]


def create_task(token, body):
    status, payload, _ = call("POST", "/api/v1/calendar/tasks", body, token)
    assert status == 201, (status, payload)
    return data(payload)


def q(params):
    return urllib.parse.urlencode(params, doseq=True)


def rest_get(token, params):
    path = "/api/v1/calendar/tasks"
    suffix = q(params) if params else ""
    return call("GET", f"{path}?{suffix}" if suffix else path, token=token)


def rest_case(case, token, params, check):
    status, payload, raw = rest_get(token, params)
    try:
        ok, detail = check(status, payload)
    except Exception as e:  # noqa: BLE001 - probe must keep going
        ok, detail = False, f"check raised {e!r}"
    record(case, ok, detail, {"method": "GET", "path": "/api/v1/calendar/tasks", "params": params}, status, payload)
    return payload


def mcp_rpc(token, method, params, rpc_id=1):
    request = {"jsonrpc": "2.0", "id": rpc_id, "method": method, "params": params}
    status, payload, raw = call("POST", "/mcp", request, token,
                                accept="application/json, text/event-stream")
    parsed = payload
    if isinstance(raw, str) and raw.startswith("event:"):
        for line in raw.splitlines():
            if line.startswith("data:"):
                parsed = json.loads(line[5:].strip())
                break
    return status, parsed


def mcp_init(token):
    return mcp_rpc(token, "initialize", {
        "protocolVersion": "2025-03-26",
        "capabilities": {},
        "clientInfo": {"name": "r04-probe", "version": "1"},
    })


def mcp_call(token, args, rpc_id=2):
    status, payload = mcp_rpc(token, "tools/call",
                              {"name": "get_tasks", "arguments": args}, rpc_id)
    if not isinstance(payload, dict) or "result" not in payload:
        return status, payload
    result = payload["result"]
    is_error = bool(result.get("isError"))
    try:
        content = json.loads(result["content"][0]["text"])
    except Exception:  # noqa: BLE001
        content = result
    if isinstance(content, dict) and content.get("code") == 0 and "data" in content:
        content = content["data"]
    content["_isError"] = is_error
    return status, content


def mcp_case(case, token, args, check):
    status, payload = mcp_call(token, args)
    try:
        ok, detail = check(status, payload)
    except Exception as e:  # noqa: BLE001
        ok, detail = False, f"check raised {e!r}"
    record(case, ok, detail, {"tool": "get_tasks", "arguments": args}, status, payload)
    return payload


def item_statuses(payload):
    p = data(payload)
    return [x["status"] for x in (p["items"] if isinstance(p, dict) else p)]


def main():
    tags = os.environ.get("R04_TAG", uuid.uuid4().hex[:8])
    user_a = f"r04a_{tags}"
    user_b = f"r04b_{tags}"
    user_c = f"r04c_{tags}"
    token_a, uid_a = register(user_a)
    token_b, uid_b = register(user_b)
    token_c, uid_c = register(user_c)

    book_a1 = create_book(token_a, f"R04 Book A1 {tags}")
    book_a2 = create_book(token_a, f"R04 Book A2 {tags}")
    book_b1 = create_book(token_b, f"R04 Book B1 {tags}")
    calendar_c = create_calendar(token_c, f"R04 Calendar C {tags}")
    create_task(token_c, {
        "title": f"{tags}-calendar-only",
        "status": "NEEDS-ACTION",
        "priority": 5,
        "calendarId": calendar_c,
        "due": "2026-12-20T09:00:00Z",
    })

    due_same = "2026-12-20T09:00:00Z"
    planned_same = "2026-12-21T09:00:00Z"
    statuses = ["NEEDS-ACTION", "IN-PROCESS", "COMPLETED", "CANCELLED"]
    # A: 3 tasks per status, mixed search/priority/taskbook/time.
    for i, st in enumerate(statuses):
        for j in range(3):
            create_task(token_a, {
                "title": f"{tags}-{st}-{j}",
                "status": st,
                "priority": [1, 5, 9][j],
                "taskBookId": book_a1 if j != 2 else book_a2,
                "due": due_same,
                "dtStart": planned_same,
            })
    # stable paging fixture: 5 NEEDS-ACTION tasks with identical due/priority/book
    stable_ids = []
    for j in range(5):
        t = create_task(token_a, {
            "title": f"{tags}-stable-{j}",
            "status": "NEEDS-ACTION",
            "priority": 5,
            "taskBookId": book_a1,
            "due": due_same,
        })
        stable_ids.append(t["id"])
    # B owner: same statuses, must never appear for A.
    for st in statuses:
        create_task(token_b, {"title": f"B-{tags}-{st}", "status": st, "taskBookId": book_b1})

    total_a = 4 * 3 + 5
    total_b = 4

    # ---- REST ----
    rest_case("rest/legacy-array", token_a, {}, lambda s, p: (
        s == 200 and isinstance(data(p), list) and len(data(p)) == total_a,
        f"status={s} legacyArray={isinstance(data(p), list)} count={len(data(p)) if isinstance(data(p), list) else 'n/a'}"))

    rest_case("rest/or-two-statuses", token_a,
              [("status", "NEEDS-ACTION"), ("status", "IN-PROCESS"), ("page", 1), ("pageSize", 100)],
              lambda s, p: (
                  s == 200 and data(p)["totalCount"] == 11 and
                  sorted(set(item_statuses(p))) == ["IN-PROCESS", "NEEDS-ACTION"] and
                  all(x not in ("COMPLETED", "CANCELLED") for x in item_statuses(p)),
                  f"status={s} total={data(p).get('totalCount') if isinstance(data(p), dict) else 'n/a'} statuses={sorted(set(item_statuses(p)))}"))

    rest_case("rest/or-duplicate-dedup", token_a,
              [("status", "NEEDS-ACTION"), ("status", "COMPLETED"), ("status", "NEEDS-ACTION"), ("pageSize", 100)],
              lambda s, p: (
                  s == 200 and data(p)["totalCount"] == 11 and len(data(p)["items"]) == 11,
                  f"status={s} total={data(p).get('totalCount')} items={len(data(p).get('items', []))}"))

    rest_case("rest/empty-status-unfiltered", token_a,
              [("status", ""), ("pageSize", 100)],
              lambda s, p: (s == 200 and data(p)["totalCount"] == total_a,
                            f"status={s} total={data(p).get('totalCount')}"))

    rest_case("rest/all-space-status-unfiltered", token_a,
              [("status", "   "), ("pageSize", 100)],
              lambda s, p: (s == 200 and data(p)["totalCount"] == total_a,
                            f"status={s} total={data(p).get('totalCount')}"))

    rest_case("rest/no-status-paged-unfiltered", token_a,
              [("page", 1), ("pageSize", 100)],
              lambda s, p: (s == 200 and data(p)["totalCount"] == total_a,
                            f"status={s} total={data(p).get('totalCount')}"))

    for label, value in [
        ("comma", "NEEDS-ACTION,IN-PROCESS"),
        ("unknown", "UNKNOWN"),
        ("lowercase", "needs-action"),
        ("padded", " NEEDS-ACTION "),
        ("mixed-blank", None),
    ]:
        params = [("status", "NEEDS-ACTION"), ("status", "")] if value is None else [("status", value)]
        rest_case(f"rest/invalid-{label}", token_a, params + [("pageSize", 100)],
                  lambda s, p: (s == 400 and isinstance(p, dict) and p.get("code") == 2057,
                                f"status={s} code={p.get('code') if isinstance(p, dict) else 'n/a'}"))

    rest_case("rest/statuses-param-alone", token_a,
              [("statuses", "IN-PROCESS"), ("pageSize", 100)],
              lambda s, p: (s == 200 and data(p)["totalCount"] == total_a,
                            f"status={s} total={data(p).get('totalCount')} (unknown param ignored)"))

    rest_case("rest/status-plus-statuses", token_a,
              [("status", "NEEDS-ACTION"), ("statuses", "IN-PROCESS"), ("pageSize", 100)],
              lambda s, p: (s == 400 and isinstance(p, dict) and p.get("code") == 2057,
                            f"status={s} code={p.get('code') if isinstance(p, dict) else 'n/a'} (status+statuses rejected)"))

    # AND matrix
    rest_case("rest/and-search", token_a,
              [("search", f"{tags}-NEEDS-ACTION"), ("status", "NEEDS-ACTION"), ("status", "COMPLETED"), ("pageSize", 100)],
              lambda s, p: (s == 200 and data(p)["totalCount"] == 3 and
                            all(f"{tags}-NEEDS-ACTION" in x["title"] for x in data(p)["items"]),
                            f"status={s} total={data(p).get('totalCount')}"))

    rest_case("rest/and-priority", token_a,
              [("priority", 9), ("status", "NEEDS-ACTION"), ("status", "COMPLETED"), ("pageSize", 100)],
              lambda s, p: (s == 200 and data(p)["totalCount"] == 2 and
                            all(x["priority"] == 9 for x in data(p)["items"]),
                            f"status={s} total={data(p).get('totalCount')}"))

    rest_case("rest/and-due-window", token_a,
              [("dueFrom", "2026-12-20T00:00:00Z"), ("dueTo", "2026-12-20T23:59:59Z"),
               ("status", "NEEDS-ACTION"), ("status", "IN-PROCESS"), ("pageSize", 100)],
              lambda s, p: (s == 200 and data(p)["totalCount"] == 11 and
                            all(x["due"].startswith("2026-12-20") for x in data(p)["items"]),
                            f"status={s} total={data(p).get('totalCount')}"))

    rest_case("rest/and-planned-window", token_a,
              [("plannedFrom", "2026-12-21T00:00:00Z"), ("plannedTo", "2026-12-21T23:59:59Z"),
               ("status", "NEEDS-ACTION"), ("pageSize", 100)],
              lambda s, p: (s == 200 and data(p)["totalCount"] == 3 and
                            all(x["dtStart"].startswith("2026-12-21") for x in data(p)["items"]),
                            f"status={s} total={data(p).get('totalCount')}"))

    rest_case("rest/taskbook-and-status", token_a,
              [("taskBookId", book_a1), ("status", "NEEDS-ACTION"), ("pageSize", 100)],
              lambda s, p: (s == 200 and data(p)["totalCount"] == 7 and
                            all(x["taskBookId"] == book_a1 for x in data(p)["items"]),
                            f"status={s} total={data(p).get('totalCount')}"))

    rest_case("rest/taskbook-or-two-statuses", token_a,
              [("taskBookId", book_a1), ("status", "NEEDS-ACTION"), ("status", "IN-PROCESS"),
               ("pageSize", 100)],
              lambda s, p: (s == 200 and data(p)["totalCount"] == 9 and
                            all(x["taskBookId"] == book_a1 for x in data(p)["items"]) and
                            sorted({x["status"] for x in data(p)["items"]}) == ["IN-PROCESS", "NEEDS-ACTION"],
                            f"status={s} total={data(p).get('totalCount')}"))

    rest_case("rest/taskbook-only-paged", token_a,
              [("taskBookId", book_a1), ("pageSize", 100)],
              lambda s, p: (s == 200 and data(p)["totalCount"] == 13 and
                            all(x["taskBookId"] == book_a1 for x in data(p)["items"]),
                            f"status={s} total={data(p).get('totalCount')}"))

    taskbook_pages = []
    for page in (1, 2, 3):
        status, payload, _ = rest_get(token_a, [
            ("taskBookId", book_a1), ("status", "NEEDS-ACTION"),
            ("page", page), ("pageSize", 3),
        ])
        assert status == 200, payload
        taskbook_pages.append((payload, data(payload)))
    taskbook_ids = [x["id"] for _, d in taskbook_pages for x in d["items"]]
    taskbook_stable_ok = (
        all(d["totalCount"] == 7 for _, d in taskbook_pages) and
        len(taskbook_ids) == 7 and len(set(taskbook_ids)) == 7 and
        taskbook_ids == sorted(taskbook_ids) and
        all(x["taskBookId"] == book_a1 for _, d in taskbook_pages for x in d["items"])
    )
    record("rest/taskbook-stable-page-order", taskbook_stable_ok,
           f"total={[d['totalCount'] for _, d in taskbook_pages]} ids={taskbook_ids} sorted={taskbook_ids == sorted(taskbook_ids)}",
           {"method": "GET", "path": "/api/v1/calendar/tasks",
            "params": "taskBookId=A1&status=NEEDS-ACTION&page=1..3&pageSize=3"},
           200, {"pages": [d for _, d in taskbook_pages]})

    rest_case("rest/taskbook-invalid-status", token_a,
              [("taskBookId", book_a1), ("status", "UNKNOWN"), ("pageSize", 100)],
              lambda s, p: (s == 400 and isinstance(p, dict) and p.get("code") == 2057,
                            f"status={s} code={p.get('code') if isinstance(p, dict) else 'n/a'}"))

    rest_case("rest/taskbook-owner-isolation", token_b,
              [("taskBookId", book_a1), ("pageSize", 100)],
              lambda s, p: (s == 200 and data(p)["totalCount"] == 0,
                            f"status={s} total={data(p).get('totalCount')}"))

    # stable paging over 8 NEEDS-ACTION tasks (same due/priority; 5 share book_a1)
    pages = []
    for page in (1, 2, 3, 4):
        status, payload, _ = rest_get(token_a, [("status", "NEEDS-ACTION"), ("page", page), ("pageSize", 2)])
        assert status == 200, payload
        pages.append((payload, data(payload)))
    ids = [x["id"] for _, d in pages for x in d["items"]]
    stable_ok = (
        all(d["totalCount"] == 8 for _, d in pages) and  # 3 regular + 5 stable NEEDS-ACTION
        len(ids) == 8 and len(set(ids)) == 8 and ids == sorted(ids)
    )
    record("rest/stable-page-order-and-total", stable_ok,
           f"total={[d['totalCount'] for _, d in pages]} ids={ids} sorted={ids == sorted(ids)}",
           {"method": "GET", "path": "/api/v1/calendar/tasks", "params": "status=NEEDS-ACTION&page=1..4&pageSize=2"},
           200, {"pages": [d for _, d in pages]})

    rest_case("rest/owner-isolation", token_b,
              [("status", "NEEDS-ACTION"), ("status", "IN-PROCESS"), ("pageSize", 100)],
              lambda s, p: (s == 200 and data(p)["totalCount"] == 2 and
                            all(x["title"].startswith("B-") for x in data(p)["items"]),
                            f"status={s} total={data(p).get('totalCount')}"))

    # ---- MCP ----
    status, created, _ = call("POST", "/api/v1/mcp/clients", {"name": f"r04-probe-{tags}"}, token_a)
    assert status == 200 or status == 201, (status, created)
    mcp_token = data(created)["token"]
    status, init = mcp_init(mcp_token)
    assert status == 200, (status, init)

    status, listed = mcp_rpc(mcp_token, "tools/list", {})
    tools = listed.get("result", {}).get("tools", []) if isinstance(listed, dict) else []
    get_tasks_tool = next((t for t in tools if t.get("name") == "get_tasks"), {})
    schema_props = sorted((get_tasks_tool.get("inputSchema") or {}).get("properties", {}).keys())
    expected_props = sorted([
        "status", "statuses", "search", "calendarId", "taskBookId",
        "priority", "plannedFrom", "plannedTo", "dueFrom", "dueTo",
        "page", "pageSize",
    ])
    record("mcp/get-tasks-schema", status == 200 and schema_props == expected_props,
           f"status={status} properties={schema_props}",
           {"method": "tools/list", "tool": "get_tasks"}, status,
           {"properties": schema_props})

    mcp_case("mcp/or-two-statuses", mcp_token,
             {"statuses": ["NEEDS-ACTION", "IN-PROCESS"], "pageSize": 100},
             lambda s, p: (not p.get("_isError") and p.get("totalCount") == 11,
                           f"isError={p.get('_isError')} total={p.get('totalCount')}"))

    mcp_case("mcp/duplicate-dedup", mcp_token,
             {"statuses": ["NEEDS-ACTION", "IN-PROCESS", "NEEDS-ACTION"], "pageSize": 100},
             lambda s, p: (not p.get("_isError") and p.get("totalCount") == 11,
                           f"isError={p.get('_isError')} total={p.get('totalCount')}"))

    mcp_case("mcp/empty-array-unfiltered", mcp_token,
             {"statuses": [], "pageSize": 100},
             lambda s, p: (not p.get("_isError") and p.get("totalCount") == total_a,
                           f"isError={p.get('_isError')} total={p.get('totalCount')}"))

    mcp_case("mcp/status-single-valid", mcp_token,
             {"status": "COMPLETED", "pageSize": 100},
             lambda s, p: (not p.get("_isError") and p.get("totalCount") == 3 and
                           all(x["status"] == "COMPLETED" for x in p.get("items", [])),
                           f"isError={p.get('_isError')} total={p.get('totalCount')}"))

    mcp_case("mcp/and-search", mcp_token,
             {"statuses": ["NEEDS-ACTION"], "search": f"{tags}-NEEDS-ACTION-0", "pageSize": 100},
             lambda s, p: (not p.get("_isError") and p.get("totalCount") == 1,
                           f"isError={p.get('_isError')} total={p.get('totalCount')} expected=1"))

    mcp_case("mcp/and-priority", mcp_token,
             {"statuses": ["NEEDS-ACTION"], "priority": 9, "pageSize": 100},
             lambda s, p: (not p.get("_isError") and p.get("totalCount") == 1,
                           f"isError={p.get('_isError')} total={p.get('totalCount')} expected=1"))

    mcp_case("mcp/and-due-window", mcp_token,
             {"statuses": ["NEEDS-ACTION"], "dueFrom": "2030-01-01T00:00:00Z", "dueTo": "2030-01-02T00:00:00Z", "pageSize": 100},
             lambda s, p: (not p.get("_isError") and p.get("totalCount") == 0,
                           f"isError={p.get('_isError')} total={p.get('totalCount')} expected=0"))

    mcp_case("mcp/and-planned-window", mcp_token,
             {"statuses": ["NEEDS-ACTION"],
              "plannedFrom": "2026-12-21T00:00:00Z",
              "plannedTo": "2026-12-21T23:59:59Z", "pageSize": 100},
             lambda s, p: (not p.get("_isError") and p.get("totalCount") == 3,
                           f"isError={p.get('_isError')} total={p.get('totalCount')} expected=3"))

    mcp_case("mcp/and-taskbook", mcp_token,
             {"statuses": ["NEEDS-ACTION"], "taskBookId": book_a1, "pageSize": 100},
             lambda s, p: (not p.get("_isError") and p.get("totalCount") == 7,
                           f"isError={p.get('_isError')} total={p.get('totalCount')} expected=7"))

    mcp_case("mcp/taskbook-or-two-statuses", mcp_token,
             {"statuses": ["NEEDS-ACTION", "IN-PROCESS"], "taskBookId": book_a1, "pageSize": 100},
             lambda s, p: (not p.get("_isError") and p.get("totalCount") == 9 and
                           all(x["taskBookId"] == book_a1 for x in p.get("items", [])),
                           f"isError={p.get('_isError')} total={p.get('totalCount')} expected=9"))

    mcp_case("mcp/taskbook-only", mcp_token,
             {"taskBookId": book_a1, "pageSize": 100},
             lambda s, p: (not p.get("_isError") and p.get("totalCount") == 13 and
                           all(x["taskBookId"] == book_a1 for x in p.get("items", [])),
                           f"isError={p.get('_isError')} total={p.get('totalCount')} expected=13"))

    status, created_c, _ = call("POST", "/api/v1/mcp/clients", {"name": f"r04-probe-c-{tags}"}, token_c)
    assert status == 200 or status == 201, (status, created_c)
    mcp_token_c = data(created_c)["token"]
    status, init_c = mcp_init(mcp_token_c)
    assert status == 200, (status, init_c)
    mcp_case("mcp/calendarId-compat", mcp_token_c,
             {"statuses": ["NEEDS-ACTION"], "calendarId": calendar_c, "pageSize": 100},
             lambda s, p: (not p.get("_isError") and p.get("totalCount") == 1 and
                           p["items"][0]["calendarId"] == calendar_c,
                           f"isError={p.get('_isError')} total={p.get('totalCount')} expected=1"))

    for label, args in [
        ("conflict", {"status": "NEEDS-ACTION", "statuses": ["IN-PROCESS"]}),
        ("comma", {"status": "NEEDS-ACTION,IN-PROCESS"}),
        ("unknown", {"statuses": ["NEEDS-ACTION", "UNKNOWN"]}),
        ("lowercase", {"statuses": ["needs-action"]}),
        ("padded", {"statuses": [" NEEDS-ACTION "]}),
        ("blank-element", {"statuses": ["NEEDS-ACTION", ""]}),
        ("not-array", {"statuses": "NEEDS-ACTION"}),
    ]:
        mcp_case(f"mcp/invalid-{label}", mcp_token, args,
                 lambda s, p: (p.get("_isError") is True and p.get("code") == 400,
                               f"isError={p.get('_isError')} code={p.get('code')}"))

    mcp_case("mcp/owner-isolation", mcp_token,
             {"statuses": ["NEEDS-ACTION", "IN-PROCESS", "COMPLETED", "CANCELLED"], "pageSize": 100},
             lambda s, p: (not p.get("_isError") and p.get("totalCount") == total_a and
                           all(not x["title"].startswith("B-") for x in p.get("items", [])),
                           f"isError={p.get('_isError')} total={p.get('totalCount')}"))

    with open(os.path.join(ART, "summary.tsv"), "w", encoding="utf-8") as f:
        f.write("case\tresult\tdetail\n")
        for case, result, detail in results:
            f.write(f"{case}\t{result}\t{detail}\n")
    passed = sum(1 for _, r, _ in results if r == "PASS")
    gaps = [r for r in results if r[1] == "FAIL-KNOWN-GAP"]
    failures = [r for r in results if r[1] == "FAIL"]
    print(f"\nRESULT {passed}/{len(results)} PASS; known-gaps={len(gaps)}; unexpected-failures={len(failures)}")
    if failures:
        return 1
    return 1 if os.environ.get("R04_STRICT") == "1" and gaps else 0


if __name__ == "__main__":
    sys.exit(main())
