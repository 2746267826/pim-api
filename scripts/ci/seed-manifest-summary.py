#!/usr/bin/env python3
"""把 seed-manifest.json 渲染成 Markdown 摘要，供 job summary 与交接回执共用。

输入：环境变量 RUNNER_TEMP 下的 seed-manifest.json（由 api-acceptance.py 的
      A02A04_SEED_ONLY=1 模式写出，不含任何凭据）。
输出：标准输出。清单缺失时输出一行提示，退出码仍为 0，不阻断交接。
"""

import json
import os
import sys


def main() -> int:
    path = os.path.join(os.environ.get("RUNNER_TEMP", "."), "seed-manifest.json")
    lines = ["### A02/A04 甲乙种子清单", ""]
    if not os.path.isfile(path):
        lines += ["（未生成 seed-manifest.json，播种可能失败；见 acceptance.log）"]
        print("\n".join(lines))
        return 0

    with open(path, encoding="utf-8") as handle:
        data = json.load(handle)

    lines.append(f"API 基地址：`{data.get('apiBase')}`（仅本次 runner 回环，job 结束即销毁）")
    lines.append("")
    lines.append("| 标题 | 账号 | noteId | 创建 | 正文编辑/整理 |")
    lines.append("| --- | --- | --- | --- | --- |")
    for note in (data.get("notes") or {}).values():
        if not isinstance(note, dict) or "title" not in note:
            continue
        when = note.get("bodyEditedAt") or note.get("materialOnlyAt") or note.get("createdAt")
        lines.append(f"| {note['title']} | {note.get('account')} | {note.get('noteId')} "
                     f"| {note.get('createdAt')} | {when} |")

    lines.append("")
    lines.append("查询词：" + " / ".join(
        f"{key}={value}" for key, value in (data.get("queries") or {}).items()))
    print("\n".join(lines))
    return 0


if __name__ == "__main__":
    sys.exit(main())
