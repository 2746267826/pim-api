"""Pure admission decisions. Rows in the input queue are in priority order."""

import itertools
import os
import re
from collections import Counter
from datetime import datetime, timezone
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


def stopped_writing(row):
    """A stopped-writing receipt (原稿送审后停写) that frees the execution seat."""
    if not isinstance(row, dict):
        return None
    for source in (row, row.get("awaiting") if isinstance(row.get("awaiting"), dict) else {}):
        receipts = source.get("receipts") if isinstance(source, dict) else None
        if receipts is None and isinstance(source, dict):
            receipts = source.get("handoff_receipts")
        if not isinstance(receipts, list):
            continue
        for receipt in receipts:
            if (isinstance(receipt, dict) and receipt.get("kind") in ("stopped-writing", "awaiting-merge")
                    and nonempty(receipt.get("evidence")) and nonempty(receipt.get("at"))):
                return receipt
    return None


def frees_seat(row):
    """A stopped-writing new-work holder frees its execution seat; a repair
    row keeps counting in the repair lane (see capacity_holders)."""
    return stopped_writing(row) is not None and not is_repair_row(row)


def row_receipts(row):
    found = []
    if isinstance(row, dict):
        if isinstance(row.get("receipts"), list):
            found += row["receipts"]
        awaiting = row.get("awaiting")
        if isinstance(awaiting, dict) and isinstance(awaiting.get("receipts"), list):
            found += awaiting["receipts"]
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

    Contract-sync rows hold protections only. Stopped-writing new-work
    rows hold protections only; repair rows count in the lane even when a
    stopped-writing receipt is still carried for audit (a resumed seat),
    so pending/confirmed repairs are never silently uncounted.
    """
    execution, repairs = [], []
    for row in rows:
        if not isinstance(row, dict) or row.get("kind") == "contract-sync":
            continue
        if stopped_writing(row) is not None and not is_repair_row(row):
            continue
        (repairs if is_repair_row(row) else execution).append(row)
    return execution, repairs


def active_repair_holders(rows):
    """Repair holders counting toward the lane: repair rows regardless of a
    carried stopped-writing receipt. A resumed repair keeps its receipt in
    storage for audit; its execution is decided by lane, not by that receipt.
    New-work stopped-writing rows never count here.
    """
    _, repairs = capacity_holders(rows)
    return repairs


def contract_numbers(rows):
    found = set()
    for row in rows:
        if not isinstance(row, dict) or row.get("kind") == "contract-sync":
            continue
        # Stopped-writing new work frees its contract number; a resumed
        # repair holding contract work still occupies a number slot.
        if stopped_writing(row) is not None and not is_repair_row(row):
            continue
        if "contract" in (row.get("domains") or []):
            found |= numbers(row)
    return found


def station_seats(rows):
    counts = Counter()
    for row in rows:
        if not isinstance(row, dict) or row.get("kind") == "contract-sync" or is_repair_row(row) or stopped_writing(row):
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


def surfaces(row):
    paths = [path.casefold() for path in row["writes"]]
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
        for path in row["writes"]:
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
    # Lane/receipts are cumulative: a repair continuation keeps the original
    # key/number/pr protections; a new-work touch never silently drops them.
    if is_repair_row(old) or is_repair_row(new):
        merged["kind"] = "repair"
        merged["lane"] = "repair"
        merged["return_evidence"] = new.get("return_evidence") or old.get("return_evidence")
        # Explicit state transition: resuming repair on a stopped-writing
        # seat consumes a repair-lane slot from now on. Keep the original
        # receipt verbatim for audit (capacity keys off lane for repairs),
        # and append a repair-resumed receipt so the transition carries its
        # own identity instead of silently dropping the old receipt. Merge
        # receipts first (above) so the appended receipt is not overwritten.
        if stopped_writing(old) is not None:
            receipts = list(merged.get("receipts", []) or [])
            if not any(isinstance(r, dict) and r.get("kind") == "repair-resumed" for r in receipts):
                receipts.append({"kind": "repair-resumed", "evidence": (new.get("return_evidence") or old.get("return_evidence") or "repair resumed"),
                                 "at": (new.get("evidence_at") or old.get("evidence_at") or datetime.now(timezone.utc).isoformat())})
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
    return merged


def write_conflicts(left, right):
    paths = []
    if left["repo"] == right["repo"]:
        for first, second in itertools.product(left["writes"], right["writes"]):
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
        # Resumed stopped-writing repairs count in the lane (see
        # capacity_holders): a seat that was stopped new work and now resumes
        # as repair is a NEW lane occupant and waits when the lane is full,
        # even on the reuse path. An incumbent already counted in the lane
        # adds no new seat (in-flight work is retained, never double-counted).
        counted = incumbent is not None and is_repair_row(incumbent) and incumbent.get("kind") != "contract-sync"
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


def _maximum_joint(rows, occupied):
    """Exact joint search over new-work + repair candidates on one protection set.

    Objective (lexicographic, in this order):
      1. maximise total simultaneously-startable worktrees (new + repair);
      2. then maximise how many stations reach the target of 2 new worktrees
         (sum of min(new_at_station, target) over stations — a total, not a
         fixed station ordering, so no station is privileged);
      3. then the original queue order (smaller rank-sum wins), which is
         stable and deterministic for equal-size combinations.
    Caps enforced inside the search: per-station new-worktree seats,
    team-wide repair lane (counting holders on occupied), and the
    authoritative-contract number ceiling for both lanes. Compatibility is
    the shared conflict() relation against occupied and within the chosen set.
    Returns the chosen row indexes in queue order.
    """
    holders, repairs_held = capacity_holders(occupied)
    base_new = {s: sum(1 for other in holders if station_of(other) == s) for s in STATIONS}
    base_repairs = len(repairs_held)
    contract_base = contract_numbers(occupied)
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
        new_at = dict(base_new)
        repairs_now = base_repairs
        for idx in chosen:
            if is_repair_row(rows[idx]):
                repairs_now += 1
            else:
                station = station_of(rows[idx])
                if station:
                    new_at[station] += 1
        target_met = sum(min(new_at[s], STATION_TARGET) for s in STATIONS)
        return (len(chosen), target_met, -sum(chosen))

    def feasible_with(chosen, idx):
        # caps against occupied + chosen
        if is_repair_row(rows[idx]):
            if base_repairs + sum(1 for prev in chosen if is_repair_row(rows[prev])) + 1 > REPAIR_CAPACITY:
                return False
        else:
            station = station_of(rows[idx])
            if station and base_new[station] + sum(1 for prev in chosen if not is_repair_row(rows[prev]) and station_of(rows[prev]) == station) + 1 > STATION_MAX:
                return False
        if "contract" in rows[idx].get("domains", []):
            held = contract_base | {number for prev in chosen if "contract" in rows[prev].get("domains", []) for number in numbers(rows[prev])}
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
        if best_key is not None:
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
    route = row.get("launch", {})
    kind = route.get("kind")
    if kind == "followup":
        if (nonempty(route.get("brief")) and nonempty(route.get("dispatch"))
                and re.fullmatch(r"ctx_[a-zA-Z0-9]+", str(route.get("dispatch")))
                and nonempty(route.get("worktree"))):
            return []
        return ["缺原 dispatch、原工位 worktree 与 brief（待对账：原派工绑定不完整）"]
    if kind == "repair":
        if (nonempty(route.get("brief")) and nonempty(route.get("dispatch"))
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


def plan(snapshot, occupied=None, repos=None):
    validate_snapshot(snapshot)
    inventory = snapshot["occupied"] if occupied is None else occupied
    bad_inventory, known = [], []
    for row in inventory:
        errors = declaration(row, occupied=True) if occupied is None or row.get("kind") == "contract-sync" else declaration(
            {field: value for field, value in row.items() if field not in ("prs", "dispatch", "session", "worktree", "also_numbers")})
        if errors:
            bad_inventory.append({"key": row.get("key") if isinstance(row, dict) else None, "missing": errors})
        else:
            known.append(row)
    rows = snapshot["candidates"]
    keys = Counter(row["key"] for row in rows if isinstance(row, dict) and named(row.get("key")))
    effective = known.copy()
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
        mine = [other for other in effective if other["key"] == key or
                (row["repo"] == other["repo"] and row["number"] in numbers(other))]
        if len(mine) == 1 and identity(row) == identity(mine[0]):
            incumbent = mine[0]
            try:
                expanded = enlarge(incumbent, row)
                missing, denied = facts(expanded, snapshot)
                denied += blockers(expanded, [other for other in effective if other is not incumbent], incumbent)
            except ValueError as exc:
                denied.append(str(exc))
            decision["incumbent"] = incumbent["key"]
            if row["key"] != incumbent["key"]:
                missing.append(f"请用原工位 key {incumbent['key']} 续办")
            if not missing and not denied:
                effective[effective.index(incumbent)] = expanded
                decision.update(status="reuse", reasons=[f"沿用 {incumbent['key']} ({incumbent['owner']}; {incumbent['evidence']})"])
                continue
        else:
            if repos is not None and not mine:
                missing += launch_errors(row, repos)
            if mine:
                denied.extend(f"已有 {other['key']} ({other['owner']}; {other['evidence']})，不得另起" for other in mine)
            if denied:
                denied.extend(blockers(row, effective))
        if missing or denied:
            decision.update(status="missing" if missing else "blocked", reasons=missing + denied)
    # Rolling selection: one joint exact search over new-work + repair
    # candidates on the shared effective set (protections, station seats,
    # repair lane and contract ceiling all enforced together). Unselected
    # disagreements keep concrete reasons against occupied + winners.
    eligible = []
    for decision, row in zip(decisions, rows):
        if "status" in decision:
            continue
        denied = blockers(row, effective)
        if denied:
            decision.update(status="blocked", reasons=denied)
        else:
            eligible.append(row)
    chosen_idx = _maximum_joint(eligible, effective)
    winners = [eligible[idx] for idx in chosen_idx]
    new_winners = [row for row in winners if not is_repair_row(row)]
    repair_selected_rows = [row for row in winners if is_repair_row(row)]
    selected = [row["key"] for row in new_winners]
    repair_selected = [row["key"] for row in repair_selected_rows]
    winner_keys = {row["key"] for row in winners}
    for decision, row in zip(decisions, rows):
        if "status" in decision:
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
            decision.update(status="deferred", reasons=blockers(row, effective + winners) or ["与同轮最大组合的容量/互斥约束冲突"])
    duplicates = [
        {"keys": [left["key"], right["key"]], "resources": hits}
        for left, right in itertools.combinations(known, 2) if (hits := write_conflicts(left, right))
    ]
    counts = Counter(decision["status"] for decision in decisions)
    execution_holders, repair_holders = capacity_holders(known)
    seats = station_seats(execution_holders)
    _, selected_repairs_now = capacity_holders(repair_selected_rows)
    repair_now_count = len(repair_holders) + len(repair_selected_rows)
    stations_report = {}
    for name in STATIONS:
        used = seats.get(name, 0)
        picked = sum(1 for item in new_winners if station_of(item) == name)
        stations_report[name] = {"active_new": used, "target": STATION_TARGET, "max": STATION_MAX,
                                 "shortfall_to_target": max(0, STATION_TARGET - used - picked),
                                 "free_after_selected": max(0, STATION_MAX - used - picked),
                                 "selected_now": picked}
    awaiting_rows = [row for row in known if stopped_writing(row) is not None]
    contract_active = sorted(contract_numbers(known))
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
            "contract_active_numbers": contract_active,
            "total_selected_now": len(winners),
            "known_domain_occupancy": {domain: {"numbers": items, "remaining": max(0, CAPACITY - len(items))}
                                       for domain, items in domains.items()},
            "missing_candidates": counts["missing"], "missing_occupied": len(bad_inventory),
            "pr_only_syncs": sum(row.get("kind") == "contract-sync" for row in known),
            "invalid_occupied": bad_inventory, "duplicate_write_pairs": duplicates,
            "selected": selected, "repair_selected": repair_selected, "decisions": decisions}
