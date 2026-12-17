"""Pure admission decisions. Rows in the input queue are in priority order."""

import itertools
import os
import re
from collections import Counter
from datetime import datetime, timedelta, timezone
from pathlib import Path


DOMAINS = {"api": "pim-api", "web": "pim-api", "contract": "pim-api",
           "android": "pim-android", "windows": "pim-windows"}
ROLES = {"home", "api-web", "android", "windows", "qa"}
# Rolling capacity: a station is the owning Tech Lead (api-web merges the api
# and web domains of pim-api; one cross-domain worktree counts once). Prefer
# two active new items per station and allow a third when an independent
# candidate passes every protection. Repairs run on one team-wide lane.
STATIONS = ("api-web", "android", "windows")
DOMAIN_STATION = {"api": "api-web", "web": "api-web", "contract": "api-web",
                  "android": "android", "windows": "windows"}
STATION_TARGET = 2
STATION_MAX = 3
REPAIR_CAPACITY = 3
CONTRACT_MAX_NUMBERS = 2
CAPACITY = CONTRACT_MAX_NUMBERS
AWAITING_STATES = {"submitted", "awaiting-merge"}
# Execution-state receipts: the latest one (by instant, then list order)
# decides whether a holder currently occupies an execution/lane seat.
# STOPPED_KINDS are the states that free the seat while protections stay.
TRANSITION_KINDS = ("stopped-writing", "awaiting-merge", "repair-resumed", "repair-not-sent")
STOPPED_KINDS = ("stopped-writing", "awaiting-merge", "repair-not-sent")
HEX = re.compile(r"[0-9a-f]{40}\Z")
NAME = re.compile(r"[A-Za-z0-9][A-Za-z0-9_.:@-]{0,127}\Z")


def discover_modules():
    """Locate contract/modules independently of the caller's working directory.

    Precedence: PIM_CONTRACT_MODULES_DIR, then the checkout that contains this
    script, then the caller's directory ancestors (for a copy kept in a
    private directory). The nearest containing directory wins so the same
    script version always yields the same catalog on a given host.
    """
    override = os.environ.get("PIM_CONTRACT_MODULES_DIR", "")
    candidates = [Path(override).expanduser()] if override else []
    if not candidates:
        for start in (Path(__file__).resolve().parent, Path.cwd()):
            hit = next((parent / "contract" / "modules"
                        for parent in (start, *start.parents)
                        if (parent / "contract" / "modules").is_dir()), None)
            if hit is not None:
                candidates = [hit]
                break
    modules = set()
    for directory in candidates:
        if directory.is_dir():
            modules.update(path.stem for path in directory.glob("*.json"))
    return modules


MODULES = discover_modules()
MODULES_ERROR = ("无法定位 contract/modules（已检查脚本所在仓与当前目录）；请从 pim-api checkout "
                 "运行、把 dispatch 目录放在仓内，或设置 PIM_CONTRACT_MODULES_DIR；契约校验不跳过")


def nonempty_modules():
    require(bool(MODULES), MODULES_ERROR)
    return MODULES


def station_of(row):
    owner = row.get("owner")
    if owner in STATIONS:
        return owner
    domains = row.get("domains") or []
    stations = {DOMAIN_STATION[d] for d in domains if d in DOMAIN_STATION}
    return stations.pop() if len(stations) == 1 else None


def is_repair_row(row):
    return isinstance(row, dict) and (row.get("kind") == "repair" or row.get("lane") == "repair"
                                      or (row.get("launch") or {}).get("kind") == "repair")


def awaiting_state(row):
    if not isinstance(row, dict):
        return None
    state = row.get("awaiting") or row.get("handoff")
    if state in AWAITING_STATES:
        return state
    return None


def _receipt_lists(row):
    lists = []
    if not isinstance(row, dict):
        return lists
    for source in (row,
                   row.get("awaiting") if isinstance(row.get("awaiting"), dict) else {},
                   row.get("handoff") if isinstance(row.get("handoff"), dict) else {}):
        if not isinstance(source, dict):
            continue
        for field in ("receipts", "handoff_receipts"):
            if isinstance(source.get(field), list):
                lists.append(source[field])
    return lists


def current_transition(row):
    """Latest execution-state receipt on a row, or None.

    Receipts accumulate for audit (publish carries them forward, enlarge
    appends transitions), so seat decisions must key off the *current*
    state: identical (kind, evidence, at) receipts dedupe, then the winner
    is the maximum by (instant(at), list index). A later repair-resumed
    supersedes an older stopped-writing receipt; a newer stopped-writing
    or repair-not-sent supersedes the resume. Duplicate republication of
    the same receipt therefore never changes the outcome.
    """
    ordered = []
    for lst in _receipt_lists(row):
        ordered.extend(lst)
    latest_index = {}
    for index, receipt in enumerate(ordered):
        if receipt_ok(receipt) and receipt.get("kind") in TRANSITION_KINDS:
            latest_index[(receipt["kind"], receipt["evidence"], receipt["at"])] = index
    best, best_key = None, None
    for index, receipt in enumerate(ordered):
        if not receipt_ok(receipt) or receipt.get("kind") not in TRANSITION_KINDS:
            continue
        if latest_index[(receipt["kind"], receipt["evidence"], receipt["at"])] != index:
            continue
        if receipt.get("kind") == "repair-resumed" and not nonempty(receipt.get("ticket")):
            # Draft resumes appended by enlarge() are not executions yet;
            # only ticket-stamped resumes (persisted by begin_launch)
            # move the seat. Seat holders are only ever read from
            # persisted claims/snapshots, so an unstamped resume carries
            # no execution state and must not supersede a stopped seat.
            continue
        key = (instant(receipt["at"]), index)
        if best_key is None or key > best_key:
            best, best_key = receipt, key
    return best


def currently_stopped(row):
    """The current seat-freeing receipt, if the row is currently stopped."""
    end = current_transition(row)
    return end if end is not None and end.get("kind") in STOPPED_KINDS else None


def stopped_writing(row):
    """Current stopped state (原稿送审停写 / repair-not-sent) freeing the seat.

    Superseded receipts no longer count: once a repair resumes (pending or
    confirmed) the old stopped-writing receipt is audit history only.
    """
    return currently_stopped(row)


def frees_seat(row):
    """A holder whose current execution state is stopped frees its seat
    (new-work station seat or repair-lane seat alike); protections stay."""
    return currently_stopped(row) is not None


def row_receipts(row):
    found = []
    for lst in _receipt_lists(row):
        found += lst
    return found


def receipt_ok(receipt):
    if not isinstance(receipt, dict) or not nonempty(receipt.get("kind")) or not nonempty(receipt.get("evidence")):
        return False
    try:
        instant(receipt.get("at"))
    except (ValueError, TypeError):
        return False
    return True


def capacity_holders(rows):
    """Split known rows into execution-seat holders and repair-lane holders.

    Contract-sync rows hold protections only. Holders whose *current*
    execution state is stopped (stopped-writing / awaiting-merge /
    repair-not-sent as the latest transition) hold protections only, in
    either lane. A repair that resumed (repair-resumed latest, pending or
    confirmed) counts in the lane; a repair that stopped again or was
    reported not-sent frees its lane seat immediately.
    """
    execution, repairs = [], []
    for row in rows:
        if not isinstance(row, dict) or row.get("kind") == "contract-sync":
            continue
        if currently_stopped(row) is not None:
            continue
        (repairs if is_repair_row(row) else execution).append(row)
    return execution, repairs


def active_repair_holders(rows):
    """Repair holders counting toward the lane by current execution state:
    executing repairs (including resumed pending/confirmed) count;
    currently-stopped repairs (awaiting merge again, or not-sent) do not.
    """
    _, repairs = capacity_holders(rows)
    return repairs


def contract_numbers(rows):
    found = set()
    for row in rows:
        if not isinstance(row, dict) or row.get("kind") == "contract-sync":
            continue
        # Currently-stopped holders (either lane) free their contract
        # number slot; executing holders occupy one.
        if currently_stopped(row) is not None:
            continue
        if "contract" in (row.get("domains") or []):
            found |= numbers(row)
    return found


def station_seats(rows):
    counts = Counter()
    for row in rows:
        if not isinstance(row, dict) or row.get("kind") == "contract-sync" or is_repair_row(row) or currently_stopped(row):
            continue
        station = station_of(row)
        if station:
            # One worktree counts once even when it carries also_numbers.
            counts[station] += 1
    return counts




def require(condition, message):
    if not condition:
        raise ValueError(message)


def named(value):
    return isinstance(value, str) and bool(NAME.fullmatch(value))


def nonempty(value):
    return isinstance(value, str) and bool(value.strip())


def strings(value, non_empty=False):
    return (isinstance(value, list) and (not non_empty or bool(value))
            and all(nonempty(item) for item in value) and len(set(value)) == len(value))


def instant(value):
    require(nonempty(value), "需要带时区的 as_of")
    result = datetime.fromisoformat(value.replace("Z", "+00:00"))
    require(result.utcoffset() is not None, "as_of 缺时区")
    return result


def valid_path(value):
    return (nonempty(value) and all(part and part == part.strip() and not part.endswith(".") for part in value.split("/"))
            and value == value.strip() and not re.search(r'[\\:*?"<>|\[\]~\x00-\x1f]', value))


def overlaps(left, right):
    return left == right or left.startswith(right + "/") or right.startswith(left + "/")


def pending_entries(row):
    """Named pending-expand registrations on a row (old rows have none)."""
    if not isinstance(row, dict) or not isinstance(row.get("pending_expand_writes"), list):
        return []
    return [entry for entry in row["pending_expand_writes"] if isinstance(entry, dict)]


def pending_paths(row):
    return [entry["path"] for entry in pending_entries(row) if valid_path(entry.get("path"))]


def protected_writes(row):
    """Effective writes plus named pending paths: the full protection set
    queue/reserve must honour from registration until expand converts."""
    return list(row.get("writes") or []) + pending_paths(row)


def surfaces(row):
    paths = [path.casefold() for path in protected_writes(row)]
    groups = set(row.get("resources", []))
    route = row.get("launch") or {}
    if row.get("worktree"):
        groups.add("worktree:" + row["worktree"])
    if route.get("kind") == "existing" and nonempty(route.get("worktree")):
        groups.add("worktree:" + route["worktree"])
    if route.get("kind") in ("followup", "repair") and nonempty(route.get("worktree")):
        groups.add("worktree:" + route["worktree"])
    if route.get("kind") == "new" and named(route.get("name")):
        groups.add("new-worktree:" + row["repo"] + ":" + route["name"])
    for path in paths:
        parts = path.split("/")
        if "migrations" in parts or parts[-1].endswith("modelsnapshot.cs"):
            groups.add("db-migrations")
        if overlaps(path, ".github/workflows"):
            groups.add("workflows")
        if ("generated" in parts or overlaps(path, "web/client-web/src/api/generated")
                and row["repo"] == "pim-api" or overlaps(path, "contract/locks")
                or parts[-1].startswith("contract.lock") or parts[-1].startswith("contractmodels")):
            groups.add(row["repo"] + ":contract-generated")
    return groups


def declaration(row, occupied=False):
    if not isinstance(row, dict):
        return ["记录不是对象"]
    bad = []
    sync = row.get("kind") == "contract-sync"
    repair = is_repair_row(row)
    for field in ("key", "order", "module"):
        if not named(row.get(field)):
            bad.append(field)
    if not sync and (not isinstance(row.get("number"), str) or not re.fullmatch(r"[A-Z][0-9]{2}", row["number"])):
        bad.append("number：每行一个原始编号")
    extra = row.get("also_numbers", [])
    lane_bad = row.get("lane") not in (None, "new", "repair")
    if lane_bad:
        bad.append("lane：仅返修行可置 repair；kind=repair 与 lane=repair 须一致")
    elif row.get("lane") == "repair" and not repair:
        bad.append("lane：仅返修行可置 repair；kind=repair 与 lane=repair 须一致")
    if repair and row.get("kind") == "repair" and row.get("lane", "repair") != "repair":
        bad.append("lane：返修行须置 lane=repair")
    if repair and (row.get("lane") == "new" or row.get("number") in extra
                   or not nonempty(row.get("return_evidence"))):
        route = row.get("launch") or {}
        standalone_ok = (not occupied and nonempty(row.get("return_evidence"))
                         and route.get("kind") in ("followup", "repair")
                         and isinstance(route.get("dispatch"), str)
                         and bool(re.fullmatch(r"ctx_[a-zA-Z0-9]+", route["dispatch"]))
                         and nonempty(route.get("brief")))
        if not standalone_ok:
            bad.append("repair：返修须在飞占位，或带原 dispatch/return_evidence 的续派候选（真实退回/回归失败依据）")
    if not strings(extra) or any(not re.fullmatch(r"[A-Z][0-9]{2}", number) for number in extra) or (
            extra and (not occupied or sync or row.get("number") in extra)):
        bad.append("also_numbers：仅已在飞联合交付可附其他不同原始编号")
    if sync and (not occupied or "number" not in row or row["number"] is not None or
                 row.get("domains") != [] or row.get("repo") not in ("pim-android", "pim-windows")
                 or row.get("owner") != row.get("repo", "").removeprefix("pim-")
                 or row.get("changes") or row.get("launch") or row.get("dispatch") or row.get("session")
                 or not strings(row.get("prs")) or len(row["prs"]) != 1):
        bad.append("contract-sync 只记录已核实的原生端同步 PR；不派 worker、不占原编号容量")
    if not MODULES:
        bad.append("module：" + MODULES_ERROR)
    elif not named(row.get("module")) or row["module"] not in MODULES:
        bad.append("module：需要规范主模块")
    if not named(row.get("pr_group", row.get("order"))):
        bad.append("pr_group：每仓一条正式 PR 的所属工单")
    if "launch" in row and not isinstance(row["launch"], dict):
        bad.append("launch")
    if "worktree" in row and not nonempty(row["worktree"]):
        bad.append("worktree")
    resources = row.get("resources", [])
    if not strings(resources) or not all(re.fullmatch(r"[a-z0-9][a-z0-9-]*", resource) for resource in resources):
        bad.append("resources：跨仓共享位须为规范名称")
    if not named(row.get("owner")) or row["owner"] not in ROLES:
        bad.append("owner")
    repo = row.get("repo")
    if not named(repo) or repo not in DOMAINS.values():
        bad.append("repo")
    domains = row.get("domains")
    if not strings(domains, not sync) or any(DOMAINS.get(domain) != repo for domain in domains):
        bad.append("domains")
    reads = row.get("reads")
    if not isinstance(reads, dict) or not all(named(mod) and named(ref) for mod, ref in reads.items()):
        bad.append("reads")
    elif set(reads) - MODULES - {"shared", "fallback"}:
        bad.append("reads：未知契约模块")
    changes = row.get("changes", {})
    if not isinstance(changes, dict) or not all(
        mod in MODULES | {"shared", "fallback"} and isinstance(auth, dict)
        and all(nonempty(auth.get(field)) for field in ("by", "id", "scope", "evidence"))
        for mod, auth in changes.items()
    ):
        bad.append("changes：需要逐模块事前授权人、编号及证据")
    writes = row.get("writes")
    if not strings(writes, True) or not all(valid_path(path) for path in writes):
        bad.append("writes：需要仓内规范化文件或目录，不接受 glob")
    if type(row.get("pr_slot")) is not bool:
        bad.append("pr_slot")
    if not nonempty(row.get("evidence")):
        bad.append("evidence")
    if not occupied and "pending_expand_writes" in row:
        bad.append("pending_expand_writes：仅在飞 occupied 行可登记待扩路径，候选须以 writes 声明扩写目标")
    if occupied:
        if not strings(row.get("prs")) or not all(
            re.fullmatch(re.escape(str(repo)) + r"#[1-9]\d*", ref) for ref in row["prs"]
        ):
            bad.append("prs")
        elif row["prs"] and row.get("pr_slot") is not True:
            bad.append("open PR 必须占 pr_slot")
        dispatch = row.get("dispatch")
        if dispatch is not None and not (isinstance(dispatch, str) and re.fullmatch(r"ctx_[a-zA-Z0-9]+", dispatch)):
            bad.append("dispatch")
        pending_raw = row.get("pending_expand_writes")
        if pending_raw is not None:
            if sync and pending_raw:
                bad.append("pending_expand_writes：contract-sync 行不得登记待扩写")
            if not isinstance(pending_raw, list):
                bad.append("pending_expand_writes：须为具名登记列表")
            else:
                seen_paths = []
                for entry in pending_raw:
                    if not isinstance(entry, dict) or set(entry) != {"path", "pr", "head", "key", "dispatch", "source", "stopped"}:
                        bad.append("pending_expand_writes：每项须恰含 path/pr/head/key/dispatch/source/stopped")
                        continue
                    path = entry["path"]
                    if not valid_path(path):
                        bad.append(f"pending_expand_writes：路径不规范 {path!r}")
                    if not isinstance(entry["head"], str) or not HEX.fullmatch(entry["head"]):
                        bad.append("pending_expand_writes：head 须为完整 40 位 SHA")
                    if entry["key"] != row.get("key"):
                        bad.append("pending_expand_writes：key 须与原工位一致")
                    dispatch_ok = (isinstance(entry["dispatch"], str)
                                   and re.fullmatch(r"ctx_[a-zA-Z0-9]+", entry["dispatch"]))
                    if entry["dispatch"] != dispatch or not dispatch_ok:
                        bad.append("pending_expand_writes：dispatch 须与原 dispatch 一致")
                    prs = row.get("prs") if isinstance(row.get("prs"), list) else []
                    if entry["pr"] not in prs:
                        bad.append("pending_expand_writes：pr 须在当前行 prs 内")
                    if not nonempty(entry["source"]):
                        bad.append("pending_expand_writes：source 须注明声明来源")
                    if entry["stopped"] is not True:
                        bad.append("pending_expand_writes：stopped 须为 true（待扩路径停写至 expand 成功）")
                    if valid_path(path):
                        if any(overlaps(path.casefold(), seen) for seen in seen_paths):
                            bad.append(f"pending_expand_writes：路径重复或父子重叠 {path}")
                        seen_paths.append(path.casefold())
                        if any(isinstance(write, str) and overlaps(path.casefold(), write.casefold())
                               for write in (row.get("writes") or [])):
                            bad.append(f"pending_expand_writes：路径已是生效写位或与其父子重叠 {path}")
        if "session" in row and not nonempty(row["session"]):
            bad.append("session")
        if not row.get("prs") and not dispatch and not row.get("session"):
            bad.append("在飞项缺 PR、dispatch 或直接启动会话回执")
        if repair and occupied:
            if not row.get("prs") and not dispatch:
                bad.append("repair：在飞返修须有原 PR 或原 dispatch 锚点")
            if row.get("kind") == "repair" and row.get("lane", "repair") != "repair":
                bad.append("lane：返修行须置 lane=repair")
        for receipt in row_receipts(row):
            if not receipt_ok(receipt):
                bad.append("receipts：每项须有 kind、evidence 与带时区 at")
        for receipt in row_receipts(row):
            if isinstance(receipt, dict) and receipt.get("kind") in ("stopped-writing", "awaiting-merge"):
                if not row.get("prs"):
                    bad.append("stopped-writing：须有真实送审 PR 才能交出名额")
                if receipt.get("kind") == "stopped-writing" and nonempty(receipt.get("prhead")) and receipt["prhead"] != row.get("pr_head"):
                    bad.append("stopped-writing：回执 prhead 与登记 pr_head 不一致")
    elif any(field in row for field in ("prs", "dispatch", "session", "worktree")):
        bad.append("候选不能声明宿主回执、已用工位或已占 PR")
    return bad


def lane_of(row):
    if isinstance(row, dict) and is_repair_row(row):
        return "repair"
    return "new"


def restrictions(row):
    reasons = []
    changes = row.get("changes", {})
    lead = {"pim-api": "api-web", "pim-windows": "windows", "pim-android": "android"}
    if row["owner"] != lead[row["repo"]]:
        reasons.append("业务单只能由本仓原 Tech Lead 派发")
    if changes and (row["repo"] != "pim-api" or row["owner"] != "api-web" or "contract" not in row["domains"]):
        reasons.append("权威契约需要 API/Web 单写并占契约域")
    if row["repo"] == "pim-api":
        if any(overlaps(path, "src") or overlaps(path, "tests/Pim.UnitTests") for path in row["writes"]) and "api" not in row["domains"]:
            reasons.append("后端实现/专测须占 API 域")
        if any(overlaps(path, "web/client-web") and not path.startswith("web/client-web/src/api/generated/")
               for path in row["writes"]) and "web" not in row["domains"]:
            reasons.append("Web 产品写位须占 Web 域")
        for module in changes:
            prefix = "contract/" if module in ("shared", "fallback") else "contract/modules/"
            if prefix + module + ".json" not in row["writes"]:
                reasons.append(f"{module} 契约变更缺对应的权威文件写位")
        for path in protected_writes(row):
            if overlaps(path.casefold(), "contract"):
                match = re.fullmatch(r"contract/(?:modules/([a-z0-9-]+)|(shared|fallback))\.json", path)
                if not match or (match[1] or match[2]) not in changes:
                    reasons.append(f"{path}：权威契约必须逐文件声明授权范围")
            if (path.rsplit("/", 1)[-1] == "Program.cs" or "db-migrations" in surfaces(row)) and row["owner"] != "api-web":
                reasons.append(f"{path}：共享写位只归 API/Web")
    return reasons


def validate_snapshot(snapshot):
    require(bool(MODULES), MODULES_ERROR)
    require(isinstance(snapshot, dict) and snapshot.get("scope") == "pim", "仅接受 scope=pim")
    instant(snapshot.get("as_of"))
    require(nonempty(snapshot.get("evidence")), "快照缺核对证据")
    for field in ("queue_complete", "inventory_complete"):
        require(type(snapshot.get(field)) is bool, f"缺 {field}")
    for field in ("candidates", "occupied"):
        require(isinstance(snapshot.get(field), list), f"缺 {field} 数组")
    registry = snapshot.get("contracts")
    require(isinstance(registry, dict), "缺 contracts 登记表")
    for module, versions in registry.items():
        require(module in MODULES | {"shared", "fallback"} and isinstance(versions, dict), "无效的契约登记")
        for ref, record in versions.items():
            require(named(ref) and isinstance(record, dict) and nonempty(record.get("evidence"))
                    and (record.get("state") == "pending" or record.get("state") in ("merged", "legacy-occupied")
                         and HEX.fullmatch(ref)), f"无效的契约事实 {module}@{ref}")
    approvals = snapshot.get("authorizations", {})
    require(isinstance(approvals, dict) and all(isinstance(entries, dict) for entries in approvals.values()),
            "authorizations 需要逐模块登记")
    for field in ("out_of_scope_prs", "excluded_sessions", "excluded_dispatches"):
        require(isinstance(snapshot.get(field, {}), dict), f"{field} 需要逐项登记")


def change_errors(row, snapshot):
    missing, blocked = [], []
    for module, intent in row.get("changes", {}).items():
        auth = snapshot.get("authorizations", {}).get(module, {}).get(intent["id"])
        if not isinstance(auth, dict) or not nonempty(auth.get("evidence")):
            missing.append(f"缺 {module} 的独立事前授权回执 {intent['id']}")
        elif (auth.get("number"), auth.get("order"), auth.get("by"), auth.get("scope")) != (
                row["number"], row["order"], intent["by"], intent["scope"]):
            blocked.append(f"{module} 事前授权不属于此工单：{auth['evidence']}")
    return missing, blocked


def facts(row, snapshot):
    missing, blocked = [], restrictions(row)
    change_missing, change_blocked = change_errors(row, snapshot)
    missing += change_missing
    blocked += change_blocked
    if "_catalog" in snapshot:
        original = snapshot["_catalog"]["records"].get(row["number"])
        if not original:
            blocked.append("原编号不在已核对的工单总表")
        elif row["number"] in snapshot.get("not_queued", {}):
            blocked.append("本轮已有不入队裁定：" + snapshot["not_queued"][row["number"]])
        elif original["assignment"] == "不排期" or original["assignment"].startswith("随 "):
            blocked.append(f"{original['evidence']} 当前裁定：{original['assignment']}，不单独启动")
        elif not original["orders"]:
            missing.append(f"{original['evidence']} 缺原工单号")
        elif (row["owner"] not in original["owners"] or row["order"] not in original["orders"]
              or row["module"] != original["module"]):
            blocked.append(f"{original['evidence']} 原岗、原工单或主模块与总表不符")
    for module, ref in row["reads"].items():
        proof = snapshot["contracts"].get(module, {}).get(ref)
        if proof is None:
            missing.append(f"缺 {module}@{ref} 合入状态证据")
        elif proof["state"] == "legacy-occupied":
            blocked.append(f"{module}@{ref} 仅用于登记旧聚合 PR 占位，不能据此另启新单：{proof['evidence']}")
        elif proof["state"] != "merged":
            blocked.append(f"{module}@{ref} 尚未合入：{proof['evidence']}")
    return missing, blocked


def identity(row):
    return (*[row[field] for field in ("number", "order", "owner", "repo", "module")],
            row.get("pr_group", row["order"]))


def numbers(row):
    return {row["number"], *row.get("also_numbers", [])} - {None}


def enlarge(old, new):
    require(identity(old) == identity(new), "原编号、工单、负责人、仓或主模块不同，不得接管")
    require(not old.get("worktree") or new.get("worktree", old["worktree"]) == old["worktree"],
            "活动工位的 worktree 不得改变")
    require(not any(module in old["reads"] and old["reads"][module] != ref
                    for module, ref in new["reads"].items()), "活动工位不能替换已固定的读取版本")
    merged = {**old, **new, "key": old["key"], "reads": {**old["reads"], **new["reads"]},
            "also_numbers": sorted(set(old.get("also_numbers", []) + new.get("also_numbers", []))),
            "changes": {**old.get("changes", {}), **new.get("changes", {})},
            "resources": sorted(set(old.get("resources", []) + new.get("resources", []))),
            "writes": sorted(set(old["writes"] + new["writes"])),
            "domains": sorted(set(old["domains"] + new["domains"])),
            "pr_slot": old["pr_slot"] or new["pr_slot"]}
    if old.get("receipts") or new.get("receipts"):
        merged["receipts"] = list(old.get("receipts", [])) + [r for r in new.get("receipts", []) if r not in old.get("receipts", [])]
    # Lane/receipts are cumulative for audit, but seat accounting keys off
    # the latest transition receipt (current_transition), so a repair
    # continuation keeps protections while its execution state moves.
    if is_repair_row(old) or is_repair_row(new):
        merged["kind"] = "repair"
        merged["lane"] = "repair"
        merged["return_evidence"] = new.get("return_evidence") or old.get("return_evidence")
        # Explicit state transition: resuming work on a currently-stopped
        # seat consumes an execution/lane slot from now on. Keep the
        # original receipt verbatim for audit and append repair-resumed
        # so the transition carries its own identity. The resumed stamp
        # must be strictly after the stopped receipt it supersedes, so it
        # wins on instant alone regardless of which receipt list holds
        # the older stopped receipt.
        prior_stopped = currently_stopped(old)
        if prior_stopped is not None:
            receipts = list(merged.get("receipts", []) or [])
            resumed_at = (new.get("evidence_at") or old.get("evidence_at")
                          or datetime.now(timezone.utc).isoformat())
            stopped_instant = instant(prior_stopped["at"])
            resumed_instant = instant(resumed_at)
            if resumed_instant <= stopped_instant:
                resumed_at = (stopped_instant + timedelta(seconds=1)).isoformat()
            def _supersedes(r):
                # Only a resume stamped by an actual launch attempt
                # (carrying a ticket) supersedes for seat purposes; an
                # unstamped draft resume from enlarge() is not yet an
                # execution and must not block a fresh stamped append.
                if not (isinstance(r, dict) and r.get("kind") == "repair-resumed"
                        and nonempty(r.get("evidence")) and receipt_ok(r)
                        and nonempty(r.get("ticket"))):
                    return False
                return instant(r["at"]) > stopped_instant
            if not any(_supersedes(r) for r in receipts):
                receipts.append({"kind": "repair-resumed", "evidence": (new.get("return_evidence") or old.get("return_evidence") or "repair resumed"),
                                 "at": resumed_at})
            merged["receipts"] = receipts
    if "awaiting" in old and "awaiting" not in new:
        merged["awaiting"] = old["awaiting"]
    if "prs" in old and "prs" not in new:
        merged["prs"] = old["prs"]
    if "dispatch" in old and "dispatch" not in new:
        merged["dispatch"] = old["dispatch"]
    if "worktree" in old and "worktree" not in new:
        merged["worktree"] = old["worktree"]
    if "pr_head" in old and "pr_head" not in new:
        merged["pr_head"] = old["pr_head"]
    # Pending registrations accumulate by (path, pr); the newest
    # declaration wins for head/dispatch/source. An entry whose path is
    # now covered by effective writes is converted and drops out.
    pending_by_path = {}
    for source in (old, new):
        for entry in pending_entries(source):
            path = entry.get("path")
            if valid_path(path) and nonempty(entry.get("pr")):
                pending_by_path[(path.casefold(), entry["pr"])] = entry
    kept = [entry for entry in pending_by_path.values()
            if not any(overlaps(entry["path"].casefold(), write.casefold()) for write in merged["writes"])]
    if kept:
        merged["pending_expand_writes"] = sorted(kept, key=lambda entry: (entry["path"], entry["pr"]))
    else:
        merged.pop("pending_expand_writes", None)
    return merged


def write_conflicts(left, right):
    paths = []
    if left["repo"] == right["repo"]:
        for first, second in itertools.product(protected_writes(left), protected_writes(right)):
            if overlaps(first.casefold(), second.casefold()):
                paths.append(f"{left['repo']}:{first} ↔ {second}")
    return paths + sorted(surfaces(left) & surfaces(right))


def conflict(row, other):
    reasons = write_conflicts(row, other)
    for module in row["reads"].keys() & other["reads"].keys():
        if row["reads"][module] != other["reads"][module]:
            reasons.append(f"共享读取 {module} 未固定同版")
    if row["repo"] == other["repo"]:
        if numbers(row) & numbers(other):
            reasons.append("同编号同仓工位")
        same_group = row.get("pr_group", row["order"]) == other.get("pr_group", other["order"])
        if (row["order"] == other["order"] or same_group) and row["pr_slot"] and other["pr_slot"]:
            reasons.append(f"{row.get('pr_group', row['order'])} 同仓正式 PR 位")
    if row["module"] == other["module"] and row["order"] != other["order"]:
        reasons.append(f"同主模块 {row['module']} 异单")
    for writer, reader in ((row, other), (other, row)):
        used = set(reader["reads"]) | set(reader.get("changes", {})) | {reader["module"]}
        for module in sorted(set(writer.get("changes", {})) & used):
            reasons.append(f"契约写入 {module}")
    return list(dict.fromkeys(reasons))


def _cap_blockers(row, occupied, incumbent=None):
    reasons = []
    lane = lane_of(row)
    others = list(occupied)
    if incumbent is not None:
        others = [other for other in occupied if other is not incumbent]
    # The authoritative-contract cap applies to BOTH lanes (repairs are
    # independent of new-work seats, never of the contract-number ceiling).
    # Incumbent reuse already holding its number adds nothing new.
    if "contract" in row.get("domains", []):
        present_numbers = contract_numbers(others + ([incumbent] if incumbent is not None else []))
        added = numbers(row) - present_numbers
        if added and len(present_numbers) + len(added) > CONTRACT_MAX_NUMBERS:
            where = ", ".join(sorted(present_numbers))
            reasons.append(f"contract 权威编号在飞 {len(present_numbers)}/{CONTRACT_MAX_NUMBERS}，容不下 {sorted(added)}（{where}）")
    if lane == "repair":
        # Lane counting follows current execution state: an incumbent that
        # is already an executing repair adds no new seat (in-flight work
        # is retained, never double-counted); a currently-stopped
        # incumbent resuming as repair — or any fresh repair — is a NEW
        # lane occupant and waits when the lane is full.
        counted = (incumbent is not None and is_repair_row(incumbent)
                   and incumbent.get("kind") != "contract-sync"
                   and currently_stopped(incumbent) is None)
        if not counted:
            present_repairs = active_repair_holders(others)
            if len(present_repairs) + 1 > REPAIR_CAPACITY:
                where = ", ".join(f"{other['key']} ({other['evidence']})" for other in present_repairs)
                reasons.append(f"返修线名额 {REPAIR_CAPACITY}/{REPAIR_CAPACITY} 已满（全队共用）；{row['key']} 须等空位：{where}")
        return reasons
    holders, _repairs = capacity_holders(others + ([incumbent] if incumbent is not None else []))
    station = station_of(row)
    if station is not None and incumbent is None:
        holders_at = [other for other in holders if station_of(other) == station]
        # Station seats count worktrees (rows), not original numbers: a
        # joint holder carrying also_numbers is one seat here.
        present = len(holders_at)
        if present + 1 > STATION_MAX:
            where = ", ".join(f"{other['key']} ({other['evidence']})" for other in holders_at)
            reasons.append(f"{station} 岗执行工位 {present}/{STATION_MAX} 已满，容不下工位 {row['key']}：{where}")
    return reasons


def blockers(row, occupied, incumbent=None):
    reasons = []
    for other in occupied:
        if incumbent is not None and other is incumbent:
            continue
        hits = conflict(row, other)
        if hits:
            reasons.append(f"{other['key']} ({other['owner']}; {other['evidence']})：" + "、".join(hits))
    reasons += _cap_blockers(row, occupied, incumbent)
    return list(dict.fromkeys(reasons))


def _counts_of(rows_list):
    holders, repairs = capacity_holders(rows_list)
    by_station = {s: sum(1 for other in holders if station_of(other) == s) for s in STATIONS}
    return by_station, len(repairs), contract_numbers(rows_list)


def _effective_set(occupied, rows, chosen, conversions):
    """Effective holder set for a chosen set: base holders with every
    winning conversion incumbent replaced by its expanded row."""
    replaced = set()
    effective = list(occupied)
    for idx in chosen:
        incumbent = conversions.get(idx)
        if incumbent is not None:
            replaced.add(id(incumbent))
            for pos, other in enumerate(effective):
                if other is incumbent:
                    effective[pos] = rows[idx]
                    break
    return effective


def _executing_view(row):
    """Seat-counting view of a winning bid: a chosen conversion executes
    from launch even before begin_launch stamps its ticket, so drop the
    transition receipts that would otherwise keep it looking stopped.
    Protections (writes/resources/reads) are untouched."""
    view = {**row}
    view.pop("receipts", None)
    for field in ("awaiting", "handoff"):
        if isinstance(view.get(field), dict):
            nested = {**view[field]}
            nested.pop("receipts", None)
            nested.pop("handoff_receipts", None)
            view[field] = nested
    return view


def _counted_set(occupied, rows, chosen, conversions):
    """Occupied rows with winning bids substituted by their executing
    views and fresh winners appended, for cap/target counting.

    Conversion incumbents are removed and replaced exactly once; fresh
    winners are new occupants. Counting a conversion as executing (not
    merely replacing its stopped form) is what makes a resumed seat
    consume the lane/station cap in the same search that spends it.
    """
    conversion_ids = {id(conversions[idx]) for idx in chosen if idx in conversions}
    counted = [other for other in occupied if id(other) not in conversion_ids]
    for idx in chosen:
        counted.append(_executing_view(rows[idx]) if idx in conversions else rows[idx])
    return counted


def _maximum_joint(rows, occupied, conversions=None):
    """Exact joint search over new-work + repair candidates on one protection set.

    Objective (lexicographic, in this order):
      1. maximise total simultaneously-startable worktrees (new + repair);
      2. then maximise how many stations reach the target of 2 new worktrees
         (sum of min(new_at_station, target) over stations — a total, not a
         fixed station ordering, so no station is privileged);
      3. then the original queue order (smaller rank-sum wins), which is
         stable and deterministic for equal-size combinations.
    Caps enforced inside the search: per-station new-worktree seats,
    team-wide repair lane, and the authoritative-contract number ceiling
    for both lanes, all counted on the *effective* set. Conversions
    (pool index -> incumbent row) participate as bids: choosing a bid
    replaces its incumbent with the expanded row in the effective set, so
    a new->repair conversion frees the station seat in the same search
    that may spend it, and a stopped incumbent resuming competes on equal
    footing with fresh candidates instead of being pre-applied. Legacy
    over-capacity base holders are retained: a candidate is infeasible
    only when it *increases* a count beyond its cap. Compatibility is the
    shared conflict() relation against occupied and within the chosen set.
    Returns the chosen row indexes in queue order.
    """
    conversions = conversions or {}
    base_new, base_repairs, contract_base = _counts_of(occupied)
    n = len(rows)
    compatible = [[True] * n for _ in range(n)]
    for left, right in itertools.combinations(range(n), 2):
        ok = not conflict(rows[left], rows[right])
        compatible[left][right] = compatible[right][left] = ok
    # Suffix counts for the capacity bound in visit(): remaining candidates
    # per lane/station so branches that cannot reach the best total prune.
    station_index = {name: pos for pos, name in enumerate(STATIONS)}
    suffix_new = [[0] * len(STATIONS) for _ in range(n + 1)]
    suffix_repair = [0] * (n + 1)
    suffix_other = [0] * (n + 1)
    if not conversions:
        for idx in range(n - 1, -1, -1):
            suffix_new[idx] = suffix_new[idx + 1][:]
            suffix_repair[idx] = suffix_repair[idx + 1]
            suffix_other[idx] = suffix_other[idx + 1]
            if is_repair_row(rows[idx]):
                suffix_repair[idx] += 1
            elif station_of(rows[idx]) in station_index:
                suffix_new[idx][station_index[station_of(rows[idx])]] += 1
            else:
                suffix_other[idx] += 1
    best = []
    best_key = None

    def key_of(chosen):
        new_at, _repairs_now, _numbers_now = _counts_of(_counted_set(occupied, rows, chosen, conversions))
        target_met = sum(min(new_at[s], STATION_TARGET) for s in STATIONS)
        return (len(chosen), target_met, -sum(chosen))

    def feasible_with(chosen, idx):
        # Protections against the effective set after adding idx: every
        # occupied row that remains in force must be compatible with the
        # pool row. A conversion incumbent replaced by a chosen bid (or
        # by idx itself) is skipped here because pairwise compatibility
        # against the expanded row already covers it; an incumbent whose
        # bid is NOT chosen keeps its original writes/resources/reads/PR
        # protections, so a fresh candidate conflicting that original row
        # can never enter a combo reserve would accept (review 6324383387).
        replaced_ids = {id(conversions[prev]) for prev in chosen + [idx] if prev in conversions}
        for other in occupied:
            if id(other) in replaced_ids:
                continue
            if conflict(rows[idx], other):
                return False
        # Caps against the effective set after adding idx: a pool row is
        # infeasible when it *increases* its station/lane count beyond
        # cap relative to the effective set before it (chosen included).
        # Legacy over-capacity base holders are retained: adding on top
        # of an already-over-capacity count increases it further, so it
        # fails; a conversion that merely replaces its incumbent keeps
        # the count flat and stays feasible. Contract numbers use the
        # base set plus already-chosen rows (see below).
        before_new, before_repairs, before_numbers = _counts_of(_counted_set(occupied, rows, chosen, conversions))
        after_new, after_repairs, after_numbers = _counts_of(_counted_set(occupied, rows, chosen + [idx], conversions))
        for station in STATIONS:
            if after_new[station] > STATION_MAX and after_new[station] > max(base_new[station], before_new[station]):
                return False
        if after_repairs > REPAIR_CAPACITY and after_repairs > max(base_repairs, before_repairs):
            return False
        if "contract" in rows[idx].get("domains", []):
            base_numbers = contract_base
            chosen_numbers = {number for prev in chosen if "contract" in rows[prev].get("domains", []) for number in numbers(rows[prev])}
            held = base_numbers | chosen_numbers
            if numbers(rows[idx]) - held and len(held | numbers(rows[idx])) > CONTRACT_MAX_NUMBERS:
                return False
        return True

    def visit(start, chosen):
        nonlocal best, best_key
        key = key_of(chosen)
        if best_key is None or key > best_key:
            best_key = key
            best = chosen.copy()
        # Branch and bound: even taking everything left cannot beat best on
        # total (primary objective), so stop. Ties on total may still win on
        # target_met/rank, so only prune when strictly below on total.
        if best_key is not None and len(chosen) + (n - start) < best_key[0]:
            return
        if best_key is not None and not conversions:
            chosen_new = {name: 0 for name in STATIONS}
            chosen_repairs = 0
            for prev in chosen:
                if is_repair_row(rows[prev]):
                    chosen_repairs += 1
                elif station_of(rows[prev]) in chosen_new:
                    chosen_new[station_of(rows[prev])] += 1
            bound = min(suffix_repair[start], max(0, REPAIR_CAPACITY - base_repairs - chosen_repairs))
            bound += suffix_other[start]
            bound += sum(min(suffix_new[start][station_index[name]],
                             max(0, STATION_MAX - base_new[name] - chosen_new[name])) for name in STATIONS)
            if len(chosen) + bound < best_key[0]:
                return
        for idx in range(start, n):
            if any(not compatible[idx][prev] for prev in chosen):
                continue
            if not feasible_with(chosen, idx):
                continue
            visit(idx + 1, chosen + [idx])
    visit(0, [])
    return best


def _maximum_new(rows, occupied):
    """Backward-compatible entry: joint search restricted to new-work rows."""
    chosen = _maximum_joint(rows, occupied)
    return [rows[idx] for idx in chosen]


def maximum(rows, occupied):
    """Backward-compatible entry: rolling maximum over the new-work lane."""
    return _maximum_new(rows, occupied)


def _repair_blockers(candidates_rows, occupied):
    """Legacy greedy shape kept for callers/tests that ask per-row blockers
    against occupied only. plan() no longer uses this for selection: joint
    search in _maximum_joint decides new+repair together. This helper now
    also honours the contract-number ceiling via blockers()."""
    result = []
    chosen_rows = []
    _, repairs = capacity_holders(occupied)
    for row in candidates_rows:
        if len(repairs) + len(chosen_rows) >= REPAIR_CAPACITY:
            result.append((row, [f"返修线名额 {REPAIR_CAPACITY}/{REPAIR_CAPACITY} 已满（全队共用）；{row['key']} 须等空位"]))
            continue
        hits = blockers(row, list(occupied) + chosen_rows)
        hits = [hit for hit in hits if not hit.startswith(f"{row.get('key')} ")]
        if hits:
            result.append((row, hits))
        else:
            result.append((row, []))
            chosen_rows.append(row)
    return result


def result_rows(pairs):
    return [row for row, reasons in pairs if not reasons]


def launch_errors(row, repos):
    # Optional original-PR route claim (launch.prs): format is part of the
    # route contract; equality with the released binding is checked in
    # plan()/reserve where the binding is available.
    route_prs = row.get("launch", {}).get("prs")
    prs_bad = route_prs is not None and (not strings(route_prs) or not all(
        re.fullmatch(re.escape(row["repo"]) + r"#[1-9]\d*", ref) for ref in route_prs))
    route = row.get("launch", {})
    kind = route.get("kind")
    if kind == "followup":
        if (not prs_bad and nonempty(route.get("brief")) and nonempty(route.get("dispatch"))
                and re.fullmatch(r"ctx_[a-zA-Z0-9]+", str(route.get("dispatch")))
                and nonempty(route.get("worktree"))):
            return []
        return ["缺原 dispatch、原工位 worktree 与 brief（待对账：原派工绑定不完整）"]
    if kind == "repair":
        if (not prs_bad and nonempty(route.get("brief")) and nonempty(route.get("dispatch"))
                and re.fullmatch(r"ctx_[a-zA-Z0-9]+", str(route.get("dispatch")))
                and nonempty(route.get("worktree"))):
            return []
        return ["缺返修续派的原 dispatch、原工位 worktree 与 brief（待对账：原派工绑定不完整）"]
    if not nonempty(route.get("brief")) or not named(route.get("agent")):
        return ["缺新启动的原工单 brief 或 agent"]
    if kind == "new" and named(route.get("name")):
        return []
    if kind == "existing" and nonempty(route.get("worktree")) and route["worktree"].startswith(repos[row["repo"]]["id"] + "::/"):
        return []
    return ["缺本仓可执行的新建/既有工位路由"]


def _binding_view(binding):
    """Normalise a released binding (store releases table row) for matching."""
    if not isinstance(binding, dict):
        return None
    return {
        "key": binding.get("key"),
        "dispatch": binding.get("dispatch"),
        "worktree": binding.get("worktree"),
        "prs": sorted(set(binding.get("prs") or [])),
        "identity": (binding.get("number"), binding.get("order"), binding.get("owner"),
                     binding.get("repo"), binding.get("module"), binding.get("pr_group", binding.get("order"))),
    }


def binding_matches_identity(binding, row):
    """True only when a released binding names this row's exact identity.

    A key can be reused by a different owner/repo/module (for example an
    api-web/pim-api R04 released binding followed later by an
    android/pim-android R04). The historical binding constrains only the
    identity it was released under; it must not block, or lend its PRs to,
    a different identity that happens to share the key.
    """
    view = _binding_view(binding)
    if view is None or not isinstance(row, dict):
        return False
    try:
        return view["identity"] == identity(row)
    except (KeyError, TypeError):
        return False


def released_binding_errors(row, released=None):
    """Verify a standalone followup/repair candidate against the released
    original-PR binding ledger. The candidate's route must name the same
    key/dispatch/worktree as the binding; when it lists prs they must be
    contained in the binding PR set. A missing binding (or one without
    PRs) is a 待对账 reason, never a silent pass.
    """
    route = row.get("launch") or {}
    if route.get("kind") not in ("followup", "repair"):
        return []
    if not released:
        # No binding ledger at all: a route that names an original PR is
        # unverifiable (待对账); a route without a PR claim binds purely by
        # dispatch/worktree and is checked at reserve/launch against the
        # claim it reuses. Released-key recovery (binding present but
        # empty PRs) is still rejected below.
        if route.get("prs"):
            return ["待对账：缺已释放原 PR 绑定，无法核对原派工 route（dispatch/worktree/prs）"]
        return []
    binding = None
    if isinstance(released, dict):
        for candidate_binding in released.values():
            if binding_matches_identity(candidate_binding, row):
                binding = candidate_binding
                break
    if binding is None:
        # No released binding exists for this exact identity. A ledger row
        # under the same key but a different owner/repo/module identity is
        # a different original-PR identity, so it neither satisfies nor
        # blocks this route: a route naming PRs is unverifiable against a
        # binding for this identity (待对账), and a route without a PR claim
        # binds by dispatch/worktree against the live claim at reserve.
        if route.get("prs"):
            return ["待对账：缺已释放原 PR 绑定，无法核对原派工 route（dispatch/worktree/prs）"]
        return []
    view = _binding_view(binding)
    if view is None or view["key"] != row.get("key"):
        return [f"待对账：已释放原 PR 绑定与候选 key {row.get('key')} 不对应，缺原 dispatch/原工位/原 PR 对账"]
    errors = []
    if route.get("dispatch") != view["dispatch"]:
        errors.append(f"待对账：route dispatch {route.get('dispatch')} 与已释放绑定 dispatch {view['dispatch']} 不一致")
    if route.get("worktree") != view["worktree"]:
        errors.append(f"待对账：route worktree 与已释放绑定 worktree {view['worktree']} 不一致")
    route_prs = route.get("prs")
    if route_prs is not None and not set(route_prs) <= set(view["prs"]):
        errors.append(f"待对账：route prs {sorted(route_prs)} 不在已释放绑定 PR {view['prs']} 内")
    if not view["prs"]:
        errors.append("待对账：缺已释放原 PR 绑定（绑定 prs 为空，无法恢复原 PR 身份）")
    return errors


def plan(snapshot, occupied=None, repos=None, released=None):
    validate_snapshot(snapshot)
    inventory = snapshot["occupied"] if occupied is None else occupied
    if released is None and isinstance(snapshot.get("released_bindings"), dict):
        released = snapshot["released_bindings"]
    bad_inventory, known = [], []
    for row in inventory:
        errors = declaration(row, occupied=True) if occupied is None or row.get("kind") == "contract-sync" else declaration(
            {field: value for field, value in row.items() if field not in ("prs", "dispatch", "session", "worktree", "also_numbers", "pending_expand_writes")})
        if errors:
            bad_inventory.append({"key": row.get("key") if isinstance(row, dict) else None, "missing": errors})
        else:
            known.append(row)
    rows = snapshot["candidates"]
    keys = Counter(row["key"] for row in rows if isinstance(row, dict) and named(row.get("key")))
    # `working` holds settled holders plus immediately-applied same-lane
    # expansions. State-changing conversions (currently-stopped resume in
    # either lane, or a lane change such as executing new -> repair) are
    # NOT pre-applied: they enter the joint search as bids against their
    # incumbent so queue selection and reserve apply/remove them under one
    # constraint set (review 6319470534 #3).
    working = known.copy()
    conversion_bids = []  # (decision, expanded_row, incumbent_row)
    decisions = []
    for rank, row in enumerate(rows, 1):
        errors = declaration(row)
        key = row.get("key") if isinstance(row, dict) else None
        decision = {"key": key, "rank": rank, "evidence": row.get("evidence") if isinstance(row, dict) else None}
        decisions.append(decision)
        if isinstance(row, dict):
            decision["claim"] = {field: row[field] for field in ("number", "order", "owner", "repo", "module", "domains", "writes", "resources")
                                 if field in row}
            if isinstance(row.get("reads"), dict):
                decision["contracts"] = {mod: {"ref": ref, **snapshot["contracts"].get(mod, {}).get(ref, {})}
                                         for mod, ref in row["reads"].items() if named(ref)}
        if named(key) and keys[key] > 1:
            errors.append("候选 key 重复")
        if errors:
            decision.update(status="missing", reasons=errors)
            continue
        missing, denied = facts(row, snapshot)
        mine = [other for other in working if other["key"] == key or
                (row["repo"] == other["repo"] and row["number"] in numbers(other))]
        if len(mine) == 1 and identity(row) == identity(mine[0]):
            incumbent = mine[0]
            try:
                expanded = enlarge(incumbent, row)
                missing, denied = facts(expanded, snapshot)
                route = row.get("launch") or {}
                if route.get("kind") in ("followup", "repair"):
                    if route.get("dispatch") and incumbent.get("dispatch") and route["dispatch"] != incumbent["dispatch"]:
                        denied.append("待对账：续派 route dispatch 与在飞绑定不一致")
                    if route.get("worktree") and incumbent.get("worktree") and route["worktree"] != incumbent["worktree"]:
                        denied.append("待对账：续派 route worktree 与在飞工位不一致")
                    route_prs = route.get("prs")
                    if route_prs is not None and not set(route_prs) <= set(incumbent.get("prs") or []):
                        denied.append("待对账：续派 route prs 不在在飞原 PR 集合内")
                denied += blockers(expanded, [other for other in working if other is not incumbent], incumbent)
            except ValueError as exc:
                denied.append(str(exc))
            decision["incumbent"] = incumbent["key"]
            if row["key"] != incumbent["key"]:
                missing.append(f"请用原工位 key {incumbent['key']} 续办")
            if missing:
                decision.update(status="missing", reasons=missing + denied)
                continue
            if denied:
                decision.update(status="blocked", reasons=denied)
                continue
            # Same-lane executing expansions keep immediate reuse priority:
            # the holder already occupies its seat. State-changing bids
            # (resuming a stopped seat, lane change) defer to joint search.
            same_lane = lane_of(row) == lane_of(incumbent)
            resuming_stopped = currently_stopped(incumbent) is not None
            if same_lane and not resuming_stopped:
                working[working.index(incumbent)] = expanded
                decision.update(status="reuse", reasons=[f"沿用 {incumbent['key']} ({incumbent['owner']}; {incumbent['evidence']})"])
                continue
            conversion_bids.append((decision, expanded, incumbent))
            continue
        else:
            if repos is not None and not mine:
                route_errors = launch_errors(row, repos)
                if not route_errors and released is not None:
                    route_errors = released_binding_errors(row, released)
                missing += route_errors
            if mine:
                denied.extend(f"已有 {other['key']} ({other['owner']}; {other['evidence']})，不得另起" for other in mine)
            if denied:
                denied.extend(blockers(row, working))
        if missing or denied:
            decision.update(status="missing" if missing else "blocked", reasons=missing + denied)
    # Rolling selection: one joint exact search over fresh new-work,
    # standalone repairs and conversion bids on the shared protection set
    # (protections, station seats, repair lane and contract ceiling all
    # enforced together). Fresh candidates prefilter against `working`
    # excluding bid incumbents only for capacity blockers, so a candidate
    # that only fits *after* a winning conversion still enters the pool;
    # an incumbent's original protections still apply in full (the
    # expanded row is a superset, so a candidate conflicting the original
    # row can coexist with that worktree in neither outcome), and the
    # search re-checks them against the effective set.
    eligible = []
    eligible_bids = {}  # eligible index -> incumbent row (conversions only)
    for decision, expanded, incumbent in conversion_bids:
        eligible_bids[len(eligible)] = incumbent
        eligible.append(expanded)
    for decision, row in zip(decisions, rows):
        if "status" in decision:
            continue
        incumbent_ids = {id(incumbent) for incumbent in eligible_bids.values()}
        base = [other for other in working if id(other) not in incumbent_ids]
        denied = blockers(row, base)
        for other in working:
            if id(other) not in incumbent_ids:
                continue
            hits = conflict(row, other)
            if hits:
                denied.append(f"{other['key']} ({other['owner']}; {other['evidence']})：" + "、".join(hits))
        if denied:
            decision.update(status="blocked", reasons=denied)
        else:
            eligible.append(row)
    chosen_idx = _maximum_joint(eligible, working, eligible_bids)
    winners = [eligible[idx] for idx in chosen_idx]
    winner_bids = {idx: eligible_bids[idx] for idx in chosen_idx if idx in eligible_bids}
    new_winners = [row for row in winners if not is_repair_row(row)]
    repair_selected_rows = [row for row in winners if is_repair_row(row)]
    fresh_repair_rows = [row for idx, row in enumerate(winners) if idx not in winner_bids and is_repair_row(row)]
    selected = [row["key"] for row in new_winners]
    repair_selected = [row["key"] for row in repair_selected_rows]
    converted_keys = sorted({incumbent["key"] for incumbent in winner_bids.values()})
    effective = _effective_set(working, eligible, chosen_idx, eligible_bids)
    winner_keys = {row["key"] for row in winners}
    for idx, row in enumerate(eligible):
        decision = next(item for item in decisions if item["key"] == row["key"])
        if idx in winner_bids:
            incumbent = winner_bids[idx]
            if is_repair_row(row):
                decision.update(status="repair-selected",
                                reasons=[f"返修线（全队共用 {REPAIR_CAPACITY}）有空位；原岗原工位续派 {row['key']}（转换在飞工位 {incumbent['key']}），与新活名额无关；"
                                         f"与同轮入选 {len(winners)} 项在共同保护集合上互不冲突，顺位 {decision['rank']}"],
                                incumbent=incumbent["key"])
            else:
                decision.update(status="reuse",
                                reasons=[f"沿用 {incumbent['key']} ({incumbent['owner']}; {incumbent['evidence']})；在可同时启动的最大 {len(winners)} 项联合组合内顺位 {decision['rank']} 入选"],
                                incumbent=incumbent["key"])
            continue
        if row["key"] in winner_keys:
            if is_repair_row(row):
                decision.update(status="repair-selected", reasons=[f"返修线（全队共用 {REPAIR_CAPACITY}）有空位；"
                                                                    f"原岗原工位续派 {row['key']}，与新活名额无关；"
                                                                    f"与同轮入选 {len(winners)} 项在共同保护集合上互不冲突，顺位 {decision['rank']}"])
            else:
                station = station_of(row)
                decision.update(status="selected", reasons=[f"{station} 岗有名额（优先补至 {STATION_TARGET} 条），"
                                                            f"已核写位互不重叠；在可同时启动的最大 {len(winners)} 项联合组合内、顺位 {decision['rank']} 入选"])
        else:
            others = [other for other in effective + winners
                      if not (idx in eligible_bids and other is eligible_bids[idx])]
            decision.update(status="deferred", reasons=blockers(row, others, eligible_bids.get(idx)) or ["与同轮最大组合的容量/互斥约束冲突"])
    duplicates = [
        {"keys": [left["key"], right["key"]], "resources": hits}
        for left, right in itertools.combinations(known, 2) if (hits := write_conflicts(left, right))
    ]
    counts = Counter(decision["status"] for decision in decisions)
    # Post-selection occupancy follows the effective set (conversion
    # incumbents replaced by their winning expansions).
    post_execution, post_repairs = capacity_holders(effective)
    reported_execution = [row for row in post_execution if row["key"] not in converted_keys]
    execution_holders, repair_holders = capacity_holders(known)
    seats = station_seats(reported_execution)
    _, selected_repairs_now = capacity_holders(fresh_repair_rows)
    repair_now_count = len(post_repairs)
    stations_report = {}
    for name in STATIONS:
        used = seats.get(name, 0)
        picked = sum(1 for item in new_winners if station_of(item) == name)
        stations_report[name] = {"active_new": used, "target": STATION_TARGET, "max": STATION_MAX,
                                 "shortfall_to_target": max(0, STATION_TARGET - used - picked),
                                 "free_after_selected": max(0, STATION_MAX - used - picked),
                                 "selected_now": picked}
    newly_resumed_keys = {incumbent["key"] for incumbent in winner_bids.values()
                          if currently_stopped(incumbent) is not None}
    awaiting_rows = [row for row in known if currently_stopped(row) is not None and row["key"] not in newly_resumed_keys]
    contract_active = sorted(contract_numbers(effective))
    all_holders = execution_holders + repair_holders
    domains = {domain: sorted({number for row in all_holders if domain in row["domains"] for number in numbers(row)})
               for domain in DOMAINS}
    return {"as_of": snapshot["as_of"], "evidence": snapshot["evidence"],
            "queue_complete": snapshot["queue_complete"], "inventory_complete": snapshot["inventory_complete"],
            "global_verifiable": bool(repos is not None and "_catalog" in snapshot
                                      and snapshot["queue_complete"] and snapshot["inventory_complete"]
                                      and not counts["missing"] and not bad_inventory),
            "candidates": len(rows), "occupied": len(inventory), "counts": dict(counts),
            "policy": {"station_target": STATION_TARGET, "station_max": STATION_MAX,
                       "repair_capacity": REPAIR_CAPACITY, "contract_max_numbers": CONTRACT_MAX_NUMBERS},
            "stations": stations_report,
            "repairs": {"active": len(repair_holders), "selected_now": len(repair_selected_rows),
                        "free_after_selected": max(0, REPAIR_CAPACITY - repair_now_count),
                        "keys_active": sorted(row["key"] for row in repair_holders),
                        "keys_selected": repair_selected},
            "awaiting_merge": [{"key": row["key"], "owner": row.get("owner"),
                                "receipt": stopped_writing(row)} for row in awaiting_rows],
            "pending_expand": [{"key": row["key"], "owner": row.get("owner"),
                                "prs": list(row.get("prs") or []), "items": pending_entries(row)}
                               for row in known if pending_entries(row)],
            "contract_active_numbers": contract_active,
            "total_selected_now": len(winners),
            "converted_now": converted_keys,
            "known_domain_occupancy": {domain: {"numbers": items, "remaining": max(0, CAPACITY - len(items))}
                                       for domain, items in domains.items()},
            "missing_candidates": counts["missing"], "missing_occupied": len(bad_inventory),
            "pr_only_syncs": sum(row.get("kind") == "contract-sync" for row in known),
            "invalid_occupied": bad_inventory, "duplicate_write_pairs": duplicates,
            "selected": selected, "repair_selected": repair_selected, "decisions": decisions}
