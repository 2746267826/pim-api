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
MODULE_PATH = re.compile(r"^(?:contract/(?:modules|locks)|scripts/contract/operations)/([a-z0-9-]+)\.json$")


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
    claims = changed_claims(files)
    if not claims:
        return
    observed = run_gh(base)
    if observed["head"]["sha"] != current["head"]["sha"] or observed["base"]["sha"] != current["base"]["sha"]:
        parser.error("The PR head changed while reading claims. Re-run the check")
    current = observed
    if not can_publish_shared(name, files, current):
        parser.error("The API/Web contract maintainer publishes changes to contract/shared.json")
    if not work_order(current):
        parser.error("Add exactly one WO-YYYYMMDD-NN work order to the title or body")
    missing = claims - labels(current)
    if missing:
        parser.error(f"Add module labels before merging: {', '.join(PREFIX + key for key in sorted(missing))}")
    collisions = conflicts(current, claims, all_open_pulls(owner))
    for url, modules in collisions:
        readable = urlsplit(url).path
        print(f"::error::Module claim collision for {', '.join(modules)} on {readable}")
    if collisions:
        raise SystemExit(1)
    print(f"Checked module claims for {work_order(current)}: {', '.join(sorted(claims))}")


if __name__ == "__main__":
    main()
