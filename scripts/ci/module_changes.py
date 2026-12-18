#!/usr/bin/env python3
"""Compare the module content at an API CI baseline and head."""

import argparse
import hashlib
import json
from pathlib import Path
import subprocess

from openapi_modules import (
    FALLBACK, SHARED, affected, encode, load, module_file, modules, read_documents, restore,
)


def revision_file(revision, name):
    result = subprocess.run(["git", "show", f"{revision}:contract/{name}"], capture_output=True)
    if result.returncode == 0:
        return json.loads(result.stdout)
    return None


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--base", required=True)
    parser.add_argument("--force", choices=("true", "false"), required=True)
    args = parser.parse_args()
    directory = Path("contract")
    layout = load(directory / "routing.json")
    current = read_documents(directory, layout)
    keys = (*modules(layout), "shared", "fallback")
    old_layout = revision_file(args.base, "routing.json") if args.base else None
    if args.force == "true" or old_layout != layout:
        changes = sorted(keys)
    else:
        previous = {file: revision_file(args.base, file) for file in current}
        if any(value is None for value in previous.values()):
            changes = sorted(keys)
        else:
            changes = affected(previous, current, layout)
            changes.extend(key for key, file in (("shared", SHARED), ("fallback", FALLBACK))
                           if current[file] != previous[file])
            # Ownership moves can change the tracked module even if its bundled
            # paths and components have the same behavior.
            changes.extend(key for key in modules(layout)
                           if current[module_file(key)] != previous[module_file(key)])
            changes = sorted(set(changes))
    aggregate = encode(restore(layout, current))
    print("modules=" + json.dumps(changes, separators=(",", ":")))
    print("changed=" + str(bool(changes)).lower())
    print("sha256=" + hashlib.sha256(aggregate).hexdigest())
    print("bytes=" + str(len(aggregate)))


if __name__ == "__main__":
    main()
