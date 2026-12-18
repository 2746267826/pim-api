#!/usr/bin/env python3
"""PIM 团队排队、占位和有回执的受管启动；无第三方依赖。"""

import argparse
import base64
import json
import os
import re
import sqlite3
import subprocess
import sys
from itertools import chain
from pathlib import Path

import client_snapshot
import store
import catalog
from policy import HEX, MODULES, binding_matches_identity, capacity_holders, change_errors, currently_stopped, declaration, instant, is_repair_row, nonempty, pending_entries, pending_paths, plan, require, station_seats, stopped_writing, validate_snapshot


def read(path):
    return json.loads(Path(path).read_text(encoding="utf-8"))


def invoke(argv, body=None, timeout=60):
    process = subprocess.run(argv, input=body, text=True, capture_output=True, timeout=timeout)
    try:
        return json.loads(process.stdout)
    except ValueError:
        raise ValueError(f"宿主未给 JSON 回执 (exit={process.returncode})") from None


def orca(config, verb, *args, body=None):
    return invoke([config["orca"], "orchestration", verb, "--environment", "local", *args, "--json"],
                  body, timeout=180)


def verify_target(config, repo=None, worktree=None):
    local = ["--environment", "local", "--json"]
    reply = invoke([config["orca"], "repo", "list", *local])
    actual = {entry["id"]: entry for entry in reply.get("result", {}).get("repos", [])}
    for name in ([repo] if repo else config["repos"]):
        bound = config["repos"][name]
        found = actual.get(bound["id"], {})
        origin = found.get("gitRemoteIdentity") or {}
        require(found.get("kind") == "git" and origin.get("remoteName") == "origin"
                and origin.get("canonicalKey") == "github.com/" + bound["github"], f"{name} 本机仓身份不符")
    if worktree:
        reply = invoke([config["orca"], "worktree", "show", "--worktree", "id:" + worktree, *local])
        tree = reply.get("result", {}).get("worktree", {})
        require(tree.get("id") == worktree and tree.get("repoId") == config["repos"][repo]["id"]
                and tree.get("isMainWorktree") is False and tree.get("isArchived") is False
                and tree.get("branch") not in (None, "", "master", "refs/heads/master"),
                "已有工位必须是本仓未归档的非主干独立 worktree")
        return tree
    return actual


def agents(config, worktree=None):
    args = ["--worktree", "id:" + worktree] if worktree else []
    reply = invoke([config["orca"], "agent", "list", "--environment", "local", *args, "--json"])
    result = reply.get("result", {})
    require(reply.get("ok") is True and result.get("truncated") is False and isinstance(result.get("agents"), list),
            "宿主会话清单不完整")
    repo_ids = {repo["id"] for repo in config["repos"].values()}
    return [{"session": entry.get("orcaSessionId") or entry.get("paneKey"),
             "worktree": entry["worktreeId"], "state": entry.get("state")} for entry in result["agents"]
            if (entry.get("worktreeId") or "").split("::")[0] in repo_ids]


def _worktree_absent(config, worktree):
    """True only when the host explicitly cannot resolve this worktree."""
    if not worktree:
        return False
    try:
        reply = invoke([config["orca"], "worktree", "show", "--worktree", "id:" + worktree,
                        "--environment", "local", "--json"])
    except (ValueError, TypeError, OSError, subprocess.SubprocessError):
        return True
    if reply.get("ok") is True:
        return False
    error = reply.get("error") or {}
    return error.get("code") == "selector_not_found"


def pages(config, verb, field, *args):
    cursors = set()
    cursor = None
    while True:
        more = ["--cursor", cursor] if cursor else []
        reply = orca(config, verb, "--limit", "100", *args, *more)
        page = reply.get("result", {})
        require(reply.get("ok") is True and isinstance(page.get(field), list), f"{verb} 未返回可分页清单")
        yield page
        cursor = page.get("nextCursor")
        if cursor is None:
            require(not page.get("warnings") and not page.get("truncated"), f"{verb} 有警告但无续页凭据")
            break
        require(nonempty(cursor) and cursor not in cursors, f"{verb} 未取得下一页")
        cursors.add(cursor)


def workers(config):
    first = pages(config, "worker-list", "workers")
    page = next(first)
    if page.get("scope", {}).get("source") == "all":
        accounting = chain([page], first)
    else:
        accounting = (batch for listed in pages(config, "run-list", "runs")
                      for run in listed["runs"] for batch in pages(config, "worker-list", "workers", "--run", run["id"]))
    repo_ids = {repo["id"] for repo in config["repos"].values()}
    records = {}
    for batch in accounting:
        for entry in batch["workers"]:
            if (entry.get("workspace") or "").split("::")[0] not in repo_ids:
                continue
            if entry.get("terminalState") == "released" and entry.get("liveness") == "exited":
                continue
            records[entry["dispatchId"]] = {field: entry.get(field) for field in
                                              ("workspace", "state", "liveness", "terminalState", "outcome")}
    return records


def observe(config):
    prs = {}
    for repo, binding in config["repos"].items():
        entries = invoke(["gh", "pr", "list", "--repo", binding["github"], "--state", "open",
                          "--limit", "1000", "--json", "number,labels,headRefOid,url"])
        require(isinstance(entries, list) and len(entries) < 1000, f"{repo} 的开放 PR 清单不完整")
        prs.update({f"{repo}#{entry['number']}": {"head": entry["headRefOid"], "url": entry["url"],
                    "suspended": "SUSPENDED" in [tag["name"] for tag in entry["labels"]]} for entry in entries})
    return {"open_prs": prs, "sessions": agents(config), "workers": workers(config)}


def verify_open_pr(config, row, ref, expected):
    repo, number = ref.split("#")
    source = config["repos"][repo]["github"]
    view = ["gh", "pr", "view", number, "--repo", source, "--json"]
    pr = invoke([*view, "state,headRefOid,headRefName,isCrossRepository,changedFiles,labels"])
    count = pr.get("changedFiles")
    require(pr.get("state") == "OPEN" and pr.get("headRefOid") == expected
            and all(label["name"] != "SUSPENDED" for label in pr["labels"])
            and type(count) is int and 0 < count <= 3000, f"{ref} 已变化或无法核对完整 diff")
    paths, filenames = set(), set()
    for page in range((count + 99) // 100):
        files = invoke(["gh", "api", f"repos/{source}/pulls/{number}/files?per_page=100&page={page + 1}",
                        "--jq", "[.[] | {path:.filename, previous:.previous_filename}]"])
        require(isinstance(files, list), f"{ref} 文件清单不可用")
        for item in files:
            filenames.add(item["path"])
            paths.add(item["path"])
            if item.get("previous"):
                paths.add(item["previous"])
    require(len(filenames) == count and invoke([*view, "headRefOid"]).get("headRefOid") == expected,
            f"{ref} 核对期间 head 或文件数变化")
    # Named pending-expand paths for this PR count as declared coverage
    # (they are registered, stopped, and awaiting expand), but every
    # registration must bind to this row's key/original dispatch and to
    # the exact head GitHub just reported, and must actually be present
    # in the PR diff. Anything else is an unregistered extra path.
    pending_for_ref = [entry for entry in pending_entries(row) if entry.get("pr") == ref]
    for entry in pending_for_ref:
        require(isinstance(entry.get("path"), str) and bool(entry["path"]),
                f"{ref} pending_expand_writes 路径缺失")
        require(entry.get("key") == row.get("key"),
                f"{ref} pending_expand_writes key 与原工位不一致：{entry.get('path')}")
        require(entry.get("dispatch") == row.get("dispatch"),
                f"{ref} pending_expand_writes dispatch 与原 dispatch 不一致：{entry.get('path')}")
        require(entry.get("head") == expected,
                f"{ref} pending_expand_writes head 与当前 PR head 不一致：{entry.get('path')}")
        require(entry.get("stopped") is True,
                f"{ref} pending_expand_writes 路径须停写至 expand 成功：{entry.get('path')}")
    covered_claims = list(row["writes"]) + [entry["path"] for entry in pending_for_ref
                                            if isinstance(entry.get("path"), str)]
    uncovered = sorted(path for path in paths if not any(path == claim or path.startswith(claim + "/") for claim in covered_claims))
    require(not uncovered, f"{ref} 实际写位漏报：{uncovered}")
    for entry in pending_for_ref:
        path = entry["path"]
        require(any(actual == path or actual.startswith(path + "/") for actual in paths),
                f"{ref} pending_expand_writes 声明路径未在 PR 实际文件清单中：{path}")
    return {**pr, "files": [{"path": path} for path in sorted(paths)]}


def contract_modules(details):
    modules = set()
    for item in details["files"]:
        path = item["path"]
        if path == "contract/shared.json":
            modules.add("shared")
        elif path == "contract/fallback.json":
            modules.add("fallback")
        else:
            match = re.fullmatch(r"contract/modules/([a-z0-9-]+)\.json", path)
            if match:
                modules.add(match.group(1))
    return modules


def verify_contract_delta(row, ref, details, snapshot, config=None, api_root=None):
    if row.get("kind") == "contract-sync":
        return
    actual = contract_modules(details)
    if row.get("repo") in ("pim-android", "pim-windows") and actual and config:
        require(api_root is not None, f"{ref} 缺 API 源仓")
        for module in sorted(actual - {"shared", "fallback"}):
            pin = row["reads"].get(module)
            require(isinstance(pin, str) and HEX.fullmatch(pin)
                    and snapshot["contracts"].get(module, {}).get(pin, {}).get("state") == "merged",
                    f"{ref} 客户端 {module} 快照缺已合入的 reads pin")

            def upstream(path, source_pin=pin):
                return subprocess.run(["git", "-C", str(api_root), "show", source_pin + ":" + path],
                                      capture_output=True, check=True, timeout=15).stdout

            api_master = invoke(["gh", "api", "repos/" + config["repos"]["pim-api"]["github"]
                                 + "/git/ref/heads/master"])["object"]["sha"]
            require(isinstance(api_master, str) and HEX.fullmatch(api_master), "无法核实当前 API master")

            def is_merged(source_pin):
                return subprocess.run(["git", "-C", str(api_root), "merge-base", "--is-ancestor",
                                       source_pin, api_master], capture_output=True, timeout=15).returncode == 0

            def client(path):
                source = config["repos"][row["repo"]]["github"]
                response = invoke(["gh", "api", f"repos/{source}/contents/{path}?ref={details['headRefOid']}"])
                require(isinstance(response, dict) and response.get("type") == "file"
                        and response.get("encoding") == "base64" and response.get("path") == path
                        and isinstance(response.get("content"), str), f"{ref} 客户端快照不可读：{path}")
                content = base64.b64decode("".join(response["content"].split()), validate=True)
                require(len(content) == response.get("size"), f"{ref} 客户端快照不完整：{path}")
                return content

            shared_pin = client_snapshot.verify(module, pin, config["repos"]["pim-api"]["github"],
                                                upstream, client, is_merged)
            if shared_pin is not None:
                declared_shared = row.get("reads", {}).get("shared")
                require(declared_shared == shared_pin,
                        f"{ref} 客户端 {module} 实际读取 shared@{shared_pin}，但 reads.shared={declared_shared!r}")
                shared_record = snapshot.get("contracts", {}).get("shared", {}).get(shared_pin)
                require(isinstance(shared_record, dict) and shared_record.get("state") == "merged",
                        f"{ref} 客户端 shared@{shared_pin} 缺 snapshot.contracts.shared 的 merged 记录")
            actual.remove(module)
    declared = set(row.get("changes", {}))
    require(actual == declared,
            f"{ref} 权威契约文件差量与 changes 不一致：实际 {sorted(actual)}，声明 {sorted(declared)}")
    for module in actual:
        require(module in MODULES | {"shared", "fallback"}, f"{ref} 含未登记的权威契约文件：{module}")
    actual_paths = {item["path"] for item in details["files"] if
                    item["path"] in {"contract/shared.json", "contract/fallback.json"}
                    or re.fullmatch(r"contract/modules/[a-z0-9-]+\.json", item["path"])}
    covered_paths = set(row["writes"]) | {entry["path"] for entry in pending_entries(row)
                                          if entry.get("pr") == ref and isinstance(entry.get("path"), str)}
    missing_paths = sorted(actual_paths - covered_paths)
    require(not missing_paths, f"{ref} 权威契约文件未逐文件登记写位：{missing_paths}")
    missing, blocked = change_errors(row, snapshot)
    require(not missing and not blocked, f"{ref} 契约变更缺少事前授权：" + "；".join(missing + blocked))


def verify_sync(config, row, pr=None):
    ref = row["reads"].get(row["module"])
    require(isinstance(ref, str) and HEX.fullmatch(ref), "同步 PR 须声明所消费模块的完整已合入 SHA")
    if pr is None:
        pr = invoke(["gh", "pr", "view", row["prs"][0].split("#")[1], "--repo", config["repos"][row["repo"]]["github"],
                     "--json", "headRefName,isCrossRepository,state,files,changedFiles,labels"])
    paths = {entry["path"] for entry in pr.get("files", [])}
    require(pr.get("state") == "OPEN" and pr.get("isCrossRepository") is False
            and pr.get("headRefName") == "contract-sync-linux/modules-" + ref[:12]
            and "contract:" + row["module"] in [label["name"] for label in pr["labels"]]
            and paths == set(row["writes"]) and len(paths) == pr["changedFiles"]
            and "contract/locks/" + row["module"] + ".json" in paths,
            "不是与此 pin、模块标签和完整变更路径相符的开放同步 PR")
    for path in paths:
        require(path in {f"contract/locks/{row['module']}.json", f"contract/modules/{row['module']}.json",
                         f"scripts/contract/operations/{row['module']}.json"} or
                re.fullmatch(r"src/.+/[Cc]ontract/Contract(?:Models|Requests|Operations)[A-Za-z0-9]*\.(?:kt|cs)", path),
                "同步 PR 含非生成路径，需要按原始业务工单登记")


def verified_inputs(config, snapshot):
    validate_snapshot(snapshot)
    store.fresh(snapshot, config)
    catalog.bind(snapshot, config["approved_csv"])
    with store.transaction() as conn:
        previous = {key: row for key, (row, _) in store.claims(conn).items()}
        released_map = store.releases(conn)
    actual = verify_target(config)
    seen = observe(config)
    claimed_prs, sessions, dispatches = set(), set(), set()
    successors = {}
    for row in snapshot["occupied"]:
        errors = declaration(row, occupied=True)
        require(not errors, f"在飞项缺声明：{errors}")
        # A row whose key was released earlier must not silently re-enter
        # as occupied under the same original-PR identity with different
        # PRs: for that identity its prs must stay within the released
        # binding set. A historical binding recorded under a different
        # owner/repo/module identity (same key reused by another lane)
        # does not constrain this row; its PRs are still verified below
        # against the live open-PR inventory and claimed here so no open
        # PR escapes the in-scope mapping.
        binding = released_map.get(row["key"])
        if binding is not None and binding_matches_identity(binding, row) \
                and set(row.get("prs") or []) - set(binding.get("prs") or []):
            require(False, f"{row['key']} 已释放原 PR 绑定的 prs 与当前在飞声明不一致；保留原绑定")
        for module, pin in row["reads"].items():
            state = snapshot["contracts"].get(module, {}).get(pin, {}).get("state")
            allowed = ("merged",) if row.get("kind") == "contract-sync" or not row["prs"] else ("merged", "legacy-occupied")
            require(state in allowed, f"{row['key']} 缺可信的在飞读取版本 {module}@{pin}")
        for ref in row["prs"]:
            require(ref not in claimed_prs and ref in seen["open_prs"] and not seen["open_prs"][ref]["suspended"],
                    f"{ref} 重复映射或不在活动 PR 清单，联合编号须在同一行")
            details = verify_open_pr(config, row, ref, seen["open_prs"][ref]["head"])
            if row.get("kind") == "contract-sync":
                verify_sync(config, row, details)
            else:
                verify_contract_delta(row, ref, details, snapshot, config,
                                      actual[config["repos"]["pim-api"]["id"]]["path"])
        claimed_prs.update(row["prs"])
        if row.get("dispatch"):
            dispatches.add(row["dispatch"])
            data = show(config, row["dispatch"])
            require(row.get("worktree") == data["projection"]["workspace"]["id"]
                    and data["projection"]["outcome"] not in ("failed", "cancelled"),
                    "在飞工位与宿主回执不一致")
            prior_dispatch = previous.get(row["key"], {}).get("dispatch")
            if prior_dispatch and prior_dispatch != row["dispatch"]:
                successors[row["key"]] = verify_successor(config, row, prior_dispatch, data)
                dispatches.add(prior_dispatch)
        if row.get("session"):
            if not row.get("dispatch"):
                require(any(entry["session"] == row["session"] and entry["worktree"] == row.get("worktree")
                            for entry in seen["sessions"]), "直接启动的会话没有本仓宿主回执")
            sessions.add((row["session"], row.get("worktree")))
    for dispatch in seen["workers"].keys() - dispatches:
        require(nonempty(snapshot.get("excluded_dispatches", {}).get(dispatch)),
                f"{dispatch} 缺在飞映射或只读/范围外/明确结束依据")
    for ref, details in seen["open_prs"].items():
        if not details["suspended"] and ref not in claimed_prs:
            require(nonempty(snapshot.get("out_of_scope_prs", {}).get(ref)), f"{ref} 缺原编号映射或范围外裁决")
    for session in seen["sessions"]:
        if session["state"] != "done" and (session["session"], session["worktree"]) not in sessions:
            require(session["session"] and nonempty(snapshot.get("excluded_sessions", {}).get(session["session"])),
                    f"{session} 缺占用或只读/范围外裁决")
    api = config["repos"]["pim-api"]
    root = actual[api["id"]]["path"]
    head = invoke(["gh", "api", "repos/" + api["github"] + "/git/ref/heads/master"])["object"]["sha"]
    require(HEX.fullmatch(head), "无法核实当前远端 master")
    for module, versions in snapshot["contracts"].items():
        for ref, record in versions.items():
            if record["state"] == "pending":
                continue
            path = ("contract/" if module in ("shared", "fallback") else "contract/modules/") + module + ".json"
            if record["state"] == "legacy-occupied":
                path = "contract/openapi.json"
            for args in (["merge-base", "--is-ancestor", ref, head], ["cat-file", "-e", ref + ":" + path]):
                require(subprocess.run(["git", "-C", root, *args], capture_output=True, timeout=15).returncode == 0,
                        f"{module}@{ref} 未证明来自已合入的 master；先 fetch 并核对该模块")
    return {"master": head, "open_prs": len(seen["open_prs"]), "visible_sessions": len(seen["sessions"]),
            "unreleased_dispatches": len(seen["workers"]), "successors": successors}


def show(config, dispatch):
    require(isinstance(dispatch, str) and re.fullmatch(r"ctx_[a-zA-Z0-9]+", dispatch), "需要确切的 dispatch ID")
    reply = orca(config, "worker-show", "--dispatch", dispatch, "--full")
    data = reply.get("result", {})
    require(reply.get("ok") is True and data.get("dispatch", {}).get("id") == dispatch,
            "不能核实原 dispatch 的宿主回执")
    return data


def verify_successor(config, row, prior_dispatch, data):
    prior = show(config, prior_dispatch)
    old_workspace = prior["projection"]["workspace"]["id"]
    new_workspace = data["projection"]["workspace"]["id"]
    require(row.get("worktree") == old_workspace == new_workspace,
            "续派回执不在原工位；保留占位")
    require(data["dispatch"].get("followUpOf") == prior_dispatch,
            "新 dispatch 不是原 dispatch 的后继；保留占位")
    require(nonempty(data["dispatch"].get("taskId"))
            and data["dispatch"]["taskId"] != prior["dispatch"].get("taskId"),
            "续派未形成新 Task；保留占位")
    require(data["projection"].get("outcome") not in ("failed", "cancelled"),
            "续派回执失败或取消；保留占位")
    return {"from": prior_dispatch, "to": data["dispatch"]["id"], "worktree": new_workspace}


def validate_worker(config, row, ticket, dispatch):
    data = show(config, dispatch)
    record = data["dispatch"]
    projection = data["projection"]
    require(projection["workspace"]["id"].startswith(config["repos"][row["repo"]]["id"] + "::"),
            "回执仓库不符")
    route = row["launch"]
    if route["kind"] == "existing":
        require(projection["workspace"]["id"] == route["worktree"], "不是指定的既有工位")
    if route["kind"] in ("followup", "repair"):
        require(record["followUpOf"] == route["dispatch"], "不是原 dispatch 的续派")
        require(projection["workspace"]["id"] == row.get("worktree"), "续派回执不在原工位；占位保留")
    brief = orca(config, "brief", "--dispatch", dispatch)
    proof = brief.get("result", {})
    require(brief.get("ok") is True and proof.get("dispatchId") == dispatch
            and proof.get("taskId") == record["taskId"] and f"[pim-admission:{ticket}]" in proof.get("preamble", ""),
            "派工原文与本票据未绑定；占位保留")
    require(projection["evidence"]["durable"] and record.get("dispatchedAt") and
            (projection["stage"]["detail"] in ("input_accepted", "turn_started", "settled") or
             any(effect.get("kind") == "dispatch_input" and effect.get("state") == "accepted"
                 for effect in data.get("worker", {}).get("effects", []))), "仍无持久输入接收回执")
    return {"dispatch": dispatch, "task": record["taskId"], "follow_up_of": record.get("followUpOf"),
            "workspace": projection["workspace"]["id"], "at": record["dispatchedAt"],
            "stage": projection["stage"]["detail"]}


def ids_in(data):
    if isinstance(data, list):
        for entry in data:
            yield from ids_in(entry)
    elif isinstance(data, dict):
        for field, item in data.items():
            if field in ("id", "dispatchId", "dispatch_id") and isinstance(item, str) and re.fullmatch(r"ctx_[a-zA-Z0-9]+", item):
                yield item
            elif isinstance(item, (list, dict)):
                yield from ids_in(item)


def execute_launch(args):
    with store.transaction(True) as conn:
        action, info = store.begin_launch(conn, args.key, args.revision, args.request)
    if action is None:
        return info
    config, route, row = action
    marker = f"[pim-admission:{info['ticket']}]"
    body = marker + "\n" + route["brief"]
    sent = False
    receipt = {"note": "不得重新启动；核对原票据"}
    status = "pending"
    try:
        tree = verify_target(config, row["repo"], route.get("worktree") if route["kind"] == "existing" else row.get("worktree"))
        if route["kind"] == "existing":
            require(not any(entry["state"] != "done" for entry in agents(config, route["worktree"])),
                    "既有工作树上仍有活动或状态未知的会话；请复用原工位")
            for ref in row.get("prs", []):
                pr = invoke(["gh", "pr", "view", ref.split("#")[1], "--repo", config["repos"][row["repo"]]["github"],
                             "--json", "headRefName,isCrossRepository,state"])
                require(pr.get("state") == "OPEN" and pr.get("isCrossRepository") is False and
                        pr["headRefName"] == tree["branch"].removeprefix("refs/heads/"), "既有工位不是本单开放 PR 分支")
        if route["kind"] in ("followup", "repair"):
            original = show(config, route["dispatch"])
            require(original["projection"]["workspace"]["id"] == row.get("worktree"), "原 dispatch 与在飞工位不符")
            require(original["dispatch"].get("completedAt") and original["dispatch"]["status"] == "completed",
                    "原工位未确认结束，沿用已有接修人，不重复派发")
            verb = "send"
            argv = ["--to", "dispatch:" + route["dispatch"], "--type", "handoff",
                    "--subject", marker, "--body-file", "-", "--full"]
        else:
            verb = "worker-start"
            argv = ["--spec-file", "-", "--agent", route["agent"], "--full"]
            if route["kind"] == "new":
                argv += ["--worktree", "new-top-level", "--repo", "id:" + config["repos"][row["repo"]]["id"],
                         "--name", route["name"]]
            else:
                argv += ["--worktree", "id:" + route["worktree"]]
        sent = True
        reply = orca(config, verb, *argv, body=body)
        if reply.get("ok") is False and reply.get("error", {}).get("data", {}).get("effectsApplied") is False:
            status, receipt = "not-sent", {"host_no_effect": reply["error"].get("code")}
        else:
            ids = set(ids_in(reply.get("result"))) - {route.get("dispatch")}
            receipt.update(dispatch_candidates=sorted(ids))
            if len(ids) == 1:
                receipt = validate_worker(config, row, info["ticket"], ids.pop())
                status = "confirmed"
    except (OSError, ValueError, KeyError, TypeError, subprocess.SubprocessError) as exc:
        status = "pending" if sent else "not-sent"
        receipt["note"] = str(exc) if isinstance(exc, ValueError) else type(exc).__name__
    with store.transaction(True) as conn:
        return store.settle(conn, info["ticket"], status, receipt)


def recover(args):
    with store.transaction() as conn:
        config, role, _, _ = store.context(conn)
        info = store.attempt(conn, args.ticket)
        if info["state"] != "pending":
            return info
        row, _ = store.claims(conn)[info["key"]]
        require(row["owner"] == role, "需原负责人核对回执")
    receipt = validate_worker(config, row, args.ticket, args.dispatch)
    with store.transaction(True) as conn:
        return store.settle(conn, args.ticket, "confirmed", receipt)


def release(args):
    with store.transaction() as conn:
        config, role, snapshot, row, state, _ = store.incumbent(conn, args.key, args.revision)
    require(state != "pending" and all(entry["key"] != args.key for entry in snapshot["occupied"]),
            "仍在在飞表或启动未确认；不释放")
    require(not any(isinstance(entry, dict) and entry.get("key") == args.key for entry in snapshot["candidates"]),
            "请先由 Home 从本轮新启动队列撤下已办结的 key，再释放")
    proof = {"inventory": snapshot["evidence"], "prs": {}}
    if row.get("session") and not row.get("dispatch"):
        require(any(entry["session"] == row["session"] and entry["state"] == "done"
                    for entry in agents(config, row["worktree"])), "直接启动的旧会话没有明确结束回执")
    proof["dispatch"] = row.get("dispatch")
    proof["worktree"] = row.get("worktree")
    if row.get("dispatch"):
        data = show(config, row["dispatch"])
        projection = data.get("projection") or {}
        dispatch_state = data.get("dispatch") or {}
        stage = (projection.get("stage") or {}).get("detail")
        outcome = projection.get("outcome")
        status = dispatch_state.get("status")
        try:
            ended_ok = bool(dispatch_state.get("completedAt")) and instant(dispatch_state["completedAt"]) <= instant(snapshot["as_of"])
        except (ValueError, TypeError, KeyError):
            ended_ok = False
        if status == "completed":
            require(ended_ok and stage == "settled",
                    "需要在此 dispatch 结束之后重新核对全部工位与 open PR")
            proof["dispatch_status"] = status
            proof["dispatch_outcome"] = outcome
            proof["dispatch_stage"] = stage
            proof["worktree_state"] = "verified"
        elif status in ("failed", "cancelled"):
            # A failed/cancelled dispatch that has explicitly settled is a
            # real terminal credential just like a completed one: the host
            # projection must say settled+failed/cancelled, liveness must
            # be exited, the resource must be released, the workspace must
            # still bind to the original worktree, and no live session may
            # remain on that worktree (a missing worktree is unambiguous
            # only together with the released-resource evidence above).
            liveness = (projection.get("liveness") or {}).get("verdict")
            resource = projection.get("resource") or {}
            require(stage == "settled" and outcome == status and liveness == "exited"
                    and resource.get("state") == "released"
                    and resource.get("terminalState") == "released",
                    "dispatch failed/cancelled 但无明确终结证据（stage/outcome/liveness/resource 未全齐 settled+released），保留占位")
            require((projection.get("workspace") or {}).get("id") == row.get("worktree"),
                    "dispatch 回执的工位与在飞登记不一致，不是原工位；保留占位")
            require(ended_ok,
                    "需要在此 dispatch 结束之后重新核对全部工位与 open PR")
            try:
                live = [entry for entry in agents(config, row["worktree"]) if entry.get("state") != "done"]
            except Exception:
                live = []
            require(not live, "dispatch 已终结但原工位仍有活动会话，保留占位")
            proof["dispatch_status"] = status
            proof["dispatch_outcome"] = outcome
            proof["dispatch_stage"] = stage
            proof["worktree_state"] = "absent" if _worktree_absent(config, row["worktree"]) else "no_live_session"
        else:
            require(False, "dispatch 状态未明确终结，保留占位；需要结束回执后重新核对")
        ended = data["dispatch"].get("completedAt")
        proof["dispatch_ended"] = ended
        proof["dispatch_ended_at"] = ended
    for ref in row.get("prs", []):
        repo, number = ref.split("#")
        gh = invoke(["gh", "pr", "view", number, "--repo", config["repos"][repo]["github"],
                     "--json", "number,state,labels,url"])
        require(str(gh.get("number")) == number and (gh["state"] in ("CLOSED", "MERGED") or
                gh["state"] == "OPEN" and "SUSPENDED" in [label["name"] for label in gh["labels"]]),
                f"{ref} 未合入、未关闭且未挂起，保留占位")
        proof["prs"][ref] = gh
    with store.transaction(True) as conn:
        _, _, _, latest, latest_state, _ = store.incumbent(conn, args.key, args.revision)
        require((row, state) == (latest, latest_state), "核对期间状态已变，请重读")
        # Persist the verified original-PR binding before deleting the
        # claim, in the same write transaction. A later standalone repair
        # candidate on this released key matches its route against this
        # ledger (dispatch/worktree/prs); historical attempts stay intact.
        binding = {
            "key": latest["key"], "number": latest.get("number"),
            "order": latest.get("order"), "owner": latest.get("owner"),
            "repo": latest.get("repo"), "module": latest.get("module"),
            "pr_group": latest.get("pr_group", latest.get("order")),
            "also_numbers": list(latest.get("also_numbers", [])),
            "dispatch": latest.get("dispatch"), "worktree": latest.get("worktree"),
            "prs": list(latest.get("prs", [])), "pr_head": latest.get("pr_head"),
            "writes": list(latest.get("writes", [])), "domains": list(latest.get("domains", [])),
            "resources": list(latest.get("resources", [])), "changes": latest.get("changes", {}),
            "reads": latest.get("reads", {}),
            "released_at": snapshot["as_of"],
            "pr_states": {ref: proof["prs"][ref].get("state") for ref in proof["prs"]},
            "dispatch_ended": proof.get("dispatch_ended"),
            "evidence": snapshot["evidence"],
        }
        store.save_release(conn, binding)
        conn.execute("DELETE FROM claims WHERE key=?", (args.key,))
        store.log(conn, role, "release", {"key": args.key, **proof})
    return {"released": args.key, "proof": proof, "binding": binding}


def run(args):
    verb = args.command
    if verb == "draft":
        return catalog.draft(args.file)
    if verb == "replay":
        return plan(read(args.file))
    if verb == "init":
        config = read(args.file)
        store.validate_config(config)
        catalog.read_catalog(config["approved_csv"])
        verify_target(config)
        return store.init(config)
    if verb == "launch":
        return execute_launch(args)
    if verb == "recover":
        return recover(args)
    if verb == "release":
        return release(args)
    if verb in ("observe", "publish"):
        with store.transaction() as conn:
            config, role, revision, _ = store.context(conn)
        if verb == "observe":
            return observe(config)
        require(role == "home" and revision == args.revision, "需要 Home 和当前 revision")
        snapshot = read(args.file)
        proof = verified_inputs(config, snapshot)
        successors = proof.pop("successors")
        with store.transaction(True) as conn:
            return {**store.publish(conn, snapshot, args.revision, successors), "checked": proof}
    with store.transaction(verb not in ("queue", "status")) as conn:
        if verb == "queue":
            return store.queue(conn)
        if verb == "reserve":
            return store.reserve(conn, args.revision, args.request)
        if verb == "expand":
            return store.expand(conn, args.key, args.revision)
        _, role, revision, snapshot = store.context(conn)
        held_rows = [row for row, _state in store.claims(conn).values()]
        _exec, _repairs = capacity_holders(held_rows)
        return {"revision": revision, "role": role, "as_of": snapshot and snapshot["as_of"],
                "policy": {"station_target": 2, "station_max": 3, "repair_capacity": 3},
                "stations": {name: {"active_new": count} for name, count in station_seats(_exec).items()},
                "repairs_active": len(_repairs),
                "awaiting_merge": [{"key": row["key"], "receipt": currently_stopped(row)}
                                   for row in held_rows if currently_stopped(row) is not None],
                "claims": {key: {"state": state, "owner": row["owner"], "number": row["number"],
                                 "writes": row["writes"], "pending_expand_writes": pending_paths(row),
                                 "dispatch": row.get("dispatch"), "prs": row.get("prs", [])}
                           for key, (row, state) in store.claims(conn).items()},
                "pending": [store.attempt(conn, record["ticket"]) for record in conn.execute(
                    "SELECT ticket FROM attempts WHERE state='pending'")]}


def main():
    os.umask(0o077)
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    for name, help_text in (
        ("draft", "从原始总表起草声明，绝不推测拟写路径"), ("replay", "只读离线快照（与实时台账隔离）"),
        ("init", "一次性配置同机共享台账"),
        ("observe", "只读三仓开放 PR 和本机相关会话"), ("publish", "Home 提交已核对的完整快照"), ("queue", "只读排队，不占位"),
        ("reserve", "单事务预留整组，不启动"), ("launch", "原负责人凭预留启动或原位续派"),
        ("expand", "原工位扩写/开 PR 前重查并占位"), ("recover", "以宿主回执恢复票据，绝不发单"),
        ("release", "核验新鲜全量对账、worker 与 open PR 后解除占位"), ("status", "读回工位与未决票据")
    ):
        sub = commands.add_parser(name, help=help_text)
        if name in ("init", "draft", "replay", "publish"):
            sub.add_argument("file")
        if name in ("expand", "launch", "release"):
            sub.add_argument("key")
        if name in ("expand", "launch", "reserve", "release", "publish"):
            sub.add_argument("--revision", type=int, required=True)
        if name in ("launch", "reserve"):
            sub.add_argument("--request", required=True)
        if name == "recover":
            sub.add_argument("ticket")
            sub.add_argument("--dispatch", required=True)
    try:
        output = run(parser.parse_args())
        print(json.dumps(output, indent=2, ensure_ascii=False))
        return 3 if output.get("state") in ("pending", "not-sent") else 0
    except (OSError, ValueError, KeyError, TypeError, sqlite3.Error, subprocess.SubprocessError) as exc:
        print(json.dumps({"error": str(exc)}, ensure_ascii=False), file=sys.stderr)
        return 2


if __name__ == "__main__":
    sys.exit(main())
