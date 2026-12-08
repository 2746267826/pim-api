#!/usr/bin/env python3
"""Split the Test Swagger export and bundle its checked-in OpenAPI modules."""

import argparse
from collections import defaultdict
from copy import deepcopy
import json
from pathlib import Path
import sys


METHODS = frozenset(("get", "put", "post", "delete", "options", "head", "patch", "trace"))
SHARED = "shared.json"
FALLBACK = "fallback.json"
LOCAL_COMPONENTS = "#/components/"
# The Swagger filter exposes this request form inline, so it has no incoming reference.
UNREFERENCED_OWNERS = {("schemas", "StartNoteAsrBatchForm"): "native-notes"}


class ContractError(ValueError):
    pass


def unique_keys(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ContractError(f"Duplicate JSON key {key!r}")
        result[key] = value
    return result


def load(path):
    with path.open(encoding="utf-8") as stream:
        result = json.load(stream, object_pairs_hook=unique_keys)
    if not isinstance(result, dict):
        raise ContractError(f"{path} must contain a JSON object")
    return result


def encode(document):
    return (json.dumps(document, ensure_ascii=False, sort_keys=True, indent=2) + "\n").encode()


def modules(layout):
    if layout.get("schemaVersion") != 1 or not layout.get("modules"):
        raise ContractError("Expected OpenAPI routing schemaVersion 1 and at least one module")
    declared = layout["modules"]
    claimed = set()
    for module, rules in declared.items():
        if not module or not all(ch.isascii() and (ch.islower() or ch.isdigit() or ch == "-") for ch in module):
            raise ContractError(f"Invalid module name {module!r}")
        if module in {"shared", "fallback"} or not isinstance(rules, list) or not rules:
            raise ContractError(f"Invalid route rules for module {module!r}")
        for rule in rules:
            if not isinstance(rule, str) or not rule.startswith("/") or rule.endswith("/") or rule in claimed:
                raise ContractError(f"Invalid or duplicate route prefix {rule!r}")
            claimed.add(rule)
    if layout.get("fallbackPath") in claimed or layout.get("fallbackPath") != "/api/{path}":
        raise ContractError("The API catch-all requires its own exact fallbackPath")
    return declared


def owner_for_path(path, layout):
    if path == layout["fallbackPath"]:
        return "fallback"
    matches = [name for name, rules in layout["modules"].items()
               for rule in rules if path == rule or path.startswith(rule + "/")]
    if len(matches) != 1:
        raise ContractError(f"{path} must have exactly one module owner, found {matches}")
    return matches[0]


def module_file(module):
    return FALLBACK if module == "fallback" else f"modules/{module}.json"


def refs(node):
    if isinstance(node, dict):
        for key, value in node.items():
            if key == "$ref":
                yield node, value
            elif isinstance(value, (dict, list)):
                yield from refs(value)
    elif isinstance(node, list):
        for value in node:
            yield from refs(value)


def key_of(ref):
    if not isinstance(ref, str) or not ref.startswith(LOCAL_COMPONENTS):
        raise ContractError(f"Expected a local, named OpenAPI component, got {ref!r}")
    kind, separator, name = ref[len(LOCAL_COMPONENTS):].partition("/")
    if not kind or not separator or not name or "/" in name:
        raise ContractError(f"Invalid component reference {ref!r}")
    return kind, name.replace("~1", "/").replace("~0", "~")


def pointer(key):
    kind, name = key
    return f"{LOCAL_COMPONENTS}{kind}/{name.replace('~', '~0').replace('/', '~1')}"


def definitions(document):
    return {(kind, name): value for kind, entries in document.get("components", {}).items()
            for name, value in entries.items()}


def organized(entries):
    result = {}
    for (kind, name), value in entries.items():
        result.setdefault(kind, {})[name] = value
    return result


def operations(document):
    return {(method, path) for path, item in document.get("paths", {}).items()
            for method in item if method in METHODS}


def security_keys(document):
    nodes = [document] + [item[method] for item in document.get("paths", {}).values()
                          for method in item if method in METHODS]
    return {("securitySchemes", name) for node in nodes
            for requirement in node.get("security", []) for name in requirement}


def closure(entries, roots):
    visited = set()
    pending = list(roots)
    while pending:
        key = pending.pop()
        if key in visited:
            continue
        if key not in entries:
            raise ContractError(f"Unresolved component {pointer(key)}")
        visited.add(key)
        pending.extend(key_of(ref) for _, ref in refs(entries[key]))
    return visited


def minimal_header(source, module):
    return {"openapi": source["openapi"],
            "info": {"title": f"PIM API {module}", "version": source["info"]["version"]}}


def split(source, layout, previous_shared=None):
    declared = modules(layout)
    entries = definitions(source)
    by_module = {name: {} for name in (*declared, "fallback")}
    for path, item in source["paths"].items():
        by_module[owner_for_path(path, layout)][path] = item

    metadata = {key: value for key, value in source.items() if key not in {"paths", "components"}}
    consumers = defaultdict(set)
    for module, paths in by_module.items():
        view = {"paths": paths, **metadata}
        roots = {key_of(ref) for _, ref in refs(view)} | security_keys(view)
        for key in closure(entries, roots):
            consumers[key].add(module)
    # Transport metadata and named security schemes have a single owner even if their
    # first usage happens to occur in just one module.
    shared_roots = {key for key in entries if key[0] in {"securitySchemes", "headers", "responses"}
                    or len(consumers[key]) > 1}
    shared_roots.update(definitions(previous_shared or {}).keys() & entries.keys())
    shared_keys = closure(entries, shared_roots)
    owners = {}
    for key in entries:
        if key in shared_keys:
            file = SHARED
        elif len(consumers[key]) == 1:
            file = module_file(next(iter(consumers[key])))
        elif key in UNREFERENCED_OWNERS and UNREFERENCED_OWNERS[key] in declared:
            file = module_file(UNREFERENCED_OWNERS[key])
        else:
            raise ContractError(f"Assign an owner for unreferenced component {pointer(key)}")
        owners[key] = file

    docs = {SHARED: {**metadata, "paths": {},
                     "components": organized({key: value for key, value in entries.items()
                                              if owners[key] == SHARED})}}
    for module, paths in by_module.items():
        file = module_file(module)
        view = {**minimal_header(source, module), "paths": paths}
        local = {key: value for key, value in entries.items() if owners[key] == file}
        for key in security_keys({**metadata, "paths": paths}):
            local[key] = {"$ref": pointer(key)}
        view["components"] = organized(local)
        docs[file] = view
    for file, document in docs.items():
        docs[file] = deepcopy(document)
        for node, ref in refs(docs[file]):
            key = key_of(ref)
            target = owners.get(key)
            if target is None:
                raise ContractError(f"{file} refers to absent component {ref!r}")
            if target == file:
                continue
            if target != SHARED:
                raise ContractError(f"{file} refers to private component {ref!r} from {target}")
            node["$ref"] = ("../" if file.startswith("modules/") else "./") + SHARED + ref
    return docs


def read_documents(directory, layout):
    expected = {module_file(module) for module in modules(layout)} | {SHARED, FALLBACK}
    actual = {path.relative_to(directory).as_posix() for path in (directory / "modules").glob("*.json")}
    actual.update(file for file in (SHARED, FALLBACK) if (directory / file).is_file())
    if expected != actual:
        raise ContractError(f"Missing documents {sorted(expected - actual)}, unexpected {sorted(actual - expected)}")
    return {file: load(directory / file) for file in sorted(expected)}


def restore(layout, docs):
    shared = docs[SHARED]
    shared_components = definitions(shared)
    output = {key: value for key, value in shared.items() if key not in {"paths", "components"}}
    paths = {}
    entries = {}
    if shared.get("paths") or "paths" not in shared:
        raise ContractError("shared.json must declare an empty paths object")
    for file, original in docs.items():
        document = deepcopy(original)
        local = definitions(document)
        for node, ref in refs(document):
            if ref.startswith(LOCAL_COMPONENTS):
                if key_of(ref) not in local:
                    raise ContractError(f"{file} has a dangling local reference {ref}")
                continue
            prefix = ("../" if file.startswith("modules/") else "./") + SHARED
            if file == SHARED or not ref.startswith(prefix + LOCAL_COMPONENTS):
                raise ContractError(f"{file} has an unsupported external reference {ref!r}")
            converted = ref[len(prefix):]
            if key_of(converted) not in shared_components:
                raise ContractError(f"{file} has a dangling shared reference {ref}")
            node["$ref"] = converted
        for key, value in local.items():
            if file != SHARED and key in shared_components:
                if key[0] != "securitySchemes" or value != {"$ref": pointer(key)}:
                    raise ContractError(f"{file} cannot redefine shared component {pointer(key)}")
                continue
            if key in entries:
                raise ContractError(f"Duplicate component definition {pointer(key)}")
            entries[key] = value
        for path, value in document["paths"].items():
            owner = module_file(owner_for_path(path, layout))
            if path in paths or file != owner:
                raise ContractError(f"{path} belongs in {owner}, found in {file}")
            paths[path] = value
    return {**output, "paths": paths, "components": organized(entries)}


def bundle(aggregate, selected_paths=None, complete_components=()):
    paths = aggregate["paths"] if selected_paths is None else selected_paths
    view = {**aggregate, "paths": paths}
    entries = definitions(aggregate)
    view.pop("components", None)
    roots = {key_of(ref) for _, ref in refs(view)} | security_keys(view) | set(complete_components)
    keys = closure(entries, roots)
    return {**view, "components": organized({key: entries[key] for key in keys})}


def require_equal(expected, actual):
    if operations(expected) != operations(actual):
        missing = sorted(operations(expected) - operations(actual))
        added = sorted(operations(actual) - operations(expected))
        raise ContractError(f"Operation sets differ, missing {missing}, unexpected {added}")
    differences = [
        f"{section}/{name}" for section in ("paths", "components")
        for name in sorted(expected.get(section, {}).keys() | actual.get(section, {}).keys())
        if expected.get(section, {}).get(name) != actual.get(section, {}).get(name)
    ]
    if expected != actual:
        raise ContractError(f"Aggregate is not semantically equal to the Test Swagger export; differences: {differences}")


def module_bundle(aggregate, layout, module, complete_components=()):
    paths = {path: item for path, item in aggregate["paths"].items()
             if owner_for_path(path, layout) == module}
    return bundle(aggregate, paths, complete_components)


def affected(before, after, layout):
    previous = restore(layout, before)
    current = restore(layout, after)
    return [name for name in modules(layout)
            if module_bundle(previous, layout, name, definitions(before[module_file(name)])) !=
            module_bundle(current, layout, name, definitions(after[module_file(name)]))]


def write(path, document):
    data = encode(document)
    if path.is_file() and path.read_bytes() == data:
        return
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_bytes(data)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--directory", type=Path, default=Path("contract"))
    commands = parser.add_subparsers(dest="command", required=True)
    for command in ("split", "verify"):
        sub = commands.add_parser(command)
        sub.add_argument("swagger", type=Path)
    merge = commands.add_parser("aggregate")
    merge.add_argument("output", type=Path)
    packaged = commands.add_parser("bundle")
    packaged.add_argument("output_directory", type=Path)
    changes = commands.add_parser("affected")
    changes.add_argument("base_directory", type=Path)
    args = parser.parse_args()
    directory = args.directory
    layout = load(directory / "routing.json")
    if args.command == "split":
        previous = load(directory / SHARED) if (directory / SHARED).exists() else None
        original = load(args.swagger)
        docs = split(original, layout, previous)
        require_equal(original, restore(layout, docs))
        for file, document in docs.items():
            write(directory / file, document)
    else:
        docs = read_documents(directory, layout)
        restored = restore(layout, docs)
        if args.command == "verify":
            original = load(args.swagger)
            require_equal(original, restored)
            expected = split(original, layout, docs[SHARED])
            stale = [file for file in expected if expected[file] != docs[file]]
            if stale:
                raise ContractError(f"Module definitions differ from the Test Swagger export: {stale}")
            def_count = len(definitions(restored))
            op_count = len(operations(restored))
            print(f"Verified {len(layout['modules'])} modules, {op_count} operations, {def_count} components")
        elif args.command == "aggregate":
            write(args.output, restored)
        elif args.command == "bundle":
            for module in (*layout["modules"], "fallback"):
                file = module_file(module)
                write(args.output_directory / f"{module}.json", module_bundle(
                    restored, layout, module, definitions(docs[file])))
            write(args.output_directory / "shared.json", bundle(restored, {}, definitions(docs[SHARED])))
        elif args.command == "affected":
            base = read_documents(args.base_directory, layout)
            print(json.dumps(affected(base, docs, layout)))


if __name__ == "__main__":
    try:
        main()
    except (ContractError, KeyError, OSError, TypeError, AttributeError) as error:
        print(f"OpenAPI module error: {error}", file=sys.stderr)
        sys.exit(1)
