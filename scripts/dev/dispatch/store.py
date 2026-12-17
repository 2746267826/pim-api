"""One SQLite authority per local PIM installation, independent of worktree/cwd."""

import json
import os
import sqlite3
import time
import uuid
from contextlib import closing, contextmanager
from datetime import datetime, timezone
from pathlib import Path

from policy import CONTRACT_MAX_NUMBERS, DOMAINS, HEX, REPAIR_CAPACITY, ROLES, STATION_MAX, STATIONS, binding_matches_identity, blockers, capacity_holders, change_errors, contract_numbers, currently_stopped, declaration, enlarge, facts, identity, is_repair_row, overlaps, pending_entries, pending_paths, receipt_ok, row_receipts, station_of, station_seats
from policy import instant, named, nonempty, plan, require, stopped_writing, strings, validate_snapshot


def encode(value):
    return json.dumps(value, ensure_ascii=False, separators=(",", ":"), sort_keys=True)


def database():
    return Path.home() / ".local/state/pim-team-dispatch/admission.sqlite3"


def validate_config(config):
    require(isinstance(config, dict) and config.get("scope") == "pim", "配置仅支持 PIM")
    require(nonempty(config.get("approved_csv")) and Path(config["approved_csv"]).is_absolute(),
            "请配置本机权威原始工单总表的绝对路径 approved_csv")
    roles = config.get("roles")
    require(isinstance(roles, dict) and set(roles) == ROLES and all(strings(ids, True) for ids in roles.values()),
            "请登记五岗的本机会话身份")
    members = [session for ids in roles.values() for session in ids]
    require(len(set(members)) == len(members), "会话不能兼任两岗")
    repos = config.get("repos")
    require(isinstance(repos, dict) and set(repos) == set(DOMAINS.values()), "需要三仓身份配置")
    for name, repo in repos.items():
        require(isinstance(repo, dict) and named(repo.get("id")) and nonempty(repo.get("github"))
                and len(repo["github"].split("/")) == 2 and repo["github"].split("/")[1] == name
                and named(repo["github"].split("/")[0]), f"{name} 缺 repo id/GitHub 全名")
    require(len({repo["id"] for repo in repos.values()}) == len(repos), "不同仓必须用不同 Orca repo ID")
    require(isinstance(config.get("orca"), str) and Path(config["orca"]).is_absolute()
            and os.access(config["orca"], os.X_OK), "需要可执行的绝对路径 orca")
    require(type(config.get("max_age_seconds")) is int and 0 < config["max_age_seconds"] <= 900,
            "核对有效期应为 1–900 秒")


def init(config):
    validate_config(config)
    path = database()
    path.parent.mkdir(mode=0o700, parents=True, exist_ok=True)
    os.close(os.open(path, os.O_CREAT | os.O_EXCL | os.O_RDWR, 0o600))
    with closing(sqlite3.connect(path)) as conn, conn:
        conn.executescript("""
          CREATE TABLE system (revision INTEGER NOT NULL, config TEXT NOT NULL, snapshot TEXT);
          CREATE TABLE claims (key TEXT PRIMARY KEY, declaration TEXT NOT NULL, state TEXT NOT NULL);
          CREATE TABLE releases (key TEXT PRIMARY KEY, binding TEXT NOT NULL, at TEXT NOT NULL);
          CREATE TABLE requests (id TEXT PRIMARY KEY, role TEXT, verb TEXT, result TEXT NOT NULL);
          CREATE TABLE attempts (ticket TEXT PRIMARY KEY, key TEXT NOT NULL, state TEXT NOT NULL,
                                 origin TEXT, receipt TEXT);
          CREATE UNIQUE INDEX one_pending ON attempts(key) WHERE state='pending';
          CREATE TABLE history (at TEXT NOT NULL, role TEXT, verb TEXT, detail TEXT NOT NULL);
        """)
        conn.execute("INSERT INTO system VALUES(0,?,NULL)", (encode(config),))
    return {"database": str(path), "revision": 0}


def ensure_releases_table(conn):
    """Create the releases ledger on an existing (pre-#676) database.

    init refuses to re-create an existing ledger, so write transactions
    lazily add the table; read paths use releases() which tolerates its
    absence. Historical attempts/requests rows are untouched.
    """
    conn.execute("CREATE TABLE IF NOT EXISTS releases (key TEXT PRIMARY KEY, binding TEXT NOT NULL, at TEXT NOT NULL)")


def releases(conn):
    """Released original-PR bindings by key; {} when the table is absent."""
    exists = conn.execute(
        "SELECT 1 FROM sqlite_master WHERE type='table' AND name='releases'").fetchone()
    if not exists:
        return {}
    return {record["key"]: json.loads(record["binding"])
            for record in conn.execute("SELECT * FROM releases ORDER BY key")}


def save_release(conn, binding):
    ensure_releases_table(conn)
    at = binding.get("released_at") or datetime.now(timezone.utc).isoformat()
    conn.execute("INSERT INTO releases VALUES(?,?,?) ON CONFLICT(key) DO UPDATE SET "
                 "binding=excluded.binding, at=excluded.at",
                 (binding["key"], encode(binding), at))


@contextmanager
def transaction(write=False):
    uri = database().as_uri() + ("?mode=rw" if write else "?mode=ro")
    conn = sqlite3.connect(uri, uri=True, timeout=15, isolation_level=None)
    conn.row_factory = sqlite3.Row
    try:
        conn.execute("BEGIN IMMEDIATE" if write else "BEGIN")
        yield conn
        conn.commit()
    finally:
        conn.close()


def context(conn):
    system = conn.execute("SELECT * FROM system").fetchone()
    config = json.loads(system["config"])
    session = os.environ.get("ORCA_AGENT_SESSION_ID", "")
    handles = {session, "orca_session_id:" + session} if session else set()
    if os.environ.get("ORCA_TERMINAL_HANDLE"):
        handles.add(os.environ["ORCA_TERMINAL_HANDLE"])
    matches = [role for role, members in config["roles"].items() if handles.intersection(members)]
    require(len(matches) == 1, "此调用未绑定唯一已配置的 PIM 岗位")
    return config, matches[0], system["revision"], json.loads(system["snapshot"] or "null")


def fresh(snapshot, config):
    require(snapshot is not None, "请先发布经过对账的快照")
    age = time.time() - instant(snapshot["as_of"]).timestamp()
    require(0 <= age <= config["max_age_seconds"], "快照过期或在未来；请重核 PR、worker 和契约")
    require(snapshot["inventory_complete"] and snapshot["queue_complete"], "非全量快照只可 replay")


def log(conn, role, verb, detail):
    conn.execute("INSERT INTO history VALUES(?,?,?,?)",
                 (datetime.now(timezone.utc).isoformat(), role, verb, encode(detail)))


def claims(conn):
    return {record["key"]: (json.loads(record["declaration"]), record["state"])
            for record in conn.execute("SELECT * FROM claims ORDER BY key")}


def save(conn, row, state):
    conn.execute("INSERT INTO claims VALUES(?,?,?) ON CONFLICT(key) DO UPDATE SET "
                 "declaration=excluded.declaration, state=excluded.state",
                 (row["key"], encode(row), state))


def publish(conn, snapshot, expected, successors=None):
    config, role, revision, old = context(conn)
    require(role == "home" and revision == expected, "需要 Home 且版本未变化；请回读 revision")
    validate_snapshot(snapshot)
    fresh(snapshot, config)
    require(old is None or instant(old["as_of"]) < instant(snapshot["as_of"]), "拒绝旧快照或同时间覆盖")
    held = claims(conn)
    seen = set()
    for row in snapshot["occupied"]:
        errors = declaration(row, occupied=True)
        require(not errors, f"占用缺声明：{errors}")
        change_missing, change_blocked = change_errors(row, snapshot)
        require(not change_missing and not change_blocked,
                f"{row.get('key')} 契约变更授权不完整：" + "；".join(change_missing + change_blocked))
        key = row["key"]
        if row.get("dispatch") or row.get("session"):
            require(nonempty(row.get("worktree")) and
                    row["worktree"].startswith(config["repos"][row["repo"]]["id"] + "::/"),
                    f"{key} 缺原 dispatch 对应的本仓工位 ID")
        require(key not in seen, f"占用 key 重复：{key}")
        seen.add(key)
        require(not any(other != key and identity(entry) == identity(row)
                        for other, (entry, _) in held.items()), "同一占用改名；请复用原 key")
        prior, state = held.get(key, (row, "observed"))
        prior_dispatch = prior.get("dispatch")
        new_dispatch = row.get("dispatch")
        successor = successors.get(key) if successors else None
        require(state not in {"reserved", "pending"} or row.get("dispatch") in (None, prior.get("dispatch")),
                f"{key} 已有预留或待核启动，请先按票据恢复，不得从快照认领")
        if prior_dispatch and new_dispatch and prior_dispatch != new_dispatch:
            require(isinstance(successor, dict) and successor.get("from") == prior_dispatch
                    and successor.get("to") == new_dispatch and successor.get("worktree") == row.get("worktree"),
                    f"{key} 活动 dispatch 改变，但未核实为原工位后继；保留原票据")
        merged = enlarge(prior, row)
        if key in held:
            require(all(set(merged.get(field, [])) == set(prior.get(field, []))
                        for field in ("writes", "domains", "resources", "changes", "reads"))
                    and merged["pr_slot"] == prior["pr_slot"],
                    f"{key} 发现未登记扩写；停止派单，先核对并用 expand 占位")
        # Carry the prior *current* stopped receipt (and any later
        # transitions: resumed / not-sent) forward so a later snapshot
        # that merely re-states the row cannot drop the protection or
        # silently regain the execution seat. Only re-append when no
        # later transition supersedes it — re-adding an old stopped
        # receipt at the list end must never beat a newer resume.
        prior_receipt = stopped_writing(prior)
        new_receipt = stopped_writing(row)
        if prior_receipt is not None and new_receipt is None:
            transitions = [r for r in row_receipts(prior) if receipt_ok(r)
                           and r.get("kind") in ("stopped-writing", "awaiting-merge", "repair-resumed", "repair-not-sent")]
            latest = max(transitions, key=lambda r: (instant(r["at"]), row_receipts(prior).index(r))) if transitions else None
            if latest is not None and latest.get("kind") in ("stopped-writing", "awaiting-merge", "repair-not-sent"):
                merged.setdefault("receipts", [])
                if prior_receipt not in merged["receipts"]:
                    merged["receipts"] = list(merged["receipts"]) + [prior_receipt]
        if is_repair_row(prior) and not is_repair_row(row):
            merged["kind"] = "repair"
            merged["lane"] = "repair"
            merged["return_evidence"] = row.get("return_evidence") or prior.get("return_evidence")
        if "return_evidence" in row and "return_evidence" not in merged:
            merged["return_evidence"] = row["return_evidence"]
        if "launch" in prior:
            merged["launch"] = prior["launch"]
        merged["prs"] = sorted(set(prior.get("prs", [])) | set(row["prs"]))
        merged["dispatch"] = new_dispatch if successor else prior_dispatch or new_dispatch
        # Named pending registrations ride along without changing the
        # effective writes/domains/resources/changes/reads equality above:
        # publish may add or carry them, never drop or silently rebind
        # one, and never let them become writes (that is expand's job).
        # A verified successor rebinds the carried dispatch to the
        # effective dispatch; every other binding field must still match
        # the original key and a PR this row actually holds.
        held_pending = pending_entries(prior) if key in held else []
        merged_pending = pending_entries(merged)
        require({(str(entry.get("path", "")).casefold(), entry.get("pr")) for entry in held_pending}
                <= {(str(entry.get("path", "")).casefold(), entry.get("pr")) for entry in merged_pending},
                f"{key} pending_expand_writes 不得在 publish 中被撤销；只能经 expand 转为生效写位")
        if merged_pending:
            normalized = []
            for entry in merged_pending:
                require(entry.get("key") == key and entry.get("pr") in merged["prs"]
                        and isinstance(entry.get("head"), str) and HEX.fullmatch(entry["head"])
                        and entry.get("stopped") is True,
                        f"{key} pending_expand_writes 绑定与原 claim/PR/head 不一致：{entry.get('path')}")
                normalized.append({**entry, "dispatch": merged.get("dispatch")})
            merged["pending_expand_writes"] = sorted(
                normalized, key=lambda entry: (entry["path"], entry["pr"]))
        else:
            merged.pop("pending_expand_writes", None)
        save(conn, merged, state)
        held[key] = merged, state
    conn.execute("UPDATE system SET revision=?, snapshot=?", (revision + 1, encode(snapshot)))
    log(conn, role, "publish", {"revision": revision + 1, "evidence": snapshot["evidence"]})
    return {"revision": revision + 1, "retained_claims": len(held)}


def result(conn, request, role, verb):
    require(named(request), "需要稳定的 --request 标识")
    record = conn.execute("SELECT * FROM requests WHERE id=?", (request,)).fetchone()
    if record:
        require((record["role"], record["verb"]) == (role, verb), "请求号已被其他操作使用")
        return json.loads(record["result"])


def remember(conn, request, role, verb, value):
    conn.execute("INSERT INTO requests VALUES(?,?,?,?)", (request, role, verb, encode(value)))
    log(conn, role, verb, {"request": request, **value})
    return value


def queue(conn):
    config, _, revision, snapshot = context(conn)
    require(snapshot is not None, "尚无核对快照")
    decision = plan(snapshot, [row for row, _ in claims(conn).values()], config["repos"],
                    released=releases(conn))
    current = 0 <= time.time() - instant(snapshot["as_of"]).timestamp() <= config["max_age_seconds"]
    return {**decision, "revision": revision, "inventory_fresh": current,
            "global_verifiable": current and decision["global_verifiable"]}


def reserve(conn, expected, request):
    config, role, revision, snapshot = context(conn)
    verb = f"reserve:{expected}"
    cached = result(conn, request, role, verb)
    if cached is not None:
        return cached
    require(revision == expected, "队列版本已变化")
    fresh(snapshot, config)
    decision = queue(conn)
    selected = set(decision["selected"]) | set(decision.get("repair_selected", []))
    repair_selected = set(decision.get("repair_selected", []))
    converted_keys = set(decision.get("converted_now", []))
    applied_conversions = {row["key"] for row in snapshot["candidates"]
                           if isinstance(row, dict) and row.get("key") in converted_keys}
    released_map = releases(conn)
    held = claims(conn)
    # Pre-batch claims drive the recount below: conversions overwrite
    # `held` in place, so keep a frozen copy of the originals.
    pre_batch_held = {key: (record[0], record[1]) for key, record in held.items()}
    # Approved binding for a reservable repair: root dispatch/worktree/prs
    # resolved from the existing claim, the released original-PR binding
    # ledger, or the candidate's verified route (launch.dispatch). The
    # union is persisted at reserve time so launch/recover verify against
    # the original worktree and original PRs.
    def repair_binding(row):
        route = row.get("launch") or {}
        prior = held.get(row["key"], (None, None))[0] or {}
        # Only a binding released under this row's exact identity lends
        # its PRs; a same-key binding from another owner/repo/module
        # identity must not leak its PRs into this claim.
        binding = released_map.get(row["key"]) or {}
        if not binding_matches_identity(binding, row):
            binding = {}
        dispatch = prior.get("dispatch") or route.get("dispatch")
        worktree = prior.get("worktree") or route.get("worktree") or row.get("worktree")
        prs = sorted(set(prior.get("prs", [])) | set(row.get("prs", []))
                     | set(binding.get("prs", [])) | set(route.get("prs") or []))
        return dispatch, worktree, prs
    def binding_prs(row):
        binding = released_map.get(row["key"]) or {}
        if not binding_matches_identity(binding, row):
            return []
        return sorted(set(binding.get("prs", [])))
    # A bound repair must carry its original worktree: without it the row can
    # never launch (launch/recover keys off the stored worktree), so stop in
    # 待对账 instead of persisting an unlaunchable reservation. The queue
    # already flags the same gap via launch_errors; re-check here so reserve
    # never writes a dead binding. A released-key repair (its key is in the
    # releases ledger and has no live claim) must additionally recover its
    # original PRs from that binding; a never-claimed standalone repair
    # binds by dispatch/worktree route alone.
    for row in snapshot["candidates"]:
        if isinstance(row, dict) and row.get("key") in repair_selected:
            dispatch, worktree, _prs = repair_binding(row)
            require(bool(worktree), f"预留复验失败 {row['key']}：缺原工位 worktree 绑定（待对账：原派工绑定不完整）")
            require(bool(dispatch), f"预留复验失败 {row['key']}：缺原 dispatch 绑定（待对账：原派工绑定不完整）")
            if binding_matches_identity(released_map.get(row["key"]), row) \
                    and row["key"] not in held:
                require(binding_prs(row),
                        f"预留复验失败 {row['key']}：缺已释放原 PR 绑定（待对账：原派工绑定不完整）")
                route_prs = (row.get("launch") or {}).get("prs")
                if route_prs is not None:
                    require(set(route_prs) <= set(binding_prs(row)),
                            f"预留复验失败 {row['key']}：route prs 不在已释放绑定 PR 内（待对账）")
    # Apply winning conversions atomically in this same write transaction:
    # the incumbent claim is replaced by its expanded form (held state and
    # protections preserved) together with fresh reservations, so queue
    # and reserve can never diverge on lane changes or stopped resumes.
    for key in sorted(converted_keys):
        prior, prior_state = held[key]
        proposed = candidate(snapshot, key)
        merged = enlarge(prior, proposed)
        if pending_entries(prior):
            # A reserve-applied lane conversion must not convert pending
            # paths ahead of the original station's expand: keep the
            # prior effective writes and the named pending set intact.
            merged["writes"] = list(prior["writes"])
            merged["pending_expand_writes"] = sorted(
                pending_entries(prior), key=lambda entry: (entry["path"], entry.get("pr") or ""))
        route = proposed.get("launch") or {}
        dispatch, worktree, prs = repair_binding(proposed) if is_repair_row(proposed) else (
            prior.get("dispatch"), prior.get("worktree"), sorted(set(prior.get("prs", [])) | set(route.get("prs") or [])))
        if dispatch:
            merged["dispatch"] = dispatch
        if worktree:
            merged["worktree"] = worktree
        merged["prs"] = sorted(set(prior.get("prs", [])) | set(merged.get("prs", [])) | set(prs))
        save(conn, merged, prior_state)
        held[key] = (merged, prior_state)
    for row in snapshot["candidates"]:
        if isinstance(row, dict) and named(row.get("key")) and row["key"] in selected:
            if row["key"] in applied_conversions:
                continue
            if row["key"] in repair_selected:
                dispatch, worktree, prs = repair_binding(row)
                bound = {**row, "prs": prs, "dispatch": dispatch}
                if worktree:
                    bound["worktree"] = worktree
                elif dispatch:
                    # keep key present so publish/reserve re-runs are stable
                    bound.setdefault("worktree", None)
                save(conn, bound, "reserved")
            else:
                save(conn, {**row, "prs": [], "dispatch": None}, "reserved")
    # Re-verify the persisted joint set in the same write transaction: no two
    # reserved/held rows may conflict, and caps must still hold for the
    # newly reserved set. Mirror the queue rules exactly: plan() already
    # guarantees the batch is compatible with settled holders and within
    # caps, so re-verify only guards against a batch member conflicting
    # with a settled/batch row persisted in this same transaction — cap
    # reasons that merely restate a pre-existing legacy over-capacity
    # holder are not new violations. `settled` excludes applied-conversion
    # keys (their post-conversion rows are part of the batch), so a
    # new->repair conversion correctly frees its station seat for the
    # fresh candidate reserved beside it in this same transaction.
    final_rows = [row for row, _ in claims(conn).values()]
    by_key = {row["key"]: row for row in final_rows}
    batch_rows = [by_key[key] for key in selected if key in by_key]
    settled = [row for row in final_rows if row["key"] not in selected]
    # "Already seated, adds nothing new" must mirror capacity_holders
    # exactly: a settled row occupying the candidate's lane (repair lane
    # for repairs, station seat for new work) by current execution
    # state. A batch row whose key matches a settled row in the *other*
    # lane (e.g. a new->repair conversion of a stopped incumbent) is a
    # new occupant of its lane and counts once.
    batch_is_new = {}
    for row in batch_rows:
        # A conversion incumbent keeps its key on the batch side while
        # its pre-conversion row sits in final_rows under the same key
        # (placed last by ORDER BY), so a settled-side lookup never
        # sees it. pre_batch_held keeps the incumbent's original
        # lane/state from before this transaction applied conversions.
        prior_claim = pre_batch_held.get(row["key"], (None, None))[0]
        seated_here = False
        if prior_claim is not None and not currently_stopped(prior_claim):
            seated_here = is_repair_row(prior_claim) == is_repair_row(row)
        elif prior_claim is not None and row["key"] in converted_keys:
            # Stopped resume keeps its seat identity: the queue search
            # counted the expanded row against the *replaced* set, so
            # re-verification must not charge it again on top of the
            # settled repairs.
            seated_here = True
        batch_is_new[row["key"]] = not seated_here
    # Contract numbers use the same net-increment baseline as the queue
    # search: converting an incumbent never adds a number it already
    # held, so a legacy base already over the ceiling does not by itself
    # block a conversion (or a compatible non-contract fresh row beside
    # it). Only numbers genuinely new to the pre-batch base count against
    # the ceiling; a truly new number that would cross it still fails.
    base_numbers = contract_numbers([row for row, _ in pre_batch_held.values()])
    pending_numbers = set()
    for row in batch_rows:
        if "contract" in row.get("domains", []) and batch_is_new[row["key"]]:
            pending_numbers |= {row["number"], *row.get("also_numbers", [])}
    pending_numbers.discard(None)
    added_numbers = pending_numbers - base_numbers
    require(not added_numbers or len(base_numbers | pending_numbers) <= CONTRACT_MAX_NUMBERS,
            f"预留复验失败：contract 权威编号在飞 {len(base_numbers | pending_numbers)}/{CONTRACT_MAX_NUMBERS}，容不下 {sorted(added_numbers)}")
    for candidate_row in batch_rows:
        others = [other for other in final_rows if other["key"] != candidate_row["key"]]
        reasons = blockers(candidate_row, others, incumbent=candidate_row)
        conflict_reasons = [r for r in reasons if r.split(" (")[0] in {o["key"] for o in others}]
        require(not conflict_reasons,
                f"预留复验失败 {candidate_row['key']}：" + "；".join(conflict_reasons))
        # Caps for THIS batch over settled holders: a batch member that is a
        # repair already counted settled-side adds nothing; a new-work
        # incumbent reuse whose settled row already holds the seat likewise
        # adds nothing (it is re-saved, not newly occupied).
        held_exec, held_repairs_list = capacity_holders(settled)
        held_at_station = station_seats(held_exec)
        batch_repairs_new = [row for row in batch_rows if is_repair_row(row) and batch_is_new[row["key"]]]
        if is_repair_row(candidate_row) and batch_is_new[candidate_row["key"]]:
            require(len(held_repairs_list) + len(batch_repairs_new) <= REPAIR_CAPACITY,
                    f"预留复验失败 {candidate_row['key']}：返修线名额 {REPAIR_CAPACITY}/{REPAIR_CAPACITY} 已满（全队共用）；须等空位")
        elif not is_repair_row(candidate_row):
            station = station_of(candidate_row)
            if station and batch_is_new[candidate_row["key"]]:
                batch_at = sum(1 for row in batch_rows if not is_repair_row(row) and station_of(row) == station and batch_is_new[row["key"]])
                require(held_at_station.get(station, 0) + batch_at <= STATION_MAX,
                        f"预留复验失败 {candidate_row['key']}：{station} 岗执行工位 {held_at_station.get(station, 0) + batch_at}/{STATION_MAX} 已满，容不下工位 {candidate_row['key']}")
    return remember(conn, request, role, verb, {**decision, "reserved": sorted(selected),
                                                "converted": sorted(converted_keys),
                                                "reserved_new": decision["selected"],
                                                "reserved_repair": decision.get("repair_selected", [])})


def incumbent(conn, key, expected):
    config, role, revision, snapshot = context(conn)
    fresh(snapshot, config)
    require(revision == expected, "快照版本已变化")
    held = claims(conn)
    require(key in held, "没有该占位；先 queue / reserve")
    row, state = held.pop(key)
    require(row["owner"] == role, "只能由原负责人操作")
    return config, role, snapshot, row, state, [entry for entry, _ in held.values()]


def candidate(snapshot, key):
    matches = [row for row in snapshot["candidates"] if isinstance(row, dict) and row.get("key") == key]
    require(len(matches) == 1, "需要当前队列内的唯一声明，不得按旧派单启动")
    errors = declaration(matches[0])
    require(not errors, f"声明不完整：{errors}")
    return matches[0]


def expanded(row, proposed, snapshot, others):
    merged = enlarge(row, proposed)
    missing, blocked = facts(merged, snapshot)
    reasons = missing + blocked + blockers(merged, others, row)
    require(not reasons, "；".join(reasons))
    return merged


def expand(conn, key, expected):
    _, role, snapshot, row, state, others = incumbent(conn, key, expected)
    require(state != "pending", "启动未核实，不得扩写")
    proposed = candidate(snapshot, key)
    pending = pending_entries(row)
    if pending:
        uncovered = [entry["path"] for entry in pending
                     if not any(overlaps(write.casefold(), entry["path"].casefold())
                                for write in proposed["writes"])]
        require(not uncovered,
                f"待扩写声明与候选不一致：候选 writes 未覆盖待扩路径 {uncovered}；"
                "请由 Home 发布覆盖全部待扩路径的候选声明后重试（pending 登记保持不变）")
    merged = expanded(row, proposed, snapshot, others)
    if pending:
        require(not pending_paths(merged),
                "expand 未将待扩路径全部转为生效写位；保持 pending 登记并重试")
    decision = next(item for item in queue(conn)["decisions"] if item["key"] == key)
    require(decision["status"] in ("reuse", "repair-selected"), "；".join(decision["reasons"]))
    # A repair enlargement must also respect the team-wide lane in the same
    # transaction (resumed stopped-writing seats included), so expand()
    # cannot smuggle a fourth repair past the cap.
    if is_repair_row(merged) and not is_repair_row(row):
        _, repairs = capacity_holders(others)
        require(len(repairs) + 1 <= REPAIR_CAPACITY,
                "返修线已满（全队共用 3 条）；须等空位（当前在途 " + str(len(repairs)) + " 条）")
    save(conn, merged, state)
    log(conn, role, "expand", merged)
    return {"key": key, "writes": merged["writes"], "domains": merged["domains"], "pr_slot": merged["pr_slot"],
            "pending_expand_writes": pending_paths(merged),
            "converted": [entry["path"] for entry in pending]}


def begin_launch(conn, key, expected, request):
    config, role, _, _ = context(conn)
    verb = f"launch:{key}"
    cached = result(conn, request, role, verb)
    if cached:
        return None, {**cached, **attempt(conn, cached["ticket"])}
    _, _, snapshot, row, state, others = incumbent(conn, key, expected)
    require(state != "pending", "已有未确认启动；核对原票据，不得再次发送")
    require(not pending_entries(row),
            "待扩写路径尚未经原岗 expand 转为生效写位，不得提前启动或使用这些路径；先由原负责人执行 expand")
    proposed = candidate(snapshot, key)
    merged = expanded(row, proposed, snapshot, others)
    decision = next(item for item in queue(conn)["decisions"] if item["key"] == key)
    require(decision["status"] in ("reuse", "repair-selected"), "；".join(decision["reasons"]))
    # One transaction, one count following current execution state:
    # expanded() already ran blockers() against others with this row as
    # incumbent. Re-assert the repair lane explicitly so a resumed
    # currently-stopped seat (a NEW lane occupant) can never slip past,
    # while an already-executing repair incumbent adds nothing.
    if is_repair_row(merged):
        if is_repair_row(row) and currently_stopped(row) is None:
            _, repairs = capacity_holders(others + [row])
            require(len(repairs) <= REPAIR_CAPACITY,
                    "返修线已满（全队共用 3 条）；当前在途 " + str(len(repairs)) + " 条")
        else:
            _, repairs = capacity_holders(others)
            require(len(repairs) + 1 <= REPAIR_CAPACITY,
                    "返修线已满（全队共用 3 条）；须等空位（当前在途 " + str(len(repairs)) + " 条）")
    route = proposed.get("launch")
    require(isinstance(route, dict) and nonempty(route.get("brief")), "缺派单原文")
    kind = route.get("kind")
    repo_id = config["repos"][row["repo"]]["id"]
    require(state == "reserved" and kind in ("new", "existing") or
            state == "observed" and kind == "existing" and row.get("prs") and
            not row.get("dispatch") and not row.get("session") or
            state in ("reserved", "observed", "confirmed") and kind == "followup" and
            row.get("dispatch") and route.get("dispatch") == row["dispatch"] or
            state in ("reserved", "observed", "confirmed") and kind == "repair" and
            row.get("dispatch") and route.get("dispatch") == row["dispatch"],
            "已有工位不得新建；续派仅发给原 dispatch；未知原工位先对账")
    if kind in ("followup", "repair"):
        route_prs = route.get("prs")
        if route_prs is not None:
            require(set(route_prs) <= set(merged.get("prs") or []),
                    "待对账：续派 route prs 不在原 PR 集合内")
    if kind not in ("followup", "repair"):
        require(named(route.get("agent")), "缺指定 agent")
        if kind == "new":
            require(named(route.get("name")), "缺新工位名称")
        else:
            worktree = route.get("worktree")
            require(nonempty(worktree) and worktree.startswith(repo_id + "::/"), "已有工位必须属于已配置的 PIM 仓")
            require(not row.get("worktree") or row["worktree"] == worktree, "须复用原工位")
    ticket = uuid.uuid4().hex
    # Stamp the resumed transition with this ticket BEFORE persisting, so
    # settle(not-sent) can tie the not-sent receipt to exactly this
    # attempt: only a not-yet-confirmed resume returns its lane seat.
    if currently_stopped(row) is not None and is_repair_row(merged):
        receipts = list(merged.get("receipts", []) or [])
        for pos in range(len(receipts) - 1, -1, -1):
            entry = receipts[pos]
            if isinstance(entry, dict) and entry.get("kind") == "repair-resumed":
                receipts[pos] = {**entry, "ticket": ticket}
                break
        else:
            receipts.append({"kind": "repair-resumed",
                             "evidence": merged.get("return_evidence") or "repair resumed",
                             "at": datetime.now(timezone.utc).isoformat(), "ticket": ticket})
        merged["receipts"] = receipts
    conn.execute("INSERT INTO attempts VALUES(?,?, 'pending',?,NULL)", (ticket, key, state))
    save(conn, merged, "pending")
    info = remember(conn, request, role, verb, {"ticket": ticket, "key": key})
    return (config, route, merged), {**info, "state": "pending"}


def attempt(conn, ticket):
    record = conn.execute("SELECT * FROM attempts WHERE ticket=?", (ticket,)).fetchone()
    require(record, "票据不存在")
    return {"ticket": ticket, "key": record["key"], "state": record["state"],
            "receipt": json.loads(record["receipt"] or "null")}


def settle(conn, ticket, status, receipt):
    info = attempt(conn, ticket)
    if info["state"] != "pending":
        return info
    record = conn.execute("SELECT origin FROM attempts WHERE ticket=?", (ticket,)).fetchone()
    row, state = claims(conn)[info["key"]]
    require(state == "pending", "票据与在飞登记不一致")
    if status == "confirmed":
        row["dispatch"] = receipt["dispatch"]
        row["worktree"] = receipt["workspace"]
        save(conn, row, "confirmed")
    elif status == "not-sent":
        # Return the lane seat only when this attempt's resume never
        # reached the host: the latest repair-resumed receipt must carry
        # this ticket. A confirmed execution re-launch that reports
        # not-sent must not free a previously confirmed seat.
        receipts = list(row.get("receipts", []) or [])
        resumed = None
        for entry in reversed(receipts):
            if isinstance(entry, dict) and entry.get("kind") == "repair-resumed" and receipt_ok(entry):
                resumed = entry
                break
        if resumed is not None and resumed.get("ticket") == ticket:
            # not-sent is terminal for this attempt: stamp it strictly
            # after the resume it cancels (the resume may carry a future
            # evidence timestamp), so it wins as the current transition.
            from datetime import timedelta
            resumed_instant = instant(resumed["at"])
            not_sent_at = max(datetime.now(timezone.utc), resumed_instant + timedelta(seconds=1))
            receipts.append({"kind": "repair-not-sent",
                             "evidence": f"host reported not sent (ticket {ticket})",
                             "at": not_sent_at.isoformat(), "ticket": ticket})
            row["receipts"] = receipts
        save(conn, row, record["origin"])
    conn.execute("UPDATE attempts SET state=?,receipt=? WHERE ticket=?", (status, encode(receipt), ticket))
    log(conn, row["owner"], status, {"ticket": ticket, **receipt})
    return attempt(conn, ticket)
