import json
from pathlib import Path
import unittest

from openapi_modules import ContractError
from verify_client_compat import (
    Compatibility,
    load_approved_request_parameter_removals,
    load_approved_response_enum_additions,
    load_approved_response_field_removals,
)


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

    def test_approved_search_parameter_removals_are_limited_to_type_and_limit(self):
        policy = compatibility_policy()
        approved = load_approved_request_parameter_removals(policy)
        self.assertEqual(
            {
                ("get", "/api/v1/search"): {
                    ("query", "type"), ("query", "limit"),
                },
            },
            approved,
        )

        old = document(obj(["id"], ["id"]), obj(["id"], ["id"]),
                       path="/api/v1/search", method="get")
        new = document(obj(["id"], ["id"]), obj(["id"], ["id"]),
                       path="/api/v1/search", method="get")
        old["paths"]["/api/v1/search"]["get"]["parameters"] = [
            {"in": "query", "name": name, "schema": {"type": "string"}}
            for name in ("q", "type", "limit")
        ]
        new["paths"]["/api/v1/search"]["get"]["parameters"] = [
            {"in": "query", "name": "q", "schema": {"type": "string"}}
        ]
        check = Compatibility(old, new, True, approved_request_parameter_removals=approved)
        check.compare({"path": "/api/v1/search", "method": "GET"})
        self.assertEqual([], check.problems)

        check = Compatibility(old, new, True)
        check.compare({"path": "/api/v1/search", "method": "GET"})
        self.assertEqual(2, len(check.problems))

    def test_approved_search_parameter_removal_does_not_require_every_legacy_parameter(self):
        policy = compatibility_policy()
        approved = load_approved_request_parameter_removals(policy)
        old = document(obj(["id"], ["id"]), obj(["id"], ["id"]),
                       path="/api/v1/search", method="get")
        new = document(obj(["id"], ["id"]), obj(["id"], ["id"]),
                       path="/api/v1/search", method="get")
        old["paths"]["/api/v1/search"]["get"]["parameters"] = [
            {"in": "query", "name": "type", "schema": {"type": "string"}},
        ]
        new["paths"]["/api/v1/search"]["get"]["parameters"] = []

        check = Compatibility(old, new, True, approved_request_parameter_removals=approved)
        check.compare({"path": "/api/v1/search", "method": "GET"})
        self.assertEqual([], check.problems)

    def test_approved_status_enum_addition_is_limited_to_search_index_value(self):
        policy = compatibility_policy()
        approved = load_approved_response_enum_additions(policy)
        self.assertEqual(
            {
                ("get", "/api/v1/status"): {
                    "#/components/schemas/StatusComponentKind": {8},
                },
            },
            approved,
        )
        path = "/api/v1/status"
        reference = {"$ref": "#/components/schemas/StatusComponentKind"}
        old = {
            "paths": {path: {"get": {"responses": {
                "200": {"content": {"application/json": {"schema": reference}}},
            }}}},
            "components": {"schemas": {"StatusComponentKind": {
                "type": "integer",
                "enum": list(range(8)),
                "x-enum-varnames": ["Api", "Database", "Storage", "TextExtraction",
                                       "Daemon", "ActivityWatch", "KeyStats", "BackgroundJobs"],
            }}},
        }
        new = {
            "paths": {path: {"get": {"responses": {
                "200": {"content": {"application/json": {"schema": reference}}},
            }}}},
            "components": {"schemas": {"StatusComponentKind": {
                "type": "integer",
                "enum": list(range(9)),
                "x-enum-varnames": ["Api", "Database", "Storage", "TextExtraction",
                                       "Daemon", "ActivityWatch", "KeyStats", "BackgroundJobs",
                                       "SearchIndex"],
            }}},
        }
        check = Compatibility(old, new, True, approved_response_enum_additions=approved)
        check.compare({"path": path, "method": "GET"})
        self.assertEqual([], check.problems)

        check = Compatibility(old, new, True)
        check.compare({"path": path, "method": "GET"})
        self.assertEqual(2, len(check.problems))

    def test_approved_status_enum_addition_does_not_allow_existing_name_changes(self):
        policy = compatibility_policy()
        approved = load_approved_response_enum_additions(policy)
        path = "/api/v1/status"
        reference = {"$ref": "#/components/schemas/StatusComponentKind"}
        names = ["Api", "Database", "Storage", "TextExtraction",
                 "Daemon", "ActivityWatch", "KeyStats", "BackgroundJobs"]
        old = {
            "paths": {path: {"get": {"responses": {
                "200": {"content": {"application/json": {"schema": reference}}},
            }}}},
            "components": {"schemas": {"StatusComponentKind": {
                "type": "integer", "enum": list(range(8)), "x-enum-varnames": names,
            }}},
        }
        new = {
            "paths": {path: {"get": {"responses": {
                "200": {"content": {"application/json": {"schema": reference}}},
            }}}},
            "components": {"schemas": {"StatusComponentKind": {
                "type": "integer",
                "enum": list(range(9)),
                "x-enum-varnames": ["RenamedApi", *names[1:], "SearchIndex"],
            }}},
        }
        check = Compatibility(old, new, True, approved_response_enum_additions=approved)
        check.compare({"path": path, "method": "GET"})
        self.assertEqual(
            [
                "GET /api/v1/status response 200 application/json: "
                "schema constraint changed: x-enum-varnames",
            ],
            check.problems,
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

    def test_request_parameter_policy_rejects_an_unapproved_name(self):
        policy = compatibility_policy()
        policy["approvedRequestParameterRemovals"][0]["parameters"].append(
            {"in": "query", "name": "scope"}
        )
        with self.assertRaisesRegex(ContractError, "Unapproved request parameter removals"):
            load_approved_request_parameter_removals(policy)

    def test_request_parameter_policy_rejects_an_unapproved_operation(self):
        policy = compatibility_policy()
        policy["approvedRequestParameterRemovals"][0]["path"] = "/api/v1/calendar"
        with self.assertRaisesRegex(ContractError, "Unapproved request parameter removal operation"):
            load_approved_request_parameter_removals(policy)

    def test_response_enum_policy_rejects_an_unapproved_value(self):
        policy = compatibility_policy()
        policy["approvedResponseEnumAdditions"][0]["values"].append(9)
        with self.assertRaisesRegex(ContractError, "Unapproved response enum values"):
            load_approved_response_enum_additions(policy)

    def test_response_enum_policy_rejects_an_unapproved_schema(self):
        policy = compatibility_policy()
        policy["approvedResponseEnumAdditions"][0]["schemaRef"] = "#/components/schemas/UnrelatedStatus"
        with self.assertRaisesRegex(ContractError, "Unapproved response enum schema"):
            load_approved_response_enum_additions(policy)

    def test_omitted_response_field_or_required_request_field_fails(self):
        old = document(obj(["id"], ["id"]), obj(["id"], ["id"]))
        new = document(obj([], []), obj(["id", "phase"], ["id", "phase"]))
        check = Compatibility(old, new, True)
        check.compare({"path": "/example", "method": "POST"})
        self.assertTrue(any("new required fields" in problem for problem in check.problems))
        self.assertTrue(any("required fields may disappear" in problem for problem in check.problems))


if __name__ == "__main__":
    unittest.main()
