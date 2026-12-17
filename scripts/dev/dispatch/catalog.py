"""Read the owner's local original-order table; never infer write sets from prose."""

import csv
import hashlib
import io
import re
from datetime import datetime, timezone
from pathlib import Path

from policy import MODULES, nonempty, numbers, require


def read_catalog(filename):
    path = Path(filename)
    raw = path.read_bytes()
    reader = csv.DictReader(io.StringIO(raw.decode("utf-8-sig"), newline=""))
    require({"编号", "所属模块", "负责人", "材料包位置", "状态"} <= set(reader.fieldnames or []), "原始工单总表缺列")
    roles = {"API 与 Web 负责人": "api-web", "Android 负责人": "android", "Windows 负责人": "windows"}
    records = {}
    for line, row in enumerate(reader, 2):
        number, module = row["编号"], row["所属模块"]
        require(re.fullmatch(r"[A-Z][0-9]{2}", number) and number not in records and module in MODULES,
                f"总表第 {line} 行编号或模块有误")
        assignment = row["材料包位置"].rsplit("；", 1)[-1].strip()
        owners = row["负责人"].split("；")
        require(all(owner in roles for owner in owners), f"{number} 的原岗映射未知")
        records[number] = {"module": module, "owners": [roles[owner] for owner in owners],
                           "orders": re.findall(r"\bWO-[A-Za-z0-9-]+", assignment), "assignment": assignment,
                           "status": row["状态"], "evidence": f"{path.name}:{line}"}
    require(records, "原始工单表为空")
    return {"sha256": hashlib.sha256(raw).hexdigest(), "records": records}


def bind(snapshot, filename):
    catalog = read_catalog(filename)
    records = catalog["records"]
    excluded = snapshot.get("not_queued", {})
    require(isinstance(excluded, dict) and all(number in records and nonempty(proof) for number, proof in excluded.items()),
            "不入本轮队列的每个原编号需要依据")
    covered = {row["number"] for row in snapshot["candidates"] if isinstance(row, dict) and isinstance(row.get("number"), str)}
    for row in snapshot["occupied"]:
        if isinstance(row, dict) and row.get("number"):
            covered.update(numbers(row))
    missing = records.keys() - covered - excluded.keys()
    require(not missing, f"自报全量但总表有 {len(missing)} 个原编号未入队、未占位且无去向：{sorted(missing)}")
    snapshot["_catalog"] = catalog


def draft(filename):
    catalog = read_catalog(filename)
    rows, excluded = [], {}
    for number, item in catalog["records"].items():
        if item["assignment"] == "不排期" or item["assignment"].startswith("随 "):
            excluded[number] = item["assignment"] + "，" + item["evidence"]
            continue
        rows.append({"key": number, "number": number, "module": item["module"],
                     "owner": item["owners"][0] if len(item["owners"]) == 1 else None,
                     "order": item["orders"][0] if len(item["orders"]) == 1 else None,
                     "evidence": item["evidence"] + "；待原岗补切片声明和优先序"})
    return {"scope": "pim", "as_of": datetime.now(timezone.utc).isoformat(), "evidence": "待全量对账",
            "queue_complete": False, "inventory_complete": False, "contracts": {}, "occupied": [],
            "not_queued": excluded, "candidates": rows, "catalog_sha256": catalog["sha256"]}
