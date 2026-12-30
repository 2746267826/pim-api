#!/usr/bin/env python3
"""Check open PR module claims for related work across the three PIM repositories."""

import argparse
import base64
import json
import re
import subprocess
from urllib.parse import urlsplit


REPOSITORIES = ("pim-api", "pim-android", "pim-windows")
PREFIX = "contract:"
WORK_ORDER = re.compile(r"(?<![\w-])WO-\d{8}-\d{2,}(?![\w-])", re.IGNORECASE)
MODULE_PATH = re.compile(r"^(?:contract/(?:modules|locks)|scripts/contract/operations)/([a-z0-9-]+)\.json$")
ROUTING_MODULE = re.compile(r"^[a-z0-9-]+$")


def run_gh(*args):
    return json.loads(subprocess.check_output(["gh", "api", *args], text=True, encoding="utf-8"))


def work_order(pull):
    matches = {match.upper() for item in (pull.get("title"), pull.get("body"))
               if item for match in WORK_ORDER.findall(item)}
    return next(iter(matches)) if len(matches) == 1 else None


def routing_claims(before, after):
    def modules(document):
        if not isinstance(document, dict) or not isinstance(document.get("modules"), dict):
            return None
        if not isinstance(document.get("fallbackPath"), str) or \
                not isinstance(document.get("schemaVersion"), int) or \
                isinstance(document.get("schemaVersion"), bool):
            return None
        for name, prefixes in document["modules"].items():
            if not ROUTING_MODULE.fullmatch(name) or name in {"shared", "fallback"}:
                return None
            if not isinstance(prefixes, list) or not prefixes or any(
                    not isinstance(prefix, str) or not prefix.startswith("/")
                    for prefix in prefixes):
                return None
        return document["modules"]

    before_modules = modules(before)
    after_modules = modules(after)
    if before_modules is None or after_modules is None:
        return {"shared"}
    before_global = {key: value for key, value in before.items() if key != "modules"}
    after_global = {key: value for key, value in after.items() if key != "modules"}
    if before_global != after_global:
        return {"shared"}
    return {
        name for name in before_modules.keys() | after_modules.keys()
        if before_modules.get(name) != after_modules.get(name)
    }


def changed_claims(filenames, repo=None, routing_before=None, routing_after=None):
    claims = set()
    for filename in filenames:
        if filename in {"contract/shared.json", "contract/locks/shared.json"}:
            claims.add("shared")
        elif filename == "contract/routing.json":
            if repo == "pim-api":
                claims.update(routing_claims(routing_before, routing_after))
            else:
                claims.add("shared")
        elif filename == "contract/fallback.json":
            claims.add("fallback")
        elif match := MODULE_PATH.fullmatch(filename):
            claims.add(match[1])
    return claims


def labels(pull):
    return {label["name"].removeprefix(PREFIX)
            for label in pull["labels"] if label["name"].startswith(PREFIX)}


def conflicts(current, claims, open_pulls):
    own_group = work_order(current)
    own_url = current["html_url"]
    return [(pull["html_url"], sorted(claims & labels(pull)))
            for pull in open_pulls
            if pull["html_url"] != own_url and labels(pull) & claims
            and (not own_group or work_order(pull) != own_group)]


def all_open_pulls(owner):
    return [pull for repo in REPOSITORIES
            for page in run_gh("--paginate", "--slurp",
                               f"repos/{owner}/{repo}/pulls?state=open&per_page=100")
            for pull in page]


def source_read_count(current):
    total = current["changed_files"]
    if total > 3000:
        raise SystemExit("The GitHub files API cannot inspect all paths in this PR")
    return total


def claim_files(pull):
    url = urlsplit(pull["html_url"]).path
    endpoint = f"repos{url.replace('/pull/', '/pulls/', 1)}/files?per_page=100"
    files = run_gh("--paginate", "--slurp", endpoint)
    return [name for page in files for file in page
            for name in (file["filename"], file.get("previous_filename", ""))]


def routing_at_revision(repo, revision):
    response = run_gh(
        f"repos/{repo}/contents/contract/routing.json?ref={revision}")
    if response.get("encoding") != "base64" or not isinstance(response.get("content"), str):
        return None
    try:
        encoded = "".join(response["content"].split())
        content = base64.b64decode(encoded, validate=True)
        return json.loads(content)
    except (ValueError, json.JSONDecodeError):
        return None


def can_publish_shared(repo, files, pull):
    if repo != "pim-api" or "contract/shared.json" not in files:
        return True
    return pull["user"]["login"] == "2746267826"


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--repo", required=True)
    parser.add_argument("--pr", type=int, required=True)
    args = parser.parse_args()
    owner, name = args.repo.split("/")
    if owner != "2746267826" or name not in REPOSITORIES or args.pr <= 0:
        parser.error("Expected a PIM repository and positive PR number")
    base = f"repos/{args.repo}/pulls/{args.pr}"
    current = run_gh(base)
    files = claim_files(current)
    if len(files) != 2 * source_read_count(current):
        parser.error("The PR changed while reading claims. Re-run the check")
    routing_before = None
    routing_after = None
    if name == "pim-api" and "contract/routing.json" in files:
        try:
            routing_before = routing_at_revision(args.repo, current["base"]["sha"])
            routing_after = routing_at_revision(args.repo, current["head"]["sha"])
        except (subprocess.CalledProcessError, KeyError, TypeError, ValueError):
            # A missing/unavailable routing snapshot must keep the conservative shared claim.
            routing_before = None
            routing_after = None
    claims = changed_claims(files, name, routing_before, routing_after)
    if not claims:
        return
    observed = run_gh(base)
    if observed["head"]["sha"] != current["head"]["sha"] or observed["base"]["sha"] != current["base"]["sha"]:
        parser.error("The PR head changed while reading claims. Re-run the check")
    current = observed
    if not can_publish_shared(name, files, current):
        parser.error("The API/Web contract maintainer publishes changes to contract/shared.json")
    missing = claims - labels(current)
    if missing:
        parser.error(f"Add module labels before merging: {', '.join(PREFIX + key for key in sorted(missing))}")
    collisions = conflicts(current, claims, all_open_pulls(owner))
    for url, modules in collisions:
        readable = urlsplit(url).path
        print(f"::error::Module claim collision for {', '.join(modules)} on {readable}")
    if collisions:
        raise SystemExit(1)
    order = work_order(current) or "no external work order"
    print(f"Checked module claims for {order}: {', '.join(sorted(claims))}")


if __name__ == "__main__":
    main()
