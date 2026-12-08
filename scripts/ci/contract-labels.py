#!/usr/bin/env python3
"""Check open PR module claims for related work across the three PIM repositories."""

import argparse
import json
import re
import subprocess
from urllib.parse import urlsplit


REPOSITORIES = ("pim-api", "pim-android", "pim-windows")
PREFIX = "contract:"
WORK_ORDER = re.compile(r"(?<![\w-])WO-\d{8}-\d{2,}(?![\w-])", re.IGNORECASE)
MODULE_PATH = re.compile(r"^contract/(?:modules|locks)/([a-z0-9-]+)\.json$")


def run_gh(*args):
    return json.loads(subprocess.check_output(["gh", "api", *args], text=True, encoding="utf-8"))


def work_order(pull):
    matches = {match.upper() for item in (pull.get("title"), pull.get("body"))
               if item for match in WORK_ORDER.findall(item)}
    return next(iter(matches)) if len(matches) == 1 else None


def changed_claims(filenames):
    claims = set()
    for filename in filenames:
        if filename in {"contract/shared.json", "contract/routing.json", "contract/locks/shared.json"}:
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
    files = run_gh("--paginate", "--slurp", f"{base}/files?per_page=100")
    claims = changed_claims(name for page in files for file in page
                            for name in (file["filename"], file.get("previous_filename", "")))
    if not claims:
        return
    if not work_order(current):
        parser.error("Add exactly one WO-YYYYMMDD-NN work order to the title or body")
    missing = claims - labels(current)
    if missing:
        parser.error(f"Add module labels before merging: {', '.join(PREFIX + key for key in sorted(missing))}")
    pulls = [pull for repo in REPOSITORIES
             for page in run_gh("--paginate", "--slurp",
                                f"repos/{owner}/{repo}/pulls?state=open&per_page=100")
             for pull in page]
    for url, modules in conflicts(current, claims, pulls):
        readable = urlsplit(url).path
        print(f"::error::Module claim collision for {', '.join(modules)} on {readable}")
    if conflicts(current, claims, pulls):
        raise SystemExit(1)
    print(f"Checked module claims for {work_order(current)}: {', '.join(sorted(claims))}")


if __name__ == "__main__":
    main()
