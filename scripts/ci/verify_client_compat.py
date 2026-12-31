#!/usr/bin/env python3
"""Check wire compatibility against the API shape used by pinned client releases."""

import argparse
import json
import os
from pathlib import Path
import re
import sys
from urllib.error import HTTPError
import urllib.request

from openapi_modules import ContractError, key_of, load, module_file, restore

APPROVED_RESPONSE_FIELD_REMOVALS = {
    ("get", "/api/client/shell/latest"): frozenset({
        "shellAndroidUrl", "shellAndroidVersion", "shellWindowsUrl", "shellWindowsVersion",
    }),
    ("get", "/api/v1/client/shell/latest"): frozenset({
        "shellAndroidUrl", "shellAndroidVersion", "shellWindowsUrl", "shellWindowsVersion",
    }),
    ("get", "/api/version"): frozenset({
        "shellAndroidVersion", "shellWindowsVersion",
    }),
}
APPROVED_REQUEST_PARAMETER_REMOVALS = {
    ("get", "/api/v1/search"): frozenset({("query", "type"), ("query", "limit")}),
}
APPROVED_RESPONSE_ENUM_ADDITIONS = {
    ("get", "/api/v1/status", "#/components/schemas/StatusComponentKind"): frozenset({8}),
}


def read_source(client, relative, fixtures, missing_ok=False):
    name = client["repo"]
    if name not in {"pim-android", "pim-windows"} or not re.fullmatch(r"[0-9a-f]{40}", client["commit"]):
        raise ContractError(f"Invalid compatibility client {name}")
    if fixtures:
        path = fixtures / name / relative
        return None if missing_ok and not path.is_file() else load(path)
    url = f"https://raw.githubusercontent.com/2746267826/{name}/{client['commit']}/{relative}"
    try:
        with urllib.request.urlopen(url, timeout=30) as response:
            if response.geturl() != url:
                raise ContractError(f"Unexpected redirect for {name}:{relative}")
            return json.load(response)
    except HTTPError as error:
        if error.code == 404 and missing_ok:
            return None
        raise


def baseline(client, fixtures):
    layout = read_source(client, "contract/routing.json", fixtures, missing_ok=True)
    if layout is None:
        document = read_source(client, "contract/openapi.json", fixtures)
        registry = read_source(client, "scripts/contract/client-operations.json", fixtures)["operations"]
        return document, registry

    documents = {"shared.json": read_source(client, "contract/shared.json", fixtures)}
    operations = []
    for name in layout["modules"]:
        relative = module_file(name)
        document = read_source(client, f"contract/{relative}", fixtures, missing_ok=True)
        manifest = read_source(client, f"scripts/contract/operations/{name}.json", fixtures, missing_ok=True)
        if document is not None and manifest is not None:
            documents[relative] = document
            operations.extend(manifest["operations"])
        elif document is not None or manifest is not None:
            raise ContractError(f'{client["repo"]} has an incomplete released module {name}')
    if not operations:
        raise ContractError(f'{client["repo"]} release has no operation declarations')
    return restore(layout, documents), operations


class Compatibility:
    def __init__(
        self,
        baseline,
        current,
        accepts_unknown,
        approved_response_field_removals=None,
        approved_request_parameter_removals=None,
        approved_response_enum_additions=None,
    ):
        self.baseline = baseline
        self.current = current
        self.accepts_unknown = accepts_unknown
        self.approved_response_field_removals = approved_response_field_removals or {}
        self.approved_request_parameter_removals = approved_request_parameter_removals or {}
        self.approved_response_enum_additions = approved_response_enum_additions or {}
        self.visited = set()
        self.problems = []

    def compare(self, entry):
        method, path = entry["method"].lower(), entry["path"]
        self.visited = set()
        before_path = self.baseline["paths"][path]
        after_path = self.current["paths"].get(path, {})
        old, new = before_path[method], after_path.get(method)
        label = f"{method.upper()} {path}"
        if new is None:
            self.problem(label, "removed operation")
            return
        for prop in ("security", "servers"):
            if old.get(prop, self.baseline.get(prop)) != new.get(prop, self.current.get(prop)):
                self.problem(label, f"{prop} changed")
        for scheme in {name for requirement in old.get("security", self.baseline.get("security", []))
                       for name in requirement}:
            previous = self.baseline["components"]["securitySchemes"].get(scheme)
            current = self.current["components"]["securitySchemes"].get(scheme)
            if previous != current:
                self.problem(label, f"security scheme {scheme} changed")
        approved_parameters = self.approved_request_parameter_removals.get((method, path), set())
        self.parameters(
            label,
            before_path.get("parameters", []) + old.get("parameters", []),
            after_path.get("parameters", []) + new.get("parameters", []),
            approved_parameters,
        )
        if old.get("requestBody") or new.get("requestBody"):
            former, latter = old.get("requestBody", {}), new.get("requestBody", {})
            if latter.get("required") and not former.get("required"):
                self.problem(label, "request body became required")
            self.content(label + " request", former, latter, "request")
        before = {code: value for code, value in old["responses"].items() if code.startswith("2")}
        after = {code: value for code, value in new["responses"].items() if code.startswith("2")}
        for code in before.keys() | after.keys():
            if code in before and code not in after:
                self.problem(label, f"removed success response {code}")
            elif code not in before:
                self.problem(label, f"added success response {code}")
            else:
                former = self.resolve(self.baseline, before[code])
                latter = self.resolve(self.current, after[code])
                approved_fields = self.approved_response_field_removals.get((method, path), set())
                approved_enums = self.approved_response_enum_additions.get((method, path), {})
                self.content(
                    f"{label} response {code}", former, latter, "response",
                    approved_fields, approved_enums,
                )
                if former.get("headers", {}) != latter.get("headers", {}):
                    self.problem(label, f"success response header contract changed for {code}")

    def problem(self, label, detail):
        self.problems.append(f"{label}: {detail}")

    def parameters(self, label, before, after, approved_removals=None):
        approved_removals = approved_removals or set()
        old = {(p.get("in"), p.get("name")): p for p in before}
        new = {(p.get("in"), p.get("name")): p for p in after}
        for key, param in new.items():
            if param.get("required") and (key not in old or not old[key].get("required")):
                self.problem(label, f"required parameter added or tightened: {key}")
        for key, param in old.items():
            if key not in new:
                if key not in approved_removals:
                    self.problem(label, f"removed parameter {key}")
                continue
            candidate = new[key]
            if any(param.get(field) != candidate.get(field) for field in ("style", "explode", "allowReserved")):
                self.problem(label, f"parameter encoding changed: {key}")
            self.schema(f"{label} parameter {key}", param.get("schema", {}), candidate.get("schema", {}),
                        "request")

    def content(
        self, label, before, after, direction, approved_response_field_removals=None,
        approved_response_enum_additions=None,
    ):
        old, new = before.get("content", {}), after.get("content", {})
        if old.keys() - new.keys():
            self.problem(label, f"removed media types {sorted(old.keys() - new.keys())}")
        for media in old.keys() & new.keys():
            if old[media].get("encoding") != new[media].get("encoding"):
                self.problem(label, f"{media} encoding changed")
            self.schema(
                f"{label} {media}", old[media].get("schema", {}), new[media].get("schema", {}),
                direction, approved_response_field_removals, approved_response_enum_additions,
            )

    def resolve(self, document, schema):
        if "$ref" in schema:
            kind, name = key_of(schema["$ref"])
            return document["components"][kind][name]
        return schema

    def schema(
        self, label, old, new, direction, approved_response_field_removals=None,
        approved_response_enum_additions=None,
    ):
        old_reference = old.get("$ref")
        new_reference = new.get("$ref")
        if "$ref" in old and "$ref" in new:
            identity = (direction, old["$ref"], new["$ref"])
            if identity in self.visited:
                return
            self.visited.add(identity)
        old = self.resolve(self.baseline, old)
        new = self.resolve(self.current, new)
        for combinator in ("allOf", "anyOf", "oneOf"):
            previous = old.get(combinator, [])
            current = new.get(combinator, [])
            if len(previous) != len(current):
                self.problem(label, f"schema alternatives changed: {combinator}")
            for index, (former, latter) in enumerate(zip(previous, current)):
                self.schema(
                    f"{label}/{combinator}/{index}", former, latter, direction,
                    approved_response_field_removals, approved_response_enum_additions,
                )
        approved_enum_values = set()
        if direction == "response" and old_reference == new_reference:
            approved_enum_values = (approved_response_enum_additions or {}).get(old_reference, set())
        old_enum_values = old.get("enum")
        new_enum_values = new.get("enum")
        old_enum_names = old.get("x-enum-varnames")
        new_enum_names = new.get("x-enum-varnames")
        approved_enum_names_append = (
            bool(approved_enum_values)
            and isinstance(old_enum_values, list)
            and isinstance(new_enum_values, list)
            and isinstance(old_enum_names, list)
            and isinstance(new_enum_names, list)
            and new_enum_values[:len(old_enum_values)] == old_enum_values
            and len(new_enum_values[len(old_enum_values):]) == len(approved_enum_values)
            and set(new_enum_values[len(old_enum_values):]) == approved_enum_values
            and len(old_enum_names) == len(old_enum_values)
            and len(new_enum_names) == len(new_enum_values)
            and new_enum_names[:len(old_enum_names)] == old_enum_names
        )
        compared = {"description", "example", "examples", "title", "deprecated", "externalDocs",
                    "properties", "items", "required", "enum", "nullable", "additionalProperties",
                    "allOf", "anyOf", "oneOf"}
        keys = (old.keys() | new.keys()) - compared
        if approved_enum_names_append:
            keys.discard("x-enum-varnames")
        for key in sorted(keys):
            if old.get(key) != new.get(key):
                self.problem(label, f"schema constraint changed: {key}")
        for key in ("items", "additionalProperties"):
            before, after = old.get(key), new.get(key)
            if isinstance(before, dict) and isinstance(after, dict):
                self.schema(
                    f"{label}/{key}", before, after, direction,
                    approved_response_field_removals, approved_response_enum_additions,
                )
            elif before != after:
                self.problem(label, f"schema shape changed: {key}")
        old_values, new_values = old.get("enum"), new.get("enum")
        if old_values is not None and new_values is not None:
            if direction == "request":
                incompatible = any(item not in new_values for item in old_values)
            else:
                incompatible = any(
                    item not in old_values and item not in approved_enum_values for item in new_values
                )
            if incompatible:
                self.problem(label, f"{direction} enum became incompatible")
        elif old_values != new_values:
            forbidden = new_values is not None if direction == "request" else old_values is not None
            if forbidden:
                self.problem(label, f"{direction} enum became incompatible")
        if old.get("nullable", False) != new.get("nullable", False):
            forbidden = not new.get("nullable") if direction == "request" else new.get("nullable")
            if forbidden:
                self.problem(label, f"{direction} nullability became incompatible")
        old_props, new_props = old.get("properties", {}), new.get("properties", {})
        old_required, new_required = set(old.get("required", [])), set(new.get("required", []))
        if direction == "request" and new_required - old_required:
            self.problem(label, f"new required fields {sorted(new_required - old_required)}")
        if direction == "response" and old_required - new_required:
            self.problem(label, f"formerly required fields may disappear {sorted(old_required - new_required)}")
        removed_fields = old_props.keys() - new_props.keys()
        if approved_response_field_removals:
            removed_fields = removed_fields - approved_response_field_removals
        if removed_fields:
            self.problem(label, f"fields removed {sorted(removed_fields)}")
        if direction == "response" and not self.accepts_unknown and new_props.keys() - old_props.keys():
            self.problem(label, f"reader rejects new response fields {sorted(new_props.keys() - old_props.keys())}")
        for name in sorted(old_props.keys() & new_props.keys()):
            self.schema(
                f"{label}/{name}", old_props[name], new_props[name], direction,
                approved_response_field_removals, approved_response_enum_additions,
            )


def load_approved_response_field_removals(policy):
    entries = policy.get("approvedResponseFieldRemovals", [])
    if not isinstance(entries, list):
        raise ContractError("approvedResponseFieldRemovals must be a list")

    approved = {}
    for entry in entries:
        if not isinstance(entry, dict):
            raise ContractError("Each approved response field removal must be an object")
        method, path = entry.get("method"), entry.get("path")
        fields, reason = entry.get("fields"), entry.get("reason")
        if not isinstance(method, str) or not method or not isinstance(path, str) or not path:
            raise ContractError("Approved response field removals need a method and path")
        if not isinstance(fields, list) or not fields or not all(isinstance(field, str) and field for field in fields):
            raise ContractError("Approved response field removals need nonempty field names")
        if len(set(fields)) != len(fields) or not isinstance(reason, str) or not reason.strip():
            raise ContractError("Approved response field removals need unique fields and a reason")
        key = (method.lower(), path)
        if key in approved:
            raise ContractError(f"Duplicate approved response field removal operation {method.upper()} {path}")
        allowed_fields = APPROVED_RESPONSE_FIELD_REMOVALS.get(key)
        if allowed_fields is None:
            raise ContractError(f"Unapproved response field removal operation {method.upper()} {path}")
        unapproved_fields = set(fields) - allowed_fields
        if unapproved_fields:
            raise ContractError(
                f"Unapproved response field removal fields for {method.upper()} {path}: "
                f"{sorted(unapproved_fields)}"
            )
        approved[key] = set(fields)
    return approved


def load_approved_request_parameter_removals(policy):
    entries = policy.get("approvedRequestParameterRemovals", [])
    if not isinstance(entries, list):
        raise ContractError("approvedRequestParameterRemovals must be a list")

    approved = {}
    for entry in entries:
        if not isinstance(entry, dict):
            raise ContractError("Each approved request parameter removal must be an object")
        method, path = entry.get("method"), entry.get("path")
        parameters, reason = entry.get("parameters"), entry.get("reason")
        if not isinstance(method, str) or not method or not isinstance(path, str) or not path:
            raise ContractError("Approved request parameter removals need a method and path")
        if not isinstance(parameters, list) or not parameters:
            raise ContractError("Approved request parameter removals need nonempty parameters")
        keys = []
        for parameter in parameters:
            if not isinstance(parameter, dict):
                raise ContractError("Approved request parameters must be objects")
            location, name = parameter.get("in"), parameter.get("name")
            if location != "query" or not isinstance(name, str) or not name:
                raise ContractError("Approved request parameters need query location and a name")
            keys.append((location, name))
        if len(set(keys)) != len(keys) or not isinstance(reason, str) or not reason.strip():
            raise ContractError("Approved request parameter removals need unique parameters and a reason")
        key = (method.lower(), path)
        if key in approved:
            raise ContractError(f"Duplicate approved request parameter removal operation {method.upper()} {path}")
        allowed = APPROVED_REQUEST_PARAMETER_REMOVALS.get(key)
        if allowed is None:
            raise ContractError(f"Unapproved request parameter removal operation {method.upper()} {path}")
        unapproved = set(keys) - allowed
        if unapproved:
            raise ContractError(
                f"Unapproved request parameter removals for {method.upper()} {path}: {sorted(unapproved)}"
            )
        approved[key] = set(keys)
    return approved


def load_approved_response_enum_additions(policy):
    entries = policy.get("approvedResponseEnumAdditions", [])
    if not isinstance(entries, list):
        raise ContractError("approvedResponseEnumAdditions must be a list")

    approved = {}
    for entry in entries:
        if not isinstance(entry, dict):
            raise ContractError("Each approved response enum addition must be an object")
        method, path = entry.get("method"), entry.get("path")
        reference, values, reason = entry.get("schemaRef"), entry.get("values"), entry.get("reason")
        if not isinstance(method, str) or not method or not isinstance(path, str) or not path:
            raise ContractError("Approved response enum additions need a method and path")
        if not isinstance(reference, str) or not reference.startswith("#/components/schemas/"):
            raise ContractError("Approved response enum additions need a component schema reference")
        if not isinstance(values, list) or not values or not all(type(value) is int for value in values):
            raise ContractError("Approved response enum additions need nonempty integer values")
        if len(set(values)) != len(values) or not isinstance(reason, str) or not reason.strip():
            raise ContractError("Approved response enum additions need unique values and a reason")
        key = (method.lower(), path)
        allowed = APPROVED_RESPONSE_ENUM_ADDITIONS.get((key[0], key[1], reference))
        if allowed is None:
            raise ContractError(f"Unapproved response enum schema {method.upper()} {path} {reference}")
        if key not in approved:
            approved[key] = {}
        if reference in approved[key]:
            raise ContractError(f"Duplicate approved response enum addition {method.upper()} {path} {reference}")
        unapproved = set(values) - allowed
        if unapproved:
            raise ContractError(
                f"Unapproved response enum values for {method.upper()} {path}: {sorted(unapproved)}"
            )
        approved[key][reference] = set(values)
    return approved


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("current", type=Path)
    parser.add_argument("--policy", type=Path, default=Path("contract/compatibility-clients.json"))
    parser.add_argument("--fixture-root", type=Path)
    args = parser.parse_args()
    if args.fixture_root and (os.environ.get("CI") or os.environ.get("GITHUB_ACTIONS")):
        parser.error("Local compatibility fixtures are only available outside CI")
    current = load(args.current)
    policy = load(args.policy)
    if policy.get("schemaVersion") != 1 or not policy.get("clients"):
        raise ContractError("Expected pinned client compatibility baselines")
    approved_response_field_removals = load_approved_response_field_removals(policy)
    approved_request_parameter_removals = load_approved_request_parameter_removals(policy)
    approved_response_enum_additions = load_approved_response_enum_additions(policy)
    failures = []
    for client in policy["clients"]:
        before, operations = baseline(client, args.fixture_root)
        existing = {(entry["method"], entry["path"]) for entry in operations}
        direct_paths = ["/health", "/api/version"] if client["repo"] == "pim-android" else ["/health"]
        operations.extend({"method": "GET", "path": path} for path in direct_paths
                          if ("GET", path) not in existing)
        check = Compatibility(
            before, current, client["acceptsUnknownResponseFields"],
            approved_response_field_removals, approved_request_parameter_removals,
            approved_response_enum_additions,
        )
        for entry in operations:
            check.compare(entry)
        failures.extend(f'{client["release"]} {problem}' for problem in check.problems)
        print(f'{client["release"]}: checked {len(operations)} operations')
    if failures:
        raise ContractError("\n".join(failures))


if __name__ == "__main__":
    try:
        main()
    except (ValueError, OSError, KeyError, AttributeError) as error:
        print(f"Client API compatibility error: {error}", file=sys.stderr)
        sys.exit(1)
