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
