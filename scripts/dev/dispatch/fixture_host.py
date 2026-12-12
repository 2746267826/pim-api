#!/usr/bin/env python3
"""Subprocess fixture for test_admission. Never connect to a host or network."""

import json
import os
import sys
from pathlib import Path


def main():
    home = Path(os.environ["PIM_FIXTURE_HOME"])
    options = sys.argv[1:]
    config = json.loads((home / "fixture.json").read_text())
    if options[:2] == ["repo", "list"]:
        result = {"repos": [{"id": repo["id"], "kind": "git", "path": config["root"],
                             "gitRemoteIdentity": {"remoteName": "origin", "canonicalKey": "github.com/" + repo["github"]}}
                            for repo in config["repos"].values()]}
    elif options[:2] == ["agent", "list"]:
        result = {"truncated": False, "agents": []}
    elif options[:2] == ["orchestration", "worker-list"]:
        result = {"scope": {"source": "all"}, "nextCursor": None, "workers": []}
    elif options[:2] == ["pr", "list"]:
        print(json.dumps(config.get("open_prs", [])))
        return
    elif options[:1] == ["api"]:
        print(json.dumps({"object": {"sha": config["pin"]}}))
        return
    elif options[:2] == ["worktree", "show"]:
        worktree = options[options.index("--worktree") + 1].removeprefix("id:")
        result = {"worktree": {"id": worktree, "repoId": worktree.split("::")[0], "isArchived": False,
                               "isMainWorktree": False, "branch": "refs/heads/example/topic"}}
    elif options[:2] == ["orchestration", "worker-start"]:
        body = sys.stdin.read()
        assert options[options.index("--environment") + 1] == "local"
        assert options[options.index("--spec-file") + 1] == "-"
        with (home / "starts").open("a") as log:
            print(json.dumps({"argv": options, "brief": body}), file=log)
        (home / "brief").write_text(body)
        result = {"dispatchId": "ctx_fixture"}
    elif options[:2] == ["orchestration", "worker-show"]:
        result = {"dispatch": {"id": "ctx_fixture", "taskId": "task_fixture", "dispatchedAt": "fixture"},
                  "projection": {"workspace": {"id": "pim-api::/fixture"},
                                 "evidence": {"durable": True}, "stage": {"detail": "input_accepted"}}}
    elif options[:2] == ["orchestration", "brief"]:
        result = {"dispatchId": "ctx_fixture", "taskId": "task_fixture", "preamble": (home / "brief").read_text()}
    else:
        raise ValueError("Unexpected fixture operation")
    print(json.dumps({"ok": True, "result": result}))


if __name__ == "__main__":
    main()
