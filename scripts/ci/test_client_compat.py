import json
from pathlib import Path
import unittest

from openapi_modules import ContractError
from verify_client_compat import Compatibility, load_approved_response_field_removals


def document(response, request, path="/example", method="post"):
    return {"paths": {path: {method: {
        "requestBody": {"content": {"application/json": {"schema": request}}},
        "responses": {"200": {"content": {"application/json": {"schema": response}}}},
    }}}}


def obj(fields, required):
    return {"type": "object", "properties": {key: {"type": "string"} for key in fields},
            "required": required}


def compatibility_policy():
    policy_path = Path(__file__).resolve().parents[2] / "contract" / "compatibility-clients.json"
    return json.loads(policy_path.read_text(encoding="utf-8"))


class ClientCompatibilityTests(unittest.TestCase):
    def test_old_reader_may_ignore_a_new_required_response_field(self):
        old = document(obj(["id"], ["id"]), obj(["id"], ["id"]))
        new = document(obj(["id", "phase"], ["id", "phase"]), obj(["id"], ["id"]))
        open_reader = Compatibility(old, new, True)
        closed_reader = Compatibility(old, new, False)
        entry = {"path": "/example", "method": "POST"}
        open_reader.compare(entry)
        closed_reader.compare(entry)
        self.assertEqual([], open_reader.problems)
        self.assertTrue(closed_reader.problems)

    def test_approved_response_field_removal_is_limited_to_named_fields(self):
        old = document(
            obj(["id", "shellWindowsVersion", "unexpected"], ["id"]),
            obj(["id"], ["id"]),
            path="/api/version",
            method="get",
        )
        new = document(
            obj(["id"], ["id"]), obj(["id"], ["id"]),
            path="/api/version", method="get",
        )
        check = Compatibility(
            old, new, True,
            {("get", "/api/version"): {"shellWindowsVersion"}},
        )
        check.compare({"path": "/api/version", "method": "GET"})
        expected = ["GET /api/version response 200 application/json: fields removed ['unexpected']"]
        self.assertEqual(expected, check.problems)

    def test_approved_response_field_removal_does_not_cover_other_operations(self):
        old = document(
            obj(["id", "shellWindowsVersion"], ["id"]), obj(["id"], ["id"]), method="get",
        )
        new = document(
            obj(["id"], ["id"]), obj(["id"], ["id"]), method="get",
        )
        check = Compatibility(
            old, new, True,
            {("get", "/api/version"): {"shellWindowsVersion"}},
        )
        check.compare({"path": "/example", "method": "GET"})
        self.assertTrue(any("fields removed ['shellWindowsVersion']" in problem for problem in check.problems))

    def test_current_policy_matches_the_fixed_allowlist(self):
        policy = compatibility_policy()
        approved = load_approved_response_field_removals(policy)

        self.assertEqual(
            {
                ("get", "/api/client/shell/latest"): {
                    "shellAndroidUrl", "shellAndroidVersion", "shellWindowsUrl", "shellWindowsVersion",
                },
                ("get", "/api/v1/client/shell/latest"): {
                    "shellAndroidUrl", "shellAndroidVersion", "shellWindowsUrl", "shellWindowsVersion",
                },
                ("get", "/api/version"): {
                    "shellAndroidVersion", "shellWindowsVersion",
                },
            },
            approved,
        )

    def test_policy_rejects_an_unapproved_operation(self):
        policy = compatibility_policy()
        policy["approvedResponseFieldRemovals"].append({
            "method": "POST",
            "path": "/api/client/shell/latest",
            "fields": ["shellAndroidUrl"],
            "reason": "test",
        })

        with self.assertRaisesRegex(ContractError, "Unapproved response field removal operation"):
            load_approved_response_field_removals(policy)

    def test_policy_rejects_an_unapproved_field(self):
        policy = compatibility_policy()
        policy["approvedResponseFieldRemovals"][2]["fields"].append("shellAndroidUrl")

        with self.assertRaisesRegex(ContractError, "Unapproved response field removal fields"):
            load_approved_response_field_removals(policy)

    def test_omitted_response_field_or_required_request_field_fails(self):
        old = document(obj(["id"], ["id"]), obj(["id"], ["id"]))
        new = document(obj([], []), obj(["id", "phase"], ["id", "phase"]))
        check = Compatibility(old, new, True)
        check.compare({"path": "/example", "method": "POST"})
        self.assertTrue(any("new required fields" in problem for problem in check.problems))
        self.assertTrue(any("required fields may disappear" in problem for problem in check.problems))


if __name__ == "__main__":
    unittest.main()
