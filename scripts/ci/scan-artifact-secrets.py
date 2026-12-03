#!/usr/bin/env python3
"""扫描验收工件里的凭据，命中只报相对文件名与字段名。

只用于 CI 隔离作业：在 upload-artifact 之前检查本次准备上传的日志、JSON 报告和
浏览器证据目录。命中即退出 1，由工作流阻止工件上传；绝不打印凭据值本身。

检测两类：
* JSON 凭据键和 HAR 请求头、Cookie；
* 文本中的 JWT 或 ``Bearer <token>`` 形状。
"""

import json
import os
import re
import sys

CREDENTIAL_KEYS = {
    "token", "accesstoken", "refreshtoken", "idtoken", "password", "passwd",
    "authorization", "auth", "secret", "clientsecret", "apikey", "api_key",
    "cookie", "setcookie",
}
HAR_CREDENTIAL_HEADERS = CREDENTIAL_KEYS | {"xapikey", "xauthtoken", "proxyauthorization"}
JWT = re.compile(r"eyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}")
BEARER = re.compile(r"Bearer\s+[A-Za-z0-9._~+/-]{12,}", re.IGNORECASE)
TEXT_SUFFIXES = {
    ".json", ".log", ".txt", ".md", ".csv", ".xml", ".html", ".js", ".mjs",
    ".ts", ".tsx", ".yml", ".yaml", ".har",
}


def files(paths):
    for path in paths:
        if os.path.isdir(path):
            for base, _dirs, names in os.walk(path):
                for name in names:
                    yield os.path.join(base, name)
        elif os.path.isfile(path):
            yield path


def display(path, roots):
    for root in roots:
        if os.path.isdir(root) and os.path.commonpath([os.path.abspath(path), os.path.abspath(root)]) \
                == os.path.abspath(root):
            return os.path.relpath(path, root)
    return os.path.basename(path)


def scan_json(path, relative, hits, har=False):
    try:
        with open(path, encoding="utf-8", errors="replace") as handle:
            document = json.load(handle)
    except (json.JSONDecodeError, OSError):
        return False

    def scan_har_entries(key, entries, prefix):
        if not isinstance(entries, list):
            return
        for index, entry in enumerate(entries):
            if not isinstance(entry, dict):
                continue
            name, value = entry.get("name"), entry.get("value")
            if not isinstance(value, str) or not value.strip():
                continue
            if key == "cookies" or (isinstance(name, str) and
                                     re.sub(r"[-_]", "", name.lower()) in HAR_CREDENTIAL_HEADERS):
                hits.append(f"{relative} :: {prefix}[{index}].value")

    def walk(value, prefix):
        if isinstance(value, dict):
            for key, item in value.items():
                name = f"{prefix}.{key}" if prefix else str(key)
                if str(key).lower() in CREDENTIAL_KEYS and isinstance(item, str) and item.strip():
                    hits.append(f"{relative} :: {name}")
                if har and key in ("headers", "cookies"):
                    scan_har_entries(key, item, name)
                walk(item, name)
        elif isinstance(value, list):
            for index, item in enumerate(value):
                walk(item, f"{prefix}[{index}]")

    walk(document, "")
    return True


def scan_text(path, relative, hits):
    try:
        with open(path, encoding="utf-8", errors="replace") as handle:
            for number, line in enumerate(handle, 1):
                if JWT.search(line):
                    hits.append(f"{relative} :: 文本第 {number} 行 JWT")
                if BEARER.search(line):
                    hits.append(f"{relative} :: 文本第 {number} 行 Bearer")
    except OSError:
        pass


def main(paths):
    roots = [path for path in paths if os.path.isdir(path)]
    hits = []
    scanned = 0
    for path in files(paths):
        relative = display(path, roots)
        suffix = os.path.splitext(path)[1].lower()
        scanned += 1
        if suffix in (".json", ".har"):
            scan_json(path, relative, hits, har=suffix == ".har")
        if suffix in TEXT_SUFFIXES or suffix == "":
            scan_text(path, relative, hits)

    if hits:
        print(f"发现疑似凭据 {len(hits)} 处（只列相对文件名与字段名，不打印值）：")
        for hit in hits:
            print(f"  {hit}")
        return 1
    print(f"工件凭据扫描通过：{scanned} 个文件，无凭据键、JWT 或 Bearer 值")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
