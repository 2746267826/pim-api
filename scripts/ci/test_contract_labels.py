from importlib.util import module_from_spec, spec_from_file_location
from pathlib import Path
import unittest


spec = spec_from_file_location("claims", Path(__file__).with_name("contract-labels.py"))
claims = module_from_spec(spec)
spec.loader.exec_module(claims)


def pull(number, order, *labels):
    return {"title": order, "body": "", "html_url": f"https://github.com/pim/pull/{number}",
            "labels": [{"name": f"contract:{name}"} for name in labels]}


class ModuleClaimsTests(unittest.TestCase):
    def test_open_pr_claims_conflict_in_both_directions(self):
        first = pull(1, "WO-20261208-01", "calendar")
        second = pull(2, "WO-20261208-02", "calendar", "fallback")
        self.assertEqual([(second["html_url"], ["calendar"])],
                         claims.conflicts(first, {"calendar"}, [first, second]))
        self.assertEqual([(first["html_url"], ["calendar"])],
                         claims.conflicts(second, {"calendar", "fallback"}, [first, second]))
        self.assertEqual([], claims.conflicts(second, {"calendar", "fallback"}, [second]))

    def test_same_work_order_and_separate_keys(self):
        first = pull(1, "WO-20261208-01", "calendar", "fallback", "shared")
        second = pull(2, "WO-20261208-01", "calendar")
        third = pull(3, "WO-20261208-02", "pc", "ops")
        self.assertEqual([], claims.conflicts(first, {"calendar", "fallback", "shared"}, [first, second, third]))
        self.assertEqual({"calendar", "shared", "fallback"}, claims.changed_claims([
            "contract/locks/calendar.json", "contract/shared.json", "contract/fallback.json",
        ]))

    def test_api_routing_changes_claim_only_affected_modules(self):
        before = {
            "schemaVersion": 1,
            "fallbackPath": "/api/{path}",
            "modules": {
                "devices": ["/api/v1/notifications"],
                "admin": ["/api/v1/admin"],
                "files": ["/api/v1/files"],
                "workspace": ["/api/v1/search"],
            },
        }
        after = {
            **before,
            "modules": {
                **before["modules"],
                "devices": ["/api/v1/notifications", "/api/v1/client"],
            },
        }
        changed = claims.changed_claims(
            ["contract/routing.json"], "pim-api", before, after)
        self.assertEqual({"devices"}, changed)

        current = pull(1, "WO-20261229-02", *changed)
        same_module = pull(2, "WO-20261229-03", "devices")
        unrelated_modules = pull(3, "WO-20261229-04", "admin", "files", "workspace")
        self.assertEqual(
            [(same_module["html_url"], ["devices"])],
            claims.conflicts(current, changed, [current, same_module, unrelated_modules]))
        related_same_module = pull(4, "WO-20261229-02", "devices")
        self.assertEqual(
            [], claims.conflicts(current, changed, [current, related_same_module]))

    def test_api_routing_ownership_move_claims_both_affected_modules(self):
        before = {
            "schemaVersion": 1,
            "fallbackPath": "/api/{path}",
            "modules": {
                "devices": ["/api/v1/notifications", "/api/v1/client"],
                "admin": ["/api/v1/admin"],
            },
        }
        after = {
            **before,
            "modules": {
                "devices": ["/api/v1/client"],
                "admin": ["/api/v1/admin", "/api/v1/notifications"],
            },
        }
        self.assertEqual(
            {"devices", "admin"},
            claims.changed_claims(
                ["contract/routing.json"], "pim-api", before, after))

    def test_routing_global_change_unparseable_or_missing_snapshot_falls_back_to_shared(self):
        valid = {
            "schemaVersion": 1,
            "fallbackPath": "/api/{path}",
            "modules": {"devices": ["/api/v1/notifications"]},
        }
        global_change = {**valid, "fallbackPath": "/api/v2/{path}"}
        self.assertEqual(
            {"shared"},
            claims.changed_claims(
                ["contract/routing.json"], "pim-api", valid, global_change))
        self.assertEqual(
            {"shared"},
            claims.changed_claims(
                ["contract/routing.json"], "pim-api", valid, {"modules": []}))
        self.assertEqual(
            {"shared"},
            claims.changed_claims(
                ["contract/routing.json"], "pim-api", valid, "invalid-json"))
        self.assertEqual(
            {"shared"},
            claims.changed_claims(["contract/routing.json"], "pim-api"))

    def test_non_api_routing_change_keeps_shared_claim(self):
        self.assertEqual(
            {"shared"},
            claims.changed_claims(["contract/routing.json"], "pim-android"))

    def test_no_external_work_order_is_allowed_and_claims_still_conflict(self):
        first = pull(1, "Feature without external order", "calendar")
        second = pull(2, "Another feature without external order", "calendar")
        self.assertIsNone(claims.work_order(first))
        self.assertEqual([(second["html_url"], ["calendar"])],
                         claims.conflicts(first, {"calendar"}, [first, second]))

    def test_manifest_only_pr_claims_its_module(self):
        self.assertEqual({"devices"}, claims.changed_claims([
            "scripts/contract/operations/devices.json",
            "docs/contract-transition.md",
        ]))

    def test_api_maintainer_publishes_shared_definitions(self):
        owner = {"user": {"login": "2746267826"}}
        other = {"user": {"login": "module-contributor"}}
        self.assertTrue(claims.can_publish_shared("pim-api", ["contract/shared.json"], owner))
        self.assertFalse(claims.can_publish_shared("pim-api", ["contract/shared.json"], other))
        self.assertTrue(claims.can_publish_shared("pim-windows", ["contract/shared.json"], other))


if __name__ == "__main__":
    unittest.main()
