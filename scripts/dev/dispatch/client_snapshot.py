"""Verify native module projections against immutable API sources, without running client code."""

from copy import deepcopy
import hashlib
import json

from policy import HEX, require


METHODS = {"get", "put", "post", "delete", "patch", "head", "options", "trace"}
PREFIX = "#/components/"


def load(content):
    def unique(pairs):
        result = {}
        for name, value in pairs:
            require(name not in result, f"客户端快照 JSON 键重复：{name}")
            result[name] = value
        return result

    document = json.loads(content, object_pairs_hook=unique)
    require(isinstance(document, dict), "客户端快照须为 JSON 对象")
    return document


def encode(document):
    return (json.dumps(document, sort_keys=True, indent=2, ensure_ascii=False) + "\n").encode()


def refs(value):
    if isinstance(value, dict):
        for name, child in value.items():
            if name == "$ref":
                yield value, child
            elif isinstance(child, (dict, list)):
                yield from refs(child)
    elif isinstance(value, list):
        for child in value:
            yield from refs(child)


def component(pointer):
    require(isinstance(pointer, str) and pointer.startswith(PREFIX), "客户端快照含未知外部引用")
    kind, separator, name = pointer[len(PREFIX):].partition("/")
    require(kind and separator and name and "/" not in name, "客户端快照组件引用无效")
    return kind, name.replace("~1", "/").replace("~0", "~")


def project(source, shared, operations):
    view = deepcopy(source)
    components = view.pop("components", {})
    paths = view.pop("paths")
    selected = {}
    require(operations.get("schemaVersion") == 1 and isinstance(operations.get("operations"), list)
            and operations["operations"], "客户端操作清单无效")
    for entry in operations["operations"]:
        require(isinstance(entry, dict) and isinstance(entry.get("method"), str)
                and isinstance(entry.get("path"), str), "客户端操作声明无效")
        method, path = entry["method"].lower(), entry["path"]
        require(method in METHODS and method in paths.get(path, {}), "客户端操作不在固定源中")
        item = paths[path]
        selected.setdefault(path, {name: value for name, value in item.items()
                                   if name.lower() not in METHODS})[method] = item[method]
    view["paths"] = selected
    shared_defs = shared.get("components", {})
    combined = deepcopy(shared_defs)
    for kind, values in components.items():
        group = combined.setdefault(kind, {})
        for name, definition in values.items():
            if name in group:
                require(kind == "securitySchemes" and definition == {
                    "$ref": f"../shared.json#/components/{kind}/{name}"}, "客户端模块重定义共享组件")
            else:
                group[name] = definition
    for node, pointer in refs([view, combined]):
        require(isinstance(pointer, str), "客户端快照引用须为字符串")
        if pointer.startswith("../shared.json" + PREFIX):
            node["$ref"] = pointer.removeprefix("../shared.json")
        else:
            component(pointer)
    roots = {component(pointer) for _, pointer in refs(view)}
    for item in selected.values():
        for method, operation in item.items():
            if method.lower() in METHODS:
                roots.update(("securitySchemes", name) for requirement in
                             operation.get("security", shared.get("security", [])) for name in requirement)
    included = {}
    pending = set(roots)
    while pending:
        kind, name = pending.pop()
        group = included.setdefault(kind, {})
        if name in group:
            continue
        require(name in combined.get(kind, {}), f"客户端快照引用缺失：{kind}/{name}")
        definition = combined[kind][name]
        group[name] = definition
        pending.update(component(pointer) for _, pointer in refs(definition))
    for kind, entries in list(included.items()):
        for name in entries.keys() & shared_defs.get(kind, {}).keys():
            del entries[name]
        if not entries:
            del included[kind]
    for kind, name in roots:
        if kind == "securitySchemes" and name in shared_defs.get(kind, {}):
            included.setdefault(kind, {})[name] = {"$ref": f"../shared.json#/components/{kind}/{name}"}
    view["components"] = included
    view.pop("security", None)
    view.pop("x-pim-transport-security", None)
    for node, pointer in refs(view):
        kind, name = component(pointer.removeprefix("../shared.json"))
        if name in shared_defs.get(kind, {}):
            node["$ref"] = "../shared.json" + pointer.removeprefix("../shared.json")
    return view


def verify(module, pin, source_repo, upstream, client, is_merged):
    require(isinstance(pin, str) and HEX.fullmatch(pin) and is_merged(pin), "客户端模块源不是已合入的 API commit")
    path = f"contract/modules/{module}.json"
    source = upstream(path)
    shared = upstream("contract/shared.json")
    document = load(client(path))
    lock = load(client(f"contract/locks/{module}.json"))
    expected_source = {"commit": pin, "bytes": len(source), "sha256": hashlib.sha256(source).hexdigest(),
                       "sourcePath": path,
                       "sourceUrl": f"https://raw.githubusercontent.com/{source_repo}/{pin}/{path}"}
    require(lock.get("schemaVersion") == 1 and lock.get("commit") == pin
            and lock.get("source") == expected_source, f"客户端 {module} 快照源与 reads pin 不符")
    require(lock.get("snapshotSha256") == hashlib.sha256(encode(document)).hexdigest(),
            f"客户端 {module} 快照与 lock 摘要不符")
    shared_snapshot = load(client("contract/shared.json"))
    require(shared_snapshot == load(shared), "客户端共享快照与固定 API 源不符")
    shared_lock = load(client("contract/locks/shared.json"))
    shared_pin = shared_lock.get("commit")
    shared_path = "contract/shared.json"
    shared_source = shared_lock.get("source")
    require(isinstance(shared_pin, str) and HEX.fullmatch(shared_pin)
            and is_merged(shared_pin), "客户端共享源不是已合入的 API commit")
    shared_raw = upstream(shared_path, shared_pin)
    require(shared_lock.get("schemaVersion") == 1 and shared_source == {
                "commit": shared_pin, "bytes": len(shared_raw),
                "sha256": hashlib.sha256(shared_raw).hexdigest(), "sourcePath": shared_path,
                "sourceUrl": f"https://raw.githubusercontent.com/{source_repo}/{shared_pin}/{shared_path}"}
            and shared_snapshot == load(shared_raw)
            and shared_lock.get("snapshotSha256") == hashlib.sha256(encode(shared_snapshot)).hexdigest(),
            "客户端 shared lock 来源、内容或摘要与已合入 API 源不符")
    operations = load(client(f"scripts/contract/operations/{module}.json"))
    require(document == project(load(source), load(shared), operations),
            f"客户端 {module} 快照不是固定 API 源的操作投影")
    return shared_pin if any(isinstance(pointer, str) and pointer.startswith("../shared.json")
                             for _, pointer in refs(document)) else None
