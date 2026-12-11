"""Pure admission decisions. Rows in the input queue are in priority order."""

import itertools
import re
from collections import Counter
from datetime import datetime
from pathlib import Path


DOMAINS = {"api": "pim-api", "web": "pim-api", "contract": "pim-api",
           "android": "pim-android", "windows": "pim-windows"}
ROLES = {"home", "api-web", "android", "windows", "qa"}
CAPACITY = 2
HEX = re.compile(r"[0-9a-f]{40}\Z")
NAME = re.compile(r"[A-Za-z0-9][A-Za-z0-9_.:@-]{0,127}\Z")
MODULES = {path.stem for path in (Path(__file__).resolve().parents[3] / "contract/modules").glob("*.json")}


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
    for field in ("key", "order", "module"):
        if not named(row.get(field)):
            bad.append(field)
    if not sync and (not isinstance(row.get("number"), str) or not re.fullmatch(r"[A-Z][0-9]{2}", row["number"])):
        bad.append("number：每行一个原始编号")
    extra = row.get("also_numbers", [])
    if not strings(extra) or any(not re.fullmatch(r"[A-Z][0-9]{2}", number) for number in extra) or (
            extra and (not occupied or sync or row.get("number") in extra)):
        bad.append("also_numbers：仅已在飞联合交付可附其他不同原始编号")
    if sync and (not occupied or "number" not in row or row["number"] is not None or
                 row.get("domains") != [] or row.get("repo") not in ("pim-android", "pim-windows")
                 or row.get("owner") != row.get("repo", "").removeprefix("pim-")
                 or row.get("changes") or row.get("launch") or row.get("dispatch") or row.get("session")
                 or not strings(row.get("prs")) or len(row["prs"]) != 1):
        bad.append("contract-sync 只记录已核实的原生端同步 PR；不派 worker、不占原编号容量")
    if not named(row.get("module")) or row["module"] not in MODULES:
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
    elif any(field in row for field in ("prs", "dispatch", "session", "worktree")):
        bad.append("候选不能声明宿主回执、已用工位或已占 PR")
    return bad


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
    return {**old, **new, "key": old["key"], "reads": {**old["reads"], **new["reads"]},
            "also_numbers": sorted(set(old.get("also_numbers", []) + new.get("also_numbers", []))),
            "changes": {**old.get("changes", {}), **new.get("changes", {})},
            "resources": sorted(set(old.get("resources", []) + new.get("resources", []))),
            "writes": sorted(set(old["writes"] + new["writes"])),
            "domains": sorted(set(old["domains"] + new["domains"])),
            "pr_slot": old["pr_slot"] or new["pr_slot"]}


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


def blockers(row, occupied, incumbent=None):
    reasons = []
    for other in occupied:
        hits = conflict(row, other)
        if hits:
            reasons.append(f"{other['key']} ({other['owner']}; {other['evidence']})：" + "、".join(hits))
    for domain in row["domains"]:
        owners = {number: other for other in occupied if domain in other["domains"] for number in numbers(other)}
        if incumbent is not None and domain in incumbent["domains"]:
            owners.update({number: incumbent for number in numbers(incumbent)})
        added = numbers(row) - owners.keys()
        if added and len(owners) + len(added) > CAPACITY:
            where = ", ".join(f"{number}:{other['key']} ({other['evidence']})" for number, other in owners.items())
            reasons.append(f"{domain} 在飞 {len(owners)}/{CAPACITY}，容不下 {sorted(added)}：{where}")
    return reasons


def maximum(rows, occupied):
    """Priority-first exact search, bounded by remaining domain slots and incompatibility."""
    free = {domain: max(0, CAPACITY - len({number for row in occupied if domain in row["domains"] for number in numbers(row)}))
            for domain in DOMAINS}
    masks = {domain: sum(1 << idx for idx, row in enumerate(rows) if domain in row["domains"])
             for domain in DOMAINS}
    neighbors = [0] * len(rows)
    for left, right in itertools.combinations(range(len(rows)), 2):
        if not conflict(rows[left], rows[right]):
            neighbors[left] |= 1 << right
    best = []

    def color_bound(available, needed):
        colors = 0
        while available and colors < needed:
            color = available
            while color:
                member = color & -color
                available ^= member
                color ^= member
                color &= ~neighbors[member.bit_length() - 1]
            colors += 1
        return colors

    def visit(available, chosen):
        nonlocal best
        if len(chosen) > len(best):
            best = chosen.copy()
        while available:
            bound = sum(min(free[domain], (available & mask).bit_count()) for domain, mask in masks.items())
            needed = len(best) + 1 - len(chosen)
            if min(bound, available.bit_count()) < needed or color_bound(available, needed) < needed:
                return
            first = available & -available
            idx = first.bit_length() - 1
            available ^= first
            following = available & neighbors[idx]
            for domain in rows[idx]["domains"]:
                free[domain] -= 1
                if not free[domain]:
                    following &= ~masks[domain]
            visit(following, chosen + [idx])
            for domain in rows[idx]["domains"]:
                free[domain] += 1

    visit((1 << len(rows)) - 1, [])
    return [rows[idx] for idx in best]


def launch_errors(row, repos):
    route = row.get("launch", {})
    kind = route.get("kind")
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
    eligible = []
    for decision, row in zip(decisions, rows):
        if "status" in decision:
            continue
        denied = blockers(row, effective)
        if denied:
            decision.update(status="blocked", reasons=denied)
        else:
            eligible.append(row)
    winners = maximum(eligible, effective)
    selected = [row["key"] for row in winners]
    for decision, row in zip(decisions, rows):
        if "status" not in decision:
            if row["key"] in selected:
                seats = ", ".join(row["domains"])
                decision.update(status="selected", reasons=[f"{seats} 有名额，已核写位互不重叠；"
                                                            f"在可并发的最大 {len(winners)} 项组内按顺位 {decision['rank']} 入选"])
            else:
                decision.update(status="deferred", reasons=blockers(row, effective + winners))
    duplicates = [
        {"keys": [left["key"], right["key"]], "resources": hits}
        for left, right in itertools.combinations(known, 2) if (hits := write_conflicts(left, right))
    ]
    counts = Counter(decision["status"] for decision in decisions)
    domains = {domain: sorted({number for row in known if domain in row["domains"] for number in numbers(row)})
               for domain in DOMAINS}
    return {"as_of": snapshot["as_of"], "evidence": snapshot["evidence"],
            "queue_complete": snapshot["queue_complete"], "inventory_complete": snapshot["inventory_complete"],
            "global_verifiable": bool(repos is not None and "_catalog" in snapshot
                                      and snapshot["queue_complete"] and snapshot["inventory_complete"]
                                      and not counts["missing"] and not bad_inventory),
            "candidates": len(rows), "occupied": len(inventory), "counts": dict(counts),
            "known_domain_occupancy": {domain: {"numbers": items, "remaining": max(0, CAPACITY - len(items))}
                                       for domain, items in domains.items()},
            "missing_candidates": counts["missing"], "missing_occupied": len(bad_inventory),
            "pr_only_syncs": sum(row.get("kind") == "contract-sync" for row in known),
            "invalid_occupied": bad_inventory, "duplicate_write_pairs": duplicates,
            "selected": selected, "decisions": decisions}
