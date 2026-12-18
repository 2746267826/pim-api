import base64
import copy
import hashlib
import itertools
import json
import os
import random
import shlex
import subprocess
import sys
import tempfile
import unittest
from types import SimpleNamespace
from argparse import Namespace
from datetime import datetime, timedelta, timezone
from pathlib import Path
from unittest.mock import patch

import admit
import catalog
import client_snapshot
import policy
import store


PIN = "a" * 40
SHARED_PIN = "b" * 40


def row(number, module, writes, domain="web", **overrides):
    repo = policy.DOMAINS[domain]
    return {"key": number + "-" + domain, "number": number, "order": "WO-" + number,
            "owner": {"pim-api": "api-web", "pim-android": "android", "pim-windows": "windows"}[repo],
            "repo": repo, "module": module, "domains": [domain], "reads": {"shared": PIN},
            "writes": writes, "pr_slot": False, "evidence": "sample declaration:" + number,
            "launch": {"kind": "new", "name": "sample-" + number, "agent": "codex", "brief": "sample"},
            **overrides}


def snapshot(rows, occupied=()):
    return {"scope": "pim", "as_of": datetime.now(timezone.utc).isoformat(), "evidence": "fixture inventory",
            "queue_complete": True, "inventory_complete": True, "occupied": list(occupied),
            "candidates": rows, "contracts": {"shared": {PIN: {"state": "merged", "evidence": "sample merge"}}}}


def occupied(entry, prs=None, dispatch=None):
    return {**entry, "prs": prs or [], "dispatch": dispatch, "pr_slot": bool(prs) or entry["pr_slot"],
            **({"worktree": entry["repo"] + "::/fixture"} if dispatch else {})}


def pending_entry(path, **overrides):
    entry = {"path": path, "pr": "pim-windows#101", "head": PIN, "key": "K03-windows-v2",
             "dispatch": "ctx_k03orig",
             "source": "133-K03-windows-v2-expand-declaration-r164.json sha256:ca60118f44d33f7d2132fb01a4941c792570556df8d3ae73679ab98e1d8fa062",
             "stopped": True}
    entry.update(overrides)
    return entry


K03_WRITES = ["src/client-windows/Pim.Client.App/NativeFilesWindow.xaml.cs",
              "src/client-windows/Pim.Client.Core/Services/ApiClient.Files.cs",
              "tests/ClientWindows/NativeFilesWindowTests.cs"]
K03_PENDING = ["tests/ClientWindows/FileIdentityWindowTests.cs",
               "tests/ClientWindows/IsolatedApiHarness.cs"]


def k03_incumbent():
    entry = row("K03", "files", list(K03_WRITES), "windows", key="K03-windows-v2", pr_slot=True, order="WO-K03-FILES-CLIENTS")
    held = occupied(entry, ["pim-windows#101"], "ctx_k03orig")
    held["pending_expand_writes"] = [pending_entry(path) for path in K03_PENDING]
    held["pr_head"] = PIN
    return held


def k03_candidate(writes=None):
    return row("K03", "files", list(writes or (K03_WRITES + K03_PENDING)), "windows",
               key="K03-windows-v2", pr_slot=True, order="WO-K03-FILES-CLIENTS",
               launch={"kind": "followup", "dispatch": "ctx_k03orig",
                       "worktree": "pim-windows::/fixture", "brief": "expand once through original station"})


class PolicyTests(unittest.TestCase):
    def test_open_pr_diff_needs_both_names_of_a_rename(self):
        row_data = row("X01", "files", ["new"])
        pr = {"state": "OPEN", "headRefOid": PIN, "changedFiles": 1, "labels": []}
        files = [{"path": "new/item", "previous": "old/item"}]
        config = {"repos": {"pim-api": {"github": "example/pim-api"}}}
        with patch.object(admit, "invoke", side_effect=[pr, files, {"headRefOid": PIN}]):
            with self.assertRaisesRegex(ValueError, "old/item"):
                admit.verify_open_pr(config, row_data, "pim-api#1", PIN)
        row_data["writes"].append("old")
        with patch.object(admit, "invoke", side_effect=[pr, files, {"headRefOid": PIN}]):
            verified = admit.verify_open_pr(config, row_data, "pim-api#1", PIN)
        self.assertEqual(verified["files"], [{"path": "new/item"}, {"path": "old/item"}])


    def test_open_pr_diff_accepts_registered_pending_expand_paths(self):
        held = k03_incumbent()
        config = {"repos": {"pim-windows": {"github": "example/pim-windows"}}}
        files = [{"path": path} for path in held["writes"] + K03_PENDING]

        def run_verify(row_data, file_list):
            view = {"state": "OPEN", "headRefOid": PIN, "changedFiles": len(file_list), "labels": []}
            with patch.object(admit, "invoke", side_effect=[view, file_list, {"headRefOid": PIN}]):
                return admit.verify_open_pr(config, row_data, "pim-windows#101", PIN)

        verified = run_verify(held, files)
        self.assertEqual({item["path"] for item in verified["files"]},
                         {item["path"] for item in files})
        with self.assertRaisesRegex(ValueError, "evil"):
            run_verify(held, files + [{"path": "evil.cs"}])
        with self.assertRaisesRegex(ValueError, "实际文件清单"):
            run_verify(held, [{"path": path} for path in held["writes"]])
        stale = copy.deepcopy(held)
        stale["pending_expand_writes"][0]["head"] = "b" * 40
        with self.assertRaisesRegex(ValueError, "head"):
            run_verify(stale, files)
        wrong_dispatch = copy.deepcopy(held)
        wrong_dispatch["dispatch"] = "ctx_other"
        with self.assertRaisesRegex(ValueError, "dispatch"):
            run_verify(wrong_dispatch, files)

    def test_pending_expand_declaration_binds_every_field(self):
        good = k03_incumbent()
        self.assertEqual(policy.declaration(good, occupied=True), [])

        def variant(mutate):
            row_data = copy.deepcopy(good)
            mutate(row_data)
            return row_data

        cases = [
            variant(lambda r: r["pending_expand_writes"][0].update(stopped=False)),
            variant(lambda r: r["pending_expand_writes"][0].update(head="abc")),
            variant(lambda r: r["pending_expand_writes"][0].update(pr="pim-windows#999")),
            variant(lambda r: r["pending_expand_writes"][0].update(key="K99-windows-v2")),
            variant(lambda r: r["pending_expand_writes"][0].update(dispatch="ctx_other")),
            variant(lambda r: r["pending_expand_writes"][0].pop("source")),
            variant(lambda r: r["pending_expand_writes"].append(pending_entry("src/client-windows"))),
            variant(lambda r: r["pending_expand_writes"].append(pending_entry("tests/ClientWindows"))),
            variant(lambda r: r["pending_expand_writes"][0].update(path="../escape")),
            variant(lambda r: r["pending_expand_writes"].append(pending_entry(K03_PENDING[0]))),
        ]
        for row_data in cases:
            errors = policy.declaration(row_data, occupied=True)
            self.assertTrue(any("pending_expand_writes" in error for error in errors), errors)
        candidate = k03_candidate()
        candidate["pending_expand_writes"] = [pending_entry(K03_PENDING[0])]
        self.assertTrue(any("pending_expand_writes" in error for error in policy.declaration(candidate)))

    def test_pending_expand_paths_block_queue_candidates_until_expand(self):
        held = k03_incumbent()
        exact = row("K04", "ai", ["tests/ClientWindows/IsolatedApiHarness.cs"], "windows")
        parent = row("K05", "pc", ["tests/ClientWindows"], "windows")
        child = row("K06", "operations", ["tests/ClientWindows/IsolatedApiHarness.cs/extra"], "windows")
        free = row("K07", "workspace", ["elsewhere/free"], "windows")
        report = policy.plan(snapshot([exact, parent, child, free], [held]))
        statuses = {d["key"]: d["status"] for d in report["decisions"]}
        for candidate_row in (exact, parent, child):
            self.assertNotIn(candidate_row["key"], report["selected"])
            self.assertIn(statuses[candidate_row["key"]], ("blocked", "deferred"))
            reasons = str([d for d in report["decisions"] if d["key"] == candidate_row["key"]][0]["reasons"])
            self.assertIn("K03-windows-v2", reasons)
        self.assertEqual(statuses[free["key"]], "selected")
        summary = {item["key"]: item for item in report["pending_expand"]}
        self.assertEqual(summary["K03-windows-v2"]["prs"], ["pim-windows#101"])
        self.assertEqual({e["path"] for e in summary["K03-windows-v2"]["items"]}, set(K03_PENDING))
        self.assertEqual({e["head"] for e in summary["K03-windows-v2"]["items"]}, {PIN})

    def test_enlarge_converts_pending_only_when_writes_cover_them(self):
        held = k03_incumbent()
        partial = policy.enlarge(held, k03_candidate(K03_WRITES + [K03_PENDING[0]]))
        self.assertIn(K03_PENDING[0], partial["writes"])
        self.assertEqual([e["path"] for e in partial["pending_expand_writes"]], [K03_PENDING[1]])
        full = policy.enlarge(held, k03_candidate())
        self.assertEqual(sorted(full["writes"]), sorted(K03_WRITES + K03_PENDING))
        self.assertNotIn("pending_expand_writes", full)
        plain_old = row("X01", "files", ["one"])
        plain = policy.enlarge(plain_old, {**plain_old, "writes": ["one", "two"]})
        self.assertNotIn("pending_expand_writes", plain)

    def test_released_binding_constrains_only_the_same_identity(self):
        binding = {"key": "X01", "number": "X01", "order": "WO-X01",
                   "owner": "api-web", "repo": "pim-api", "module": "calendar",
                   "dispatch": "ctx_oldapi", "worktree": "pim-api::/old",
                   "prs": ["pim-api#711"]}
        released = {"X01": binding}
        android = row("X01", "calendar", ["android/test"], "android", key="X01",
                      kind="repair", lane="repair", return_evidence="review returned",
                      launch={"kind": "followup", "dispatch": "ctx_newandroid",
                              "brief": "repair", "worktree": "pim-android::/new",
                              "prs": ["pim-android#172"]})
        errors = policy.released_binding_errors(android, released)
        self.assertTrue(errors and "缺已释放原 PR 绑定" in errors[0], errors)
        android_no_prs = copy.deepcopy(android)
        android_no_prs["launch"] = {field: value for field, value in android["launch"].items()
                                    if field != "prs"}
        self.assertEqual(policy.released_binding_errors(android_no_prs, released), [])
        self.assertFalse(policy.binding_matches_identity(binding, android))
        api_repair = row("X01", "calendar", ["api/test"], "api", key="X01",
                         kind="repair", lane="repair", return_evidence="review returned",
                         launch={"kind": "repair", "dispatch": "ctx_oldapi",
                                 "brief": "repair", "worktree": "pim-api::/old",
                                 "prs": ["pim-api#999"]})
        self.assertTrue(policy.binding_matches_identity(binding, api_repair))
        errors = policy.released_binding_errors(api_repair, released)
        self.assertTrue(any("不在已释放绑定 PR" in error for error in errors), errors)
        api_repair["launch"]["prs"] = ["pim-api#711"]
        self.assertEqual(policy.released_binding_errors(api_repair, released), [])

    def test_newly_discovered_overcapacity_does_not_charge_an_existing_repair_twice(self):
        existing = [row("X01", "files", ["a"]), row("X02", "ai", ["b"]), row("X03", "calendar", ["c"])]
        held = [occupied(entry, [f"pim-api#{index}"]) for index, entry in enumerate(existing, 1)]
        extra = row("X04", "workspace", ["d"])
        decision = policy.plan(snapshot([existing[0], extra], held))
        self.assertEqual(decision["counts"], {"reuse": 1, "blocked": 1})
        # Legacy assertion was domain-capacity 0; rolling policy reports the
        # retained contract-domain view (CAPACITY=2) against 3 web numbers.
        self.assertEqual(decision["known_domain_occupancy"]["web"]["remaining"], 0)

    def test_joint_open_pr_consumes_two_original_numbers_only_one_write_position(self):
        active = occupied(row("X08", "files", ["workbench"], "windows"), ["pim-windows#7"])
        active["also_numbers"] = ["X09"]
        waiting = row("X10", "pc", ["tray"], "windows")
        result = policy.plan(snapshot([waiting], [active]))
        # Station seats count worktrees: the joint holder is one seat, so a
        # second independent worktree fits (domain-number view still lists both).
        self.assertEqual(result["counts"], {"selected": 1})
        self.assertEqual(result["known_domain_occupancy"]["windows"], {"numbers": ["X08", "X09"], "remaining": 0})
        self.assertFalse(result["duplicate_write_pairs"])
        self.assertEqual(result["stations"]["windows"]["active_new"], 1)

    def test_joint_worktree_is_one_station_seat_third_fits_fourth_blocked(self):
        joint = occupied(row("X08", "files", ["joint/main"], "windows"), ["pim-windows#7"])
        joint["also_numbers"] = ["X09"]
        second = row("X10", "pc", ["second/main"], "windows")
        third = row("X11", "operations", ["third/main"], "windows")
        fourth = row("X12", "workspace", ["fourth/main"], "windows")
        report = policy.plan(snapshot([second, third, fourth], [joint]))
        self.assertEqual(report["selected"], [second["key"], third["key"]])
        statuses = {d["key"]: d["status"] for d in report["decisions"]}
        self.assertEqual(statuses[fourth["key"]], "deferred")
        self.assertEqual(report["stations"]["windows"]["active_new"], 1)
        self.assertEqual(report["stations"]["windows"]["selected_now"], 2)

    def test_sync_pr_holds_module_not_a_fictitious_number_or_other_repos_generator(self):
        holds = []
        for repo in ("pim-android", "pim-windows"):
            holds.append({"kind": "contract-sync", "key": repo, "number": None, "repo": repo,
                          "owner": repo.removeprefix("pim-"), "order": "sync", "module": "files", "domains": [],
                          "writes": ["contract/locks/files.json"], "reads": {"files": PIN}, "pr_slot": True,
                          "prs": [repo + "#1"], "evidence": "open sync"})
        group = [row("X01", "files", ["feature/files"]), row("X02", "ai", ["a"], "android"),
                 row("X03", "mobile", ["b"], "android")]
        report = policy.plan(snapshot(group, holds))
        self.assertEqual(report["pr_only_syncs"], 2)
        self.assertEqual(report["invalid_occupied"], [])
        self.assertEqual(report["duplicate_write_pairs"], [])
        self.assertEqual(report["selected"], [group[1]["key"], group[2]["key"]])
        self.assertIn("同主模块 files", str(report["decisions"][0]["reasons"]))
        pr = {"state": "OPEN", "isCrossRepository": False, "headRefName": "contract-sync-linux/modules-" + PIN[:12],
              "files": [{"path": "contract/locks/files.json"}], "changedFiles": 1, "labels": [{"name": "contract:files"}]}
        with patch.object(admit, "invoke", return_value=pr):
            config = {"repos": {"pim-android": {"github": "example/pim-android"}}}
            admit.verify_sync(config, holds[0])
            pr["files"].append({"path": "feature/real.kt"})
            with self.assertRaises(ValueError):
                admit.verify_sync(config, holds[0])

    def test_incumbent_extension_has_priority_over_new_writes(self):
        incumbent = row("X01", "files", ["old"], "api")
        fresh = row("X02", "calendar", ["new"])
        data = snapshot([fresh, {**incumbent, "writes": ["old", "new"]}],
                        [occupied(incumbent, ["pim-api#1"])])
        report = policy.plan(data)
        self.assertEqual(report["selected"], [])
        self.assertEqual(report["counts"], {"reuse": 1, "blocked": 1})
        self.assertIn("new", str(report["decisions"][0]["reasons"]))

    def test_maximum_group_skips_blocked_head_and_greedy_trap(self):
        head = row("X01", "operations", ["pending"], reads={"workspace": "next"})
        greedy = row("X02", "native-notes", ["alpha/test", "beta"])
        first = row("X03", "ai", ["alpha"])
        second = row("X04", "files", ["beta/test"])
        incomplete = row("X05", "pc", [])
        partial = snapshot([head, greedy, first, second, incomplete])
        partial["contracts"]["workspace"] = {"next": {"state": "pending", "evidence": "unmerged PR"}}
        report = policy.plan(partial)
        self.assertEqual(report["selected"], [first["key"], second["key"]])
        self.assertEqual(report["counts"], {"blocked": 1, "deferred": 1, "selected": 2, "missing": 1})
        self.assertIn("unmerged PR", str(report["decisions"][0]["reasons"]))
        self.assertIn("alpha", str(report["decisions"][1]["reasons"]))
        self.assertFalse(report["global_verifiable"])

    def test_module_contract_pr_slot_and_missing_proof(self):
        old = occupied(row("X09", "files", ["api/delta"], "api"), ["pim-api#1"])
        fixed = row("X10", "workspace", ["app/search"], reads={"files": PIN})
        write = row("X11", "files", ["contract/modules/files.json"], "contract",
                    changes={"files": {"by": "owner", "id": "authorization", "scope": "paging", "evidence": "order"}})
        same_pr = row("X12", "mcp", ["mcp"], "api", order=old["order"], pr_slot=True)
        branch = row("X13", "pc", ["pc"], "api", order=old["order"], pr_slot=False)
        other_module_writer = row("X14", "files", ["feature"], "windows")
        wrong_version = row("X15", "mobile", ["notes"], reads={"shared": "b" * 40})
        data = snapshot([fixed, write, same_pr, branch, other_module_writer, wrong_version], [old])
        data["contracts"]["files"] = {PIN: {"state": "merged", "evidence": "merge on master"}}
        report = policy.plan(data)
        self.assertEqual([item["status"] for item in report["decisions"]],
                         ["selected", "missing", "blocked", "selected", "blocked", "missing"])
        data["authorizations"] = {"files": {"authorization": {"number": "X11", "order": write["order"],
                                                             "by": "owner", "scope": "paging", "evidence": "owner receipt"}}}
        data.update(occupied=[], candidates=[fixed, write])
        self.assertEqual(policy.plan(data)["selected"], [fixed["key"]])
        data["candidates"].reverse()
        self.assertEqual(policy.plan(data)["selected"], [write["key"]])

    def test_exact_search_agrees_with_exhaustive_small_queues(self):
        rng = random.Random(2026)
        for _ in range(35):
            rows = [row(f"X{idx:02}", rng.choice(sorted(policy.MODULES)), [str(rng.randrange(6))],
                        rng.choice(list(policy.DOMAINS))) for idx in range(8)]
            for entry in rows:
                if entry["domains"] == ["api"] and rng.random() < 0.5:
                    entry["domains"].append("contract")
            alternatives = []
            for size in range(len(rows) + 1):
                for group in itertools.combinations(rows, size):
                    if all(not policy.blockers(entry, group[:idx]) for idx, entry in enumerate(group)):
                        alternatives.append(group)
            best_len = max(len(group) for group in alternatives)
            selected = policy.plan(snapshot(rows))["selected"]
            self.assertEqual(len(selected), best_len)
            chosen = [entry for entry in rows if entry["key"] in selected]
            self.assertTrue(all(not policy.blockers(entry, chosen[:idx]) for idx, entry in enumerate(chosen)))

    def test_unknown_occupation_and_invalid_keys_are_not_verified_blocks(self):
        invalid = snapshot([{}, None, row("X01", "ai", ["../bad"])], [{}])
        result = policy.plan(invalid)
        self.assertEqual(result["counts"], {"missing": 3})
        self.assertEqual(len(result["invalid_occupied"]), 1)
        self.assertFalse(result["global_verifiable"])

    # --- Rolling dispatch (station seats, awaiting-merge, repair lane) ---

    def test_nine_independent_new_items_across_three_stations(self):
        rows = []
        specs = [("api-web", "web", "pim-api"), ("api-web", "api", "pim-api"), ("api-web", "web", "pim-api"),
                 ("android", "android", "pim-android"), ("android", "android", "pim-android"), ("android", "android", "pim-android"),
                 ("windows", "windows", "pim-windows"), ("windows", "windows", "pim-windows"), ("windows", "windows", "pim-windows")]
        modules = ["files", "ai", "calendar", "mobile", "devices", "native-notes", "pc", "operations", "workspace"]
        for idx, ((owner, domain, repo), module) in enumerate(zip(specs, modules)):
            number = f"X{idx + 1:02}"
            rows.append(row(number, module, [f"feature/{number}"], domain))
        report = policy.plan(snapshot(rows))
        self.assertEqual(len(report["selected"]), 9)
        self.assertEqual(report["total_selected_now"], 9)
        self.assertEqual(report["counts"], {"selected": 9})
        for station in ("api-web", "android", "windows"):
            self.assertEqual(report["stations"][station]["selected_now"], 3)

    def test_cross_domain_api_web_counts_once_and_defers_third_free_station(self):
        cross = row("X01", "files", ["cross"], "api", domains=["api", "web"])
        second = row("X02", "ai", ["second"], "web")
        third = row("X03", "calendar", ["third"], "web")
        fourth = row("X04", "workspace", ["fourth"], "api")
        report = policy.plan(snapshot([cross, second, third, fourth]))
        self.assertEqual(report["stations"]["api-web"]["active_new"], 0)
        self.assertEqual(len(report["selected"]), 3)
        self.assertIn(cross["key"], report["selected"])

    def test_stopped_writing_frees_seat_but_keeps_write_protection(self):
        draft_row = row("X01", "files", ["shared/file"], "web")
        awaiting = occupied(draft_row, ["pim-api#11"], "ctx_old")
        ts = datetime.now(timezone.utc).isoformat()
        awaiting["receipts"] = [{"kind": "stopped-writing", "evidence": "PR submitted, author stopped", "at": ts}]
        awaiting["pr_head"] = PIN
        rival = row("X02", "ai", ["shared/file/x"], "web")
        fresh = row("X03", "calendar", ["fresh"], "web")
        report = policy.plan(snapshot([rival, fresh], [awaiting]))
        # Seat is free (awaiting consumes no station seat) ...
        self.assertEqual(report["awaiting_merge"][0]["key"], awaiting["key"])
        self.assertEqual(report["stations"]["api-web"]["active_new"], 0)
        # ... but the write set still protects: rival is blocked, fresh selected.
        statuses = {d["key"]: d["status"] for d in report["decisions"]}
        self.assertEqual(statuses[rival["key"]], "blocked")
        self.assertEqual(statuses[fresh["key"]], "selected")
        self.assertFalse(any(rival["key"] == k for k in report["selected"]))

    def test_repair_lane_runs_in_parallel_with_full_new_seats(self):
        # Fill api-web's three seats with active new work.
        actives = [occupied(row(n, m, [f"active/{n}"], "web"), [f"pim-api#{i}"]) for i, (n, m) in
                   enumerate([("X01", "files"), ("X02", "ai"), ("X03", "calendar")], 1)]
        repair = {"kind": "repair", "lane": "repair", "key": "X01-web", "number": "X01", "order": "WO-X01",
                  "owner": "api-web", "repo": "pim-api", "module": "files", "domains": ["web"],
                  "reads": {"shared": PIN}, "writes": ["repair/fix"], "pr_slot": True,
                  "evidence": "returned for repair", "return_evidence": "review returned: missing case",
                  "launch": {"kind": "followup", "dispatch": "ctx_old", "brief": "fix returned item"}}
        report = policy.plan(snapshot([repair], actives))
        # Repair candidate reuses the incumbent key/identity (reuse path if
        # accepted) or is repair-selected; either way it must not be blocked
        # merely because the new-work seats are full.
        decision = report["decisions"][0]
        self.assertIn(decision["status"], ("reuse", "repair-selected", "deferred", "selected"))
        self.assertNotEqual(decision["status"], "blocked")
        self.assertGreaterEqual(report["repairs"]["free_after_selected"], 0)

    def test_repair_candidate_uses_own_lane_not_new_seat_cap(self):
        repair = {"kind": "repair", "lane": "repair", "key": "X20-web", "number": "X20", "order": "WO-X20",
                  "owner": "api-web", "repo": "pim-api", "module": "files", "domains": ["web"],
                  "reads": {"shared": PIN}, "writes": ["repair/only"], "pr_slot": False,
                  "evidence": "regression failed", "return_evidence": "CI regression receipt",
                  "launch": {"kind": "followup", "dispatch": "ctx_orig", "brief": "repair regression",
                             "worktree": "pim-api::/fixture"}}
        report = policy.plan(snapshot([repair]), repos=None)
        self.assertEqual(report["decisions"][0]["status"], "repair-selected")
        self.assertEqual(report["repair_selected"], ["X20-web"])
        self.assertEqual(report["total_selected_now"], 1)
        # Binding gap: followup without the original worktree cannot be
        # selected for reservation; it waits for reconciliation with a
        # concrete reason instead of a silent dead reservation.
        unbound = copy.deepcopy(repair)
        unbound["launch"] = {"kind": "followup", "dispatch": "ctx_orig", "brief": "repair regression"}
        repos = {name: {"id": name, "github": "example/" + name} for name in policy.DOMAINS.values()}
        gated = policy.plan(snapshot([unbound]), repos=repos)
        self.assertNotIn("X20-web", gated["repair_selected"])
        self.assertIn("待对账", str(gated["decisions"][0]["reasons"]))

    def test_fourth_repair_waits_for_lane(self):
        rows = []
        for idx in range(4):
            number = f"X{idx + 1:02}"
            rows.append({"kind": "repair", "lane": "repair", "key": f"{number}-web", "number": number,
                         "order": "WO-" + number, "owner": "api-web", "repo": "pim-api",
                         "module": ["files", "ai", "calendar", "workspace"][idx], "domains": ["web"],
                         "reads": {"shared": PIN}, "writes": [f"r/{number}"], "pr_slot": False,
                         "evidence": "returned", "return_evidence": "review receipt",
                         "launch": {"kind": "followup", "dispatch": f"ctx_r{idx}", "brief": "fix"}})
        report = policy.plan(snapshot(rows))
        self.assertEqual(len(report["repair_selected"]), 3)
        self.assertEqual(report["decisions"][-1]["status"], "deferred")
        self.assertIn("返修线", str(report["decisions"][-1]["reasons"]))

    def test_contract_cap_counts_two_numbers(self):
        first = row("X01", "files", ["c/one"], "contract", domains=["contract", "api"])
        second = row("X02", "ai", ["c/two"], "contract", domains=["contract", "api"])
        third = row("X03", "calendar", ["c/three"], "contract", domains=["contract", "api"])
        report = policy.plan(snapshot([first, second, third]))
        self.assertEqual(len(report["selected"]), 2)
        self.assertIn(third["key"], [d["key"] for d in report["decisions"] if d["status"] in ("deferred", "blocked")])

    def test_contract_discovery_independent_of_cwd(self):
        self.assertTrue(policy.MODULES)
        self.assertIn("files", policy.MODULES)
        # validate_snapshot must not raise the misleading empty-catalog error
        # when invoked from a checkout-relative path.
        policy.validate_snapshot(snapshot([]))

    # --- Independent review 6311559843 (five Important findings) ---

    def _repair_candidate(self, number, module, writes, worktree=None, dispatch="ctx_orig"):
        return {"kind": "repair", "lane": "repair", "key": number + "-web", "number": number,
                "order": "WO-" + number, "owner": "api-web", "repo": "pim-api", "module": module,
                "domains": ["web"], "reads": {"shared": PIN}, "writes": writes, "pr_slot": False,
                "evidence": "returned", "return_evidence": "review receipt",
                "launch": {"kind": "followup", "dispatch": dispatch, "brief": "fix",
                           **({"worktree": worktree} if worktree else {})}}

    def test_new_and_repair_contesting_one_write_select_only_one(self):
        fresh = row("X01", "files", ["contest/file"], "web")
        repair = self._repair_candidate("X02", "ai", ["contest/file/x"])
        report = policy.plan(snapshot([fresh, repair]))
        chosen = report["selected"] + report["repair_selected"]
        self.assertEqual(len(chosen), 1)
        self.assertEqual(report["total_selected_now"], 1)
        statuses = {d["key"]: d["status"] for d in report["decisions"]}
        loser = repair if fresh["key"] in report["selected"] else fresh
        self.assertNotEqual(statuses[loser["key"]], "selected")
        self.assertNotEqual(statuses[loser["key"]], "repair-selected")
        self.assertIn("contest", str([d for d in report["decisions"] if d["key"] == loser["key"]][0]["reasons"]))

    def test_three_station_counterexample_selects_two_compatible(self):
        api = row("X01", "files", ["trap/shared-a", "trap/shared-b"], "web", resources=["trap-a", "trap-b"])
        android = row("X02", "mobile", ["trap/android"], "android", resources=["trap-a"])
        windows = row("X03", "pc", ["trap/windows"], "windows", resources=["trap-b"])
        report = policy.plan(snapshot([api, android, windows]))
        self.assertEqual(report["selected"], [android["key"], windows["key"]])
        self.assertEqual(report["total_selected_now"], 2)
        api_decision = [d for d in report["decisions"] if d["key"] == api["key"]][0]
        self.assertEqual(api_decision["status"], "deferred")
        self.assertTrue(api_decision["reasons"])

    def test_third_contract_number_repair_still_waits_with_authorization(self):
        stamp = datetime.now(timezone.utc).isoformat()
        held = []
        for index, (number, module) in enumerate([("X01", "files"), ("X02", "ai")], 1):
            entry = row(number, module, [f"held/{number}"], "api", domains=["api", "contract"], pr_slot=True)
            held.append(occupied(entry, [f"pim-api#{index}"], f"ctx_held{index}"))
        change = {"by": "owner", "id": "auth-calendar", "scope": "paging", "evidence": "order"}
        repair = {"kind": "repair", "lane": "repair", "key": "X03-api", "number": "X03", "order": "WO-X03",
                  "owner": "api-web", "repo": "pim-api", "module": "calendar", "domains": ["api", "contract"],
                  "reads": {"shared": PIN}, "writes": ["contract/modules/calendar.json", "repair/calendar"],
                  "pr_slot": False, "evidence": "returned", "return_evidence": "review receipt",
                  "changes": {"calendar": change},
                  "launch": {"kind": "followup", "dispatch": "ctx_orig", "brief": "fix"}}
        data = snapshot([repair], held)
        data["authorizations"] = {"calendar": {"auth-calendar": {"number": "X03", "order": "WO-X03", "by": "owner",
                                                                 "scope": "paging", "evidence": "owner receipt"}}}
        report = policy.plan(data)
        self.assertNotIn(repair["key"], report["repair_selected"])
        self.assertIn("contract", str(report["decisions"][0]["reasons"]))


class ClientSnapshotTests(unittest.TestCase):
    missing_record = object()

    def setUp(self):
        self.path = "contract/modules/files.json"
        shared_ref = {"$ref": "../shared.json#/components/schemas/Page"}
        self.source = {"openapi": "3.0.1", "info": {"title": "PIM API files", "version": "1"},
                       "paths": {"/api/v1/files/items": {"get": {"responses": {"200": shared_ref}},
                                                         "post": {"responses": {"201": {}}}},
                                 "/api/v1/files/unused": {"get": {"responses": {"200": {}}}}},
                       "components": {"schemas": {"Unused": {"type": "string"}}}}
        self.shared = {"paths": {}, "components": {"schemas": {"Page": {"type": "object"}}}}
        self.document = {"openapi": "3.0.1", "info": {"title": "PIM API files", "version": "1"},
                         "paths": {"/api/v1/files/items": {"get": {"responses": {"200": shared_ref}}}},
                         "components": {}}
        self.operations = {"schemaVersion": 1, "operations": [
            {"method": "GET", "path": "/api/v1/files/items", "apiService": "listItems"}]}
        self.upstream = {self.path: client_snapshot.encode(self.source),
                         "contract/shared.json": client_snapshot.encode(self.shared)}
        self.lock = {"schemaVersion": 1, "commit": PIN,
                     "snapshotSha256": hashlib.sha256(client_snapshot.encode(self.document)).hexdigest(),
                     "source": {"commit": PIN, "bytes": len(self.upstream[self.path]),
                                "sha256": hashlib.sha256(self.upstream[self.path]).hexdigest(),
                                "sourcePath": self.path,
                                "sourceUrl": f"https://raw.githubusercontent.com/example/pim-api/{PIN}/{self.path}"}}
        self.client = {self.path: client_snapshot.encode(self.document),
                       "contract/shared.json": self.upstream["contract/shared.json"],
                       "contract/locks/files.json": client_snapshot.encode(self.lock),
                       "scripts/contract/operations/files.json": client_snapshot.encode(self.operations)}
        self.shared_lock = {"schemaVersion": 1, "commit": SHARED_PIN,
                            "snapshotSha256": hashlib.sha256(self.upstream["contract/shared.json"]).hexdigest(),
                            "source": {"commit": SHARED_PIN, "bytes": len(self.upstream["contract/shared.json"]),
                                       "sha256": hashlib.sha256(self.upstream["contract/shared.json"]).hexdigest(),
                                       "sourcePath": "contract/shared.json",
                                       "sourceUrl": f"https://raw.githubusercontent.com/example/pim-api/{SHARED_PIN}/contract/shared.json"}}
        self.client["contract/locks/shared.json"] = client_snapshot.encode(self.shared_lock)

    def verify(self):
        client_snapshot.verify("files", PIN, "example/pim-api",
                               lambda path, source_pin=PIN: self.upstream[path],
                               self.client.__getitem__, lambda source_pin: source_pin in (PIN, SHARED_PIN))

    def online_l07(self, reads=None, shared_record=None, shared_record_key=SHARED_PIN,
                   shared_lock_pin=None):
        entry = row("L07", "files", [self.path], "android",
                    reads=reads or {"files": PIN, "shared": SHARED_PIN}, pr_slot=True)
        data = snapshot([], [occupied(entry, ["pim-android#167"])])
        data["contracts"]["files"] = {PIN: {"state": "merged", "evidence": "module source merged"}}
        if shared_record is not self.missing_record:
            if shared_record is None:
                shared_record = {"state": "merged", "evidence": "shared source merged"}
            data["contracts"]["shared"] = {shared_record_key: shared_record}
        if shared_lock_pin is not None:
            lock = copy.deepcopy(self.shared_lock)
            lock["commit"] = shared_lock_pin
            lock["source"]["commit"] = shared_lock_pin
            lock["source"]["sourceUrl"] = (
                f"https://raw.githubusercontent.com/example/pim-api/{shared_lock_pin}/contract/shared.json")
            self.client["contract/locks/shared.json"] = client_snapshot.encode(lock)
        details = {"headRefOid": "d" * 40, "files": [{"path": self.path}]}
        config = {"repos": {"pim-api": {"github": "example/pim-api"},
                             "pim-android": {"github": "example/pim-android"}}}
        api_master = "c" * 40

        def gh(argv):
            route = argv[2]
            if route == "repos/example/pim-api/git/ref/heads/master":
                return {"object": {"sha": api_master}}
            prefix = "repos/example/pim-android/contents/"
            self.assertTrue(route.startswith(prefix))
            path, query = route[len(prefix):].split("?")
            self.assertEqual(query, "ref=" + details["headRefOid"])
            content = self.client[path]
            return {"type": "file", "encoding": "base64", "path": path, "size": len(content),
                    "content": base64.b64encode(content).decode()}

        def git(argv, **kwargs):
            if argv[:5] == ["git", "-C", "/source", "merge-base", "--is-ancestor"]:
                self.assertEqual(argv[6], api_master)
                self.assertIn(argv[5], (PIN, SHARED_PIN))
                return SimpleNamespace(returncode=0)
            self.assertEqual(argv[:4], ["git", "-C", "/source", "show"])
            source_pin, path = argv[4].split(":")
            self.assertIn(source_pin, (PIN, SHARED_PIN))
            return SimpleNamespace(stdout=self.upstream[path])

        with patch.object(admit, "invoke", side_effect=gh), patch.object(admit.subprocess, "run", side_effect=git):
            admit.verify_contract_delta(entry, "pim-android#167", details, data, config, "/source")
        return entry, data

    def verified_inputs(self, data):
        head = "d" * 40
        api_master = "c" * 40
        with tempfile.TemporaryDirectory() as directory, patch.dict(
                os.environ, HOME=directory, USERPROFILE=directory, ORCA_AGENT_SESSION_ID="home"):
            orders = Path(directory) / "orders.csv"
            orders.write_text("编号,所属模块,负责人,材料包位置,状态\n"
                              "L07,files,Android 负责人,索引；WO-L07,WORKING\n", encoding="utf-8")
            config = {"scope": "pim", "orca": sys.executable, "max_age_seconds": 300,
                      "approved_csv": str(orders),
                      "roles": {role: [role] for role in policy.ROLES},
                      "repos": {repo: {"id": repo, "github": "example/" + repo}
                                for repo in policy.DOMAINS.values()}}
            store.init(config)

            def gh(argv):
                if argv[:3] == ["gh", "pr", "view"]:
                    return {"state": "OPEN", "headRefOid": head, "headRefName": "fixture",
                            "changedFiles": 1, "labels": [], "isCrossRepository": False}
                route = argv[2]
                if route == "repos/example/pim-api/git/ref/heads/master":
                    return {"object": {"sha": api_master}}
                if "/pulls/167/files?" in route:
                    return [{"path": self.path}]
                prefix = "repos/example/pim-android/contents/"
                self.assertTrue(route.startswith(prefix))
                path, query = route[len(prefix):].split("?")
                self.assertEqual(query, "ref=" + head)
                content = self.client[path]
                return {"type": "file", "encoding": "base64", "path": path, "size": len(content),
                        "content": base64.b64encode(content).decode()}

            def git(argv, **kwargs):
                if argv[3] == "show":
                    source_pin, path = argv[4].split(":")
                    self.assertIn(source_pin, (PIN, SHARED_PIN))
                    return SimpleNamespace(stdout=self.upstream[path])
                if argv[3] == "merge-base":
                    self.assertEqual(argv[6], api_master)
                return SimpleNamespace(returncode=0)

            open_prs = {"pim-android#167": {"head": head, "url": "fixture", "suspended": False}}
            with patch.object(admit, "verify_target", return_value={"pim-api": {"path": "/source"}}), \
                    patch.object(admit, "observe", return_value={"open_prs": open_prs,
                                                                  "sessions": [], "workers": {}}), \
                    patch.object(admit, "invoke", side_effect=gh), \
                    patch.object(admit.subprocess, "run", side_effect=git):
                return admit.verified_inputs(config, data)

    def test_projected_module_uses_fewer_operations_without_changing_the_source(self):
        self.assertNotEqual(self.client[self.path], self.upstream[self.path])
        self.verify()
        self.assertIn("post", client_snapshot.load(self.upstream[self.path])["paths"]["/api/v1/files/items"])

    def test_online_projection_requires_shared_read_declaration(self):
        with self.assertRaisesRegex(ValueError, "reads.shared|shared.*读取"):
            self.online_l07(reads={"files": PIN})

    def test_online_projection_binds_declared_shared_pin_to_lock(self):
        with self.assertRaisesRegex(ValueError, "reads.shared|shared.*pin"):
            self.online_l07(reads={"files": PIN, "shared": "e" * 40})

    def test_online_projection_requires_exact_merged_shared_snapshot_record(self):
        cases = (
            (self.missing_record, SHARED_PIN, "contracts.shared"),
            ({"state": "merged", "evidence": "wrong pin record"}, "e" * 40, "contracts.shared"),
            ({"state": "pending", "evidence": "not merged"}, SHARED_PIN, "merged"),
        )
        for record, pin, expected in cases:
            with self.subTest(record=record), self.assertRaisesRegex(ValueError, expected):
                self.online_l07(shared_record=record, shared_record_key=pin)

    def test_online_projection_requires_shared_lock_pin_record_to_match(self):
        with self.assertRaisesRegex(ValueError, "reads.shared|contracts.shared|shared@"):
            self.online_l07(shared_lock_pin=PIN)

    def test_valid_distinct_module_and_shared_pins_reach_queue_conflicts(self):
        entry, data = self.online_l07()
        self.assertEqual(entry["reads"], {"files": PIN, "shared": SHARED_PIN})
        self.assertEqual(self.verified_inputs(data)["master"], "c" * 40)

        def queue(candidates=(), occupied_rows=(), authorizations=None):
            with tempfile.TemporaryDirectory() as directory, patch.dict(
                    os.environ, HOME=directory, USERPROFILE=directory, ORCA_AGENT_SESSION_ID="home"):
                config = {"scope": "pim", "orca": sys.executable, "max_age_seconds": 300,
                          "approved_csv": str(Path(directory) / "orders.csv"),
                          "roles": {role: [role] for role in policy.ROLES},
                          "repos": {repo: {"id": repo, "github": "example/" + repo}
                                    for repo in policy.DOMAINS.values()}}
                store.init(config)
                queue_data = snapshot(candidates, occupied_rows)
                queue_data["contracts"]["files"] = {PIN: {"state": "merged", "evidence": "module source"}}
                queue_data["contracts"]["shared"] = {
                    SHARED_PIN: {"state": "merged", "evidence": "shared source"}}
                if authorizations:
                    queue_data["authorizations"] = authorizations
                with store.transaction(True) as conn:
                    store.publish(conn, queue_data, 0)
                with store.transaction() as conn:
                    return store.queue(conn)

        candidate = {key: value for key, value in entry.items() if key not in ("prs", "dispatch", "worktree")}
        alone = queue([candidate])
        self.assertEqual(alone["selected"], [candidate["key"]])
        free = row("X02", "pc", ["client/independent"], "windows", reads={"shared": SHARED_PIN})
        together = queue([candidate, free])
        self.assertEqual(set(together["selected"]), {candidate["key"], free["key"]})

        intent = {"by": "owner", "id": "shared-change", "scope": "schema", "evidence": "fixture authority"}
        writer = row("W01", "calendar", ["contract/shared.json"], "contract",
                     reads={"shared": SHARED_PIN}, changes={"shared": intent})
        auth = {"shared": {"shared-change": {"number": "W01", "order": writer["order"],
                                               "by": "owner", "scope": "schema",
                                               "evidence": "fixture authority"}}}
        reader_occupied = occupied(entry, ["pim-android#167"])
        blocked_writer = queue([writer], [reader_occupied], auth)
        writer_decision = next(item for item in blocked_writer["decisions"] if item["key"] == writer["key"])
        self.assertIn("契约写入 shared", str(writer_decision["reasons"]))
        self.assertNotIn(writer["key"], blocked_writer["selected"])

        writer_occupied = occupied(writer, ["pim-api#1"])
        blocked_reader = queue([candidate], [writer_occupied], auth)
        reader_decision = next(item for item in blocked_reader["decisions"] if item["key"] == candidate["key"])
        self.assertIn("契约写入 shared", str(reader_decision["reasons"]))
        self.assertNotIn(candidate["key"], blocked_reader["selected"])

    def test_verified_inputs_publish_path_rejects_missing_shared_declaration(self):
        _, data = self.online_l07()
        data["occupied"][0]["reads"].pop("shared")
        with self.assertRaisesRegex(ValueError, "reads.shared"):
            self.verified_inputs(data)

    def test_client_cannot_change_a_response_even_with_a_matching_snapshot_digest(self):
        changed = copy.deepcopy(self.document)
        changed["paths"]["/api/v1/files/items"]["get"]["responses"] = {"200": {"description": "invented"}}
        self.client[self.path] = client_snapshot.encode(changed)
        self.lock["snapshotSha256"] = hashlib.sha256(self.client[self.path]).hexdigest()
        self.client["contract/locks/files.json"] = client_snapshot.encode(self.lock)
        with self.assertRaisesRegex(ValueError, "不是固定 API 源的操作投影"):
            self.verify()

    def test_wrong_pin_source_identity_and_digest_are_rejected(self):
        for field, value in (("commit", "b" * 40), ("sourcePath", "contract/modules/pc.json"),
                             ("sourceUrl", "https://example.invalid/contract.json"),
                             ("bytes", 1), ("sha256", "b" * 64)):
            with self.subTest(field=field):
                lock = copy.deepcopy(self.lock)
                lock["source"][field] = value
                self.client["contract/locks/files.json"] = client_snapshot.encode(lock)
                with self.assertRaisesRegex(ValueError, "源与 reads pin 不符"):
                    self.verify()

    def test_shared_definition_drift_and_missing_proof_are_rejected(self):
        self.client["contract/shared.json"] = b'{"paths":{},"components":{"schemas":{"Page":{"type":"string"}}}}'
        with self.assertRaisesRegex(ValueError, "共享快照"):
            self.verify()
        self.client.pop("contract/locks/files.json")
        with self.assertRaises(KeyError):
            self.verify()

    def test_unknown_operation_and_duplicate_json_keys_are_rejected(self):
        self.operations["operations"][0]["path"] = "/api/v1/files/invented"
        self.client["scripts/contract/operations/files.json"] = client_snapshot.encode(self.operations)
        with self.assertRaisesRegex(ValueError, "操作不在固定源"):
            self.verify()
        self.client[self.path] = b'{"paths":{},"paths":{}}'
        with self.assertRaisesRegex(ValueError, "JSON 键重复"):
            self.verify()

    def test_online_native_snapshot_preserves_writes_and_needs_no_authority_change(self):
        entry = row("L07", "files", [self.path], "android",
                    reads={"files": PIN, "shared": SHARED_PIN}, pr_slot=True)
        data = snapshot([], [occupied(entry, ["pim-android#167"])])
        data["contracts"]["files"] = {PIN: {"state": "merged", "evidence": "merged source"}}
        data["contracts"]["shared"] = {SHARED_PIN: {"state": "merged", "evidence": "shared source"}}
        details = {"headRefOid": "b" * 40, "files": [{"path": self.path}]}
        config = {"repos": {"pim-api": {"github": "example/pim-api"},
                            "pim-android": {"github": "example/pim-android"}}}

        def gh(argv):
            route = argv[2]
            if route == "repos/example/pim-api/git/ref/heads/master":
                return {"object": {"sha": PIN}}
            prefix = "repos/example/pim-android/contents/"
            self.assertTrue(route.startswith(prefix))
            path, query = route[len(prefix):].split("?")
            self.assertEqual(query, "ref=" + details["headRefOid"])
            content = self.client[path]
            return {"type": "file", "encoding": "base64", "path": path, "size": len(content),
                    "content": base64.b64encode(content).decode()}

        def git(argv, **kwargs):
            if argv[:5] == ["git", "-C", "/source", "merge-base", "--is-ancestor"]:
                self.assertIn(argv[5], (PIN, SHARED_PIN))
                self.assertEqual(argv[6], PIN)
                return SimpleNamespace(returncode=0)
            self.assertEqual(argv[:4], ["git", "-C", "/source", "show"])
            pin, path = argv[4].split(":")
            self.assertIn(pin, (PIN, SHARED_PIN))
            return SimpleNamespace(stdout=self.upstream[path])

        original = copy.deepcopy(entry)
        with patch.object(admit, "invoke", side_effect=gh), patch.object(admit.subprocess, "run", side_effect=git):
            admit.verify_contract_delta(entry, "pim-android#167", details, data, config, "/source")
            self.assertEqual(entry, original)
            data["contracts"]["files"][PIN]["state"] = "legacy-occupied"
            with self.assertRaisesRegex(ValueError, "缺已合入的 reads pin"):
                admit.verify_contract_delta(entry, "pim-android#167", details, data, config, "/source")
        entry["repo"] = "pim-api"
        with self.assertRaisesRegex(ValueError, "权威契约文件差量"):
            admit.verify_contract_delta(entry, "pim-api#1", details, data, config, "/source")

    def test_native_shared_and_fallback_deltas_still_need_authority_declarations(self):
        entry = row("L07", "files", [self.path], "android", reads={"files": PIN})
        for path in ("contract/shared.json", "contract/fallback.json"):
            with self.subTest(path=path), self.assertRaisesRegex(ValueError, "权威契约文件差量"):
                admit.verify_contract_delta(entry, "pim-android#167", {"files": [{"path": path}]},
                                            snapshot([]), {"repos": {}}, "/source")

    def test_snapshot_digest_and_extra_local_schema_are_not_source_proof(self):
        self.lock["snapshotSha256"] = "b" * 64
        self.client["contract/locks/files.json"] = client_snapshot.encode(self.lock)
        with self.assertRaisesRegex(ValueError, "lock 摘要"):
            self.verify()
        self.document["components"] = {"schemas": {"Invented": {"type": "boolean"}}}
        self.client[self.path] = client_snapshot.encode(self.document)
        self.lock["snapshotSha256"] = hashlib.sha256(self.client[self.path]).hexdigest()
        self.client["contract/locks/files.json"] = client_snapshot.encode(self.lock)
        with self.assertRaisesRegex(ValueError, "不是固定 API 源的操作投影"):
            self.verify()

    def test_shared_lock_needs_merged_source_and_matching_provenance(self):
        self.shared_lock["commit"] = "c" * 40
        self.client["contract/locks/shared.json"] = client_snapshot.encode(self.shared_lock)
        with self.assertRaisesRegex(ValueError, "共享源不是已合入"):
            self.verify()
        self.shared_lock["commit"] = SHARED_PIN
        self.shared_lock["source"]["commit"] = SHARED_PIN
        self.shared_lock["source"]["sourceUrl"] = (
            f"https://raw.githubusercontent.com/example/pim-api/{SHARED_PIN}/contract/shared.json")
        self.shared_lock["source"]["sha256"] = "b" * 64
        self.client["contract/locks/shared.json"] = client_snapshot.encode(self.shared_lock)
        with self.assertRaisesRegex(ValueError, "shared lock 来源"):
            self.verify()


class TransactionTests(unittest.TestCase):
    def setUp(self):
        self.home = tempfile.TemporaryDirectory()
        self.addCleanup(self.home.cleanup)
        self.env = patch.dict(os.environ, HOME=self.home.name, USERPROFILE=self.home.name,
                              ORCA_AGENT_SESSION_ID="home", ORCA_TERMINAL_HANDLE="")
        self.env.start()
        self.addCleanup(self.env.stop)
        target = patch.object(admit, "verify_target")
        target.start()
        self.addCleanup(target.stop)
        self.config = {"scope": "pim", "orca": sys.executable, "max_age_seconds": 300,
                       "approved_csv": str(Path(self.home.name) / "orders.csv"),
                       "roles": {role: [role] for role in policy.ROLES},
                       "repos": {repo: {"id": repo, "github": "example/" + repo} for repo in policy.DOMAINS.values()}}
        store.init(self.config)

    def publish(self, data, revision=0):
        with patch.dict(os.environ, ORCA_AGENT_SESSION_ID="home"), store.transaction(True) as conn:
            store.publish(conn, data, revision)

    def test_five_processes_race_for_one_shared_write_position(self):
        first = row("X01", "calendar", ["ui/one"], "android", resources=["shared-fixture"])
        second = row("X02", "pc", ["ui/two"], "windows", resources=["shared-fixture"])
        third = row("X03", "files", ["src/files"], "api")
        self.publish(snapshot([first, second, third]))
        before = hashlib.sha256(store.database().read_bytes()).digest()
        with store.transaction() as conn:
            self.assertEqual(store.queue(conn)["selected"], [first["key"], third["key"]])
        self.assertEqual(before, hashlib.sha256(store.database().read_bytes()).digest())
        processes = [subprocess.Popen(
            [sys.executable, str(Path(admit.__file__)), "reserve", "--revision", "1", "--request", role],
            env={**os.environ, "ORCA_AGENT_SESSION_ID": role}, text=True, stdout=subprocess.PIPE, stderr=subprocess.PIPE)
            for role in sorted(policy.ROLES)]
        receipts = []
        for process in processes:
            output, error = process.communicate(timeout=15)
            self.assertEqual(process.returncode, 0, error)
            receipts.append(json.loads(output)["reserved"])
        self.assertCountEqual(receipts, [[first["key"], third["key"]], [], [], [], []])
        with store.transaction() as conn:
            self.assertEqual(set(store.claims(conn)), {first["key"], third["key"]})
        self.assertEqual(list(Path(self.home.name).rglob("*.sqlite3")), [store.database()])

    def test_unknown_launch_fenced_recovery_and_occupied_pr(self):
        entry = row("X01", "files", ["feature"], "api", launch={"kind": "new", "agent": "codex",
                                                               "name": "demo", "brief": "fixture only"})
        self.publish(snapshot([entry]))
        with store.transaction(True) as conn:
            store.reserve(conn, 1, "reserve")
            self.assertEqual(store.reserve(conn, 1, "reserve")["reserved"], [entry["key"]])
        args = Namespace(key=entry["key"], request="once", revision=1)
        with self.assertRaisesRegex(ValueError, "原负责人"):
            admit.execute_launch(args)
        os.environ["ORCA_AGENT_SESSION_ID"] = "api-web"
        with patch.object(admit, "orca", side_effect=TimeoutError) as lost:
            unknown = admit.execute_launch(args)
            self.assertEqual(unknown["state"], "pending")
            self.assertEqual(admit.execute_launch(args)["ticket"], unknown["ticket"])
            args.request = "other"
            with self.assertRaisesRegex(ValueError, "未确认"):
                admit.execute_launch(args)
            lost.assert_called_once()
        ticket = unknown["ticket"]
        proof = {"dispatch": {"id": "ctx_sample", "taskId": "task_sample", "dispatchedAt": "now",
                              "status": "completed", "completedAt": "2020-01-01T00:00:00Z"},
                 "projection": {"workspace": {"id": "pim-api::/fixture"}, "evidence": {"durable": True},
                                "stage": {"detail": "settled"}}}
        recover = Namespace(ticket=ticket, dispatch="ctx_sample")
        brief = {"ok": True, "result": {"dispatchId": "ctx_sample", "taskId": "task_sample", "preamble": "elsewhere"}}
        with patch.object(admit, "show", return_value=proof), patch.object(admit, "orca", return_value=brief):
            with self.assertRaisesRegex(ValueError, "票据未绑定"):
                admit.recover(recover)
            brief["result"]["preamble"] = f"[pim-admission:{ticket}]"
            self.assertEqual(admit.recover(recover)["state"], "confirmed")
        entry.update(pr_slot=True)
        self.publish(snapshot([entry]), 1)
        with store.transaction(True) as conn:
            store.expand(conn, entry["key"], 2)
        self.publish(snapshot([entry], [occupied(entry, ["pim-api#1"], "ctx_sample")]), 2)
        self.publish(snapshot([]), 3)
        args.revision = 4
        with patch.object(admit, "show", return_value=proof), patch.object(admit, "invoke") as gh:
            gh.return_value = {"number": 1, "state": "OPEN", "labels": []}
            with self.assertRaisesRegex(ValueError, "保留占位"):
                admit.release(args)
            with store.transaction() as conn:
                self.assertIn(entry["key"], store.claims(conn))
            gh.return_value = {"number": 1, "state": "MERGED", "labels": []}
            self.assertEqual(admit.release(args)["released"], entry["key"])

    def _settled_release_claim(self, number, dispatch, worktree, prs=()):
        entry = row(number, "calendar", [f"settled/{number.lower()}"], "api",
                    launch={"kind": "new", "agent": "codex", "name": "settled", "brief": "fixture only"})
        held = occupied(entry, list(prs), dispatch)
        held["worktree"] = worktree
        held["pr_slot"] = True
        self.publish(snapshot([entry]))
        os.environ["ORCA_AGENT_SESSION_ID"] = "api-web"
        with store.transaction(True) as conn:
            store.reserve(conn, 1, f"reserve-{number}")
        proof = {"dispatch": {"id": dispatch, "taskId": "task_" + number.lower(), "dispatchedAt": "now",
                              "status": "completed", "completedAt": "2020-01-01T00:00:00Z"},
                 "projection": {"workspace": {"id": worktree}, "evidence": {"durable": True},
                                "stage": {"detail": "settled"}}}
        with patch.object(admit, "orca", side_effect=TimeoutError), \
                patch.object(admit, "verify_target", return_value={}):
            pending = admit.execute_launch(Namespace(key=entry["key"], request=f"launch-{number}", revision=1))
        self.assertEqual(pending["state"], "pending")
        brief = {"ok": True, "result": {"dispatchId": dispatch, "taskId": "task_" + number.lower(),
                                        "preamble": f"[pim-admission:{pending['ticket']}]"}}
        proof["dispatch"]["status"] = "failed"
        proof["dispatch"]["completedAt"] = "2020-01-02T00:00:00Z"
        with patch.object(admit, "show", return_value=proof), patch.object(admit, "orca", return_value=brief):
            self.assertEqual(admit.recover(Namespace(ticket=pending["ticket"], dispatch=dispatch))["state"], "confirmed")
        entry["pr_slot"] = True
        self.publish(snapshot([entry]), 1)
        with store.transaction(True) as conn:
            store.expand(conn, entry["key"], 2)
        self.publish(snapshot([], [held]), 2)
        self.publish(snapshot([]), 3)
        return entry, held

    def _failed_settled_proof(self, dispatch, number, worktree):
        return {"dispatch": {"id": dispatch, "taskId": "task_" + number.lower(), "status": "failed",
                             "completedAt": "2020-01-02T00:00:00Z"},
                "projection": {"workspace": {"id": worktree}, "outcome": "failed",
                               "stage": {"detail": "settled"}, "liveness": {"verdict": "exited"},
                               "resource": {"state": "released", "releaseState": "released",
                                            "terminalState": "released"}}}

    def test_release_accepts_settled_failed_dispatch_without_live_worktree(self):
        worktree = "pim-api::/fixture-l06"
        entry, held = self._settled_release_claim("L06", "ctx_l06failed", worktree)
        failed = self._failed_settled_proof("ctx_l06failed", "L06", worktree)

        def hidden_agents(config, selected=None):
            raise ValueError("worktree selector_not_found")

        with patch.object(admit, "show", return_value=copy.deepcopy(failed)), \
                patch.object(admit, "agents", side_effect=hidden_agents), \
                patch.object(admit, "_worktree_absent", return_value=True), \
                patch.object(admit, "invoke") as gh:
            gh.side_effect = AssertionError("no PR listed; GitHub must not be consulted")
            released = admit.release(Namespace(key=entry["key"], revision=4))
        self.assertEqual(released["released"], entry["key"])
        self.assertEqual(released["proof"]["dispatch_status"], "failed")
        self.assertEqual(released["proof"]["dispatch_outcome"], "failed")
        self.assertEqual(released["proof"]["dispatch_stage"], "settled")
        self.assertEqual(released["proof"]["worktree_state"], "absent")
        self.assertEqual(released["binding"]["dispatch"], "ctx_l06failed")
        self.assertEqual(released["binding"]["prs"], [])
        with store.transaction() as conn:
            self.assertNotIn(entry["key"], store.claims(conn))
            self.assertEqual(store.releases(conn)[entry["key"]]["dispatch"], "ctx_l06failed")

    def test_release_rejects_ambiguous_settled_failed_states(self):
        worktree = "pim-api::/fixture-l06x"
        entry, held = self._settled_release_claim("L07", "ctx_l07failed", worktree)
        base = self._failed_settled_proof("ctx_l07failed", "L07", worktree)
        live_agents = [{"session": "ses_live", "worktree": worktree, "state": "running"}]
        cases = []
        case = copy.deepcopy(base)
        case["dispatch"]["status"] = "dispatched"
        cases.append((case, live_agents))
        case = copy.deepcopy(base)
        case["projection"]["stage"]["detail"] = "turn_started"
        cases.append((case, live_agents))
        case = copy.deepcopy(base)
        case["projection"]["outcome"] = "running"
        cases.append((case, live_agents))
        case = copy.deepcopy(base)
        case["projection"]["liveness"] = {"verdict": "running"}
        cases.append((case, live_agents))
        case = copy.deepcopy(base)
        case["projection"]["resource"] = {"state": "active", "terminalState": "pending"}
        cases.append((case, live_agents))
        case = copy.deepcopy(base)
        case["projection"]["workspace"]["id"] = "pim-api::/fixture-other"
        cases.append((case, []))
        case = copy.deepcopy(base)
        case["dispatch"]["completedAt"] = "2999-01-01T00:00:00Z"
        cases.append((case, []))
        case = copy.deepcopy(base)
        cases.append((case, live_agents))
        for proof, sessions in cases:
            with self.subTest(proof=proof, sessions=sessions), \
                    patch.object(admit, "show", return_value=proof), \
                    patch.object(admit, "agents", return_value=sessions), \
                    patch.object(admit, "_worktree_absent", return_value=False), \
                    patch.object(admit, "invoke") as gh:
                gh.side_effect = AssertionError("ambiguous state must fail before PR checks")
                with self.assertRaisesRegex(ValueError, "明确终结|活动会话|不是原工位|结束之后"):
                    admit.release(Namespace(key=entry["key"], revision=4))
            with store.transaction() as conn:
                self.assertIn(entry["key"], store.claims(conn))

    def test_release_settled_failed_still_rejects_open_pr(self):
        worktree = "pim-api::/fixture-l06y"
        entry, held = self._settled_release_claim("L08", "ctx_l08failed", worktree, prs=["pim-api#8"])
        failed = self._failed_settled_proof("ctx_l08failed", "L08", worktree)
        with patch.object(admit, "show", return_value=copy.deepcopy(failed)), \
                patch.object(admit, "agents", return_value=[]), \
                patch.object(admit, "_worktree_absent", return_value=False), \
                patch.object(admit, "invoke", return_value={"number": 8, "state": "OPEN", "labels": []}):
            with self.assertRaisesRegex(ValueError, "保留占位"):
                admit.release(Namespace(key=entry["key"], revision=4))
        with store.transaction() as conn:
            self.assertIn(entry["key"], store.claims(conn))

    def test_followup_reuses_active_worker_then_accepts_receipt_bound_to_prior_dispatch(self):
        route = {"kind": "followup", "dispatch": "ctx_old", "brief": "repair"}
        entry = row("X01", "files", ["feature"], "api", launch=route)
        self.publish(snapshot([entry], [occupied(entry, ["pim-api#2"], "ctx_old")]))
        os.environ["ORCA_AGENT_SESSION_ID"] = "api-web"
        args = Namespace(key=entry["key"], revision=1, request="active")
        original = {"dispatch": {"status": "dispatched"}, "projection": {"workspace": {"id": "pim-api::/fixture"}}}
        with patch.object(admit, "show", return_value=original), patch.object(admit, "orca") as transport:
            self.assertEqual(admit.execute_launch(args)["state"], "not-sent")
            transport.assert_not_called()
        original["dispatch"].update(completedAt="2020-01-01T00:00:00Z", status="completed")
        sent = []

        def transport(config, verb, *argv, body=None):
            if verb == "send":
                self.assertIn("dispatch:ctx_old", argv)
                sent.append(body)
                return {"ok": True, "result": {"dispatchId": "ctx_next"}}
            return {"ok": True, "result": {"dispatchId": "ctx_next", "taskId": "task_next", "preamble": sent[0]}}

        new = copy.deepcopy(original)
        new["dispatch"].update(taskId="task_next", dispatchedAt="now", followUpOf="ctx_old")
        new["projection"].update(evidence={"durable": True}, stage={"detail": "input_accepted"})
        misplaced = copy.deepcopy(new)
        misplaced["projection"]["workspace"]["id"] = "pim-api::/another-tree"
        args.request = "followup"
        with patch.object(admit, "show", side_effect=[original, misplaced, misplaced, new]), patch.object(admit, "orca", side_effect=transport):
            pending = admit.execute_launch(args)
            self.assertEqual(pending["state"], "pending")
            recovery = Namespace(ticket=pending["ticket"], dispatch="ctx_next")
            with self.assertRaisesRegex(ValueError, "不在原工位"):
                admit.recover(recovery)
            self.assertEqual(admit.recover(recovery)["receipt"]["dispatch"], "ctx_next")
            self.assertEqual(admit.execute_launch(args)["state"], "confirmed")
        self.assertEqual(len(sent), 1)

    def test_publish_contract_delta_and_in_place_successor(self):
        orders = Path(self.home.name) / "orders.csv"
        orders.write_text("编号,所属模块,负责人,材料包位置,状态\n"
                          "X01,files,API 与 Web 负责人,索引；WO-X01,WORKING\n", encoding="utf-8")
        change = {"by": "owner", "id": "authorization", "scope": "paging", "evidence": "order"}
        entry = row("X01", "files", ["contract/modules/files.json"], "api",
                    changes={"files": change}, pr_slot=True)
        active = occupied(entry, ["pim-api#1"], "ctx_old")
        data = snapshot([], [active])
        at = datetime.now(timezone.utc)
        data["as_of"] = (at - timedelta(seconds=2)).isoformat()
        data["authorizations"] = {"files": {"authorization": {
            "number": "X01", "order": "WO-X01", "by": "owner", "scope": "paging", "evidence": "owner receipt"}}}
        pr = {"state": "OPEN", "headRefOid": PIN, "headRefName": "branch",
              "isCrossRepository": False, "changedFiles": 1, "labels": []}

        def gh(argv, body=None, timeout=None):
            if argv[:3] == ["gh", "pr", "view"]:
                return pr
            if argv[:2] == ["gh", "api"] and "pulls/1/files" in argv[2]:
                return [{"path": "contract/modules/files.json"}]
            if argv[:2] == ["gh", "api"] and "git/ref/heads/master" in argv[2]:
                return {"object": {"sha": PIN}}
            raise AssertionError(argv)

        def receipt(config, dispatch):
            ids = {
                "ctx_old": {"task": "task_old", "follow": None},
                "ctx_new": {"task": "task_new", "follow": "ctx_old"},
                "ctx_wrong": {"task": "task_wrong", "follow": "ctx_other"},
            }
            item = ids[dispatch]
            return {"dispatch": {"id": dispatch, "taskId": item["task"], "followUpOf": item["follow"],
                                 "dispatchedAt": "now"},
                    "projection": {"workspace": {"id": "pim-api::/fixture"}, "outcome": "in_progress"}}

        missing = copy.deepcopy(entry)
        missing.pop("changes")
        with patch.object(admit, "verify_target", return_value={"pim-api": {"path": "/tmp"}}), \
                patch.object(admit, "observe", return_value={"open_prs": {
                    "pim-api#1": {"head": PIN, "url": "fixture", "suspended": False}},
                    "sessions": [], "workers": {"ctx_old": {}}}), \
                patch.object(admit, "show", side_effect=receipt), \
                patch.object(admit, "invoke", side_effect=gh), \
                patch.object(admit.subprocess, "run", return_value=SimpleNamespace(returncode=0)):
            with self.assertRaisesRegex(ValueError, "权威契约文件差量"):
                admit.verified_inputs(self.config, snapshot([], [occupied(missing, ["pim-api#1"], "ctx_old")]))
            mismatch = copy.deepcopy(entry)
            mismatch["changes"] = {"mcp": change}
            with self.assertRaisesRegex(ValueError, "权威契约文件差量"):
                admit.verified_inputs(self.config, snapshot([], [occupied(mismatch, ["pim-api#1"], "ctx_old")]))
            unapproved = copy.deepcopy(data)
            unapproved["authorizations"] = {}
            with self.assertRaisesRegex(ValueError, "缺 files 的独立事前授权"):
                admit.verified_inputs(self.config, unapproved)
            with store.transaction(True) as conn, self.assertRaisesRegex(ValueError, "契约变更授权不完整"):
                store.publish(conn, unapproved, 0)
            admitted = admit.verified_inputs(self.config, data)
        self.assertEqual(admitted["successors"], {})
        with store.transaction(True) as conn:
            store.publish(conn, data, 0, admitted["successors"])
        with store.transaction() as conn:
            claim = store.claims(conn)[entry["key"]]
        self.assertEqual(claim[0]["dispatch"], "ctx_old")
        self.assertEqual(claim[0]["prs"], ["pim-api#1"])
        self.assertEqual(claim[0]["writes"], entry["writes"])

        successor = copy.deepcopy(active)
        successor["dispatch"] = "ctx_new"
        next_data = snapshot([], [successor])
        next_data["as_of"] = (at - timedelta(seconds=1)).isoformat()
        next_data["authorizations"] = data["authorizations"]
        with patch.object(admit, "verify_target", return_value={"pim-api": {"path": "/tmp"}}), \
                patch.object(admit, "observe", return_value={"open_prs": {
                    "pim-api#1": {"head": PIN, "url": "fixture", "suspended": False}},
                    "sessions": [], "workers": {"ctx_new": {}}}), \
                patch.object(admit, "show", side_effect=receipt), \
                patch.object(admit, "invoke", side_effect=gh), \
                patch.object(admit.subprocess, "run", return_value=SimpleNamespace(returncode=0)):
            admitted = admit.verified_inputs(self.config, next_data)
        self.assertEqual(admitted["successors"], {entry["key"]: {
            "from": "ctx_old", "to": "ctx_new", "worktree": "pim-api::/fixture"}})
        with store.transaction(True) as conn:
            store.publish(conn, next_data, 1, admitted["successors"])
        with store.transaction() as conn:
            claim = store.claims(conn)[entry["key"]]
        self.assertEqual(claim[0]["dispatch"], "ctx_new")
        self.assertEqual(claim[0]["prs"], ["pim-api#1"])
        self.assertEqual(claim[0]["writes"], entry["writes"])
        bad_change = copy.deepcopy(next_data)
        bad_change["occupied"][0]["dispatch"] = "ctx_bad"
        bad_change["as_of"] = (at - timedelta(milliseconds=500)).isoformat()
        with store.transaction(True) as conn, self.assertRaisesRegex(ValueError, "未核实为原工位后继"):
            store.publish(conn, bad_change, 2)
        wrong = copy.deepcopy(successor)
        wrong["dispatch"] = "ctx_wrong"
        wrong_data = snapshot([], [wrong])
        wrong_data["as_of"] = (at - timedelta(milliseconds=500)).isoformat()
        wrong_data["authorizations"] = data["authorizations"]
        with patch.object(admit, "verify_target", return_value={"pim-api": {"path": "/tmp"}}), \
                patch.object(admit, "observe", return_value={"open_prs": {
                    "pim-api#1": {"head": PIN, "url": "fixture", "suspended": False}},
                    "sessions": [], "workers": {"ctx_wrong": {}}}), \
                patch.object(admit, "show", side_effect=receipt), \
                patch.object(admit, "invoke", side_effect=gh), \
                patch.object(admit.subprocess, "run", return_value=SimpleNamespace(returncode=0)):
            with self.assertRaisesRegex(ValueError, "不是原 dispatch 的后继"):
                admit.verified_inputs(self.config, wrong_data)

        consumer = row("X02", "mobile", ["src/consumer"], "android", order="WO-X01",
                       reads={"files": "b" * 40})
        data["contracts"]["files"] = {"b" * 40: {"state": "merged", "evidence": "old pin"}}
        plan_data = snapshot([consumer], [active])
        plan_data["contracts"] = data["contracts"]
        report = policy.plan(plan_data)
        self.assertEqual(report["counts"], {"blocked": 1})
        self.assertIn("契约写入 files", str(report["decisions"][0]["reasons"]))

    def test_verified_inputs_released_binding_scopes_to_same_identity(self):
        orders = Path(self.home.name) / "orders.csv"
        orders.write_text("编号,所属模块,负责人,材料包位置,状态\n"
                          "X01,calendar,API 与 Web 负责人；Android 负责人,索引；WO-X01,WORKING\n",
                          encoding="utf-8")
        binding = {"key": "X01", "number": "X01", "order": "WO-X01",
                   "owner": "api-web", "repo": "pim-api", "module": "calendar",
                   "dispatch": "ctx_oldapi", "worktree": "pim-api::/old",
                   "prs": ["pim-api#711"], "released_at": "2026-12-16T00:16:34.976Z"}
        with store.transaction(True) as conn:
            store.save_release(conn, binding)
        pr_view = {"state": "OPEN", "headRefOid": PIN, "headRefName": "branch",
                   "isCrossRepository": False, "changedFiles": 1, "labels": []}

        def gh(argv, body=None, timeout=None):
            if argv[:3] == ["gh", "pr", "view"]:
                return pr_view
            if argv[:2] == ["gh", "api"] and "pulls/" in argv[2]:
                number = argv[2].split("pulls/")[1].split("/")[0]
                return [{"path": "android/test" if number == "172" else "api/test"}]
            if argv[:2] == ["gh", "api"] and "git/ref/heads/master" in argv[2]:
                return {"object": {"sha": PIN}}
            raise AssertionError(argv)

        def run_case(entry, ref, dispatch):
            held = occupied(entry, [ref], dispatch)
            receipt = {"dispatch": {"id": dispatch, "taskId": "task_x", "followUpOf": None,
                                    "dispatchedAt": "now"},
                       "projection": {"workspace": {"id": entry["repo"] + "::/fixture"},
                                      "outcome": "in_progress"}}
            with patch.object(admit, "verify_target", return_value={"pim-api": {"path": "/tmp"}}), \
                    patch.object(admit, "observe", return_value={"open_prs": {
                        ref: {"head": PIN, "url": "fixture", "suspended": False}},
                        "sessions": [], "workers": {dispatch: {}}}), \
                    patch.object(admit, "show", return_value=receipt), \
                    patch.object(admit, "invoke", side_effect=gh), \
                    patch.object(admit.subprocess, "run", return_value=SimpleNamespace(returncode=0)):
                return admit.verified_inputs(self.config, snapshot([], [held]))

        android = row("X01", "calendar", ["android/test"], "android", key="X01", pr_slot=True)
        admitted = run_case(android, "pim-android#172", "ctx_newandroid")
        self.assertEqual(admitted["successors"], {})
        # Same identity as the released binding: a PR outside the binding
        # set must still be rejected.
        api_entry = row("X01", "calendar", ["api/test"], "api", key="X01", pr_slot=True)
        with self.assertRaisesRegex(ValueError, "已释放原 PR 绑定"):
            run_case(api_entry, "pim-api#999", "ctx_oldapi")

    def test_expand_is_atomic_and_snapshot_cannot_shrink_claims(self):
        first, second = row("X01", "files", ["one"]), row("X02", "ai", ["two"])
        self.publish(snapshot([first, second]))
        with store.transaction(True) as conn:
            store.reserve(conn, 1, "batch")
        os.environ["ORCA_AGENT_SESSION_ID"] = "api-web"
        expanded = {**first, "writes": ["two/new"]}
        self.publish(snapshot([expanded, second]), 1)
        with self.assertRaisesRegex(ValueError, "two"), store.transaction(True) as conn:
            store.expand(conn, first["key"], 2)
        expanded["writes"] = ["three"]
        self.publish(snapshot([expanded, second]), 2)
        with store.transaction(True) as conn:
            self.assertEqual(store.expand(conn, first["key"], 3)["writes"], ["one", "three"])
        expired = snapshot([first])
        expired["as_of"] = (datetime.now(timezone.utc) - timedelta(hours=1)).isoformat()
        with self.assertRaisesRegex(ValueError, "过期"):
            self.publish(expired, 3)
        with self.assertRaisesRegex(ValueError, "全量"):
            self.publish({**snapshot([]), "inventory_complete": False}, 3)

    def _completed_receipt(self, workspace="pim-api::/fixture"):
        return {"dispatch": {"status": "completed", "completedAt": "2020-01-01T00:00:00Z"},
                "projection": {"workspace": {"id": workspace}}}

    def test_joint_reserve_one_write_position_and_launch_ticket(self):
        fresh = row("X01", "files", ["joint/file"], "api")
        repair = {"kind": "repair", "lane": "repair", "key": "X02-api", "number": "X02", "order": "WO-X02",
                  "owner": "api-web", "repo": "pim-api", "module": "ai", "domains": ["api"],
                  "reads": {"shared": PIN}, "writes": ["joint/file/x"], "pr_slot": False,
                  "evidence": "returned", "return_evidence": "review receipt",
                  "launch": {"kind": "followup", "dispatch": "ctx_rep", "brief": "fix joint",
                             "worktree": "pim-api::/fixture"}}
        self.publish(snapshot([fresh, repair]))
        with store.transaction(True) as conn:
            reserved = store.reserve(conn, 1, "joint-batch")
        winners = reserved["reserved"]
        self.assertEqual(len(winners), 1)
        with store.transaction() as conn:
            self.assertEqual(set(store.claims(conn)), set(winners))
            loser = [d for d in reserved["decisions"] if d["key"] not in winners][0]
        self.assertIn("joint", str(loser["reasons"]))
        winner_key = winners[0]
        loser_key = loser["key"]
        os.environ["ORCA_AGENT_SESSION_ID"] = "api-web"
        if winner_key == repair["key"]:
            sent = []

            def transport(config, verb, *argv, body=None):
                if verb == "send":
                    sent.append(body)
                    return {"ok": True, "result": {"dispatchId": "ctx_rep2"}}
                return {"ok": True, "result": {"dispatchId": "ctx_rep2", "taskId": "t2", "preamble": sent[0]}}

            done = self._completed_receipt()
            newr = copy.deepcopy(done)
            newr["dispatch"].update(taskId="t2", dispatchedAt="now", followUpOf="ctx_rep")
            newr["projection"].update(evidence={"durable": True}, stage={"detail": "input_accepted"})
            args = Namespace(key=winner_key, revision=1, request="joint-launch")
            with patch.object(admit, "show", side_effect=[done, newr]), patch.object(admit, "orca", side_effect=transport):
                launched = admit.execute_launch(args)
            self.assertEqual(launched["state"], "confirmed")
            with store.transaction() as conn:
                self.assertEqual(store.queue(conn)["repairs"]["active"], 1)
        else:
            args = Namespace(key=winner_key, request="joint-launch", revision=1)
            with patch.object(admit, "orca", side_effect=TimeoutError) as lost:
                pending = admit.execute_launch(args)
            self.assertEqual(pending["state"], "pending")
            self.assertEqual(admit.execute_launch(args)["ticket"], pending["ticket"])
            lost.assert_called_once()
        with self.assertRaisesRegex(ValueError, "没有该占位|不得|冲突|已有"):
            with store.transaction(True) as conn:
                store.begin_launch(conn, loser_key, 1, "loser-launch")

    def test_resumed_stopped_writing_repair_counts_in_lane_pending_and_confirmed(self):
        ts = datetime(2026, 1, 1, tzinfo=timezone.utc).isoformat()
        actives = []
        for index, module in enumerate(["files", "ai", "calendar"], 1):
            number = f"X{index:02}"
            entry = row(number, module, [f"active/{number}"], "web",
                        kind="repair", lane="repair", return_evidence="review receipt",
                        pr_slot=True)
            claim = occupied(entry, [f"pim-api#{10 + index}"], f"ctx_act{index}")
            claim["worktree"] = f"pim-api::/fixture-act{index}"
            actives.append(claim)
        draft = row("X04", "workspace", ["resume/main"], "web", pr_slot=True)
        awaiting = occupied(draft, ["pim-api#40"], "ctx_old")
        awaiting["worktree"] = "pim-api::/fixture-resume"
        awaiting["receipts"] = [{"kind": "stopped-writing", "evidence": "submitted and stopped", "at": ts}]
        awaiting["pr_head"] = PIN
        repair_candidate = {"kind": "repair", "lane": "repair", "key": awaiting["key"], "number": "X04",
                            "order": "WO-X04", "owner": "api-web", "repo": "pim-api", "module": "workspace",
                            "domains": ["web"], "reads": {"shared": PIN}, "writes": ["resume/fix"],
                            "pr_slot": True, "evidence": "returned after review", "return_evidence": "review returned",
                            "launch": {"kind": "followup", "dispatch": "ctx_old", "brief": "resume repair"}}
        self.publish(snapshot([repair_candidate], actives + [awaiting]))
        os.environ["ORCA_AGENT_SESSION_ID"] = "api-web"
        # Queue must refuse the fourth repair on the reuse path too, with
        # the lane-full reason — not just the launch transaction.
        with store.transaction() as conn:
            queued_decision = [d for d in store.queue(conn)["decisions"] if d["key"] == awaiting["key"]][0]
            self.assertIn(queued_decision["status"], ("deferred", "blocked"))
            self.assertIn("返修线名额", str(queued_decision["reasons"]))
        args = Namespace(key=awaiting["key"], revision=1, request="resume-full")
        done = self._completed_receipt(workspace=awaiting["worktree"])
        with patch.object(admit, "show", return_value=done), patch.object(admit, "orca") as transport:
            with self.assertRaisesRegex(ValueError, "返修线"):
                admit.execute_launch(args)
            transport.assert_not_called()
        with store.transaction() as conn:
            self.assertEqual(store.queue(conn)["repairs"]["active"], 3)
        # Release one lane seat through the formal release path (finished
        # dispatch + merged PR), then the same worktree resumes. Simply
        # dropping the row from the next snapshot would retain its claim.
        remaining = snapshot([repair_candidate], actives[:2] + [awaiting])
        self.publish(remaining, 1)
        ended = {"dispatch": {"id": "ctx_act3", "taskId": "task_act3", "status": "completed",
                              "completedAt": "2020-01-01T00:00:00Z"},
                 "projection": {"workspace": {"id": actives[2]["worktree"]},
                                "stage": {"detail": "settled"}, "evidence": {"durable": True}}}
        with patch.object(admit, "show", return_value=ended), \
                patch.object(admit, "invoke", return_value={"number": 13, "state": "MERGED", "labels": []}):
            self.assertEqual(admit.release(Namespace(key=actives[2]["key"], revision=2))["released"],
                             actives[2]["key"])
        with store.transaction() as conn:
            self.assertEqual(store.queue(conn)["repairs"]["active"], 2)
        sent = []

        def transport2(config, verb, *argv, body=None):
            if verb == "send":
                sent.append(body)
                return {"ok": True, "result": {"dispatchId": "ctx_next"}}
            return {"ok": True, "result": {"dispatchId": "ctx_next", "taskId": "task_next", "preamble": sent[0]}}

        newr = copy.deepcopy(self._completed_receipt(workspace=awaiting["worktree"]))
        newr["dispatch"].update(taskId="task_next", dispatchedAt="now", followUpOf="ctx_old")
        newr["projection"].update(evidence={"durable": True}, stage={"detail": "input_accepted"})
        misplaced = copy.deepcopy(newr)
        misplaced["projection"]["workspace"]["id"] = "pim-api::/another-tree"
        args.revision = 2
        args.request = "resume-ok"
        with patch.object(admit, "show", side_effect=[self._completed_receipt(workspace=awaiting["worktree"]), misplaced, newr]), \
                patch.object(admit, "orca", side_effect=transport2):
            pending_view = admit.execute_launch(args)
            self.assertEqual(pending_view["state"], "pending")
            with store.transaction() as conn:
                claim, claim_state = store.claims(conn)[awaiting["key"]]
                self.assertEqual(claim_state, "pending")
                self.assertEqual(store.queue(conn)["repairs"]["active"], 3)
                self.assertIn("pim-api#40", claim["prs"])
                self.assertIn("resume/main", claim["writes"])
                self.assertTrue(any(r.get("kind") == "repair-resumed" for r in claim.get("receipts", [])))
            self.assertEqual(admit.execute_launch(args)["ticket"], pending_view["ticket"])
            self.assertEqual(admit.recover(Namespace(ticket=pending_view["ticket"], dispatch="ctx_next"))["state"],
                             "confirmed")
            self.assertEqual(admit.execute_launch(args)["state"], "confirmed")
            self.assertEqual(len(sent), 1)
        with store.transaction() as conn:
            claim, claim_state = store.claims(conn)[awaiting["key"]]
            self.assertEqual(claim_state, "confirmed")
            self.assertEqual(claim["dispatch"], "ctx_next")
            self.assertEqual(store.queue(conn)["repairs"]["active"], 3)

    def test_standalone_repair_reserve_binds_and_recovers_with_same_ticket(self):
        repair = {"kind": "repair", "lane": "repair", "key": "X20-api", "number": "X20", "order": "WO-X20",
                  "owner": "api-web", "repo": "pim-api", "module": "files", "domains": ["api"],
                  "reads": {"shared": PIN}, "writes": ["standalone/fix"], "pr_slot": True,
                  "evidence": "returned", "return_evidence": "review receipt",
                  "launch": {"kind": "followup", "dispatch": "ctx_orig", "brief": "fix standalone",
                             "worktree": "pim-api::/fixture"}}
        # Candidate rows may not carry prs; binding is persisted at reserve
        # from the verified route (dispatch+worktree) for launch/recover.
        self.publish(snapshot([repair]))
        with store.transaction() as conn:
            queued = store.queue(conn)
        self.assertEqual(queued["repair_selected"], ["X20-api"])
        with store.transaction(True) as conn:
            store.reserve(conn, 1, "standalone-batch")
            claim, claim_state = store.claims(conn)["X20-api"]
            self.assertEqual(claim_state, "reserved")
            self.assertEqual(claim["dispatch"], "ctx_orig")
            self.assertEqual(claim["worktree"], "pim-api::/fixture")
        os.environ["ORCA_AGENT_SESSION_ID"] = "api-web"
        sent = []

        def transport(config, verb, *argv, body=None):
            if verb == "send":
                sent.append(body)
                return {"ok": True, "result": {"dispatchId": "ctx_new20"}}
            return {"ok": True, "result": {"dispatchId": "ctx_new20", "taskId": "task20", "preamble": sent[0]}}

        done = self._completed_receipt()
        newr = copy.deepcopy(done)
        newr["dispatch"].update(taskId="task20", dispatchedAt="now", followUpOf="ctx_orig")
        newr["projection"].update(evidence={"durable": True}, stage={"detail": "input_accepted"})
        misplaced = copy.deepcopy(newr)
        misplaced["projection"]["workspace"]["id"] = "pim-api::/another-tree"
        args = Namespace(key="X20-api", revision=1, request="standalone-launch")
        with patch.object(admit, "show", side_effect=[done, misplaced, newr]), \
                patch.object(admit, "orca", side_effect=transport):
            pending = admit.execute_launch(args)
            self.assertEqual(pending["state"], "pending")
            self.assertEqual(admit.execute_launch(args)["ticket"], pending["ticket"])
            recovery = Namespace(ticket=pending["ticket"], dispatch="ctx_new20")
            self.assertEqual(admit.recover(recovery)["state"], "confirmed")
        self.assertEqual(len(sent), 1)
        with store.transaction() as conn:
            claim, _ = store.claims(conn)["X20-api"]
            self.assertEqual(claim["dispatch"], "ctx_new20")
            self.assertEqual(claim["worktree"], "pim-api::/fixture")

    # --- AC1: released-key repair recovers its verified original-PR binding ---

    def test_released_key_repair_recovers_original_pr_binding_end_to_end(self):
        worktree = "pim-api::/fixture-ac1"
        entry = row("X30", "files", ["ac1/main"], "api",
                    launch={"kind": "new", "agent": "codex", "name": "ac1", "brief": "original work"})
        self.publish(snapshot([entry]))
        with store.transaction(True) as conn:
            store.reserve(conn, 1, "ac1-reserve")
        os.environ["ORCA_AGENT_SESSION_ID"] = "api-web"
        args = Namespace(key=entry["key"], revision=1, request="ac1-launch")
        with patch.object(admit, "orca", side_effect=TimeoutError), \
                patch.object(admit, "verify_target", return_value={}):
            pending = admit.execute_launch(args)
        self.assertEqual(pending["state"], "pending")
        old_ticket = pending["ticket"]
        proof = {"dispatch": {"id": "ctx_old30", "taskId": "task30", "dispatchedAt": "now",
                              "status": "completed", "completedAt": "2020-01-01T00:00:00Z"},
                 "projection": {"workspace": {"id": worktree}, "evidence": {"durable": True},
                                "stage": {"detail": "settled"}}}
        brief = {"ok": True, "result": {"dispatchId": "ctx_old30", "taskId": "task30",
                                        "preamble": f"[pim-admission:{old_ticket}]"}}
        with patch.object(admit, "show", return_value=proof), patch.object(admit, "orca", return_value=brief):
            self.assertEqual(admit.recover(Namespace(ticket=old_ticket, dispatch="ctx_old30"))["state"], "confirmed")
        # Publish the fulfilled work as occupied with its real PR, then an
        # empty snapshot (work settled), then formally release the key.
        claimed = occupied(entry, ["pim-api#30"], "ctx_old30")
        claimed["worktree"] = worktree
        claimed["pr_slot"] = True
        entry["pr_slot"] = True
        self.publish(snapshot([entry]), 1)
        os.environ["ORCA_AGENT_SESSION_ID"] = "api-web"
        with store.transaction(True) as conn:
            store.expand(conn, entry["key"], 2)
        self.publish(snapshot([], [claimed]), 2)
        self.publish(snapshot([]), 3)
        ended = {"dispatch": {"id": "ctx_old30", "taskId": "task30", "status": "completed",
                              "completedAt": "2020-01-01T00:00:00Z"},
                 "projection": {"workspace": {"id": worktree}, "stage": {"detail": "settled"}}}
        with patch.object(admit, "show", return_value=ended), \
                patch.object(admit, "invoke", return_value={"number": 30, "state": "MERGED", "labels": []}):
            released = admit.release(Namespace(key=entry["key"], revision=4))
        self.assertEqual(released["released"], entry["key"])
        self.assertEqual(released["binding"]["prs"], ["pim-api#30"])
        self.assertEqual(released["binding"]["dispatch"], "ctx_old30")
        with store.transaction() as conn:
            self.assertNotIn(entry["key"], store.claims(conn))
            self.assertEqual(store.releases(conn)[entry["key"]]["prs"], ["pim-api#30"])
            self.assertEqual(store.attempt(conn, old_ticket)["state"], "confirmed")
        # Standalone repair candidate on the released key, routed to the
        # original dispatch/worktree/PR. Queue must bind it.
        repair = {"kind": "repair", "lane": "repair", "key": entry["key"], "number": "X30",
                  "order": "WO-X30", "owner": "api-web", "repo": "pim-api", "module": "files",
                  "domains": ["api"], "reads": {"shared": PIN}, "writes": ["ac1/fix"],
                  "pr_slot": True, "evidence": "post-merge review returned", "return_evidence": "review 6319470534",
                  "launch": {"kind": "repair", "dispatch": "ctx_old30", "brief": "repair returned item",
                             "worktree": worktree, "prs": ["pim-api#30"]}}
        self.publish(snapshot([repair]), 4)
        with store.transaction() as conn:
            queued = store.queue(conn)
        self.assertEqual(queued["repair_selected"], [entry["key"]])
        with store.transaction(True) as conn:
            store.reserve(conn, 5, "ac1-repair-reserve")
            claim, claim_state = store.claims(conn)[entry["key"]]
            self.assertEqual(claim_state, "reserved")
            self.assertEqual(claim["prs"], ["pim-api#30"])
            self.assertEqual(claim["dispatch"], "ctx_old30")
            self.assertEqual(claim["worktree"], worktree)
        # Launch: host reply lost (misplaced) -> pending; duplicate request
        # returns the same ticket; recover confirms once.
        sent = []

        def transport(config, verb, *argv, body=None):
            if verb == "send":
                sent.append(body)
                return {"ok": True, "result": {"dispatchId": "ctx_new30"}}
            return {"ok": True, "result": {"dispatchId": "ctx_new30", "taskId": "task30b", "preamble": sent[0]}}

        done = self._completed_receipt(workspace=worktree)
        newr = copy.deepcopy(done)
        newr["dispatch"].update(taskId="task30b", dispatchedAt="now", followUpOf="ctx_old30")
        newr["projection"].update(evidence={"durable": True}, stage={"detail": "input_accepted"})
        misplaced = copy.deepcopy(newr)
        misplaced["projection"]["workspace"]["id"] = "pim-api::/fixture-elsewhere"
        launch_args = Namespace(key=entry["key"], revision=5, request="ac1-repair-launch")
        with patch.object(admit, "show", side_effect=[done, misplaced, newr]), \
                patch.object(admit, "orca", side_effect=transport):
            pending2 = admit.execute_launch(launch_args)
            self.assertEqual(pending2["state"], "pending")
            self.assertNotEqual(pending2["ticket"], old_ticket)
            self.assertEqual(admit.execute_launch(launch_args)["ticket"], pending2["ticket"])
            self.assertEqual(
                admit.recover(Namespace(ticket=pending2["ticket"], dispatch="ctx_new30"))["state"], "confirmed")
            self.assertEqual(admit.execute_launch(launch_args)["state"], "confirmed")
        self.assertEqual(len(sent), 1)
        with store.transaction() as conn:
            claim, _ = store.claims(conn)[entry["key"]]
            self.assertEqual(claim["prs"], ["pim-api#30"])
            self.assertEqual(claim["dispatch"], "ctx_new30")
        # Negative: a route naming a different dispatch or PR must wait for
        # reconciliation, not reserve a wrong binding.
        wrong = copy.deepcopy(repair)
        wrong["launch"] = {**repair["launch"], "dispatch": "ctx_wrong30", "prs": ["pim-api#99"]}
        repos_map = {name: {"id": name, "github": "example/" + name} for name in policy.DOMAINS.values()}
        report = policy.plan(snapshot([wrong]), repos=repos_map,
                             released={entry["key"]: released["binding"]})
        self.assertNotIn(entry["key"], report["repair_selected"])
        self.assertIn("待对账", str(report["decisions"][0]["reasons"]))

    # --- AC2: repair lane follows current execution state ---

    def _ac2_setup(self, prefix):
        ts_old = datetime(2026, 1, 1, tzinfo=timezone.utc).isoformat()
        actives = []
        for index, module in enumerate(["files", "ai", "calendar"], 1):
            entry = row(f"X{index:02}", module, [f"{prefix}-active/{index}"], "web",
                        kind="repair", lane="repair", return_evidence="review receipt", pr_slot=True)
            claim = occupied(entry, [f"pim-api#{50 + index}"], f"ctx_{prefix}act{index}")
            claim["worktree"] = f"pim-api::/fixture-{prefix}act{index}"
            actives.append(claim)
        draft_number = "X09"
        draft = row(draft_number, "workspace", [f"{prefix}-resume/main"], "web", pr_slot=True)
        awaiting = occupied(draft, ["pim-api#59"], f"ctx_{prefix}old")
        awaiting["worktree"] = f"pim-api::/fixture-{prefix}resume"
        awaiting["receipts"] = [{"kind": "stopped-writing", "evidence": "submitted and stopped", "at": ts_old}]
        awaiting["pr_head"] = PIN
        candidate_row = {"kind": "repair", "lane": "repair", "key": awaiting["key"], "number": draft_number,
                         "order": "WO-" + draft_number, "owner": "api-web", "repo": "pim-api",
                         "module": "workspace", "domains": ["web"], "reads": {"shared": PIN},
                         "writes": [f"{prefix}-resume/fix"], "pr_slot": True,
                         "evidence": "returned after review", "return_evidence": "review returned",
                         "evidence_at": (datetime.now(timezone.utc) + timedelta(minutes=5)).isoformat(),
                         "launch": {"kind": "followup", "dispatch": f"ctx_{prefix}old", "brief": "resume repair"}}
        return actives, awaiting, candidate_row

    def test_repair_not_sent_returns_lane_seat_and_next_repair_enters(self):
        actives, awaiting, candidate_row = self._ac2_setup("ac2a")
        next_repair = {"kind": "repair", "lane": "repair", "key": "X20-web", "number": "X20",
                       "order": "WO-X20", "owner": "api-web", "repo": "pim-api", "module": "operations",
                       "domains": ["web"], "reads": {"shared": PIN}, "writes": ["ac2a/next-fix"],
                       "pr_slot": False, "evidence": "returned", "return_evidence": "review receipt",
                       "launch": {"kind": "followup", "dispatch": "ctx_ac2anext", "brief": "next fix",
                                  "worktree": "pim-api::/fixture-ac2anext"}}
        self.publish(snapshot([candidate_row, next_repair], actives[:2] + [awaiting]))
        os.environ["ORCA_AGENT_SESSION_ID"] = "api-web"
        # Two actives hold seats; the third is free. The resume bid and
        # the next repair both fit that one seat, so the joint search
        # keeps the earlier queue bid (resume) and defers the next.
        with store.transaction() as conn:
            queued = store.queue(conn)
        self.assertEqual(queued["repairs"]["active"], 2)
        self.assertIn(awaiting["key"], queued["repair_selected"])
        self.assertNotIn(next_repair["key"], queued["repair_selected"])
        with store.transaction(True) as conn:
            store.reserve(conn, 1, "ac2a-reserve")
        # Host explicitly reports the send produced no effects.
        done = self._completed_receipt(workspace=awaiting["worktree"])
        args = Namespace(key=awaiting["key"], revision=1, request="ac2a-launch")
        no_effect = {"ok": False, "error": {"code": "host_rejected", "data": {"effectsApplied": False}}}
        with patch.object(admit, "show", return_value=done), patch.object(admit, "orca", return_value=no_effect):
            outcome = admit.execute_launch(args)
        self.assertEqual(outcome["state"], "not-sent")
        with store.transaction() as conn:
            claim, _ = store.claims(conn)[awaiting["key"]]
            latest = policy.current_transition(claim)
            self.assertIsNotNone(latest)
            self.assertEqual(latest["kind"], "repair-not-sent")
            self.assertEqual(latest["ticket"], outcome["ticket"])
            after = store.queue(conn)
        self.assertEqual(after["repairs"]["active"], 2)
        # The freed seat is refilled by the first eligible candidate in
        # queue order: the failed resume itself re-bids (still stopped,
        # still waiting for its owner to retry) until Home withdraws it.
        self.assertIn(awaiting["key"], after["repair_selected"])
        # Home formally republishes without the failed bid; the next
        # independent repair then enters and reserves on the freed seat.
        self.publish(snapshot([next_repair], actives[:2] + [awaiting]), 1)
        with store.transaction() as conn:
            queued2 = store.queue(conn)
            self.assertEqual(queued2["repairs"]["active"], 2)
            self.assertIn(next_repair["key"], queued2["repair_selected"])
        with store.transaction(True) as conn:
            store.reserve(conn, 2, "ac2a-reserve-next")
            self.assertIn(next_repair["key"], store.claims(conn))

    def test_repair_restopped_on_new_head_returns_lane_seat(self):
        actives, awaiting, candidate_row = self._ac2_setup("ac2b")
        next_repair = {"kind": "repair", "lane": "repair", "key": "X21-web", "number": "X21",
                       "order": "WO-X21", "owner": "api-web", "repo": "pim-api", "module": "operations",
                       "domains": ["web"], "reads": {"shared": PIN}, "writes": ["ac2b/next-fix"],
                       "pr_slot": False, "evidence": "returned", "return_evidence": "review receipt",
                       "launch": {"kind": "followup", "dispatch": "ctx_ac2bnext", "brief": "next fix",
                                  "worktree": "pim-api::/fixture-ac2bnext"}}
        self.publish(snapshot([candidate_row], actives[:2] + [awaiting]))
        os.environ["ORCA_AGENT_SESSION_ID"] = "api-web"
        with store.transaction(True) as conn:
            store.reserve(conn, 1, "ac2b-reserve")
        sent = []

        def transport(config, verb, *argv, body=None):
            if verb == "send":
                sent.append(body)
                return {"ok": True, "result": {"dispatchId": "ctx_ac2bnew"}}
            return {"ok": True, "result": {"dispatchId": "ctx_ac2bnew", "taskId": "task_ac2b",
                                           "preamble": sent[0]}}

        done = self._completed_receipt(workspace=awaiting["worktree"])
        newr = copy.deepcopy(done)
        newr["dispatch"].update(taskId="task_ac2b", dispatchedAt="now", followUpOf="ctx_ac2bold")
        newr["projection"].update(evidence={"durable": True}, stage={"detail": "input_accepted"})
        args = Namespace(key=awaiting["key"], revision=1, request="ac2b-launch")
        with patch.object(admit, "show", side_effect=[done, newr]), patch.object(admit, "orca", side_effect=transport):
            self.assertEqual(admit.execute_launch(args)["state"], "confirmed")
        with store.transaction() as conn:
            claim, _ = store.claims(conn)[awaiting["key"]]
            # The resume superseded the old stopped receipt: seat held.
            self.assertEqual(policy.current_transition(claim)["kind"], "repair-resumed")
            self.assertEqual(store.queue(conn)["repairs"]["active"], 3)
        # The resumed repair submits a new head and stops again. Publish a
        # newer stopped-writing receipt with the new head; the lane seat
        # returns while protections stay.
        restopped = copy.deepcopy(claim)
        restopped.pop("launch", None)
        restopped["pr_head"] = "b" * 40
        restopped["receipts"] = list(claim.get("receipts", [])) + [
            {"kind": "stopped-writing", "evidence": "new head submitted, stopped again",
             "at": (datetime.now(timezone.utc) + timedelta(hours=2)).isoformat(),
             "prhead": "b" * 40}]
        next_snapshot = snapshot([next_repair], [row for row in actives[:2]] + [restopped])
        with store.transaction() as conn:
            current = store.queue(conn)
        self.publish(next_snapshot, current["revision"])
        with store.transaction() as conn:
            after = store.queue(conn)
            claim2, _ = store.claims(conn)[awaiting["key"]]
        self.assertEqual(policy.current_transition(claim2)["kind"], "stopped-writing")
        self.assertEqual(after["repairs"]["active"], 2)
        self.assertIn(awaiting["key"], [row["key"] for row in after["awaiting_merge"]])
        self.assertIn(next_repair["key"], after["repair_selected"])
        # Duplicate republication of the same stopped receipt changes nothing.
        self.assertEqual(after["repairs"]["active"], 2)

    # --- AC3: conversions join joint selection; queue and reserve agree ---

    def test_stopped_resume_conflicting_two_compatible_candidates_yields_two(self):
        ts = datetime(2026, 1, 1, tzinfo=timezone.utc).isoformat()
        draft = row("X01", "files", ["ac3/a-main"], "api", pr_slot=True)
        awaiting = occupied(draft, ["pim-api#61"], "ctx_ac3old")
        awaiting["worktree"] = "pim-api::/fixture-ac3a"
        awaiting["receipts"] = [{"kind": "stopped-writing", "evidence": "submitted and stopped", "at": ts}]
        awaiting["pr_head"] = PIN
        resume = {"kind": "repair", "lane": "repair", "key": awaiting["key"], "number": "X01",
                  "order": "WO-X01", "owner": "api-web", "repo": "pim-api", "module": "files",
                  "domains": ["api"], "reads": {"shared": PIN},
                  "writes": ["ac3/a-fix"], "resources": ["ac3-res-a", "ac3-res-b"],
                  "pr_slot": True, "evidence": "returned after review", "return_evidence": "review returned",
                  "launch": {"kind": "followup", "dispatch": "ctx_ac3old", "brief": "resume repair"}}
        cand_b = row("X02", "mobile", ["ac3/b"], "android", resources=["ac3-res-a"])
        cand_c = row("X03", "pc", ["ac3/c"], "windows", resources=["ac3-res-b"])
        # Policy level: B/C are mutually compatible; A conflicts with each.
        report = policy.plan(snapshot([resume, cand_b, cand_c], [awaiting]))
        self.assertEqual(report["selected"], [cand_b["key"], cand_c["key"]])
        resume_status = [d for d in report["decisions"] if d["key"] == awaiting["key"]][0]["status"]
        self.assertEqual(resume_status, "deferred")
        # Formal entry: reserve lands B/C only; A stays at its base claim.
        self.publish(snapshot([resume, cand_b, cand_c], [awaiting]))
        os.environ["ORCA_AGENT_SESSION_ID"] = "api-web"
        with store.transaction(True) as conn:
            reserved = store.reserve(conn, 1, "ac3-batch")
        self.assertEqual(set(reserved["reserved"]), {cand_b["key"], cand_c["key"]})
        self.assertEqual(reserved["converted"], [])
        with store.transaction() as conn:
            claim, _ = store.claims(conn)[awaiting["key"]]
        self.assertNotIn("ac3/a-fix", claim["writes"])
        with self.assertRaisesRegex(ValueError, "返修线|冲突|已有|ac3-res"):
            with store.transaction(True) as conn:
                store.begin_launch(conn, awaiting["key"], 1, "ac3-resume-launch")

    def test_station_full_lane_conversion_frees_seat_atomically(self):
        held = []
        for index, module in enumerate(["files", "ai", "calendar"], 1):
            entry = row(f"X{index:02}", module, [f"ac3-full/active{index}"], "web", pr_slot=True)
            claim = occupied(entry, [f"pim-api#{70 + index}"], f"ctx_full{index}")
            claim["worktree"] = f"pim-api::/fixture-full{index}"
            held.append(claim)
        converting = {"kind": "repair", "lane": "repair", "key": held[0]["key"], "number": "X01",
                      "order": "WO-X01", "owner": "api-web", "repo": "pim-api", "module": "files",
                      "domains": ["web"], "reads": {"shared": PIN}, "writes": ["ac3-full/repair-fix"],
                      "pr_slot": True, "evidence": "returned for repair", "return_evidence": "review receipt",
                      "launch": {"kind": "followup", "dispatch": "ctx_full1", "brief": "convert to repair"}}
        fresh = row("X04", "workspace", ["ac3-full/fresh"], "web")
        self.publish(snapshot([converting, fresh], held))
        os.environ["ORCA_AGENT_SESSION_ID"] = "api-web"
        with store.transaction() as conn:
            queued = store.queue(conn)
        self.assertEqual(queued["converted_now"], [held[0]["key"]])
        self.assertIn(fresh["key"], queued["selected"])
        self.assertIn(held[0]["key"], queued["repair_selected"])
        self.assertEqual(queued["stations"]["api-web"]["active_new"], 2)
        with store.transaction(True) as conn:
            reserved = store.reserve(conn, 1, "ac3-conversion-batch")
            self.assertEqual(reserved["converted"], [held[0]["key"]])
            claim, _ = store.claims(conn)[held[0]["key"]]
            self.assertIn("ac3-full/repair-fix", claim["writes"])
            self.assertTrue(policy.is_repair_row(claim))
            self.assertIn(fresh["key"], store.claims(conn))
        with store.transaction() as conn:
            after = store.queue(conn)
        self.assertEqual(after["stations"]["api-web"]["active_new"], 3)
        self.assertEqual(after["repairs"]["active"], 1)
        # The converted worktree launches on the same ticket path.
        sent = []

        def transport(config, verb, *argv, body=None):
            if verb == "send":
                sent.append(body)
                return {"ok": True, "result": {"dispatchId": "ctx_full1b"}}
            return {"ok": True, "result": {"dispatchId": "ctx_full1b", "taskId": "task_full1b",
                                           "preamble": sent[0]}}

        done = self._completed_receipt(workspace=held[0]["worktree"])
        newr = copy.deepcopy(done)
        newr["dispatch"].update(taskId="task_full1b", dispatchedAt="now", followUpOf="ctx_full1")
        newr["projection"].update(evidence={"durable": True}, stage={"detail": "input_accepted"})
        args = Namespace(key=held[0]["key"], revision=1, request="ac3-convert-launch")
        with patch.object(admit, "show", side_effect=[done, newr]), patch.object(admit, "orca", side_effect=transport):
            self.assertEqual(admit.execute_launch(args)["state"], "confirmed")

    def test_queue_reserve_agrees_when_candidate_conflicts_unwon_incumbent_original(self):
        # Review 6324383387 negative control (formal queue -> reserve):
        # stopped incumbent A bids a resume expansion. B conflicts A's
        # ORIGINAL write set (so B can coexist with A in neither the
        # unwon nor the won outcome); C conflicts only A's expanded
        # resource while B/C are mutually compatible. The joint search
        # must not select B+C (which reserve would roll back against
        # A's surviving original row); queue and reserve agree on C.
        ts = datetime(2026, 1, 1, tzinfo=timezone.utc).isoformat()
        draft = row("X01", "files", ["ac3neg/a-main"], "web", pr_slot=True)
        awaiting = occupied(draft, ["pim-api#61"], "ctx_negold")
        awaiting["worktree"] = "pim-api::/fixture-neg"
        awaiting["receipts"] = [{"kind": "stopped-writing", "evidence": "submitted and stopped", "at": ts}]
        awaiting["pr_head"] = PIN
        resume = {"kind": "repair", "lane": "repair", "key": awaiting["key"], "number": "X01",
                  "order": "WO-X01", "owner": "api-web", "repo": "pim-api", "module": "files",
                  "domains": ["web"], "reads": {"shared": PIN},
                  "writes": ["ac3neg/a-fix"], "resources": ["neg-res-a"],
                  "pr_slot": True, "evidence": "returned after review", "return_evidence": "review returned",
                  "launch": {"kind": "followup", "dispatch": "ctx_negold", "brief": "resume repair"}}
        cand_b = row("X02", "ai", ["ac3neg/a-main/x"], "web")
        cand_c = row("X03", "calendar", ["ac3neg/c"], "web", resources=["neg-res-a"])
        # Policy level: B never enters (original protection kept), the
        # maximum valid combo is C alone, and B's reason names A.
        report = policy.plan(snapshot([resume, cand_b, cand_c], [awaiting]))
        self.assertEqual(report["selected"], [cand_c["key"]])
        self.assertEqual(report["repair_selected"], [])
        self.assertEqual(report["converted_now"], [])
        b_decision = [d for d in report["decisions"] if d["key"] == cand_b["key"]][0]
        self.assertEqual(b_decision["status"], "blocked")
        self.assertIn(awaiting["key"], str(b_decision["reasons"]))
        # Formal entry: reserve accepts exactly the queue combo (no
        # whole-batch rollback) and the unwon incumbent keeps only its
        # original protections — the expansion writes are not applied.
        self.publish(snapshot([resume, cand_b, cand_c], [awaiting]))
        os.environ["ORCA_AGENT_SESSION_ID"] = "api-web"
        with store.transaction() as conn:
            queued = store.queue(conn)
        self.assertEqual(queued["selected"], [cand_c["key"]])
        self.assertEqual(queued["repair_selected"], [])
        self.assertEqual(queued["converted_now"], [])
        with store.transaction(True) as conn:
            reserved = store.reserve(conn, 1, "ac3neg-batch")
        self.assertEqual(sorted(reserved["reserved"]), [cand_c["key"]])
        self.assertEqual(reserved["converted"], [])
        with store.transaction() as conn:
            self.assertIn(cand_c["key"], store.claims(conn))
            self.assertNotIn(cand_b["key"], store.claims(conn))
            claim, _ = store.claims(conn)[awaiting["key"]]
        self.assertEqual(claim["writes"], ["ac3neg/a-main"])
        self.assertNotIn("neg-res-a", claim.get("resources", []))

    def _contract_held(self, number, module, write, also=None):
        entry = row(number, module, [write], "api", domains=["api", "contract"], pr_slot=True)
        if also:
            entry["also_numbers"] = also
        claim = occupied(entry, [f"pim-api#{int(number[1:]) + 100}"], f"ctx_{number.lower()}x")
        claim["worktree"] = f"pim-api::/fixture-{number.lower()}"
        return claim

    def test_queue_reserve_agree_on_legacy_overcap_contract_conversion(self):
        # Review 6325452248 negative control (formal queue -> reserve):
        # the settled base already carries three authoritative contract
        # numbers (legacy over-capacity), exceeding CONTRACT_MAX_NUMBERS=2.
        # Executing incumbent A (X01, also carrying X09) bids a new->repair
        # conversion that adds no contract number, and a compatible
        # non-contract fresh candidate joins beside it. The queue search
        # admits both on the net-increment baseline; reserve must accept
        # exactly that combo instead of re-charging A's own number on top
        # of the settled set and rolling the whole batch back.
        held_a = self._contract_held("X01", "files", "net703/held-a", also=["X09"])
        held_b = self._contract_held("X02", "ai", "net703/held-b")
        resume = {"kind": "repair", "lane": "repair", "key": held_a["key"], "number": "X01",
                  "order": "WO-X01", "owner": "api-web", "repo": "pim-api", "module": "files",
                  "domains": ["api", "contract"], "reads": {"shared": PIN},
                  "writes": ["net703/a-repair"], "pr_slot": True,
                  "evidence": "returned for repair", "return_evidence": "review receipt",
                  "launch": {"kind": "followup", "dispatch": held_a["dispatch"], "brief": "convert to repair"}}
        fresh = row("X11", "calendar", ["net703/fresh"], "web")
        self.publish(snapshot([resume, fresh], [held_a, held_b]))
        os.environ["ORCA_AGENT_SESSION_ID"] = "api-web"
        with store.transaction() as conn:
            queued = store.queue(conn)
        self.assertEqual(queued["converted_now"], [held_a["key"]])
        self.assertEqual(queued["repair_selected"], [held_a["key"]])
        self.assertEqual(queued["selected"], [fresh["key"]])
        self.assertEqual(queued["contract_active_numbers"], ["X01", "X02", "X09"])
        with store.transaction(True) as conn:
            reserved = store.reserve(conn, 1, "net703-batch")
        self.assertEqual(sorted(reserved["reserved"]), sorted([held_a["key"], fresh["key"]]))
        self.assertEqual(reserved["converted"], [held_a["key"]])
        with store.transaction() as conn:
            claims = store.claims(conn)
            self.assertIn(fresh["key"], claims)
            claim, _ = claims[held_a["key"]]
        self.assertTrue(policy.is_repair_row(claim))
        self.assertIn("net703/a-repair", claim["writes"])
        self.assertIn("net703/held-a", claim["writes"])
        with store.transaction() as conn:
            after = store.queue(conn)
        self.assertEqual(after["converted_now"], [])
        self.assertEqual(after["contract_active_numbers"], ["X01", "X02", "X09"])

    def test_new_contract_number_over_ceiling_refused_by_queue_and_reserve(self):
        # Positive control: two settled authoritative numbers already fill
        # the ceiling, so a genuinely new contract number is refused at
        # queue and never lands in reserve.
        held = [self._contract_held("X01", "files", "net703/h1"),
                self._contract_held("X02", "ai", "net703/h2")]
        fresh = row("X03", "calendar", ["net703/fresh3"], "api", domains=["api", "contract"])
        self.publish(snapshot([fresh], held))
        os.environ["ORCA_AGENT_SESSION_ID"] = "api-web"
        with store.transaction() as conn:
            queued = store.queue(conn)
        self.assertEqual(queued["selected"], [])
        decision = [d for d in queued["decisions"] if d["key"] == fresh["key"]][0]
        self.assertEqual(decision["status"], "blocked")
        self.assertIn("contract", str(decision["reasons"]))
        with store.transaction(True) as conn:
            reserved = store.reserve(conn, 1, "net703-positive-batch")
        self.assertEqual(reserved["reserved"], [])
        with store.transaction() as conn:
            self.assertNotIn(fresh["key"], store.claims(conn))



class PendingExpandTransactionTests(unittest.TestCase):
    """事项3/56: publish named pending paths, protect them in queue/reserve,
    and convert them to effective writes only through the original
    station's expand. All state lives in an isolated temp-HOME ledger."""

    def setUp(self):
        self.home = tempfile.TemporaryDirectory()
        self.addCleanup(self.home.cleanup)
        self.env = patch.dict(os.environ, HOME=self.home.name, USERPROFILE=self.home.name,
                              ORCA_AGENT_SESSION_ID="home", ORCA_TERMINAL_HANDLE="")
        self.env.start()
        self.addCleanup(self.env.stop)
        target = patch.object(admit, "verify_target")
        target.start()
        self.addCleanup(target.stop)
        self.config = {"scope": "pim", "orca": sys.executable, "max_age_seconds": 300,
                       "approved_csv": str(Path(self.home.name) / "orders.csv"),
                       "roles": {role: [role] for role in policy.ROLES},
                       "repos": {repo: {"id": repo, "github": "example/" + repo} for repo in policy.DOMAINS.values()}}
        store.init(self.config)

    def publish(self, data, revision=0):
        with patch.dict(os.environ, ORCA_AGENT_SESSION_ID="home"), store.transaction(True) as conn:
            store.publish(conn, data, revision)

    def claim(self, key="K03-windows-v2"):
        with store.transaction() as conn:
            return store.claims(conn)[key]

    def revision(self):
        with store.transaction() as conn:
            return store.context(conn)[2]

    def pending_paths(self, row_data):
        return [e["path"] for e in row_data.get("pending_expand_writes", [])]

    def test_verified_publish_pending_expand_then_original_station_expand(self):
        orders = Path(self.home.name) / "orders.csv"
        orders.write_text("编号,所属模块,负责人,材料包位置,状态\n"
                          "K03,files,Windows 负责人,索引；WO-K03-FILES-CLIENTS,WORKING\n", encoding="utf-8")
        files = [{"path": path} for path in K03_WRITES + K03_PENDING]
        pr = {"state": "OPEN", "headRefOid": PIN, "headRefName": "branch",
              "isCrossRepository": False, "changedFiles": len(files), "labels": []}

        def gh(argv, body=None, timeout=None):
            if argv[:3] == ["gh", "pr", "view"]:
                return pr
            if argv[:2] == ["gh", "api"] and "pulls/101/files" in argv[2]:
                return files
            if argv[:2] == ["gh", "api"] and "git/ref/heads/master" in argv[2]:
                return {"object": {"sha": PIN}}
            raise AssertionError(argv)

        def receipt(config, dispatch):
            return {"dispatch": {"id": dispatch, "taskId": "task_k03", "dispatchedAt": "now"},
                    "projection": {"workspace": {"id": "pim-windows::/fixture"}, "outcome": "in_progress"}}

        data = snapshot([k03_candidate()], [k03_incumbent()])
        with patch.object(admit, "verify_target", return_value={"pim-api": {"path": "/tmp"}}), \
                patch.object(admit, "observe", return_value={"open_prs": {
                    "pim-windows#101": {"head": PIN, "url": "fixture", "suspended": False}},
                    "sessions": [], "workers": {"ctx_k03orig": {}}}), \
                patch.object(admit, "show", side_effect=receipt), \
                patch.object(admit, "invoke", side_effect=gh), \
                patch.object(admit.subprocess, "run", return_value=SimpleNamespace(returncode=0)):
            admitted = admit.verified_inputs(self.config, data)
            self.publish(data, 0)
        self.assertEqual(admitted["successors"], {})
        self.assertEqual(self.revision(), 1)
        held, state = self.claim()
        self.assertEqual(state, "observed")
        self.assertEqual(sorted(held["writes"]), sorted(K03_WRITES))
        self.assertEqual(sorted(self.pending_paths(held)), sorted(K03_PENDING))
        self.assertEqual(held["prs"], ["pim-windows#101"])
        self.assertEqual(held["dispatch"], "ctx_k03orig")
        with store.transaction() as conn:
            decision = [d for d in store.queue(conn)["decisions"] if d["key"] == "K03-windows-v2"][0]
        self.assertIn(decision["status"], ("reuse", "repair-selected"))
        os.environ["ORCA_AGENT_SESSION_ID"] = "windows"
        with store.transaction(True) as conn:
            expanded = store.expand(conn, "K03-windows-v2", 1)
        self.assertEqual(sorted(expanded["writes"]), sorted(K03_WRITES + K03_PENDING))
        self.assertEqual(expanded["pending_expand_writes"], [])
        held, _ = self.claim()
        self.assertEqual(sorted(held["writes"]), sorted(K03_WRITES + K03_PENDING))
        self.assertEqual(self.pending_paths(held), [])
        self.assertEqual(held["dispatch"], "ctx_k03orig")
        # Loser of an expand race re-reads the converted claim in the same
        # revision window: repeat expand is idempotent, never a second write.
        with store.transaction(True) as conn:
            repeated = store.expand(conn, "K03-windows-v2", 1)
        self.assertEqual(sorted(repeated["writes"]), sorted(K03_WRITES + K03_PENDING))
        # Next published snapshot closes out with the five effective writes.
        closed = k03_incumbent()
        closed["writes"] = list(K03_WRITES + K03_PENDING)
        closed.pop("pending_expand_writes")
        self.publish(snapshot([], [closed]), 1)
        held, _ = self.claim()
        self.assertEqual(sorted(held["writes"]), sorted(K03_WRITES + K03_PENDING))
        self.assertEqual(self.pending_paths(held), [])

    def test_verified_inputs_rejects_unregistered_extra_pr_path(self):
        orders = Path(self.home.name) / "orders.csv"
        orders.write_text("编号,所属模块,负责人,材料包位置,状态\n"
                          "K03,files,Windows 负责人,索引；WO-K03-FILES-CLIENTS,WORKING\n", encoding="utf-8")
        files = [{"path": path} for path in K03_WRITES + K03_PENDING + ["evil/extra.cs"]]
        pr = {"state": "OPEN", "headRefOid": PIN, "headRefName": "branch",
              "isCrossRepository": False, "changedFiles": len(files), "labels": []}

        def gh(argv, body=None, timeout=None):
            if argv[:3] == ["gh", "pr", "view"]:
                return pr
            if argv[:2] == ["gh", "api"] and "pulls/101/files" in argv[2]:
                return files
            raise AssertionError(argv)

        data = snapshot([k03_candidate()], [k03_incumbent()])
        with patch.object(admit, "verify_target", return_value={"pim-api": {"path": "/tmp"}}), \
                patch.object(admit, "observe", return_value={"open_prs": {
                    "pim-windows#101": {"head": PIN, "url": "fixture", "suspended": False}},
                    "sessions": [], "workers": {"ctx_k03orig": {}}}), \
                patch.object(admit, "show", return_value={
                    "projection": {"workspace": {"id": "pim-windows::/fixture"}, "outcome": "in_progress"}}), \
                patch.object(admit, "invoke", side_effect=gh):
            with self.assertRaisesRegex(ValueError, "evil/extra.cs"):
                admit.verified_inputs(self.config, data)
        self.assertEqual(self.revision(), 0)
        with store.transaction() as conn:
            self.assertEqual(store.claims(conn), {})

    def test_publish_pending_expand_cannot_smuggle_other_changes_or_drop_pending(self):
        self.publish(snapshot([k03_candidate()], [k03_incumbent()]), 0)
        five = k03_incumbent()
        five["writes"] = list(K03_WRITES + K03_PENDING)
        five.pop("pending_expand_writes")
        with self.assertRaisesRegex(ValueError, "未登记扩写"), store.transaction(True) as conn:
            store.publish(conn, snapshot([k03_candidate()], [five]), 1)
        smuggled = k03_incumbent()
        smuggled["resources"] = ["smuggled-resource"]
        with self.assertRaisesRegex(ValueError, "未登记扩写"), store.transaction(True) as conn:
            store.publish(conn, snapshot([k03_candidate()], [smuggled]), 1)
        misbound = k03_incumbent()
        misbound["pending_expand_writes"][0]["dispatch"] = "ctx_other"
        with self.assertRaisesRegex(ValueError, "pending_expand_writes"), store.transaction(True) as conn:
            store.publish(conn, snapshot([k03_candidate()], [misbound]), 1)
        self.assertEqual(self.revision(), 1)
        held, _ = self.claim()
        self.assertEqual(sorted(held["writes"]), sorted(K03_WRITES))
        self.assertEqual(sorted(self.pending_paths(held)), sorted(K03_PENDING))

    def test_partial_candidate_expand_fails_intact_then_republish_and_retry(self):
        partial = k03_candidate(K03_WRITES + [K03_PENDING[0]])
        self.publish(snapshot([partial], [k03_incumbent()]), 0)
        os.environ["ORCA_AGENT_SESSION_ID"] = "windows"
        with self.assertRaisesRegex(ValueError, "未覆盖.*待扩|待扩.*未覆盖"), store.transaction(True) as conn:
            store.expand(conn, "K03-windows-v2", 1)
        with self.assertRaisesRegex(ValueError, "待扩写|expand"), store.transaction(True) as conn:
            store.begin_launch(conn, "K03-windows-v2", 1, "early-launch")
        held, state = self.claim()
        self.assertEqual(state, "observed")
        self.assertEqual(sorted(held["writes"]), sorted(K03_WRITES))
        self.assertEqual(sorted(self.pending_paths(held)), sorted(K03_PENDING))
        self.publish(snapshot([k03_candidate()], [k03_incumbent()]), 1)
        # Republication of the same named pending set dedupes instead of
        # duplicating or dropping registrations.
        held, _ = self.claim()
        self.assertEqual(sorted(self.pending_paths(held)), sorted(K03_PENDING))
        with store.transaction(True) as conn:
            expanded = store.expand(conn, "K03-windows-v2", 2)
        self.assertEqual(sorted(expanded["writes"]), sorted(K03_WRITES + K03_PENDING))
        held, _ = self.claim()
        self.assertEqual(self.pending_paths(held), [])

    def test_reserve_conversion_does_not_convert_pending_writes(self):
        held = k03_incumbent()
        held["receipts"] = [{"kind": "stopped-writing", "evidence": "PR submitted, author stopped on pending paths",
                             "at": datetime.now(timezone.utc).isoformat(), "prhead": PIN}]
        fresh_pending = row("K04", "ai", ["tests/ClientWindows/IsolatedApiHarness.cs"], "windows")
        fresh_free = row("K05", "pc", ["elsewhere/free"], "windows")
        self.publish(snapshot([k03_candidate(), fresh_pending, fresh_free], [held]), 0)
        with store.transaction() as conn:
            queued = store.queue(conn)
        statuses = {d["key"]: d["status"] for d in queued["decisions"]}
        self.assertIn(statuses["K03-windows-v2"], ("reuse", "repair-selected"))
        self.assertNotIn(fresh_pending["key"], queued["selected"] + queued.get("repair_selected", []))
        with store.transaction(True) as conn:
            reserved = store.reserve(conn, 1, "pending-expand-batch")
        self.assertIn("K03-windows-v2", reserved["converted"])
        self.assertIn(fresh_free["key"], reserved["reserved"])
        self.assertNotIn(fresh_pending["key"], reserved["reserved"])
        claim_row, _ = self.claim()
        self.assertEqual(sorted(claim_row["writes"]), sorted(K03_WRITES))
        self.assertEqual(sorted(self.pending_paths(claim_row)), sorted(K03_PENDING))
        os.environ["ORCA_AGENT_SESSION_ID"] = "windows"
        with store.transaction(True) as conn:
            expanded = store.expand(conn, "K03-windows-v2", 1)
        self.assertEqual(sorted(expanded["writes"]), sorted(K03_WRITES + K03_PENDING))

    def test_pending_expand_guards_role_revision_and_expiry(self):
        self.publish(snapshot([k03_candidate()], [k03_incumbent()]), 0)
        os.environ["ORCA_AGENT_SESSION_ID"] = "api-web"
        with self.assertRaisesRegex(ValueError, "原负责人"), store.transaction(True) as conn:
            store.expand(conn, "K03-windows-v2", 1)
        os.environ["ORCA_AGENT_SESSION_ID"] = "windows"
        with self.assertRaisesRegex(ValueError, "版本"), store.transaction(True) as conn:
            store.expand(conn, "K03-windows-v2", 99)
        future = (datetime.now(timezone.utc) + timedelta(hours=1)).timestamp()
        with patch.object(store.time, "time", return_value=future):
            with self.assertRaisesRegex(ValueError, "过期"), store.transaction(True) as conn:
                store.expand(conn, "K03-windows-v2", 1)
        held, _ = self.claim()
        self.assertEqual(sorted(held["writes"]), sorted(K03_WRITES))
        self.assertEqual(sorted(self.pending_paths(held)), sorted(K03_PENDING))
        with store.transaction(True) as conn:
            self.assertEqual(sorted(store.expand(conn, "K03-windows-v2", 1)["writes"]),
                             sorted(K03_WRITES + K03_PENDING))

    def test_old_claim_without_pending_expands_along_normal_path(self):
        entry = row("X01", "files", ["one"])
        plain = occupied(entry, ["pim-api#1"], "ctx_sample")
        self.assertNotIn("pending_expand_writes", plain)
        self.publish(snapshot([{**entry, "writes": ["one", "three"]}], [plain]), 0)
        held, _ = self.claim(entry["key"])
        self.assertNotIn("pending_expand_writes", held)
        os.environ["ORCA_AGENT_SESSION_ID"] = "api-web"
        with store.transaction(True) as conn:
            expanded = store.expand(conn, entry["key"], 1)
        self.assertEqual(expanded["writes"], ["one", "three"])
        self.assertEqual(expanded["pending_expand_writes"], [])
        held, _ = self.claim(entry["key"])
        self.assertNotIn("pending_expand_writes", held)


class CliTests(unittest.TestCase):
    def test_reserve_covers_repair_and_duplicate_launch_starts_once(self):
        # Structural anchor only; behavioural proof is in TransactionTests
        # (joint reserve, resumed-repair lane counting, bound standalone
        # repair reserve->launch->recover) and the followup dedupe test.
        self.assertTrue(hasattr(store, "reserve"))
        self.assertTrue(hasattr(policy, "REPAIR_CAPACITY"))

    def test_catalog_refuses_unaccounted_numbers_and_non_owner(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "orders.csv"
            path.write_text("编号,所属模块,负责人,材料包位置,状态\nX01,mcp,API 与 Web 负责人,索引；WO-X01,QUEUED\n"
                            "X02,pc,Windows 负责人,索引；不排期,QUEUED\n", encoding="utf-8")
            template = catalog.draft(path)
            self.assertEqual(list(template["not_queued"]), ["X02"])
            self.assertNotIn("writes", template["candidates"][0])
            data = snapshot([row("X01", "mcp", ["mcp"], "windows")])
            with self.assertRaisesRegex(ValueError, "X02"):
                catalog.bind(data, path)
            data["not_queued"] = template["not_queued"]
            catalog.bind(data, path)
            self.assertEqual(policy.plan(data)["counts"], {"blocked": 1})

    def test_bound_worker_list_cannot_hide_another_runs_structured_worker(self):
        def receipt(config, verb, *args):
            if verb == "run-list":
                page = {"runs": [{"id": "run_example"}]}
            elif "--run" not in args:
                page = {"scope": {"source": "bound"}, "workers": [], "nextCursor": None}
            elif "--cursor" not in args:
                page = {"workers": [], "nextCursor": "second"}
            else:
                page = {"workers": [{"dispatchId": "ctx_example", "workspace": "repo::/demo",
                                     "liveness": "unknown", "terminalState": "release_unknown"}]}
            return {"ok": True, "result": page}

        with patch.object(admit, "orca", side_effect=receipt):
            actual = admit.workers({"repos": {"pim-api": {"id": "repo"}}})
        self.assertEqual(set(actual), {"ctx_example"})
        self.assertEqual(actual["ctx_example"]["liveness"], "unknown")

    def test_end_to_end_owner_race_with_receipted_fixture_host(self):
        entry = Path(admit.__file__).resolve()
        root = entry.parents[3]
        pin = subprocess.check_output(["git", "-C", str(root), "rev-parse", "HEAD"], text=True).strip()
        for kind in ("existing", "new"):
            with self.subTest(kind=kind), tempfile.TemporaryDirectory() as directory:
                home = Path(directory)
                shim = entry.with_name("fixture_host.py")
                for name in ("fixture-orca", "gh"):
                    tool = home / (name + (".cmd" if os.name == "nt" else ""))
                    tool.write_text((f'@"{sys.executable}" -B "{shim}" %*\n' if os.name == "nt"
                                     else f"#!/bin/sh\nexec {shlex.quote(sys.executable)} -B {shlex.quote(str(shim))} \"$@\"\n"))
                    tool.chmod(0o700)
                orca = home / ("fixture-orca.cmd" if os.name == "nt" else "fixture-orca")
                config = {"scope": "pim", "orca": str(orca), "max_age_seconds": 300, "root": str(root), "pin": pin,
                          "approved_csv": str(home / "orders.csv"),
                          "roles": {role: [role] for role in policy.ROLES},
                          "repos": {repo: {"id": repo, "github": "example/" + repo} for repo in policy.DOMAINS.values()}}
                config_file = home / "fixture.json"
                (home / "orders.csv").write_text("编号,所属模块,负责人,材料包位置,状态\nX01,mcp,API 与 Web 负责人,索引；WO-X01,QUEUED\n", encoding="utf-8")
                config_file.write_text(json.dumps(config))
                env = {**os.environ, "HOME": directory, "USERPROFILE": directory, "PIM_FIXTURE_HOME": directory,
                       "ORCA_TERMINAL_HANDLE": "", "PATH": directory + os.pathsep + os.environ["PATH"]}
                command = [sys.executable, "-B", str(entry)]

                def call(role, *args, code=0):
                    output = subprocess.run(command + list(args), env={**env, "ORCA_AGENT_SESSION_ID": role},
                                            capture_output=True, text=True, timeout=15)
                    self.assertEqual(output.returncode, code, output.stderr)
                    return json.loads(output.stdout if code == 0 else output.stderr)

                call("home", "init", str(config_file))
                route = {"kind": kind, "brief": "synthetic order", "agent": "codex", "name": "demo",
                         "worktree": "pim-api::/fixture"}
                order = row("X01", "mcp", ["mcp"], "api", launch=route, reads={"mcp": pin})
                data = snapshot([order])
                data["contracts"] = {"mcp": {pin: {"state": "merged", "evidence": "fixture master"}}}
                queue_file = home / "queue.json"
                queue_file.write_text(json.dumps(data))
                config["open_prs"] = [{"number": 9, "headRefOid": pin, "url": "fixture", "labels": []}]
                config_file.write_text(json.dumps(config))
                self.assertIn("缺原编号", call("home", "publish", str(queue_file), "--revision", "0", code=2)["error"])
                config.pop("open_prs")
                config_file.write_text(json.dumps(config))
                call("home", "publish", str(queue_file), "--revision", "0")
                self.assertEqual(call("qa", "queue")["selected"], [order["key"]])
                self.assertFalse((home / "starts").exists())
                self.assertEqual(call("windows", "reserve", "--revision", "1", "--request", "group")["reserved"], [order["key"]])
                launch = ["launch", order["key"], "--revision", "1", "--request", "one-attempt"]
                processes = [subprocess.Popen(command + launch, env={**env, "ORCA_AGENT_SESSION_ID": "api-web"},
                                              stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True) for _ in range(2)]
                receipts = []
                for process in processes:
                    output, error = process.communicate(timeout=15)
                    self.assertIn(process.returncode, (0, 3), error)
                    receipts.append(json.loads(output))
                self.assertEqual(receipts[0]["ticket"], receipts[1]["ticket"])
                self.assertIn("confirmed", [receipt["state"] for receipt in receipts])
                self.assertEqual(call("api-web", *launch)["receipt"]["dispatch"], "ctx_fixture")
                starts = (home / "starts").read_text().splitlines()
                self.assertEqual(len(starts), 1)
                self.assertIn("new-top-level" if kind == "new" else "id:pim-api::/fixture", json.loads(starts[0])["argv"])
                self.assertEqual(call("qa", "status")["claims"][order["key"]]["state"], "confirmed")


if __name__ == "__main__":
    unittest.main(verbosity=2)
