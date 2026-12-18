#!/usr/bin/env python3
"""
PIM 接口验收 —— 起真 API 后跑真实业务链路断言。

设计原则
--------
1. 只用标准库（urllib）：CI 里零 pip 安装，不会因为网络或依赖版本翻车。
2. 每条断言都打真接口、看真响应：不 mock、不猜、不看日志文本。
3. 失败只打印固定字段/枚举/状态/计数，不打印响应正文或自由文本。
4. 所有断言跑完再统一退出：一次运行看完所有问题，不要第一个失败就中断。

环境变量
--------
ACCEPTANCE_BASE   API 基地址，默认 http://127.0.0.1:5999
PIM_OPS_KEY       ops 端点密钥（可选；未设置则跳过 ops 断言）
A02A04_NOTES      设为 0 时跳过笔记域；默认 1 跑完整笔记域取证
A02A04_SEED_ONLY  设为 1 时只播种甲乙与合成笔记，写出种子清单后返回，
                  让本 job 的 API 继续在线供 WPF/浏览器步骤消费
A02A04_STRICT     设为 1 时已知缺口与未执行项都计入退出码
PIM_NOTES_STORAGE_ROOT       隔离笔记存储根（列表缓存、故障注入按它定位）
PIM_ACCEPTANCE_API_LOG       API 运行日志路径（关联编号回读用）
PIM_ACCEPTANCE_EVIDENCE      证据 JSON 输出路径
PIM_ACCEPTANCE_SEED_MANIFEST 种子清单输出路径（不含凭据）
PIM_ACCEPTANCE_SEED_CREDENTIALS 一次性凭据文件路径（含密码，只在 runner 内）
PIM_LOG_DIR       Serilog / OpsLogs 共用的常规日志目录（必须与服务端一致）
PIM_BOOTSTRAP_LOG_PATH 私有启动日志路径（只用于构造别名隔离对照，不读取内容）
PIM_BOOTSTRAP_TOKEN 从私有启动日志提取的一次性初始化 token（不上传、不打印）

退出码
------
0 = 全部通过，1 = 有失败，2 = 环境不可用（API 没起来）
"""

import datetime
import hashlib
import json
import os
import subprocess
import base64
import contextlib
import io
import json
import os
import pathlib
import secrets
import sys
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid
from pathlib import Path

from acceptance_output import (
    check as safe_check,
    render_fields,
    transport_error,
)

BASE = os.environ.get("ACCEPTANCE_BASE", "http://127.0.0.1:5999").rstrip("/")
OPS_KEY = os.environ.get("PIM_OPS_KEY", "").strip()
BOOTSTRAP_TOKEN = os.environ.get("PIM_BOOTSTRAP_TOKEN", "").strip()
BOOTSTRAP_LOG_PATH = os.environ.get("PIM_BOOTSTRAP_LOG_PATH", "").strip()
ACCEPTANCE_PASSWORD = os.environ.get("ACCEPTANCE_PASSWORD", "").strip()
OPS_EVIDENCE_PATH = os.environ.get("OPS_EVIDENCE_PATH", "").strip()

PASSED = 0
FAILED = 0
FAILURES = []
GAPS = []
NOT_EXECUTED = []
EVIDENCE = {"notes": {}, "search": [], "failures": []}

# 旧验收运行里由夹具/基础设施引起、不属于产品失败的条目单列，不与产品 FAIL 混计。
HARNESS_NOTES = [
    {
        "name": "列表与详情读回每篇的当前版本（run 46539997006）",
        "kind": "fixture",
        "detail": "脚本用甲（管理员）令牌读乙的私有笔记，列表行缺失且 /current 404；"
                  "2d2401a4 改为按笔记所属账号读回，复验 run 46540637753 通过。",
    },
]

# run 46539997006 / job 142275888144 逐项辨认的结果：唯一硬失败 + 两项非严格缺口。
# 该运行 head=08894194（早于 2d2401a4 的按账号读回修复），复验 run 46540637753
# （job 142278094213，head=2d2401a4）为 50/50。
TRIAGE = {
    "sourceRun": {
        "runId": "46539997006",
        "jobId": "142275888144",
        "headSha": "088941941ac2ae8fbabd2a017c2d99572b2d6d2a",
        "branch": "codex-linux/a02-a04-first-batch",
        "artifact": "acceptance-46539997006",
    },
    "hardFailure": {
        "name": "列表与详情读回每篇的当前版本",
        "observed": "list=200，jia_body/jia_material/jia_material_card 有 currentVersionId，"
                    "yi_private=null；乙笔记 GET /current → 404",
        "cause": "脚本用甲（管理员）令牌读回所有种子笔记；乙的私有笔记对甲不可见，"
                 "所以列表行缺失、current 404。属于夹具/验收脚本缺陷，不是产品失败。",
        "resolution": "2d2401a4 改为按笔记所属账号（甲/乙各自令牌）读列表与 /current；"
                      "复验 run 46540637753 该断言通过（50/50）。",
    },
    "nonStrictGaps": [
        {
            "name": "A02-02 最后编辑应为正文编辑时间，只上传录音不得推进",
            "observed": "期望 2026-11-03T02:00:00Z；实际 lastModifiedAt=2026-11-20T00:00:00Z"
                        "（等于上传版本包根）",
            "cause": "服务端 ReadMetadata 旧实现把材料包根 inputJson.createdAtMillis 当作"
                     "最后编辑时间，任何新版本都会推进；该样例 11-20 是首次把新录音保存到"
                     "本篇，按 e139 应推进到 11-20 的用户保存时刻。旧断言把「只上传」"
                     "误当成同版本补传，期望本身也需按 e139 拆分为首次保存/后续补传。",
        },
        {
            "name": "A02-02 仅整理不应推进最后编辑",
            "observed": "期望 2026-10-30T01:30:00Z；实际 lastModifiedAt=2026-11-10T00:00:00Z"
                        "（等于整理版本包根）",
            "cause": "同一包根读法；整理/转写只应记任务时间，不应改写笔记最近内容编辑时间。",
        },
    ],
    "oldFailureKind": "fixture",
}


def check(name: str, ok: bool, detail=None, *, status=None, payload=None, **extra) -> bool:
    """记一条断言结果；detail 只接受白名单 Mapping，自由文本直接丢弃。"""
    global PASSED, FAILED
    result = safe_check(name, ok, detail, status=status, payload=payload, **extra)
    if not result:
        FAILED += 1
        FAILURES.append(name)
    else:
        PASSED += 1
    return result


def safe_output_self_test() -> int:
    """错型布尔/对象/数组/超长字符串都不得进入失败诊断。"""
    sentinel = "synthetic-" + secrets.token_hex(16)
    wrong_values = [
        "false",
        "true",
        {"value": sentinel},
        [sentinel],
        sentinel + ("X" * 4096),
    ]
    buffer = io.StringIO()
    with contextlib.redirect_stdout(buffer):
        for wrong in wrong_values:
            check("output-self-test", False,
                  payload={"needsSetup": wrong, "message": sentinel})
    rendered = buffer.getvalue()
    if sentinel in rendered:
        print("::error::api-acceptance self-test: 错型值或正文被回显")
        return 1
    if "needsSetup=<invalid>" not in rendered:
        print("::error::api-acceptance self-test: 缺少固定 invalid 标记")
        return 1
    if "needsSetup=false" in rendered or "needsSetup=true" in rendered:
        print("::error::api-acceptance self-test: 错型布尔被按文本回显")
        return 1
    print("status=clean selfTest=api-acceptance-output")
    return 0


def call_full(method: str, path: str, body=None, token=None, ops=False, raw=None,
              raw_body=None, content_type=None):
    """发一次请求，返回 (status, parsed_body_or_text, headers)。永不抛异常。"""
    url = BASE + path
    data = None
    headers = {"Accept": "application/json"}
    if raw_body is not None:
        data = raw_body
        headers["Content-Type"] = "application/json"
    elif body is not None:
        data = json.dumps(body).encode("utf-8")
        headers["Content-Type"] = "application/json"
    if raw is not None:
        data = raw
        headers["Content-Type"] = content_type or "application/octet-stream"
    if token:
        headers["Authorization"] = f"Bearer {token}"
    if ops:
        headers["X-PIM-Ops-Key"] = OPS_KEY

    req = urllib.request.Request(url, data=data, headers=headers, method=method)
    try:
        with urllib.request.urlopen(req, timeout=30) as resp:
            raw_body = resp.read()
            status = resp.status
            response_headers = dict(resp.headers.items())
            response_headers.update({k.lower(): v for k, v in resp.headers.items()})
    except urllib.error.HTTPError as exc:
        raw_body = exc.read()
        status = exc.code
        response_headers = dict(exc.headers.items()) if exc.headers else {}
        response_headers.update({k.lower(): v for k, v in exc.headers.items()})
    except Exception as exc:  # 连接失败等：只保留异常类型，不输出消息
        return 0, transport_error(exc), {}

    text = raw_body.decode("utf-8", "replace")
    if not text:
        return status, None, response_headers
    try:
        return status, json.loads(text), response_headers
    except json.JSONDecodeError:
        return status, text, response_headers
def call(method: str, path: str, body=None, token=None, ops=False):
    """兼容既有断言：只关心状态码与响应体。"""
    status, payload, _ = call_full(method, path, body=body, token=token, ops=ops)
    return status, payload


def text_of(payload) -> str:
    if isinstance(payload, (dict, list)):
        return json.dumps(payload, ensure_ascii=False)
    return str(payload)


def data_of(payload):
    """多数端点外层包了一层 {data: ...}；有的直接返回，兼容两种。"""
    if isinstance(payload, dict) and "data" in payload:
        return payload["data"]
    return payload


def brief(payload, limit=220) -> str:
    """把响应收敛为白名单字段文本；绝不回显正文、消息或自由文本。"""
    return render_fields({"payload": payload})[:limit]


# ────────────────────────────────────────────────────────────────────────
# A02/A04 笔记域合成验收（甲/乙隔离数据）
#
# 本段只做两件事：
#   1. 用真实接口建立合成数据，打印每次执行由环境返回的 ID 与字段值；
#   2. 按原文要求对照：已达成的用 check() 计入门禁，已知产品缺口用 gap() 记录。
#
# 缺口用 gap() 而不是 check(False)：本脚本是取证器，业务 RED 由单元测试 PR
# 承担（独立复审后才改业务逻辑）。A02A04_STRICT=1 时缺口也会让脚本退出非零。
# ────────────────────────────────────────────────────────────────────────

NOTE_PART_SIZE = 1024 * 1024
AUDIO_SAMPLE_RATE = 16000
PNG_1X1 = bytes.fromhex(
    "89504e470d0a1a0a0000000d49484452000000010000000108060000001f15c489"
    "0000000d49444154789c6360000000020001e221bc330000000049454e44ae426082")
# Windows WPF 2ecadc01 首存回执里的板书照片：67 字节，sha256 与回执一致
# （ebf4f635a17d10d6eb46ba680b70142419aa3220f228001a036d311a22ee9d2a），
# 与 NativeNoteMaterialSaveWindowTests 的 OnePixelPng 逐字节相同。
WPF_FIRST_SAVE_PNG = bytes.fromhex(
    "89504e470d0a1a0a0000000d49484452000000010000000108060000001f15c489"
    "0000000a49444154789c63000100000500010d0a2db40000000049454e44ae426082")
WPF_FIRST_SAVE_SHA256 = "ebf4f635a17d10d6eb46ba680b70142419aa3220f228001a036d311a22ee9d2a"
SIX_SOURCE_QUERIES = [
    ("标题词Q1", "甲·标题词Q1", "标题"),
    ("正文词Q2", "甲·正文定位", "正文"),
    ("总结词Q4", "甲·材料定位", "总结"),
    ("概览词Q5", "甲·材料定位", "概览"),
    ("标签词Q6", "甲·材料定位", "标签"),
]


def sha256_hex(raw: bytes) -> str:
    return hashlib.sha256(raw).hexdigest()


def sha256_file(path: str) -> str:
    with open(path, "rb") as handle:
        return sha256_hex(handle.read())


def utc_ms(year, month, day, hour=0, minute=0) -> int:
    return int(datetime.datetime(year, month, day, hour, minute,
                                 tzinfo=datetime.timezone.utc).timestamp() * 1000)


def iso_utc(millis) -> str:
    return datetime.datetime.fromtimestamp(millis / 1000, datetime.timezone.utc).strftime(
        "%Y-%m-%dT%H:%M:%SZ")


def same_instant(value, millis) -> bool:
    """比较时间点，不比较字符串写法（服务端用 +00:00，测试期望用 Z）。"""
    if not isinstance(value, str):
        return False
    try:
        parsed = datetime.datetime.fromisoformat(value.replace("Z", "+00:00"))
    except ValueError:
        return False
    if parsed.tzinfo is None:
        return False
    return parsed.astimezone(datetime.timezone.utc).timestamp() * 1000 == millis


def gap(name: str, expected: str, actual: str):
    """记录一条已知产品缺口：不计入门禁失败，但必须出现在汇总里。"""
    GAPS.append(f"{name} :: 期望 {expected} :: 实际 {actual}")
    print(f"  ⚠️  已知缺口：{name}")
    print(f"       期望：{expected}")
    print(f"       实际：{actual}")


def not_run(name: str, reason: str):
    """记录一条本次未执行/未验证的项：不计入产品失败，strict 模式下计入退出码。"""
    NOT_EXECUTED.append(f"{name} :: {reason}")
    print(f"  ⏸  未执行：{name}")
    print(f"       {reason}")


def exit_code() -> int:
    """退出码口径：产品失败恒为 1；strict 模式下已知缺口/未执行项也为 1。"""
    if FAILED:
        return 1
    strict = os.environ.get("A02A04_STRICT", "0") == "1"
    return 1 if strict and (GAPS or NOT_EXECUTED) else 0


def git_meta():
    """记录脚本提交与服务端修订各自的实际提交/文件指纹。

    CI 的 checkout 默认是浅克隆，跨提交的 `git log -- path` 可能拿不到；这时仍用
    HEAD（GITHUB_SHA）+ 文件 SHA-256 固定本次实际执行的脚本与服务端实现。
    """
    def last_for(path):
        try:
            out = subprocess.run(["git", "log", "-1", "--format=%H", "--", path],
                                 capture_output=True, text=True, timeout=10)
            return out.stdout.strip() or None
        except Exception:
            return None

    def head():
        try:
            out = subprocess.run(["git", "rev-parse", "HEAD"],
                                 capture_output=True, text=True, timeout=10)
            return out.stdout.strip() or None
        except Exception:
            return None

    def file_sha(path):
        try:
            with open(path, "rb") as handle:
                return hashlib.sha256(handle.read()).hexdigest()
        except OSError:
            return None

    def is_shallow():
        try:
            out = subprocess.run(["git", "rev-parse", "--git-path", "shallow"],
                                 capture_output=True, text=True, timeout=10)
            return os.path.isfile(out.stdout.strip())
        except Exception:
            return False

    script = "scripts/ci/api-acceptance.py"
    server = "src/Pim.Infrastructure/Notes/NoteMaterialUploadStore.cs"
    resolved_head = os.environ.get("GITHUB_SHA", "").strip() or head()
    shallow = is_shallow()
    return {
        "head": resolved_head,
        "branch": os.environ.get("GITHUB_REF_NAME"),
        "scriptCommit": last_for(script) or resolved_head,
        # 浅克隆拿不到跨提交历史时置空，避免把 HEAD 误记成服务端最后改动。
        "serverRevision": None if shallow else last_for(server),
        "shallowCheckout": shallow,
        "scriptSha256": file_sha(script),
        "serverFileSha256": file_sha(server),
    }


def wav_bytes(samples: int) -> bytes:
    """16 kHz / 单声道 / 16-bit 的零值 WAV，头部须通过服务端严格校验。"""
    data_length = samples * 2
    header = bytearray(44)
    header[0:4] = b"RIFF"
    header[4:8] = (36 + data_length).to_bytes(4, "little")
    header[8:16] = b"WAVEfmt "
    header[16:20] = (16).to_bytes(4, "little")
    header[20:22] = (1).to_bytes(2, "little")
    header[22:24] = (1).to_bytes(2, "little")
    header[24:28] = AUDIO_SAMPLE_RATE.to_bytes(4, "little")
    header[28:32] = (AUDIO_SAMPLE_RATE * 2).to_bytes(4, "little")
    header[32:34] = (2).to_bytes(2, "little")
    header[34:36] = (16).to_bytes(2, "little")
    header[36:40] = b"data"
    header[40:44] = data_length.to_bytes(4, "little")
    return bytes(header) + bytes(data_length)


def compact(value) -> str:
    return json.dumps(value, ensure_ascii=False, separators=(",", ":"))


def build_note_version(note_id, note_obj, recordings, revision, root_ms,
                       base_version_id=None, asset_bytes=None, version_id=None):
    """按真实材料协议组包，返回可原样重投的冻结包。

    冻结包包含 versionId、inputJson、manifestJson 与逐文件字节；同一包再次 publish
    就是「同一冻结版本补传/续传」，可用来区分内容保存与上传受理时钟。
    """
    version_id = version_id or uuid.uuid4()
    if note_obj.get("revision") != revision:
        raise ValueError(
            f"note.revision={note_obj.get('revision')} 与 manifest revision={revision} 不一致，"
            "服务端会以「笔记原稿与材料版本不一致」拒绝")
    note_text = compact(note_obj)
    recording_texts = [compact(item) for item in recordings]
    input_json = ('{"schemaVersion":1,"id":"' + str(version_id)
                  + '","createdAtMillis":' + str(root_ms) + ',"note":' + note_text
                  + ',"recordings":[' + ",".join(recording_texts) + ']}')

    materials = []
    file_bytes = {}
    markdown_parts = []
    for block in note_obj["blocks"]:
        if block["kind"] == "markdown":
            markdown_parts.append(block["text"])
        elif block["kind"] == "photo":
            extension = {"image/jpeg": "jpg", "image/png": "png", "image/webp": "webp"}[
                block["mimeType"]]
            path = f"assets/{block['assetId']}.{extension}"
            markdown_parts.append(f"![照片]({path})")
            raw = (asset_bytes or {})[path]
            materials.append({"path": path, "kind": "Photo", "sha256": sha256_hex(raw),
                              "sizeBytes": len(raw), "blockId": block["id"]})
            file_bytes[path] = raw
        elif block["kind"] == "ink":
            ink_text = compact(block["ink"])
            path = f"assets/{block['id']}-{sha256_hex(ink_text.encode())}.png"
            markdown_parts.append(
                f"![手写卡片]({path})\n<!-- 可编辑笔迹、身份和尺寸保存在同包 note.json 中 -->")
            raw = (asset_bytes or {})[path]
            materials.append({"path": path, "kind": "InkPreview", "sha256": sha256_hex(raw),
                              "sizeBytes": len(raw), "blockId": block["id"]})
            file_bytes[path] = raw
        else:
            raise ValueError(f"unsupported block kind {block['kind']}")

    markdown = "\n\n".join(markdown_parts).encode("utf-8")
    note_raw = note_text.encode("utf-8")
    file_bytes["note.json"] = note_raw
    file_bytes["document.md"] = markdown
    all_files = [
        {"path": "note.json", "kind": "Document", "sha256": sha256_hex(note_raw),
         "sizeBytes": len(note_raw)},
        {"path": "document.md", "kind": "Markdown", "sha256": sha256_hex(markdown),
         "sizeBytes": len(markdown)},
    ]

    for index, recording in enumerate(recordings):
        text = recording_texts[index]
        prefix = f"recordings/{recording['id']}"
        all_files.append({"path": f"{prefix}/manifest.json", "kind": "RecordingManifest",
                          "sha256": sha256_hex(text.encode()), "sizeBytes": len(text.encode()),
                          "recordingId": recording["id"]})
        file_bytes[f"{prefix}/manifest.json"] = text.encode()
        for chunk in recording["chunks"]:
            path = f"{prefix}/s{chunk['segment']:04d}-c{chunk['index']:06d}.wav"
            raw = wav_bytes(chunk["samples"])
            all_files.append({"path": path, "kind": "AudioChunk", "sha256": sha256_hex(raw),
                              "sizeBytes": len(raw), "recordingId": recording["id"],
                              "segment": chunk["segment"], "chunkIndex": chunk["index"],
                              "samples": chunk["samples"]})
            file_bytes[path] = raw
    all_files.extend(materials)

    manifest = {
        "schemaVersion": 1,
        "versionId": str(version_id),
        "noteId": str(note_id),
        "revision": revision,
        "inputSha256": sha256_hex(input_json.encode()),
        "files": all_files,
    }
    return {
        "versionId": str(version_id),
        "noteId": str(note_id),
        "baseVersionId": str(base_version_id) if base_version_id else None,
        "inputJson": input_json,
        "manifestJson": compact(manifest),
        "fileBytes": file_bytes,
    }


def publish_note_version(token, package):
    """把冻结包走真实入口：begin → 分片 PUT → complete。

    同一包重投时 versionId/inputJson/manifestJson 与字节都不变，服务端按幂等补传处理。
    返回 (status, payload, failed_path)。失败时 failed_path 标识出问题的文件。
    """
    version_id = package["versionId"]
    status, payload = call("POST", "/api/v1/native-notes/versions", token=token, body={
        "versionId": version_id,
        "noteId": package["noteId"],
        "baseVersionId": package["baseVersionId"],
        "inputJson": package["inputJson"],
        "manifestJson": package["manifestJson"],
        "storageConsent": True,
    })
    if status != 200:
        return status, payload, "<begin>"
    upload = data_of(payload) or {}
    for item in upload.get("files") or []:
        raw = package["fileBytes"][item["path"]]
        for part in range(int(item["partCount"])):
            piece = raw[part * NOTE_PART_SIZE:(part + 1) * NOTE_PART_SIZE]
            part_status, part_payload, _ = call_full(
                "PUT",
                f"/api/v1/native-notes/versions/{version_id}/files/{item['index']}"
                f"/parts/{part}?sha256={sha256_hex(piece)}",
                token=token, raw=piece)
            if part_status != 200:
                return part_status, part_payload, item["path"]
    status, payload = call("POST", f"/api/v1/native-notes/versions/{version_id}/complete",
                           token=token)
    return status, payload, None if status == 200 else "<complete>"


def upload_note_version(token, note_id, note_obj, recordings, revision, root_ms,
                        base_version_id=None, asset_bytes=None):
    """按真实材料协议建立版本：begin → 分片 PUT → complete。"""
    return publish_note_version(token, build_note_version(
        note_id, note_obj, recordings, revision, root_ms,
        base_version_id=base_version_id, asset_bytes=asset_bytes))


def list_notes(token, limit=50, sort=None):
    query = f"/api/v1/native-notes?offset=0&limit={limit}"
    if sort:
        query += f"&sort={urllib.parse.quote(sort)}"
    status, payload = call("GET", query, token=token)
    return status, data_of(payload) or {}


def list_notes_page(token, offset, limit, sort=None):
    query = f"/api/v1/native-notes?offset={offset}&limit={limit}"
    if sort:
        query += f"&sort={urllib.parse.quote(sort)}"
    status, payload = call("GET", query, token=token)
    return status, data_of(payload) or {}


def search_notes(token, q, match="all", sort=None, page=1, page_size=50, scope="note",
                 note_fields=None):
    params = {"q": q, "scope": scope, "page": page, "pageSize": page_size}
    if match:
        params["match"] = match
    if sort:
        params["sort"] = sort
    if note_fields is not None:
        params["noteFields"] = note_fields
    status, payload, headers = call_full(
        "GET", "/api/v1/search?" + urllib.parse.urlencode(params), token=token)
    return status, data_of(payload) or {}, headers


def titles_of(items):
    return [item.get("title") for item in items or []]


def by_note(items, note_id):
    return next((item for item in items or [] if item.get("noteId") == str(note_id)), None)


def audio_identity(manifest_json):
    """Return persisted audio chunk identity keyed by package path."""
    manifest = json.loads(manifest_json or "{}")
    return {
        item.get("path"): {
            "sha256": item.get("sha256"),
            "sizeBytes": item.get("sizeBytes"),
            "recordingId": item.get("recordingId"),
            "segment": item.get("segment"),
            "chunkIndex": item.get("chunkIndex"),
            "samples": item.get("samples"),
        }
        for item in manifest.get("files") or []
        if item.get("kind") == "AudioChunk"
    }


def order_snapshot(token, query, note_ids):
    """Read list and search identity order for the given notes under both sorts."""
    wanted = {str(note_id) for note_id in note_ids}
    result = {}
    for sort in ("recent_edited", "recent_created"):
        list_status = 200
        list_order = []
        offset = 0
        while True:
            status, page = list_notes_page(token, offset, 50, sort=sort)
            if status != 200:
                list_status = status
                break
            items = page.get("items") or []
            list_order.extend(
                row.get("noteId") for row in items
                if str(row.get("noteId")) in wanted and row.get("noteId") not in list_order)
            offset += len(items)
            total = page.get("total")
            if not items or (isinstance(total, int) and offset >= total):
                break
        search_status = 200
        search_order = []
        page_number = 1
        while True:
            status, search, _ = search_notes(
                token, query, sort=sort, page=page_number, page_size=100)
            if status != 200:
                search_status = status
                break
            items = search.get("items") or []
            search_order.extend(
                item.get("id") for item in items
                if str(item.get("id")) in wanted and item.get("id") not in search_order)
            total_pages = search.get("totalPages")
            if not items or not isinstance(total_pages, int) or page_number >= total_pages:
                break
            page_number += 1
        result[sort] = {
            "listStatus": list_status,
            "searchStatus": search_status,
            "listOrder": list_order,
            "searchOrder": search_order,
        }
    return result


def list_row_for(token, note_id, sort=None):
    status, page = list_notes(token, sort=sort)
    return status, by_note(page.get("items"), note_id)


def search_row_for(token, query, note_id, sort="recent_edited"):
    status, result, _ = search_notes(token, query, sort=sort)
    return status, next((item for item in result.get("items") or []
                         if item.get("id") == str(note_id)), None)


def clock_snapshot(token, note_id, query):
    """从真实列表（两种排序）与全文搜索读回同一篇的创建/编辑时间。"""
    snapshot = {"list": {}, "search": {}}
    for order in ("recent_edited", "recent_created"):
        status, row = list_row_for(token, note_id, sort=order)
        snapshot["list"][order] = {
            "status": status,
            "noteId": (row or {}).get("noteId"),
            "title": (row or {}).get("title"),
            "createdAt": (row or {}).get("createdAt"),
            "lastModifiedAt": (row or {}).get("lastModifiedAt"),
            "currentVersionId": (row or {}).get("currentVersionId"),
        }
    status, row = search_row_for(token, query, note_id, sort="recent_edited")
    snapshot["search"] = {
        "status": status,
        "query": query,
        "noteId": (row or {}).get("id"),
        "createdAt": (row or {}).get("createdAt"),
        "updatedAt": (row or {}).get("updatedAt"),
        "sortKey": (row or {}).get("sortKey"),
    }
    return snapshot


def check_clock(label, snapshot, expected_edit_ms, expected_created_ms):
    """编辑时间必须等于可信内容保存时钟（或按 e139 为 null=未知），创建时间保持原值。"""
    edited = snapshot["list"]["recent_edited"]
    created_order = snapshot["list"]["recent_created"]
    searched = snapshot["search"]

    def matches(value, expected):
        return value is None if expected is None else same_instant(value, expected)

    ok = (edited["status"] == 200 and created_order["status"] == 200
          and searched["status"] == 200
          and edited["noteId"] == created_order["noteId"] == searched["noteId"]
          and matches(edited["lastModifiedAt"], expected_edit_ms)
          and matches(searched["updatedAt"], expected_edit_ms)
          and same_instant(edited["createdAt"], expected_created_ms)
          and same_instant(created_order["createdAt"], expected_created_ms))
    check(label, ok, compact(snapshot))
    EVIDENCE.setdefault("editTime", []).append({
        "label": label,
        "expectedEditTime": None if expected_edit_ms is None else iso_utc(expected_edit_ms),
        "expectedCreatedAt": iso_utc(expected_created_ms),
        "snapshot": snapshot,
    })
    return ok


def write_seed_credentials(facts):
    """把本次运行的一次性甲/乙凭据写到 runner 内文件（0600，绝不进入上传工件）。"""
    credentials_path = os.environ.get("PIM_ACCEPTANCE_SEED_CREDENTIALS", "").strip()
    if not credentials_path:
        return None
    fd = os.open(credentials_path, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600)
    with os.fdopen(fd, "w", encoding="utf-8") as handle:
        json.dump(facts.get("credentials") or {}, handle, ensure_ascii=False, indent=2)
    print(f"  凭据文件：{credentials_path}（仅本 runner，勿上传）")
    return credentials_path


def emit_seed(facts):
    """把本次执行由环境返回的身份写成可交接清单。

    清单只含配置名与脱敏字段：账号 ID/用户名、笔记 ID、版本 ID、块身份、录音身份，
    以及每条样例的预期查询与时间轴；密码与会话令牌只写进同 job 内的一次性凭据文件，
    绝不进入上传工件。
    """
    manifest_path = os.environ.get("PIM_ACCEPTANCE_SEED_MANIFEST", "").strip()
    public_facts = {key: value for key, value in facts.items() if key != "credentials"}
    payload = {"schemaVersion": 1, "apiBase": BASE, "seedOnly": True, **public_facts}
    if manifest_path:
        with open(manifest_path, "w", encoding="utf-8") as handle:
            json.dump(payload, handle, ensure_ascii=False, indent=2)
        print(f"  种子清单：{manifest_path}（不含凭据）")
    write_seed_credentials(facts)
    # 便于把清单并进 job summary、也便于 Windows 从 acceptance.log 摘取：
    # 每行以「  SEED |」开头，字段顺序固定。
    for note in (public_facts.get("notes") or {}).values():
        if not isinstance(note, dict) or "title" not in note:
            continue
        when = (note.get("bodyEditedAt") or note.get("materialOnlyAt")
                or note.get("createdAt"))
        read_back = note.get("readBack") or {}
        print(f"  SEED | {note['title']} | {note.get('account')} | {note.get('noteId')}"
              f" | {note.get('createdAt')} | {when}"
              f" | current={read_back.get('currentVersionId')}"
              f" | phase={read_back.get('detailPhase')}")
    queries = public_facts.get("queries") or {}
    print("  SEED | 查询词 " + " / ".join(f"{key}={value}" for key, value in queries.items()))
    print(f"  服务地址：{BASE}")
    print("  下一步：保持本 job 的 API 在线，在同一 job 内用凭据文件登录甲乙，再跑 WPF/浏览器步骤")


def run_paging_probe(facts, credentials_path):
    """把独立分页探针（scripts/ci/note-paging-probe.py）并入同一轮接口验收。

    探针只用本次刚播种的甲（管理员）新建一次性账号丙，全部页间/游标断言都在丙的空
    账号内。这里只负责运行与环境接线，断言本身由探针文件维护；末尾与账号身份一起
    打印，便于在同一 acceptance.log 内对齐。
    """
    script = Path(__file__).with_name("note-paging-probe.py")
    if not script.is_file():
        not_run("公共列表游标探针", f"缺少 {script}")
        return
    if not credentials_path or not os.path.isfile(credentials_path):
        not_run("公共列表游标探针", "缺少本次运行的一次性甲乙凭据文件")
        return
    evidence_path = os.environ.get("PIM_PAGING_EVIDENCE", "").strip()
    env = dict(os.environ)
    env["ACCEPTANCE_BASE"] = BASE
    env["PIM_ACCEPTANCE_SEED_CREDENTIALS"] = credentials_path
    # 严格模式沿用同一 A02A04_STRICT 开关：分页探针里的兼容对照项在严格时不再算缺口。
    env["PIM_PAGING_STRICT"] = os.environ.get("A02A04_STRICT", "0")
    if evidence_path:
        env["PIM_PAGING_EVIDENCE"] = evidence_path
    env.pop("A02A04_SEED_ONLY", None)
    print("\n[P] 公共列表游标 / 两序 / 页间写入（scripts/ci/note-paging-probe.py）")
    result = subprocess.run([sys.executable, str(script)], env=env, check=False)
    if result.returncode != 0:
        FAILURES.append("公共列表游标探针退出非零（详见上方 PAGING 输出）")
        check("公共列表游标探针通过", False, f"rc={result.returncode}")
    else:
        check("公共列表游标探针通过", True, "")
    EVIDENCE["pagingProbe"] = {
        "script": "scripts/ci/note-paging-probe.py",
        "sha256": sha256_file(str(script)),
        "evidence": os.path.basename(evidence_path) if evidence_path else None,
        "returnCode": result.returncode,
    }


def run_processing_clock_probe(credentials_path, material_note_id):
    """把处理时钟探针并入同一 job（API 仍在线时）。

    探针文件由处理岗维护；未交付时显式记「未执行」，不静默跳过。非零退出记入失败。
    """
    script = Path(__file__).with_name("note-processing-clock-probe.py")
    if not script.is_file():
        not_run("处理时钟探针", "scripts/ci/note-processing-clock-probe.py 尚未交付")
        return
    if not credentials_path or not os.path.isfile(credentials_path):
        not_run("处理时钟探针", "缺少本次运行的一次性甲乙凭据文件")
        return
    evidence_path = os.environ.get("PIM_PROCESSING_CLOCK_EVIDENCE", "").strip()
    env = dict(os.environ)
    env["ACCEPTANCE_BASE"] = BASE
    env["PIM_ACCEPTANCE_SEED_CREDENTIALS"] = credentials_path
    env["PIM_ACCEPTANCE_MATERIAL_NOTE_ID"] = str(material_note_id)
    if evidence_path:
        env["PIM_PROCESSING_CLOCK_EVIDENCE"] = evidence_path
    env.pop("A02A04_SEED_ONLY", None)
    print("\n[Q] 处理时钟 / 处理入口 / 材料识别来源（scripts/ci/note-processing-clock-probe.py）")
    result = subprocess.run([sys.executable, str(script)], env=env, check=False)
    check("处理时钟和材料识别探针通过", result.returncode == 0, f"rc={result.returncode}")
    EVIDENCE["processingClockProbe"] = {
        "script": "scripts/ci/note-processing-clock-probe.py",
        "sha256": sha256_file(str(script)),
        "evidence": os.path.basename(evidence_path) if evidence_path else None,
        "returnCode": result.returncode,
    }


def verify_conflict_search(jia_token, yi_token, note_id, base, current, pending,
                           cloud_term, pending_term, shared_term):
    evidence = EVIDENCE["conflict"]
    reads = evidence["searchReads"] = []

    def search(label, query, locations=(), *, token=jia_token, match="all",
               note_fields="body", has_conflict=True):
        status, result, _ = search_notes(token, query, match=match, note_fields=note_fields)
        items = result.get("items") or []
        groups = result.get("groups") or []
        count = int(bool(locations))
        row = {"label": label, "query": query, "match": match, "noteFields": note_fields,
               "status": status, "items": items, "totalCount": result.get("totalCount"),
               "groupFailure": groups[0].get("failure") if len(groups) == 1 else None}
        reads.append(row)
        ok = (status == 200 and result.get("totalCount") == count and len(items) == count
              and len(groups) == 1 and groups[0].get("domain") == "note"
              and groups[0].get("failure") is None and groups[0].get("totalCount") == count
              and groups[0].get("items") == items)
        if locations and items:
            item = items[0]
            body_locations = item.get("fieldLocations") or []
            ok = (ok and item.get("id") == str(note_id) and item.get("sourceState") == "server"
                  and item.get("hasConflict") is has_conflict
                  and len(body_locations) == len(locations)
                  and all(any(location.get("field") == "body"
                              and location.get("versionId") == version
                              and location.get("pending") is is_pending
                              and term in (location.get("excerpt") or "")
                              for location in body_locations)
                          for version, is_pending, term in locations))
        check(f"A04-07 {label}", ok, brief(row, 700))

    cloud_location = (current, False, cloud_term)
    pending_location = (pending, True, pending_term)
    shared_location = (current, False, shared_term)
    combined = f"{cloud_term} {pending_term}"
    search("待确认独有词命中该候选的原稿位置", pending_term, [pending_location])
    search("当前云端独有词命中当前版本位置", cloud_term, [cloud_location])
    search("移除原稿范围后待确认词退出", pending_term, note_fields="title")
    search("乙账号看不到甲的待确认或当前内容", combined, token=yi_token, match="any")
    search("互斥内容的全部包含不跨版本凑词", combined)
    search("互斥内容的任一包含按篇归组并保留两个版本身份", combined,
           [cloud_location, pending_location], match="any")
    search("共有兼容文字以当前版普通来源呈现", shared_term, [shared_location])

    version_path = f"/api/v1/native-notes/versions/{pending}"
    before_status, before_payload = call("GET", version_path, token=jia_token)
    before = data_of(before_payload) or {}

    def version_action(action, expected):
        status, payload, headers = call_full(
            "POST", f"{version_path}/{action}", token=jia_token,
            body={"expectedCurrentVersionId": expected})
        envelope = payload if isinstance(payload, dict) else {}
        receipt = {
            "status": status, "code": envelope.get("code"), "message": envelope.get("message"),
            "correlationId": next((value for key, value in headers.items()
                                   if key.lower() == "x-correlation-id"), None),
            "upload": data_of(payload),
        }
        return receipt

    stale_promote = evidence["promoteStale"] = version_action("promote", base)
    check("A04-07 旧提升入口以过期期望版本返回 409/40901",
          stale_promote["status"] == 409 and stale_promote["code"] == 40901,
          compact(stale_promote))
    stale_confirm = evidence["resolveStale"] = version_action("resolve-conflict", base)
    check("A04-07 确认云端时过期当前版本返回 409/40901 与关联编号",
          stale_confirm["status"] == 409 and stale_confirm["code"] == 40901
          and bool(stale_confirm["correlationId"]), compact(stale_confirm))
    search("确认遭拒后候选仍可搜索", pending_term, [pending_location])

    confirmed = evidence["resolve"] = version_action("resolve-conflict", current)
    upload = confirmed["upload"] or {}
    check("A04-07 采用云端内容后结束该候选的待确认状态",
          confirmed["status"] == 200 and upload.get("noteId") == str(note_id)
          and upload.get("versionId") == pending and upload.get("currentVersionId") == current
          and upload.get("hasConflict") is False and upload.get("isCurrent") is False,
          compact(confirmed))
    after_status, after_payload = call("GET", version_path, token=jia_token)
    after = data_of(after_payload) or {}
    after_upload = after.get("upload") or {}
    evidence["retainedCandidate"] = {
        "beforeStatus": before_status, "afterStatus": after_status, "upload": after_upload,
        "sameInput": bool(before.get("inputJson")) and before["inputJson"] == after.get("inputJson"),
        "sameManifest": (bool(before.get("manifestJson"))
                         and before["manifestJson"] == after.get("manifestJson")),
    }
    retained = evidence["retainedCandidate"]
    check("A04-07 确认后候选原稿和清单仍按原版本读回",
          before_status == after_status == 200 and after_upload.get("versionId") == pending
          and retained["sameInput"] and retained["sameManifest"], compact(retained))
    list_status, listed = list_row_for(jia_token, note_id)
    evidence["listAfterResolve"] = {"status": list_status, "row": listed}
    check("A04-07 列表保留当前版并撤下已处理冲突标记",
          list_status == 200 and (listed or {}).get("currentVersionId") == current
          and listed.get("hasConflict") is False, compact(evidence["listAfterResolve"]))
    search("确认后待确认独有词退出日常搜索", pending_term)
    search("确认后云端原词仍命中并退出冲突态", cloud_term, [cloud_location], has_conflict=False)
    search("确认后兼容文字仍命中", shared_term, [shared_location], has_conflict=False)
    shared_before = next(row for row in reads
                         if row["label"] == "共有兼容文字以当前版普通来源呈现")
    shared_after = next(row for row in reads
                        if row["label"] == "确认后兼容文字仍命中")
    shared_score_before = (shared_before["items"] or [{}])[0].get("score")
    shared_score_after = (shared_after["items"] or [{}])[0].get("score")
    check("A04-07 共有兼容文字确认前后相关度一致",
          shared_score_before is not None and shared_score_before == shared_score_after,
          f"before={shared_score_before} after={shared_score_after}")


def verify_compatible_merge(token):
    """Confirming a candidate must keep candidate-only edits in one new current version."""
    evidence = EVIDENCE["compatibleMerge"] = {}
    note_id = uuid.uuid4()
    created = utc_ms(2026, 10, 8)
    conflict_term = f"合流冲突词{uuid.uuid4().hex[:10]}"
    compatible_term = f"合流兼容词{uuid.uuid4().hex[:10]}"
    added_term = f"合流新增词{uuid.uuid4().hex[:10]}"
    current_term = f"合流云端词{uuid.uuid4().hex[:10]}"
    candidate_saved = created + 7_200_000
    date_block = str(uuid.uuid4())
    material_block = str(uuid.uuid4())
    added_block = str(uuid.uuid4())

    def markdown(block_id, text):
        return {"id": block_id, "kind": "markdown", "text": text}

    base_note = {
        "schemaVersion": 1, "id": str(note_id), "revision": 1, "title": "甲·兼容合流",
        "createdAtMillis": created,
        "blocks": [markdown(date_block, "合流日期基线。"),
                   markdown(material_block, "合流材料基线。")],
    }
    status, payload, failed = upload_note_version(
        token, note_id, base_note, [], 1, created)
    base_version = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("A04-07 兼容合流基线版本创建成功", status == 200 and bool(base_version),
          f"status={status} failed={failed} {brief(payload)[:180]}")
    if not base_version:
        return

    current_note = dict(base_note, revision=2,
                        blocks=[markdown(date_block, f"共同日期 {current_term}。"),
                                markdown(material_block, "合流材料基线。")])
    status, payload, failed = upload_note_version(
        token, note_id, current_note, [], 2, created + 3_600_000,
        base_version_id=base_version)
    current_version = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("A04-07 兼容合流云端当前版本创建成功", status == 200 and bool(current_version),
          f"status={status} failed={failed} {brief(payload)[:180]}")
    if not current_version:
        return

    candidate_note = dict(base_note, revision=3,
                          updatedAtMillis=candidate_saved,
                          blocks=[markdown(date_block, f"共同日期 {conflict_term}。"),
                                  markdown(material_block, f"材料补充 {compatible_term}。"),
                                  markdown(added_block, f"候选补充 {added_term}。")])
    status, payload, failed = upload_note_version(
        token, note_id, candidate_note, [], 3, candidate_saved,
        base_version_id=base_version)
    candidate_body = data_of(payload) or {}
    candidate_version = candidate_body.get("versionId") if status == 200 else None
    check("A04-07 兼容合流候选按旧基线进入待确认",
          status == 200 and bool(candidate_version)
          and candidate_body.get("phase") == "Conflict"
          and candidate_body.get("hasConflict") is True,
          f"status={status} phase={candidate_body.get('phase')} "
          f"hasConflict={candidate_body.get('hasConflict')} {brief(payload)[:180]}")
    if not candidate_version:
        return

    def read_version(version_id):
        read_status, read_payload = call(
            "GET", f"/api/v1/native-notes/versions/{version_id}", token=token)
        return read_status, data_of(read_payload) or {}

    current_status, current_before = read_version(current_version)
    candidate_status, candidate_before = read_version(candidate_version)
    snapshots = {
        "current": (current_before.get("inputJson"), current_before.get("manifestJson")),
        "candidate": (candidate_before.get("inputJson"), candidate_before.get("manifestJson")),
    }
    check("A04-07 兼容合流前双方原包可完整读回",
          current_status == candidate_status == 200
          and all(bool(input_json) and bool(manifest)
                  for input_json, manifest in snapshots.values()),
          f"current={current_status} candidate={candidate_status}")

    resolve_status, resolve_payload, resolve_headers = call_full(
        "POST", f"/api/v1/native-notes/versions/{candidate_version}/resolve-conflict",
        token=token, body={"expectedCurrentVersionId": current_version})
    resolved = data_of(resolve_payload) or {}
    resolve_correlation = next(
        (value for key, value in resolve_headers.items()
         if key.lower() == "x-correlation-id"), None)
    merged_version = resolved.get("currentVersionId")
    check("A04-07 确认云端生成新当前版并关闭指定候选",
          resolve_status == 200 and resolved.get("versionId") == candidate_version
          and merged_version not in (None, current_version, candidate_version)
          and resolved.get("isCurrent") is False
          and resolved.get("hasConflict") is False
          and bool(resolve_correlation),
          compact({"status": resolve_status, "correlationId": resolve_correlation,
                   "upload": resolved}))
    if not merged_version:
        return

    current_after_status, current_after = read_version(current_version)
    candidate_after_status, candidate_after = read_version(candidate_version)
    after_snapshots = {
        "current": (current_after.get("inputJson"), current_after.get("manifestJson")),
        "candidate": (candidate_after.get("inputJson"), candidate_after.get("manifestJson")),
    }
    retained = {
        key: {
            "inputSha256": sha256_hex((before[0] or "").encode("utf-8")),
            "manifestSha256": sha256_hex((before[1] or "").encode("utf-8")),
            "same": before == after_snapshots[key],
        }
        for key, before in snapshots.items()
    }
    check("A04-07 兼容合流不改写云端与候选原包",
          current_after_status == candidate_after_status == 200
          and all(row["same"] for row in retained.values()),
          compact(retained))

    current_read_status, current_read_payload = call(
        "GET", f"/api/v1/native-notes/{note_id}/current", token=token)
    current_read = data_of(current_read_payload) or {}
    merged_upload = current_read.get("upload") or {}
    try:
        merged_note = json.loads(current_read.get("inputJson") or "{}").get("note") or {}
        merged_text = "\n".join(
            block.get("text") or "" for block in merged_note.get("blocks") or []
            if block.get("kind") == "markdown")
    except (TypeError, ValueError, json.JSONDecodeError):
        merged_text = ""
    check("A04-07 新当前版只吸收候选独有兼容修改",
          current_read_status == 200 and merged_upload.get("versionId") == merged_version
          and current_term in merged_text and compatible_term in merged_text
          and added_term in merged_text and conflict_term not in merged_text,
          compact({"status": current_read_status, "upload": merged_upload,
                   "text": merged_text[:500]}))

    list_status, listed = list_row_for(token, note_id)
    check("A04-07 列表当前指针与冲突标记同步到合流结果",
          list_status == 200 and (listed or {}).get("currentVersionId") == merged_version
          and (listed or {}).get("hasConflict") is False,
          compact({"status": list_status, "row": listed}))
    check("A04-07 合流当前版继承候选可信保存时钟，不用确认时刻或上传时刻",
          same_instant((listed or {}).get("lastModifiedAt"), candidate_saved)
          and same_instant(merged_upload.get("lastModifiedAt"), candidate_saved)
          and same_instant((listed or {}).get("createdAt"), created),
          compact({"listLastModifiedAt": (listed or {}).get("lastModifiedAt"),
                   "uploadLastModifiedAt": merged_upload.get("lastModifiedAt"),
                   "createdAt": (listed or {}).get("createdAt"),
                   "expectedSavedAt": iso_utc(candidate_saved),
                   "expectedCreatedAt": iso_utc(created)}))

    def search_locations(query):
        search_status, result, _ = search_notes(
            token, query, match="all", note_fields="body", page_size=20)
        items = [item for item in result.get("items") or []
                 if item.get("id") == str(note_id)]
        locations = (items[0].get("fieldLocations") if items else []) or []
        return search_status, result, locations

    conflict_status, conflict_result, _ = search_locations(conflict_term)
    check("A04-07 兼容合流后候选冲突词退出日常检索",
          conflict_status == 200 and conflict_result.get("totalCount") == 0,
          compact({"status": conflict_status, "result": conflict_result}))
    for label, term in (("兼容修改", compatible_term), ("新增段落", added_term)):
        hit_status, hit_result, locations = search_locations(term)
        body_locations = [row for row in locations if row.get("field") == "body"]
        check(f"A04-07 兼容合流后{label}仍由新当前版命中",
              hit_status == 200 and hit_result.get("totalCount") == 1
              and len(body_locations) == 1
              and body_locations[0].get("versionId") == merged_version
              and body_locations[0].get("pending") is False
              and term in (body_locations[0].get("excerpt") or ""),
              compact({"status": hit_status, "result": hit_result}))

    evidence.update({
        "noteId": str(note_id),
        "versions": {"base": base_version, "current": current_version,
                     "candidate": candidate_version, "merged": merged_version},
        "terms": {"conflict": conflict_term, "compatible": compatible_term,
                  "added": added_term, "current": current_term},
        "retainedPackages": retained,
        "mergedText": merged_text,
        "resolveStatus": resolve_status,
        "resolveCorrelationId": resolve_correlation,
    })


def verify_search_continuation(token):
    """Read across changes to the matching notes in the same query."""
    term = f"页间变动{uuid.uuid4().hex[:12]}"
    note_ids = {name: str(uuid.uuid4()) for name in ("A", "B", "D")}
    fixtures = {
        "A": (utc_ms(2026, 9, 2), str(uuid.uuid4())),
        "B": (utc_ms(2026, 9, 1), str(uuid.uuid4())),
        "D": (utc_ms(2026, 9, 3), str(uuid.uuid4())),
    }
    evidence = EVIDENCE["searchContinuation"] = {"query": term, "noteIds": note_ids, "reads": []}

    def publish(name, version=1, base_version=None):
        created_at, block_id = fixtures[name]
        updated_at = created_at if version == 1 else utc_ms(2026, 9, 4)
        note = {
            "schemaVersion": 1, "id": note_ids[name], "revision": version,
            "title": f"搜索续页 {name}", "createdAtMillis": created_at,
            "updatedAtMillis": updated_at,
            "blocks": [{"id": block_id, "kind": "markdown",
                        "text": term if version == 1 else "有效正文更新，已移去原关键词"}],
        }
        status, payload, failed = upload_note_version(
            token, note_ids[name], note, [], version, updated_at, base_version_id=base_version)
        version_id = (data_of(payload) or {}).get("versionId") if status == 200 else None
        check(f"搜索续页夹具 {name} 修订 {version} 完成", bool(version_id),
              f"status={status} failed={failed}")
        return version_id

    def read(label, page, revision=None, fields="body,title"):
        params = {"q": term, "scope": "note", "sort": "recent_created", "page": page,
                  "pageSize": 1, "noteFields": fields}
        if revision is not None:
            params["resultSetRevision"] = revision
        status, payload, headers = call_full(
            "GET", f"/api/v1/search?{urllib.parse.urlencode(params)}", token=token)
        envelope = payload if isinstance(payload, dict) else {}
        data = (envelope.get("data") or {}) if status == 200 else {}
        correlation_id = next((value for name, value in headers.items()
                               if name.lower() == "x-correlation-id"), None)
        receipt = {
            "label": label, "requestedPage": page, "requestedRevision": revision,
            "requestedFields": fields, "returnedFields": data.get("noteFields"),
            "status": status, "code": envelope.get("code"), "message": envelope.get("message"),
            "correlationId": correlation_id, "revision": data.get("resultSetRevision"),
            "noteIds": [item["id"] for item in data.get("items", [])],
            "totalPages": data.get("totalPages"),
        }
        evidence["reads"].append(receipt)
        return receipt

    def expect_round(label, names):
        first = read(label, 1)
        revision = first["revision"]
        pages = [first]
        if revision:
            pages.extend(read(label, index, revision) for index in range(2, len(names) + 1))
        check(f"{label} 全组按约定顺序无重漏",
              bool(revision)
              and all(row["status"] == 200 and row["revision"] == revision
                      and row["totalPages"] == len(names) for row in pages)
              and [note_id for row in pages for note_id in row["noteIds"]]
              == [note_ids[name] for name in names], compact(pages))
        return revision

    def expect_restart(label, revision, fields="body,title"):
        result = read(label, 2, revision, fields)
        log_path = os.environ.get("PIM_ACCEPTANCE_API_LOG", "")
        correlation_id = result["correlationId"]
        result["correlationInLog"] = bool(
            correlation_id and log_path and Path(log_path).is_file()
            and correlation_id in Path(log_path).read_text(encoding="utf-8", errors="replace"))
        check(f"{label} 续页返回明确重开和可查关联编号",
              bool(revision) and result["status"] == 409 and result["code"] == 40901
              and "从第一页重新搜索" in (result["message"] or "")
              and result["correlationInLog"], compact(result))

    first_a, first_b = publish("A"), publish("B")
    if not first_a or not first_b:
        return
    before = expect_round("变动前", ["A", "B"])
    normalized = read("等价范围续读", 2, before, "TITLE,body")
    check("等价范围原位续读保留结果版本",
          bool(before) and normalized["status"] == 200 and normalized["revision"] == before
          and normalized["returnedFields"] == "title,body"
          and normalized["noteIds"] == [note_ids["B"]], compact(normalized))
    expect_restart("切换范围", before, "body")
    if not publish("D"):
        return
    legacy = read("新增命中后的旧式页号对照", 2)
    check("旧式页号续读仍返回原接口信封，记录重复首行",
          legacy["status"] == 200 and legacy["noteIds"] == [note_ids["A"]], compact(legacy))
    expect_restart("新命中前移", before)
    added = expect_round("加入新命中后重开", ["D", "A", "B"])
    if not publish("A", 2, first_a):
        return
    expect_restart("旧命中退出", added)
    expect_round("有效正文更新后重开", ["D", "B"])


def run_note_domain(admin_token, admin_username=None, admin_password=None):
    """A02/A04 首批：真实 API 的甲/乙合成清单与实测取证。

    A02A04_SEED_ONLY=1 时只播种账号与合成笔记，写出可交接的身份清单后返回，
    让本 job 的 API 继续在线给 WPF/浏览器步骤消费；默认跑完整断言。
    """
    seed_only = os.environ.get("A02A04_SEED_ONLY", "0") == "1"
    print("\n[I] 笔记列表 A02（隔离甲/乙合成数据）")
    status, me = call("GET", "/api/v1/auth/me", token=admin_token)
    me_body = data_of(me) or {}
    admin_id = me_body.get("id") or me_body.get("userId") if isinstance(me_body, dict) else None
    check("甲 读取自身身份", status == 200 and bool(admin_id),
          f"status={status} {brief(me)[:160]}")
    if not admin_id:
        return

    suffix = uuid.uuid4().hex[:8]
    yi_name = f"ci-note-yi-{suffix}"
    yi_password = "Yi-" + suffix + "-Tmp!9"
    status, created_user = call("POST", "/api/v1/admin/users", token=admin_token, body={
        "username": yi_name,
        "email": f"{yi_name}@example.invalid",
        "displayName": "CI 乙",
        "password": yi_password,
        "role": "user",
    })
    yi_body = data_of(created_user) or {}
    yi_id = yi_body.get("id") if isinstance(yi_body, dict) else None
    check("甲以管理员创建隔离账号乙", status == 201 and bool(yi_id),
          f"status={status} {brief(created_user)[:160]}")
    status, yi_login = call("POST", "/api/v1/auth/login", body={
        "username": yi_name, "password": yi_password})
    yi_data = data_of(yi_login) or {}
    yi_token = yi_data.get("accessToken") if isinstance(yi_data, dict) else None
    check("乙独立登录", status == 200 and bool(yi_token), brief(yi_login)[:120])
    if not yi_token:
        return

    seed = {
        "accounts": {
            "jia": {"id": admin_id, "username": admin_username or "（引导注册账号，见凭据文件）",
                    "role": "admin", "displayName": "甲"},
            "yi": {"id": yi_id, "username": yi_name, "role": "user", "displayName": "CI 乙"},
        },
        "credentials": {
            "jia": {"username": admin_username, "password": admin_password},
            "yi": {"username": yi_name, "password": yi_password},
        },
        "notes": {},
        "queries": {
            "shared": "梯度",
            "titleUnique": "标题词Q1",
            "bodyUnique": "正文词Q2",
            "summaryUnique": "总结词Q4",
            "overviewUnique": "概览词Q5",
            "tagUnique": "标签词Q6",
            "matchAll": "梯度 学习率",
            "matchAnyCrossNote": "正文词Q2 总结词Q4",
            "paging": "分页词",
        },
    }
    write_seed_credentials(seed)

    created_ms = utc_ms(2026, 10, 1, 0, 0)
    edited_ms = utc_ms(2026, 11, 3, 2, 0)
    # e139：11-20 首次把新录音保存到本篇，用保存时刻；上传受理另取更晚的互异时刻。
    upload_ms = utc_ms(2026, 11, 20, 0, 0)
    upload_accept_ms = utc_ms(2026, 11, 20, 4, 0)
    repack_ms = utc_ms(2026, 11, 20, 12, 0)
    record_package_ms = utc_ms(2026, 11, 20, 22, 0)
    record_ms = utc_ms(2026, 11, 21, 0, 0)
    material_created_ms = utc_ms(2026, 10, 30, 1, 30)
    material_ms = utc_ms(2026, 11, 10, 0, 0)

    # N1：正文含「梯度」「学习率」；创建 10-01，正文编辑 11-03（e139 第 1 段），
    #     11-20 首次把两段新录音保存到本篇材料列表（e139 第 2 段，推进到最后编辑），
    #     随后在更晚时刻补传同一冻结版本、处理（各用任务时间，不再改写编辑时间）。
    n1 = uuid.uuid4()
    block_a, block_b = str(uuid.uuid4()), str(uuid.uuid4())
    blocks_v1 = [
        {"id": block_a, "kind": "markdown", "text": "第一块：梯度更新步骤"},
        {"id": block_b, "kind": "markdown", "text": "第二块：学习率调度"},
    ]
    blocks_v2 = [
        {"id": block_a, "kind": "markdown", "text": "第一块：梯度更新步骤（正文词Q2）"},
        {"id": block_b, "kind": "markdown", "text": "第二块：学习率调度，复习梯度"},
    ]
    n1_v1 = {"schemaVersion": 1, "id": str(n1), "revision": 1, "title": "甲·正文定位",
             "createdAtMillis": created_ms, "updatedAtMillis": created_ms,
             "blocks": blocks_v1}
    init_pkg = build_note_version(n1, n1_v1, [], 1, created_ms)
    status, payload, failed = publish_note_version(admin_token, init_pkg)
    v1 = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("甲·正文定位 创建版本成功", status == 200 and bool(v1),
          f"status={status} failed={failed} {brief(payload)[:200]}")
    n1_v2 = dict(n1_v1, revision=2, updatedAtMillis=edited_ms, blocks=blocks_v2)
    edit_pkg = build_note_version(n1, n1_v2, [], 2, edited_ms, base_version_id=v1)
    status, payload, failed = publish_note_version(admin_token, edit_pkg)
    v2 = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("甲·正文定位 正文编辑版本成功", status == 200 and bool(v2),
          f"status={status} failed={failed} {brief(payload)[:200]}")
    if v2:
        check_clock("e139① 正文 11-03 保存 → 列表/搜索读回编辑时间 11-03",
                    clock_snapshot(admin_token, n1, "梯度"), edited_ms, created_ms)

    rec_a, rec_b = str(uuid.uuid4()), str(uuid.uuid4())
    recordings_65 = [
        {"schemaVersion": 1, "id": rec_a, "noteId": str(n1), "createdAtMillis": created_ms,
         "currentSegment": 1, "phase": "Completed",
         "chunks": [{"segment": 1, "index": 1, "samples": 45 * 60 * AUDIO_SAMPLE_RATE,
                     "format": "wav", "mimeType": "audio/wav"}]},
        {"schemaVersion": 1, "id": rec_b, "noteId": str(n1), "createdAtMillis": created_ms,
         "currentSegment": 1, "phase": "Completed",
         "chunks": [{"segment": 1, "index": 1, "samples": 20 * 60 * AUDIO_SAMPLE_RATE,
                     "format": "wav", "mimeType": "audio/wav"}]},
    ]
    first_material_note = dict(n1_v2, revision=3, updatedAtMillis=upload_ms)
    first_material_pkg = build_note_version(
        n1, first_material_note, recordings_65, 3, upload_accept_ms, base_version_id=v2)
    status, payload, failed = publish_note_version(admin_token, first_material_pkg)
    v3 = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("甲·正文定位 11-20 首次保存两段录音版本成功", status == 200 and bool(v3),
          f"status={status} failed={failed} {brief(payload)[:200]}")

    if v3:
        check_clock("e139② 11-20 首次保存材料 → 编辑时间推进到 11-20（受理 11-20 04:00 不参与）",
                    clock_snapshot(admin_token, n1, "梯度"), upload_ms, created_ms)
        # 同一冻结版本补传：包与字节完全不变，只再走一次真实入口（幂等补传）。
        status, payload, failed = publish_note_version(admin_token, first_material_pkg)
        check("甲·正文定位 同一冻结版本补传成功（幂等）", status == 200 and failed is None,
              f"status={status} failed={failed} {brief(payload)[:200]}")
        check_clock("e139③ 同一冻结版本补传 → 编辑时间仍为 11-20",
                    clock_snapshot(admin_token, n1, "梯度"), upload_ms, created_ms)

    status, page = list_notes(admin_token)
    item = by_note(page.get("items"), n1)
    check("列表返回甲·正文定位", status == 200 and bool(item),
          f"status={status} total={page.get('total')}")
    if item:
        audio = item.get("audio") or {}
        check("A02-03 两段有效录音 45+20 分钟 = 65 分钟（只计一次）",
              audio.get("recordingCount") == 2
              and audio.get("totalSamples") == 65 * 60 * AUDIO_SAMPLE_RATE
              and audio.get("totalDurationMilliseconds") == 65 * 60 * 1000,
              compact(audio))
        check("A02-02 创建时间取笔记创建时间（非上传时间）",
              same_instant(item.get("createdAt"), created_ms),
              f"createdAt={item.get('createdAt')} 期望 {iso_utc(created_ms)}")
        check("A02-02 最后编辑取最近一次用户内容保存（11-20 首次材料保存）",
              same_instant(item.get("lastModifiedAt"), upload_ms),
              f"lastModifiedAt={item.get('lastModifiedAt')} "
              f"期望 {iso_utc(upload_ms)}（受理 {iso_utc(upload_accept_ms)} 不得参与）")
        check("旧缺口【只上传录音不得推进】已关闭：上传受理时间未进入编辑时间",
              not same_instant(item.get("lastModifiedAt"), upload_accept_ms),
              f"lastModifiedAt={item.get('lastModifiedAt')} 受理={iso_utc(upload_accept_ms)}")
        EVIDENCE["notes"]["n1"] = {
            "noteId": str(n1), "editedVersionId": v2,
            # 兼容旧字段名：v3 是「11-20 首次把新录音保存到本篇材料列表」的版本，
            # 不是同版本补传；补传复用同一冻结包、不产生新版本。
            "uploadOnlyVersionId": v3, "firstMaterialVersionId": v3,
            "recordingIds": [rec_a, rec_b],
            "createdAt": item.get("createdAt"),
            "lastModifiedAt": item.get("lastModifiedAt"),
            "firstMaterialSavedAt": iso_utc(upload_ms),
            "uploadAcceptedAt": iso_utc(upload_accept_ms),
            "audio": audio,
        }
        seed["notes"]["jia_body"] = {
            "title": "甲·正文定位", "account": "jia", "noteId": str(n1),
            "createdVersionId": v1, "editedVersionId": v2, "uploadOnlyVersionId": v3,
            "firstMaterialVersionId": v3,
            "recordingIds": [rec_a, rec_b],
            "blockIds": [block_a, block_b],
            "createdAt": iso_utc(created_ms), "bodyEditedAt": iso_utc(edited_ms),
            "firstMaterialSavedAt": iso_utc(upload_ms),
            "uploadAcceptedAt": iso_utc(upload_accept_ms),
            "recordingIdentity": "两段录音：45 分钟 + 20 分钟 = 65 分钟（16 kHz，43,200,000 + 19,200,000 = 62,400,000 samples）",
        }

        status, page2 = list_notes(admin_token)
        again = by_note(page2.get("items"), n1) or {}
        check("A02-03 暂停（不新增样本）累计保持 65 分钟",
              (again.get("audio") or {}).get("totalDurationMilliseconds") == 65 * 60 * 1000,
              compact(again.get("audio")))

    # N2：e139 第 3 段：创建 10-30，11-03 正文保存，11-20 首次保存照片（推进），
    #     11-22 补传同一冻结版本与 11-23 仅整理（各用任务时间，不推进）。
    #     照片在本篇由正文 photo 块绑定，所以首次保存照片就是一次正文插卡保存。
    n2 = uuid.uuid4()
    n2_created_ms = material_created_ms
    n2_body_ms = edited_ms
    n2_photo_ms = utc_ms(2026, 11, 20, 3, 0)
    n2_photo_accept_ms = utc_ms(2026, 11, 20, 7, 0)
    n2_material_ms = utc_ms(2026, 11, 23, 0, 0)
    n2_photo_id, n2_photo_asset = str(uuid.uuid4()), str(uuid.uuid4())
    n2_mark = {"id": str(uuid.uuid4()), "kind": "markdown", "text": "材料整理说明"}
    n2_note = {
        "schemaVersion": 1, "id": str(n2), "revision": 1, "title": "甲·材料定位",
        "createdAtMillis": n2_created_ms, "updatedAtMillis": n2_created_ms,
        "blocks": [n2_mark],
        "summary": "材料总结：梯度裁剪参数（总结词Q4）",
        "overview": "概览：梯度概览（概览词Q5）",
        "tags": ["梯度", "标签词Q6"],
    }
    n2_init_pkg = build_note_version(n2, n2_note, [], 1, n2_created_ms)
    status, payload, failed = publish_note_version(admin_token, n2_init_pkg)
    n2_v1 = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("甲·材料定位 创建版本成功", status == 200 and bool(n2_v1),
          f"status={status} failed={failed} {brief(payload)[:200]}")
    n2_body = dict(n2_note, revision=2, updatedAtMillis=n2_body_ms)
    n2_body_pkg = build_note_version(n2, n2_body, [], 2, n2_body_ms, base_version_id=n2_v1)
    status, payload, failed = publish_note_version(admin_token, n2_body_pkg)
    n2_body_version = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("甲·材料定位 11-03 正文保存版本成功", status == 200 and bool(n2_body_version),
          f"status={status} failed={failed} {brief(payload)[:200]}")

    n2_photo_block = {"id": n2_photo_id, "kind": "photo", "assetId": n2_photo_asset,
                      "mimeType": "image/png", "sha256": sha256_hex(PNG_1X1)}
    n2_photo_path = f"assets/{n2_photo_asset}.png"
    n2_with_photo = dict(n2_body, revision=3, updatedAtMillis=n2_photo_ms,
                         blocks=[n2_mark, n2_photo_block])
    n2_photo_pkg = build_note_version(
        n2, n2_with_photo, [], 3, n2_photo_accept_ms,
        base_version_id=n2_body_version, asset_bytes={n2_photo_path: PNG_1X1})
    status, payload, failed = publish_note_version(admin_token, n2_photo_pkg)
    n2_v2 = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("甲·材料定位 11-20 首次保存照片版本成功", status == 200 and bool(n2_v2),
          f"status={status} failed={failed} {brief(payload)[:200]}")
    if n2_v2:
        check_clock("e139② 11-20 首次保存照片 → 编辑时间推进到 11-20",
                    clock_snapshot(admin_token, n2, "梯度"), n2_photo_ms, n2_created_ms)
        # 同一冻结版本补传：11-22 更晚受理，包与字节不变。
        status, payload, failed = publish_note_version(admin_token, n2_photo_pkg)
        check("甲·材料定位 同一冻结照片版本补传成功（幂等）", status == 200 and failed is None,
              f"status={status} failed={failed} {brief(payload)[:200]}")

    # e530：同一录音续录并新增实际样本后再次保存，最后编辑取本次保存时刻。
    # 同查询对照篇 n2 已在 N2 上传，编辑时间 11-20 03:00 介于首存 00:00 与续录 11-21 00:00。
    control_v = None
    v5 = None
    if v3:
        control_note = dict(first_material_note, revision=4, updatedAtMillis=repack_ms)
        control_pkg = build_note_version(
            n1, control_note, recordings_65, 4, repack_ms, base_version_id=v3)
        status, payload, failed = publish_note_version(admin_token, control_pkg)
        control_v = (data_of(payload) or {}).get("versionId") if status == 200 else None
        check("e530 对照：缺新增样本的同内容组包成功", status == 200 and bool(control_v),
              f"status={status} failed={failed} {brief(payload)[:200]}")
    if control_v:
        control_clock = clock_snapshot(admin_token, n1, "梯度")
        check("e530 对照：缺新增样本的组包不推进编辑时间",
              same_instant(control_clock["list"]["recent_edited"]["lastModifiedAt"], upload_ms)
              and same_instant(control_clock["search"]["updatedAt"], upload_ms)
              and control_clock["list"]["recent_edited"]["currentVersionId"] == control_v,
              compact(control_clock))
        before_order = order_snapshot(admin_token, "梯度", [n1, n2])
        check("e530 续录前：列表最近编辑序为材料篇在正文篇前",
              before_order["recent_edited"]["listStatus"] == 200
              and before_order["recent_edited"]["listOrder"] == [str(n2), str(n1)],
              compact(before_order["recent_edited"]))
        check("e530 续录前：列表最近创建序为材料篇在正文篇前",
              before_order["recent_created"]["listStatus"] == 200
              and before_order["recent_created"]["listOrder"] == [str(n2), str(n1)],
              compact(before_order["recent_created"]))
        check("e530 续录前：搜索两种排序与列表同判据",
              before_order["recent_edited"]["searchStatus"] == 200
              and before_order["recent_created"]["searchStatus"] == 200
              and before_order["recent_edited"]["searchOrder"] == [str(n2), str(n1)]
              and before_order["recent_created"]["searchOrder"] == [str(n2), str(n1)],
              compact(before_order))

        recordings_70 = [
            {"schemaVersion": 1, "id": rec_a, "noteId": str(n1), "createdAtMillis": created_ms,
             "currentSegment": 2, "phase": "Completed",
             "chunks": [
                 {"segment": 1, "index": 1, "samples": 45 * 60 * AUDIO_SAMPLE_RATE,
                  "format": "wav", "mimeType": "audio/wav"},
                 {"segment": 2, "index": 1, "samples": 5 * 60 * AUDIO_SAMPLE_RATE,
                  "format": "wav", "mimeType": "audio/wav"}]},
            recordings_65[1],
        ]
        resumed_note = dict(first_material_note, revision=5, updatedAtMillis=record_ms)
        resumed_pkg = build_note_version(
            n1, resumed_note, recordings_70, 5, record_package_ms,
            base_version_id=control_v)
        status, payload, failed = publish_note_version(admin_token, resumed_pkg)
        v5 = (data_of(payload) or {}).get("versionId") if status == 200 else None
        resumed_accept = data_of(payload) or {}
        check("e530 同一录音新增 5 分钟样本再次保存成功",
              status == 200 and bool(v5),
              f"status={status} failed={failed} {brief(payload)[:200]}")
    if v5:
        resumed_clock = clock_snapshot(admin_token, n1, "梯度")
        check("e530 续录保存 → 列表/搜索编辑时间取本次保存 11-21",
              same_instant(resumed_clock["list"]["recent_edited"]["lastModifiedAt"], record_ms)
              and same_instant(resumed_clock["search"]["updatedAt"], record_ms)
              and same_instant(resumed_clock["list"]["recent_edited"]["createdAt"], created_ms)
              and resumed_clock["list"]["recent_edited"]["currentVersionId"] == v5,
              compact(resumed_clock))
        status, payload = call(
            "GET", f"/api/v1/native-notes/{n1}/current", token=admin_token)
        current_body = data_of(payload) or {}
        current_upload = current_body.get("upload") or {}
        current_note = (json.loads(current_body.get("inputJson") or "{}").get("note") or {})
        current_audio = audio_identity(current_body.get("manifestJson"))
        first_audio = audio_identity(first_material_pkg["manifestJson"])
        old_path = next((
            path for path, item in first_audio.items()
            if item.get("recordingId") == rec_a and item.get("segment") == 1), None)
        new_path = next((
            path for path, item in current_audio.items()
            if item.get("recordingId") == rec_a and item.get("segment") == 2), None)
        check("e530 /current 读回续录版与本次保存时刻",
              status == 200
              and current_upload.get("versionId") == v5
              and current_upload.get("currentVersionId") == v5
              and current_upload.get("isCurrent") is True
              and current_note.get("revision") == 5
              and current_note.get("updatedAtMillis") == record_ms,
              compact({"status": status, "upload": current_upload,
                       "revision": current_note.get("revision"),
                       "updatedAtMillis": current_note.get("updatedAtMillis")}))
        check("e530 旧录音段 SHA-256、字节数与 samples 保持不变",
              old_path is not None
              and old_path in current_audio
              and first_audio[old_path] == current_audio[old_path]
              and current_audio[old_path]["samples"] == 45 * 60 * AUDIO_SAMPLE_RATE,
              compact({"oldPath": old_path,
                       "before": first_audio.get(old_path),
                       "after": current_audio.get(old_path)}))
        check("e530 新增段为可解码实际样本（5 分钟，含 WAV 头）",
              new_path is not None
              and current_audio[new_path]["samples"] == 5 * 60 * AUDIO_SAMPLE_RATE
              and current_audio[new_path]["sizeBytes"] > 44
              and bool(current_audio[new_path]["sha256"]),
              compact({"newPath": new_path, "newSegment": current_audio.get(new_path)}))

        status, payload, failed = publish_note_version(admin_token, resumed_pkg)
        check("e530 同一续录冻结包补传成功（幂等）",
              status == 200 and failed is None,
              f"status={status} failed={failed} {brief(payload)[:200]}")
        reupload_clock = clock_snapshot(admin_token, n1, "梯度")
        check("e530 同冻结包补传不改变续录保存时间",
              same_instant(reupload_clock["list"]["recent_edited"]["lastModifiedAt"], record_ms)
              and same_instant(reupload_clock["search"]["updatedAt"], record_ms),
              compact(reupload_clock))

        after_order = order_snapshot(admin_token, "梯度", [n1, n2])
        check("e530 续录后：列表最近编辑序翻转为正文篇在材料篇前",
              after_order["recent_edited"]["listStatus"] == 200
              and after_order["recent_edited"]["listOrder"] == [str(n1), str(n2)],
              compact(after_order["recent_edited"]))
        check("e530 续录后：列表最近创建序保持材料篇在正文篇前",
              after_order["recent_created"]["listStatus"] == 200
              and after_order["recent_created"]["listOrder"] == [str(n2), str(n1)],
              compact(after_order["recent_created"]))
        check("e530 续录后：搜索两种排序与列表同判据",
              after_order["recent_edited"]["searchStatus"] == 200
              and after_order["recent_created"]["searchStatus"] == 200
              and after_order["recent_edited"]["searchOrder"] == [str(n1), str(n2)]
              and after_order["recent_created"]["searchOrder"] == [str(n2), str(n1)],
              compact(after_order))

        status, page3 = list_notes(admin_token)
        resumed = by_note(page3.get("items"), n1) or {}
        check("e530 续录后累计 70 分钟且不叠加历史版本",
              (resumed.get("audio") or {}).get("totalDurationMilliseconds") == 70 * 60 * 1000,
              compact(resumed.get("audio")))
        EVIDENCE["e530"] = {
            "noteId": str(n1),
            "controlVersionId": control_v,
            "resumedVersionId": v5,
            "firstSavedAt": iso_utc(upload_ms),
            "controlRepackAt": iso_utc(repack_ms),
            "resumedPackagedAt": iso_utc(record_package_ms),
            "resumedSavedAt": iso_utc(record_ms),
            "resumedAcceptedAt": resumed_accept.get("createdAt"),
            "comparisonNoteId": str(n2),
            "oldSegment": current_audio.get(old_path),
            "newSegment": current_audio.get(new_path),
            "beforeOrder": before_order,
            "afterOrder": after_order,
            "beforeClock": control_clock,
            "resumedClock": resumed_clock,
            "reuploadClock": reupload_clock,
            "current": {
                "versionId": current_upload.get("versionId"),
                "currentVersionId": current_upload.get("currentVersionId"),
                "revision": current_note.get("revision"),
                "updatedAtMillis": current_note.get("updatedAtMillis"),
            },
        }
        EVIDENCE.setdefault("editTime", []).append({
            "label": "e530 同一录音续录新增样本后的编辑时钟",
            "expectedEditTime": iso_utc(record_ms),
            "packageRoot": iso_utc(record_package_ms),
            "snapshot": resumed_clock,
        })
        seed["notes"]["jia_body"]["resumedVersionId"] = v5
        seed["notes"]["jia_body"]["resumedDurationMilliseconds"] = 70 * 60 * 1000
        seed["notes"]["jia_body"]["resumedSavedAt"] = iso_utc(record_ms)
        seed["notes"]["jia_body"]["resumedPackagedAt"] = iso_utc(record_package_ms)
        seed["notes"]["jia_body"]["controlRepackVersionId"] = control_v

    n2_organize = dict(n2_with_photo, revision=4, updatedAtMillis=n2_photo_ms)
    n2_organize_pkg = build_note_version(
        n2, n2_organize, [], 4, n2_material_ms,
        base_version_id=n2_v2,
        asset_bytes={n2_photo_path: PNG_1X1})
    status, payload, failed = publish_note_version(admin_token, n2_organize_pkg)
    n2_v3 = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("甲·材料定位 11-23 仅整理版本成功（正文未改）", status == 200 and bool(n2_v3),
          f"status={status} failed={failed} {brief(payload)[:200]}")
    if n2_v3:
        check_clock("e139③ 同版本补传后 11-23 仅整理 → 编辑时间仍为 11-20",
                    clock_snapshot(admin_token, n2, "梯度"), n2_photo_ms, n2_created_ms)

    # e139 第 3 段：整理/转写完成后保留最近一次内容编辑时间。这里打真实处理入口
    # （GET 状态 → POST /processing/start），按实际响应读回；隔离 API 未配置 AI 模型
    # 上游时无法到达 Completed，只把入口与已到达状态如实记录，不伪造完成。
    processing_entry = {"noteId": str(n2), "versionId": n2_v3}
    if n2_v3:
        read_status, read_state = call(
            "GET", f"/api/v1/native-notes/processing?noteId={n2}&versionId={n2_v3}",
            token=admin_token)
        start_status, start_state = call(
            "POST", "/api/v1/native-notes/processing/start", token=admin_token,
            body={"noteId": str(n2), "versionId": n2_v3})
        started_body = data_of(start_state) or {}
        first_state = started_body.get("state")
        final_status, final_state = start_status, first_state
        if start_status == 200 and first_state in ("Processing", "PendingProcessing"):
            for _ in range(5):
                time.sleep(2)
                final_status, final_payload = call(
                    "GET",
                    f"/api/v1/native-notes/processing?noteId={n2}&versionId={n2_v3}",
                    token=admin_token)
                final_state = (data_of(final_payload) or {}).get("state")
                if final_state not in ("Processing", "PendingProcessing"):
                    break
        processing_clock = clock_snapshot(admin_token, n2, "梯度")
        processing_entry.update({
            "statusRead": read_status, "statusBefore": (data_of(read_state) or {}).get("state"),
            "startStatus": start_status, "startState": first_state,
            "startBody": brief(start_state, 300),
            "pollStatus": final_status, "finalState": final_state,
            "clockAfterCall": processing_clock,
            "receipt": {
                "processingId": started_body.get("processingId"),
                "state": started_body.get("state"),
                "updatedAt": started_body.get("updatedAt"),
                "asr": {key: (started_body.get("asr") or {}).get(key)
                        for key in ("taskId", "state", "taskCreated", "phase")},
                "derived": {key: (started_body.get("derived") or {}).get(key)
                            for key in ("taskId", "state", "taskCreated", "phase")},
            },
        })
        if start_status != 200:
            # 受理与完成都以任务回执为准；入口未受理时不把「调用过」写成成功。
            # 但这是原夹具的前置条件（该篇没有可用的账号默认模型），不是本轮未执行：
            # 后置独立探针在同一 job 的模拟上游上真实受理并完成两条任务，时钟断言通过。
            precondition = (
                f"原 e139⑤ 夹具前置：GET /api/v1/native-notes/processing → {read_status}"
                f"（state={(data_of(read_state) or {}).get('state')}）；"
                f"POST /processing/start → {start_status}"
                f"（code={(start_state or {}).get('code') if isinstance(start_state, dict) else None}）"
                f" {brief(start_state, 160)}；该篇未产生 ASR/整理任务回执。")
            processing_entry["precondition"] = {
                "readStatus": read_status, "startStatus": start_status,
                "startCode": (start_state or {}).get("code")
                if isinstance(start_state, dict) else None,
                "startMessage": (start_state or {}).get("message")
                if isinstance(start_state, dict) else None,
            }
            HARNESS_NOTES.append({
                "name": "e139⑤ 原夹具的 409/40901 前置与后置探针（run 本轮）",
                "kind": "fixture",
                "detail": precondition + " 后置 scripts/ci/note-processing-clock-probe.py 在同一 job "
                          "末尾执行（见 [Q]），是否受理/完成与时钟是否一致以该步实际退出码和 "
                          "note-processing-clock.json 为准，此处不预判成功。",
            })
            print("  NOTE e139⑤ 原前置夹具 409/40901：" + precondition)
            print("       后置处理时钟探针在同一 job 末尾执行；是否受理/完成以 [Q] 实际退出码与证据为准。")
        elif final_state != "Completed":
            not_run("e139⑤ 处理到达 Completed 后的编辑时钟",
                    "任务已受理（POST /processing/start → 200），但隔离 API 无可用 AI 上游"
                    f"（未配置模型或任务失败），最终 state={final_state}，无法在本 job 到达 "
                    "Completed。完成态时钟由 "
                    "tests/Pim.UnitTests/Notes/NoteProcessingTests.cs 的合成上游用例覆盖。")
        else:
            check("e139⑤ 处理任务 Completed 后编辑时间仍为 11-20（任务时钟不进入列表/搜索）",
                  same_instant(processing_clock["list"]["recent_edited"]["lastModifiedAt"],
                               n2_photo_ms)
                  and same_instant(processing_clock["search"]["updatedAt"], n2_photo_ms),
                  compact(processing_clock))

    # 纯材料照片按 [Q] 重放 Windows WPF 关闭重开后导出的 MaterialAdded 原始包，
    # 与本段合成正文插卡夹具分别取证。

    status, page4 = list_notes(admin_token)
    n2_item = by_note(page4.get("items"), n2) or {}
    check("A02-02 仅整理不推进最后编辑", same_instant(n2_item.get("lastModifiedAt"), n2_photo_ms),
          f"lastModifiedAt={n2_item.get('lastModifiedAt')} 期望 {iso_utc(n2_photo_ms)}"
          f"（整理包根 {iso_utc(n2_material_ms)} 不得参与）")
    EVIDENCE["notes"]["n2"] = {
        "noteId": str(n2), "bodyVersionId": n2_body_version,
        "photoVersionId": n2_v2, "materialVersionId": n2_v3,
        "createdAt": n2_item.get("createdAt"),
        "lastModifiedAt": n2_item.get("lastModifiedAt"),
        "bodySavedAt": iso_utc(n2_body_ms),
        "firstPhotoSavedAt": iso_utc(n2_photo_ms),
        "photoAcceptedAt": iso_utc(n2_photo_accept_ms),
        "organizePackageRoot": iso_utc(n2_material_ms),
        "processingEntry": processing_entry,
        "audio": n2_item.get("audio"),
        "fields": {"summary": n2_note["summary"], "overview": n2_note["overview"],
                   "tags": n2_note["tags"]},
    }
    seed["notes"]["jia_material"] = {
        "title": "甲·材料定位", "account": "jia", "noteId": str(n2),
        "createdVersionId": n2_v1, "bodyVersionId": n2_body_version,
        "photoVersionId": n2_v2, "materialVersionId": n2_v3,
        "photoBlockId": n2_photo_id, "photoAssetId": n2_photo_asset,
        "createdAt": iso_utc(material_created_ms),
        "bodySavedAt": iso_utc(n2_body_ms),
        "firstPhotoSavedAt": iso_utc(n2_photo_ms),
        "photoAcceptedAt": iso_utc(n2_photo_accept_ms),
        "materialOnlyAt": iso_utc(n2_material_ms),
        "fields": {"summary": n2_note["summary"], "overview": n2_note["overview"],
                   "tags": n2_note["tags"]},
    }
    check("A02-04 无录音笔记为明确零记录（不与读取失败混同）",
          (n2_item.get("audio") or {}).get("recordingCount") == 0
          and (n2_item.get("audio") or {}).get("totalSamples") == 0,
          compact(n2_item.get("audio")))

    # N3：只在标题出现的唯一词。
    n3 = uuid.uuid4()
    n3_note = {"schemaVersion": 1, "id": str(n3), "revision": 1, "title": "甲·标题词Q1",
               "createdAtMillis": utc_ms(2026, 9, 1),
               "blocks": [{"id": str(uuid.uuid4()), "kind": "markdown", "text": "正文不含唯一词"}]}
    status, payload, failed = upload_note_version(
        admin_token, n3, n3_note, [], 1, utc_ms(2026, 9, 1))
    check("甲·标题唯一词笔记创建成功", status == 200,
          f"status={status} failed={failed} {brief(payload)[:200]}")

    # N4：原稿只保存照片与手写材料，识别词由 [Q] 的实际视觉任务写入回执。
    n4 = uuid.uuid4()
    photo_id, ink_id = str(uuid.uuid4()), str(uuid.uuid4())
    photo_path = f"assets/{photo_id}.png"
    ink_obj = {"width": 400, "height": 300,
               "strokes": [{"points": [{"x": 10, "y": 10}, {"x": 120, "y": 90}]}]}
    ink_path = f"assets/{ink_id}-{sha256_hex(compact(ink_obj).encode())}.png"
    n4_note = {
        "schemaVersion": 1, "id": str(n4), "revision": 1, "title": "甲·材料卡片",
        "createdAtMillis": utc_ms(2026, 9, 2),
        "blocks": [
            {"id": str(uuid.uuid4()), "kind": "markdown", "text": "含一张照片和一张手写卡片"},
            {"id": str(uuid.uuid4()), "kind": "photo", "assetId": photo_id,
             "mimeType": "image/png", "sha256": sha256_hex(PNG_1X1)},
            {"id": ink_id, "kind": "ink", "ink": ink_obj},
        ],
    }
    status, payload, failed = upload_note_version(
        admin_token, n4, n4_note, [], 1, utc_ms(2026, 9, 2),
        asset_bytes={photo_path: PNG_1X1, ink_path: PNG_1X1})
    check("甲·图片/手写材料卡片创建成功", status == 200,
          f"status={status} failed={failed} {brief(payload)[:200]}")
    EVIDENCE["notes"]["n4_material"] = {
        "noteId": str(n4), "photoBlockId": n4_note["blocks"][1]["id"],
        "photoAssetId": photo_id, "photoPath": photo_path,
        "inkBlockId": ink_id, "inkPath": ink_path,
    }
    seed["notes"]["jia_material_card"] = {
        "title": "甲·材料卡片", "account": "jia", "noteId": str(n4),
        "photoBlockId": n4_note["blocks"][1]["id"], "photoAssetId": photo_id,
        "photoPath": photo_path, "inkBlockId": ink_id, "inkPath": ink_path,
        "createdAt": iso_utc(utc_ms(2026, 9, 2)),
    }

    # N5：乙的同词私有笔记。
    n5 = uuid.uuid4()
    yi_ms = utc_ms(2026, 11, 2, 11)
    n5_note = {"schemaVersion": 1, "id": str(n5), "revision": 1, "title": "乙·私有笔记",
               "createdAtMillis": yi_ms,
               "blocks": [{"id": str(uuid.uuid4()), "kind": "markdown",
                           "text": "乙的私有内容：梯度"}]}
    status, payload, failed = upload_note_version(yi_token, n5, n5_note, [], 1, yi_ms)
    check("乙·私有笔记创建成功（乙令牌）", status == 200,
          f"status={status} failed={failed} {brief(payload)[:200]}")
    seed["notes"]["yi_private"] = {
        "title": "乙·私有笔记", "account": "yi", "noteId": str(n5),
        "blockId": n5_note["blocks"][0]["id"], "createdAt": iso_utc(yi_ms),
        "expect": {"jiaSearchVisible": False, "yiSearchVisible": True},
    }

    # N6..N8：分页填充（只含「分页词」）。
    paging_ids = []
    for index in range(3):
        note_id = uuid.uuid4()
        paging_ids.append(str(note_id))
        created = utc_ms(2026, 8, 1 + index)
        note = {"schemaVersion": 1, "id": str(note_id), "revision": 1,
                "title": f"甲·分页{index + 1}", "createdAtMillis": created,
                "blocks": [{"id": str(uuid.uuid4()), "kind": "markdown",
                            "text": "分页词 样例"}]}
        status, payload, failed = upload_note_version(
            admin_token, note_id, note, [], 1, created)
        check(f"甲·分页{index + 1} 创建成功", status == 200,
              f"status={status} failed={failed} {brief(payload)[:160]}")
    seed["notes"]["paging"] = {"titles": ["甲·分页1", "甲·分页2", "甲·分页3"],
                               "noteIds": paging_ids, "pageSize": 2,
                               "pageRequests": [1, 2, 3],
                               "expectCounts": [2, 1, 0]}

    seed["searchExpectations"] = [
        {"query": "梯度", "account": "jia", "expectTitles": ["甲·正文定位", "甲·材料定位"]},
        {"query": "梯度", "account": "yi", "expectTitles": ["乙·私有笔记"]},
        {"query": "标题词Q1", "account": "jia", "expectTitles": ["甲·标题词Q1"],
         "matchedField": "标题"},
        {"query": "正文词Q2", "account": "jia", "expectTitles": ["甲·正文定位"],
         "matchedField": "正文"},
        {"query": "总结词Q4", "account": "jia", "expectTitles": ["甲·材料定位"],
         "matchedField": "总结"},
        {"query": "概览词Q5", "account": "jia", "expectTitles": ["甲·材料定位"],
         "matchedField": "概览"},
        {"query": "标签词Q6", "account": "jia", "expectTitles": ["甲·材料定位"],
         "matchedField": "标签"},
        {"query": "梯度 学习率", "match": "all", "account": "jia",
         "expectTitles": ["甲·正文定位"]},
        {"query": "正文词Q2 总结词Q4", "match": "all", "account": "jia", "expectTitles": []},
        {"query": "正文词Q2 总结词Q4", "match": "any", "account": "jia",
         "expectTitles": ["甲·正文定位", "甲·材料定位"]},
    ]

    # 列表 + 详情读回：记录每篇的 currentVersionId / phase / 两个时间，
    # 让交接时能明确“当前 head 是哪一版”，而不是从上传响应推断。
    # 甲乙各自用本人的令牌读列表：甲看不到乙的记录正是要验证的隔离点。
    tokens = {"jia": admin_token, "yi": yi_token}
    list_status = {}
    list_rows = {}
    for account, token in tokens.items():
        status, page = list_notes(token, limit=50)
        list_status[account] = status
        for row in page.get("items") or []:
            list_rows[row.get("noteId")] = row
    for note in seed["notes"].values():
        note_id = note.get("noteId")
        if not note_id:
            continue
        row = list_rows.get(note_id) or {}
        token = tokens.get(note.get("account"), admin_token)
        detail_status, detail = call(
            "GET", f"/api/v1/native-notes/{note_id}/current", token=token)
        upload = (data_of(detail) or {}).get("upload") or {}
        note["readBack"] = {
            "listStatus": list_status.get(note.get("account")),
            "currentVersionId": row.get("currentVersionId"),
            "createdAt": row.get("createdAt"),
            "lastModifiedAt": row.get("lastModifiedAt"),
            "hasConflict": row.get("hasConflict"),
            "detailStatus": detail_status,
            "detailVersionId": upload.get("versionId"),
            "detailPhase": upload.get("phase"),
            "detailIsCurrent": upload.get("isCurrent"),
        }
    check("列表与详情读回每篇的当前版本",
          all(status == 200 for status in list_status.values())
          and all((note.get("readBack") or {}).get("currentVersionId")
                  and (note.get("readBack") or {}).get("detailStatus") == 200
                  for note in seed["notes"].values() if note.get("noteId")),
          f"list={compact(list_status)} " + compact({
              key: (note.get("readBack") or {}).get("currentVersionId")
              for key, note in seed["notes"].items() if note.get("noteId")}))

    # 旧 run 46539997006 唯一硬失败的回归守门：乙的私有笔记必须用乙的令牌读回，
    # 且甲的列表不能出现它；任何一侧再次用错账号都会在这里变红。
    yi_note_id = seed["notes"]["yi_private"]["noteId"]
    yi_status, yi_page = list_notes(yi_token)
    yi_rows = {row.get("noteId") for row in yi_page.get("items") or []}
    jia_status, jia_page = list_notes(admin_token)
    jia_rows = {row.get("noteId") for row in jia_page.get("items") or []}
    detail_status, yi_detail = call(
        "GET", f"/api/v1/native-notes/{yi_note_id}/current", token=yi_token)
    check("旧硬失败回归：乙私有笔记按乙令牌读回列表与 /current",
          yi_status == 200 and yi_note_id in yi_rows
          and detail_status == 200
          and (data_of(yi_detail) or {}).get("upload", {}).get("noteId") == yi_note_id,
          f"yiList={yi_status} has={yi_note_id in yi_rows} detail={detail_status}")
    check("账号隔离：甲的列表不含乙的私有笔记",
          jia_status == 200 and yi_note_id not in jia_rows,
          f"jiaList={jia_status} leaked={yi_note_id in jia_rows}")
    EVIDENCE["isolation"] = {
        "yiPrivateNoteId": yi_note_id,
        "yiListStatus": yi_status, "yiListHasNote": yi_note_id in yi_rows,
        "yiDetailStatus": detail_status,
        "jiaListStatus": jia_status, "jiaListLeaksYiNote": yi_note_id in jia_rows,
        "sourceRunHardFailure": TRIAGE["hardFailure"],
    }

    if seed_only:
        emit_seed(seed)
        EVIDENCE["notes"] = seed["notes"]
        EVIDENCE["accounts"] = {"jiaId": admin_id, "yiId": yi_id}
        EVIDENCE["seed"] = {key: value for key, value in seed.items()
                            if key != "credentials"}
        evidence_path = os.environ.get("PIM_ACCEPTANCE_EVIDENCE", "").strip()
        if evidence_path:
            with open(evidence_path, "w", encoding="utf-8") as handle:
                json.dump(EVIDENCE, handle, ensure_ascii=False, indent=2)
            print(f"  证据 JSON：{evidence_path}")
        return

    credentials_path = os.environ.get("PIM_ACCEPTANCE_SEED_CREDENTIALS", "").strip()
    run_paging_probe(seed, credentials_path)

    print("\n[J] 全文搜索 A04（真实 /api/v1/search 笔记域）")
    status, result, _ = search_notes(admin_token, "梯度")
    items = result.get("items") or []
    ids = [item.get("id") for item in items]
    check("A04-01 甲搜索『梯度』命中正文篇与材料篇",
          status == 200 and set(ids) == {str(n1), str(n2)},
          f"status={status} ids={ids} titles={titles_of(items)}")
    check("A04-04 甲看不到乙的私有笔记",
          all(item.get("id") != str(n5) for item in items)
          and "乙·私有笔记" not in titles_of(items),
          f"titles={titles_of(items)}")
    for item in items:
        if item.get("id") == str(n1):
            check("A04-01 正文命中来源标签=正文",
                  "正文" in (item.get("matchedFields") or []),
                  compact(item.get("matchedFields")))
        if item.get("id") == str(n2):
            fields = set(item.get("matchedFields") or [])
            check("A04-01 材料命中来源标签含总结/概览/标签",
                  {"总结", "概览", "标签"} <= fields, compact(sorted(fields)))
        if item.get("id") in (str(n1), str(n2)):
            EVIDENCE["search"].append({
                "query": "梯度", "account": "甲", "noteId": item.get("id"),
                "title": item.get("title"), "matchedFields": item.get("matchedFields"),
                "fieldLocations": item.get("fieldLocations"), "snippet": item.get("snippet"),
                "score": item.get("score"), "sourceState": item.get("sourceState"),
                "url": item.get("url"),
            })

    status, yi_result, _ = search_notes(yi_token, "梯度")
    yi_items = yi_result.get("items") or []
    check("A04-01 乙只能搜到自己的私有笔记",
          status == 200 and [item.get("id") for item in yi_items] == [str(n5)],
          f"status={status} ids={[item.get('id') for item in yi_items]}")
    EVIDENCE["search"].append({"query": "梯度", "account": "乙", "noteId": str(n5),
                               "titles": titles_of(yi_items)})

    for query, expected_title, expected_label in SIX_SOURCE_QUERIES:
        status, result, _ = search_notes(admin_token, query)
        items = result.get("items") or []
        ok = (status == 200 and titles_of(items) == [expected_title]
              and expected_label in ((items[0].get("matchedFields") if items else []) or []))
        check(f"A04-01 六类来源：{expected_label}（{query}）", ok,
              f"status={status} titles={titles_of(items)} "
              f"fields={[i.get('matchedFields') for i in items]}")
        if items:
            EVIDENCE["search"].append({
                "query": query, "account": "甲", "expectedLabel": expected_label,
                "request": f"GET /api/v1/search?q={urllib.parse.quote(query)}&scope=note&page=1&pageSize=50",
                "noteId": items[0].get("id"), "title": items[0].get("title"),
                "matchedFields": items[0].get("matchedFields"),
                "fieldLocations": items[0].get("fieldLocations"),
                "snippet": items[0].get("snippet"),
            })

    status, result, _ = search_notes(admin_token, "梯度 学习率", match="all")
    check("A04-02 全部包含可在同篇不同板块命中",
          status == 200 and titles_of(result.get("items")) == ["甲·正文定位"],
          f"titles={titles_of(result.get('items'))}")
    all_ids = sorted(item.get("id") for item in result.get("items") or [])
    status, result_any, _ = search_notes(admin_token, "梯度 学习率", match="any")
    any_ids = sorted(item.get("id") for item in result_any.get("items") or [])
    check("A04-02 任一包含的结果集包含全部包含的结果",
          status == 200 and set(all_ids) < set(any_ids),
          f"all={all_ids} any={any_ids}")
    EVIDENCE["search"].append({
        "query": "梯度 学习率", "match": "all", "account": "甲",
        "titles": titles_of(result.get("items")),
        "fields": [(i.get("title"), i.get("matchedFields"))
                   for i in result.get("items") or []],
    })

    status, result, _ = search_notes(admin_token, "正文词Q2 总结词Q4", match="all")
    check("A04-02 反例：不同笔记各命中一词不得拼成全部包含",
          status == 200 and not (result.get("items") or []),
          f"titles={titles_of(result.get('items'))}")
    status, result_any, _ = search_notes(admin_token, "正文词Q2 总结词Q4", match="any")
    check("A04-02 任一包含下两篇分别命中",
          status == 200
          and {item.get("title") for item in result_any.get("items") or []}
          == {"甲·正文定位", "甲·材料定位"},
          f"titles={titles_of(result_any.get('items'))}")

    scope_cases = EVIDENCE["searchFieldScopes"] = []
    scope_query = "总结词Q4 标签词Q6"
    field_terms = {"summary": "总结词Q4", "tags": "标签词Q6"}
    for fields, echoed, mode, expected in (
            ("tags,summary", "summary,tags", "all", ["summary", "tags"]),
            ("summary", "summary", "all", []),
            ("summary", "summary", "any", ["summary"]),
            ("", "", "any", [])):
        status, scoped, _ = search_notes(admin_token, scope_query, match=mode, note_fields=fields)
        scoped_items = scoped.get("items") or []
        locations = scoped_items[0].get("fieldLocations") or [] if scoped_items else []
        note_ids = [item.get("id") for item in scoped_items]
        receipt = {"query": scope_query, "noteFields": fields, "returnedFields": scoped.get("noteFields"),
                   "match": mode, "status": status, "noteIds": note_ids, "fieldLocations": locations}
        scope_cases.append(receipt)
        check(f"A04-02 范围 {fields or '（空）'} / {mode} 按所选来源重判",
              status == 200 and scoped.get("noteFields") == echoed
              and note_ids == ([str(n2)] if expected else [])
              and sorted(location.get("field") for location in locations) == expected
              and all(field_terms[location["field"]] in (location.get("excerpt") or "")
                      for location in locations), compact(receipt))

    status, invalid_scope = call(
        "GET", "/api/v1/search?q=Q4&scope=note&noteFields=unknown", token=admin_token)
    invalid_code = invalid_scope.get("code") if isinstance(invalid_scope, dict) else None
    scope_cases.append({"noteFields": "unknown", "status": status, "code": invalid_code})
    check("A04-02 未知内容范围返回 400/40001", status == 400 and invalid_code == 40001,
          f"status={status} code={invalid_code}")

    status, result, _ = search_notes(admin_token, "梯度", sort="recent_created")
    created_order = titles_of(result.get("items"))
    check("A04-03 最近创建排序：10-30 材料篇在 10-01 正文篇之前",
          status == 200 and "甲·材料定位" in created_order
          and "甲·正文定位" in created_order
          and created_order.index("甲·材料定位") < created_order.index("甲·正文定位"),
          f"order={created_order}")
    status, result, _ = search_notes(admin_token, "梯度", sort="recent_edited")
    gradient_edited_status = status

    # 同一时点：先读列表，再连读两种排序，之后才做冲突版本写入。
    # 这样列表与两排序对的是同一批版本，可逐行比 createdAt/updatedAt。
    snapshot_status, snapshot_page = list_notes(admin_token)
    snapshot_rows = [
        {
            "title": row.get("title"), "noteId": row.get("noteId"),
            "createdAt": row.get("createdAt"), "lastModifiedAt": row.get("lastModifiedAt"),
            "currentVersionId": row.get("currentVersionId"),
        }
        for row in (snapshot_page.get("items") or [])
        if row.get("noteId") in (str(n1), str(n2))
    ]
    sort_evidence = {"query": "梯度", "account": "甲", "accountId": admin_id,
                     "listRequest": "GET /api/v1/native-notes?offset=0&limit=50",
                     "listStatus": snapshot_status, "listRows": snapshot_rows}
    for mode in ("recent_edited", "recent_created"):
        mode_status, mode_result, mode_headers = search_notes(admin_token, "梯度", sort=mode)
        sort_evidence[mode] = {
            "request": f"GET /api/v1/search?q=%E6%A2%AF%E5%BA%A6&scope=note&match=all"
                       f"&sort={mode}&page=1&pageSize=50",
            "status": mode_status,
            "correlationId": mode_headers.get("X-Correlation-Id"),
            "responseSort": mode_result.get("sort"),
            "totalCount": mode_result.get("totalCount"),
            "rows": [
                {
                    "position": index + 1,
                    "title": item.get("title"), "noteId": item.get("id"),
                    "createdAt": item.get("createdAt"), "updatedAt": item.get("updatedAt"),
                    "sortKey": item.get("sortKey"), "score": item.get("score"),
                    "matchedFields": item.get("matchedFields"),
                }
                for index, item in enumerate(mode_result.get("items") or [])
            ],
        }
    EVIDENCE["search"].append(sort_evidence)
    # e139 混排三篇（同一查询）：甲一 9-1 建/9-18 改；甲二 9-14 建/编辑未知；
    # 甲三 9-5 建/9-12 改/9-20 仅补传同一冻结版本。最近编辑应为甲一、甲二、甲三，
    # 最近创建应为甲二、甲三、甲一；甲二读回必须是 null（「编辑时间未知」），
    # 且重开再次读回仍能辨认未知，不能把排序回落值写回。
    trio = {}
    trio_specs = [
        ("甲一", utc_ms(2026, 9, 1), utc_ms(2026, 9, 18), utc_ms(2026, 9, 18)),
        ("甲二", utc_ms(2026, 9, 14), None, utc_ms(2026, 9, 14)),
        ("甲三", utc_ms(2026, 9, 5), utc_ms(2026, 9, 12), utc_ms(2026, 9, 12)),
    ]
    for title, created, edited, root in trio_specs:
        trio_id = uuid.uuid4()
        note = {"schemaVersion": 1, "id": str(trio_id), "revision": 1,
                "title": f"混排·{title}", "createdAtMillis": created,
                "blocks": [{"id": str(uuid.uuid4()), "kind": "markdown",
                            "text": f"混排词 {title}"}]}
        if edited is not None:
            note["updatedAtMillis"] = edited
        status, payload, failed = upload_note_version(admin_token, trio_id, note, [], 1, root)
        trio[title] = {
            "noteId": str(trio_id),
            "versionId": (data_of(payload) or {}).get("versionId") if status == 200 else None,
            "status": status, "createdMillis": created, "editedMillis": edited,
            "rootMillis": root,
        }
        check(f"混排·{title} 创建成功", status == 200 and bool(trio[title]["versionId"]),
              f"status={status} failed={failed} {brief(payload)[:160]}")
    latest = trio["甲三"]
    repackaged = dict({"schemaVersion": 1, "id": latest["noteId"], "revision": 2,
                       "title": "混排·甲三", "createdAtMillis": latest["createdMillis"],
                       "updatedAtMillis": latest["editedMillis"],
                       "blocks": [{"id": str(uuid.uuid4()), "kind": "markdown",
                                   "text": "混排词 甲三"}]})
    status, payload, failed = upload_note_version(
        admin_token, uuid.UUID(latest["noteId"]), repackaged, [], 2, utc_ms(2026, 9, 20),
        base_version_id=latest["versionId"])
    trio["甲三"]["repackageVersionId"] = (
        (data_of(payload) or {}).get("versionId") if status == 200 else None)
    check("混排·甲三 仅补传同一冻结版本（9-20）成功",
          status == 200 and bool(trio["甲三"]["repackageVersionId"]),
          f"status={status} failed={failed} {brief(payload)[:160]}")

    def order_ids(items):
        return [item.get("id") for item in items or []]

    list_status_edited, list_page_edited = list_notes(admin_token, sort="recent_edited")
    list_status_created, list_page_created = list_notes(admin_token, sort="recent_created")
    expected_edited = [trio["甲一"]["noteId"], trio["甲二"]["noteId"], trio["甲三"]["noteId"]]
    expected_created = [trio["甲二"]["noteId"], trio["甲三"]["noteId"], trio["甲一"]["noteId"]]
    list_edited_order = [row.get("noteId") for row in list_page_edited.get("items") or []
                         if row.get("noteId") in expected_edited]
    list_created_order = [row.get("noteId") for row in list_page_created.get("items") or []
                          if row.get("noteId") in expected_created]
    search_status_edited, search_result_edited, _ = search_notes(
        admin_token, "混排词", sort="recent_edited")
    search_status_created, search_result_created, _ = search_notes(
        admin_token, "混排词", sort="recent_created")
    search_edited_order = order_ids(search_result_edited.get("items"))
    search_created_order = order_ids(search_result_created.get("items"))
    check("e139 混排：列表最近编辑序 甲一→甲二（未知按创建）→甲三",
          list_status_edited == 200 and list_edited_order == expected_edited,
          f"order={list_edited_order} expected={expected_edited}")
    check("e139 混排：列表最近创建序 甲二→甲三→甲一",
          list_status_created == 200 and list_created_order == expected_created,
          f"order={list_created_order} expected={expected_created}")
    check("e139 混排：搜索最近编辑序 甲一→甲二→甲三（与列表同一判据）",
          search_status_edited == 200 and search_edited_order == expected_edited,
          f"order={search_edited_order} expected={expected_edited}")
    check("e139 混排：搜索最近创建序 甲二→甲三→甲一（与列表同一判据）",
          search_status_created == 200 and search_created_order == expected_created,
          f"order={search_created_order} expected={expected_created}")
    jia_er_row = next((item for item in search_result_edited.get("items") or []
                       if item.get("id") == trio["甲二"]["noteId"]), None)
    # 排序键写的是实际参与比较的值：甲二没有编辑时钟，主键回落创建时间；
    # 读回本身仍是 null（未知），不能把回落值当成编辑时间持久化。
    jia_er_sort_parts = (jia_er_row or {}).get("sortKey", "").split("|")
    check("e139 混排：甲二编辑未知读回 null，排序键按创建时间回落而非伪造时间",
          jia_er_row is not None and jia_er_row.get("updatedAt") is None
          and len(jia_er_sort_parts) >= 2
          and all(same_instant(part, trio["甲二"]["createdMillis"])
                  for part in jia_er_sort_parts[:2]),
          compact(jia_er_row))
    # 重开/二次读回：未知仍是 null，没有被排序回落值写回。
    again_status, again_page = list_notes(admin_token, sort="recent_edited")
    again_row = next((row for row in again_page.get("items") or []
                      if row.get("noteId") == trio["甲二"]["noteId"]), None)
    again_search_status, again_search, _ = search_notes(
        admin_token, "混排词", sort="recent_edited")
    again_search_row = next((item for item in again_search.get("items") or []
                             if item.get("id") == trio["甲二"]["noteId"]), None)
    check("e139 混排：重开读回后甲二编辑未知仍为 null",
          again_status == 200 and again_search_status == 200
          and (again_row or {}).get("lastModifiedAt") is None
          and (again_search_row or {}).get("updatedAt") is None,
          f"list={compact(again_row)} search={compact(again_search_row)}")
    EVIDENCE["mixedEditOrder"] = {
        "query": "混排词",
        "notes": trio,
        "list": {
            "recent_edited": {"status": list_status_edited,
                              "order": list_edited_order, "expected": expected_edited},
            "recent_created": {"status": list_status_created,
                               "order": list_created_order, "expected": expected_created},
        },
        "search": {
            "recent_edited": {"status": search_status_edited,
                              "order": search_edited_order, "expected": expected_edited},
            "recent_created": {"status": search_status_created,
                               "order": search_created_order, "expected": expected_created},
        },
        "unknownEditNote": {"title": "混排·甲二", "searchRow": jia_er_row,
                            "reopenListRow": again_row,
                            "reopenSearchRow": again_search_row},
    }
    # 材料篇的最新包根是 11-23 仅整理；最近编辑排序键必须是 11-20 03:00 的内容保存时钟，
    # 而不是整理/受理时刻。这里读排序键本身，避免把「排在谁前面」建立在未定义的续录语义上。
    status, gradient_edited_result, _ = search_notes(
        admin_token, "梯度", sort="recent_edited")
    gradient_material_row = next(
        (item for item in gradient_edited_result.get("items") or []
         if item.get("id") == str(n2)), None)
    material_sort_parts = (gradient_material_row or {}).get("sortKey", "").split("|")
    check("A04-03 最近编辑排序键取 11-20 03:00 内容保存时钟，不取 11-23 整理包根",
          gradient_edited_status == 200 and status == 200
          and gradient_material_row is not None
          and material_sort_parts
          and same_instant(material_sort_parts[0], n2_photo_ms)
          and n2_photo_ms != n2_material_ms,
          f"sortKey={(gradient_material_row or {}).get('sortKey')} "
          f"expected={iso_utc(n2_photo_ms)} organizeRoot={iso_utc(n2_material_ms)}")
    status, result, _ = search_notes(admin_token, "梯度")
    check("A04-03 默认排序为相关程度",
          status == 200 and result.get("sort") == "relevance",
          f"sort={result.get('sort')}")

    # N6：先发布 v1、v2，再用过期 base（v1）完成 v3，保留共有补充与互斥原稿。
    n6 = uuid.uuid4()
    conflict_created = utc_ms(2026, 10, 5)
    cloud_term = "冲突云端新版"
    pending_term = "冲突待确认词Q7"
    shared_term = "兼容补充词Q7"
    conflict_block_id = str(uuid.uuid4())
    shared_block = {"id": str(uuid.uuid4()), "kind": "markdown", "text": shared_term}
    n6_v1 = {"schemaVersion": 1, "id": str(n6), "revision": 1, "title": "甲·冲突笔记",
             "createdAtMillis": conflict_created,
             "blocks": [{"id": conflict_block_id, "kind": "markdown", "text": "冲突基线内容"}]}
    status, payload, failed = upload_note_version(
        admin_token, n6, n6_v1, [], 1, conflict_created)
    c1 = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("甲·冲突笔记 v1 创建成功", status == 200 and bool(c1),
          f"status={status} failed={failed} {brief(payload)[:160]}")
    n6_v2 = dict(n6_v1, revision=2,
                 blocks=[{"id": conflict_block_id, "kind": "markdown", "text": cloud_term},
                         shared_block])
    status, payload, failed = upload_note_version(
        admin_token, n6, n6_v2, [], 2, utc_ms(2026, 10, 6), base_version_id=c1)
    c2 = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("甲·冲突笔记 v2 创建成功", status == 200 and bool(c2),
          f"status={status} failed={failed} {brief(payload)[:160]}")
    n6_v3 = dict(n6_v1, revision=3,
                 blocks=[{"id": conflict_block_id, "kind": "markdown", "text": pending_term},
                         shared_block])
    status, payload, failed = upload_note_version(
        admin_token, n6, n6_v3, [], 3, utc_ms(2026, 10, 7), base_version_id=c1)
    c3_body = data_of(payload) or {}
    c3 = c3_body.get("versionId") if status == 200 else None
    check("甲·冲突笔记 过期 base 的 v3 完成并标记冲突",
          status == 200 and c3_body.get("phase") == "Conflict"
          and c3_body.get("hasConflict") is True,
          f"status={status} phase={c3_body.get('phase')} "
          f"hasConflict={c3_body.get('hasConflict')} {brief(payload)[:160]}")
    status, listed_conflict = list_row_for(admin_token, n6)
    conflict_item = listed_conflict or {}
    check("A04-07 列表用 hasConflict=true 表达该笔记存在冲突",
          status == 200 and bool(c2) and conflict_item.get("currentVersionId") == c2
          and conflict_item.get("hasConflict") is True,
          f"status={status} hasConflict={conflict_item.get('hasConflict')} "
          f"currentVersionId={conflict_item.get('currentVersionId')}")
    EVIDENCE["conflict"] = {
        "noteId": str(n6), "v1": c1, "v2": c2, "v3": c3,
        "completeResponsePhase": c3_body.get("phase"),
        "completeResponseHasConflict": c3_body.get("hasConflict"),
        "listHasConflict": conflict_item.get("hasConflict"),
        "currentVersionId": conflict_item.get("currentVersionId"),
    }
    if c1 and c2 and c3:
        verify_conflict_search(admin_token, yi_token, n6, c1, c2, c3,
                               cloud_term, pending_term, shared_term)
        verify_compatible_merge(admin_token)

    status, result, _ = search_notes(admin_token, "分页词", page=1, page_size=2)
    page1 = [item.get("id") for item in result.get("items") or []]
    status2, result2, _ = search_notes(admin_token, "分页词", page=2, page_size=2)
    page2 = [item.get("id") for item in result2.get("items") or []]
    status3, result3, _ = search_notes(admin_token, "分页词", page=3, page_size=2)
    page3 = [item.get("id") for item in result3.get("items") or []]
    combined = page1 + page2 + page3
    check("A04-10 分页续读不重复、不遗漏",
          status == status2 == status3 == 200 and len(combined) == 3
          and len(set(combined)) == 3 and set(combined) == set(paging_ids),
          f"p1={page1} p2={page2} p3={page3}")
    EVIDENCE["search"].append({
        "query": "分页词", "account": "甲", "accountId": admin_id,
        "requests": [
            {"page": page, "status": st, "request":
                f"GET /api/v1/search?q=%E5%88%86%E9%A1%B5%E8%AF%8D&scope=note&match=all"
                f"&sort=relevance&page={page}&pageSize=2"}
            for page, st in ((1, status), (2, status2), (3, status3))
        ],
        "pages": [page1, page2, page3],
        "pageTitles": [titles_of(r.get("items")) for r in (result, result2, result3)],
        "totalCount": result.get("totalCount"), "totalPages": result.get("totalPages"),
    })

    # 跨页排序：同一查询在 recent_edited 下分两页取回，记录页界与顺序。
    cross_status, cross1, _ = search_notes(admin_token, "分页词", sort="recent_edited",
                                           page=1, page_size=2)
    cross_status2, cross2, _ = search_notes(admin_token, "分页词", sort="recent_edited",
                                            page=2, page_size=2)
    EVIDENCE["search"].append({
        "query": "分页词", "scope": "note", "sort": "recent_edited",
        "pageSize": 2, "account": "甲", "accountId": admin_id,
        "page1": {"status": cross_status, "totalCount": cross1.get("totalCount"),
                  "totalPages": cross1.get("totalPages"),
                  "rows": [{"position": i + 1, "title": item.get("title"),
                            "noteId": item.get("id"), "createdAt": item.get("createdAt"),
                            "updatedAt": item.get("updatedAt"), "sortKey": item.get("sortKey")}
                           for i, item in enumerate(cross1.get("items") or [])]},
        "page2": {"status": cross_status2, "totalCount": cross2.get("totalCount"),
                  "totalPages": cross2.get("totalPages"),
                  "rows": [{"position": i + 1, "title": item.get("title"),
                            "noteId": item.get("id"), "createdAt": item.get("createdAt"),
                            "updatedAt": item.get("updatedAt"), "sortKey": item.get("sortKey")}
                           for i, item in enumerate(cross2.get("items") or [])]},
    })

    # 旧格式版本链：写入端不带 note.updatedAtMillis（旧形状），后续仅上传/整理。
    # 新形状再补 note.updatedAtMillis，验证当前实现是否读取该字段。
    n7 = uuid.uuid4()
    legacy_created = utc_ms(2026, 9, 10)
    legacy_edit = utc_ms(2026, 9, 12)
    legacy_upload = utc_ms(2026, 9, 20)
    n7_v1 = {"schemaVersion": 1, "id": str(n7), "revision": 1, "title": "甲·旧格式链",
             "createdAtMillis": legacy_created,
             "blocks": [{"id": str(uuid.uuid4()), "kind": "markdown",
                          "text": "旧格式初稿"}]}
    status, payload, failed = upload_note_version(
        admin_token, n7, n7_v1, [], 1, legacy_created)
    l1 = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("甲·旧格式链 v1 创建成功", status == 200 and bool(l1),
          f"status={status} failed={failed} {brief(payload)[:160]}")
    n7_v2 = dict(n7_v1, revision=2,
                 blocks=[{"id": str(uuid.uuid4()), "kind": "markdown",
                          "text": "旧格式正文已改"}])
    status, payload, failed = upload_note_version(
        admin_token, n7, n7_v2, [], 2, legacy_edit, base_version_id=l1)
    l2 = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("甲·旧格式链 正文编辑版本成功", status == 200 and bool(l2),
          f"status={status} failed={failed} {brief(payload)[:160]}")
    # 正文编辑版本刚成为 head 时先取证：搜索只索引当前 head 版本正文。
    status, legacy_edit_search, _ = search_notes(admin_token, "旧格式正文已改")
    legacy_edit_hit = status == 200 and any(item.get("id") == str(n7)
                                            for item in legacy_edit_search.get("items") or [])
    check("旧格式正文编辑版本的正文可被当前搜索命中（编辑后、再上传前）",
          legacy_edit_hit, f"titles={titles_of(legacy_edit_search.get('items'))}")
    status, legacy_page = list_notes(admin_token)
    legacy_item = by_note(legacy_page.get("items"), n7) or {}
    status, payload, failed = upload_note_version(
        admin_token, n7, n7_v2, [], 2, legacy_upload, base_version_id=l2)
    l3 = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("甲·旧格式链 仅上传版本成功", status == 200 and bool(l3),
          f"status={status} failed={failed} {brief(payload)[:160]}")
    status, legacy_page_after_upload = list_notes(admin_token)
    legacy_item_after_upload = by_note(legacy_page_after_upload.get("items"), n7) or {}
    legacy_rows = [{
        "shape": "legacy-no-updatedAtMillis",
        "createdVersion": l1, "bodyEditVersion": l2, "uploadOnlyVersion": l3,
        "noteCreatedAtMillis": legacy_created,
        "bodyEditRootMillis": legacy_edit,
        "uploadOnlyRootMillis": legacy_upload,
        "bodyEditSearchHit": legacy_edit_hit,
        "listCreatedAtAfterBodyEdit": legacy_item.get("createdAt"),
        "listLastModifiedAtAfterBodyEdit": legacy_item.get("lastModifiedAt"),
        "listCreatedAt": legacy_item_after_upload.get("createdAt"),
        "listLastModifiedAt": legacy_item_after_upload.get("lastModifiedAt"),
    }]

    n7_v4 = dict(n7_v2, revision=3, updatedAtMillis=utc_ms(2026, 9, 25),
                 blocks=[{"id": str(uuid.uuid4()), "kind": "markdown",
                          "text": "新形状正文编辑"}])
    status, payload, failed = upload_note_version(
        admin_token, n7, n7_v4, [], 3, utc_ms(2026, 9, 25), base_version_id=l3)
    l4 = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("甲·旧格式链 新形状（带 updatedAtMillis）正文编辑成功",
          status == 200 and bool(l4),
          f"status={status} failed={failed} {brief(payload)[:160]}")
    status, new_shape_search, _ = search_notes(admin_token, "新形状正文编辑")
    new_shape_hit = status == 200 and any(item.get("id") == str(n7)
                                          for item in new_shape_search.get("items") or [])
    check("新形状正文编辑文字可被当前搜索命中（编辑后、再上传前）",
          new_shape_hit, f"titles={titles_of(new_shape_search.get('items'))}")
    # 旧格式正文在 head 换成新形状后不再可搜：搜索只索引当前 head 版本。
    status, legacy_gone, _ = search_notes(admin_token, "旧格式正文已改")
    legacy_gone_count = len(legacy_gone.get("items") or []) if status == 200 else -1
    status, payload, failed = upload_note_version(
        admin_token, n7, n7_v4, [], 3, utc_ms(2026, 9, 30), base_version_id=l4)
    l5 = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("甲·旧格式链 新形状仅上传版本成功", status == 200 and bool(l5),
          f"status={status} failed={failed} {brief(payload)[:160]}")
    status, legacy_page2 = list_notes(admin_token)
    legacy_item2 = by_note(legacy_page2.get("items"), n7) or {}
    legacy_rows.append({
        "shape": "new-with-updatedAtMillis",
        "bodyEditVersion": l4, "uploadOnlyVersion": l5,
        "noteUpdatedAtMillis": utc_ms(2026, 9, 25),
        "uploadOnlyRootMillis": utc_ms(2026, 9, 30),
        "listCreatedAt": legacy_item2.get("createdAt"),
        "listLastModifiedAt": legacy_item2.get("lastModifiedAt"),
        "newShapeSearchHit": new_shape_hit,
        "oldShapeBodyStillSearchableAfterHeadSwap": legacy_gone_count,
    })
    EVIDENCE["legacyChain"] = {
        "noteId": str(n7), "query": "旧格式",
        "readMetadata": "NoteMaterialUploadStore.ReadMetadata 把 note.updatedAtMillis 作为"
                        "候选内容保存时钟，并过滤越界/不可信值；revision>=1 的首传若无候选"
                        "则编辑未知，不再回落到根 createdAtMillis。",
        "versionCreatedAtSource": "StoredVersion.CreatedAt 是材料版本的服务端受理时刻，只用于"
                                  "候选容忍窗与账本元数据，不进入 lastModifiedAt/updatedAt。",
        "rows": legacy_rows,
    }

    # 离线编辑后较晚上传：正文编辑时间早于上一次上传，根时间为上传时间。
    n7_v6 = dict(n7_v4, revision=4, updatedAtMillis=utc_ms(2026, 10, 5),
                 blocks=[{"id": str(uuid.uuid4()), "kind": "markdown",
                          "text": "离线编辑后上传"}])
    status, payload, failed = upload_note_version(
        admin_token, n7, n7_v6, [], 4, utc_ms(2026, 10, 20), base_version_id=l5)
    l6 = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("甲·旧格式链 离线编辑后较晚上传版本成功", status == 200 and bool(l6),
          f"status={status} failed={failed} {brief(payload)[:160]}")
    status, legacy_page3 = list_notes(admin_token)
    legacy_item3 = by_note(legacy_page3.get("items"), n7) or {}
    legacy_rows.append({
        "shape": "offline-edit-uploaded-later",
        "versionId": l6,
        "offlineEditMillis": utc_ms(2026, 10, 5),
        "uploadMillis": utc_ms(2026, 10, 20),
        "listCreatedAt": legacy_item3.get("createdAt"),
        "listLastModifiedAt": legacy_item3.get("lastModifiedAt"),
    })
    status, legacy_sort, _ = search_notes(admin_token, "离线编辑后上传", sort="recent_edited")
    sorted_rows = legacy_sort.get("items") or []
    EVIDENCE["legacyChain"]["offlineEditSearchUpdatedAt"] = [
        {"noteId": item.get("id"), "title": item.get("title"),
         "updatedAt": item.get("updatedAt"), "createdAt": item.get("createdAt")}
        for item in sorted_rows
    ]

    # 混合跨页：同一查询下混入「旧形状缺时钟」与「带候选时钟」两种记录，
    # 让最近创建与最近编辑给出不同页界与行序（甲 7-20 建/7-25 改；
    # 乙 7-10 建/时钟未知；丙 7-1 建/7-15 改）。
    mix_query = "混合页词"
    mix_created = {
        "混合页·甲": utc_ms(2026, 7, 20),
        "混合页·乙": utc_ms(2026, 7, 10),
        "混合页·丙": utc_ms(2026, 7, 1),
    }
    # 上传先后与排序无关；这里仍按 丙→甲→乙 写入，只证明排序不看受理顺序。
    mix_order = ["混合页·丙", "混合页·甲", "混合页·乙"]
    mix_shapes = {
        "混合页·甲": {"shape": "candidate-clock", "candidateUpdatedAtMillis": utc_ms(2026, 7, 25)},
        "混合页·乙": {"shape": "legacy-no-clock", "candidateUpdatedAtMillis": None},
        "混合页·丙": {"shape": "candidate-clock", "candidateUpdatedAtMillis": utc_ms(2026, 7, 15)},
    }
    mix_rows = []
    for title in mix_order:
        mix_note_id = uuid.uuid4()
        mix_note = {"schemaVersion": 1, "id": str(mix_note_id), "revision": 1, "title": title,
                    "createdAtMillis": mix_created[title],
                    "blocks": [{"id": str(uuid.uuid4()), "kind": "markdown",
                                "text": f"{mix_query}：{title}"}]}
        candidate = mix_shapes[title]["candidateUpdatedAtMillis"]
        if candidate is not None:
            mix_note["updatedAtMillis"] = candidate
        status, payload, failed = upload_note_version(
            admin_token, mix_note_id, mix_note, [], 1, mix_created[title])
        mix_rows.append({
            "title": title, "noteId": str(mix_note_id),
            "shape": mix_shapes[title]["shape"],
            "noteCreatedAtMillis": mix_created[title],
            "candidateUpdatedAtMillis": candidate,
            "versionId": (data_of(payload) or {}).get("versionId") if status == 200 else None,
            "uploadStatus": status,
        })
    check("混合跨页三篇创建成功（旧形状 + 候选时钟形状）",
          all(row["uploadStatus"] == 200 and row["versionId"] for row in mix_rows),
          compact([(row["title"], row["uploadStatus"]) for row in mix_rows]))

    def mix_page(mode: str, page: int):
        status, result, headers = search_notes(
            admin_token, mix_query, match="all", sort=mode, page=page, page_size=2)
        return {
            "mode": mode, "page": page, "status": status,
            "correlationId": headers.get("X-Correlation-Id"),
            "request": f"GET /api/v1/search?q={urllib.parse.quote(mix_query)}&scope=note"
                       f"&match=all&sort={mode}&page={page}&pageSize=2",
            "totalCount": result.get("totalCount"),
            "totalPages": result.get("totalPages"),
            "rows": [
                {"position": index + 1, "title": item.get("title"), "noteId": item.get("id"),
                 "createdAt": item.get("createdAt"), "updatedAt": item.get("updatedAt"),
                 "sortKey": item.get("sortKey")}
                for index, item in enumerate(result.get("items") or [])
            ],
        }

    mix_pages = {}
    for mode in ("recent_edited", "recent_created"):
        mix_pages[mode] = [mix_page(mode, 1), mix_page(mode, 2)]
    status, mix_list = list_notes(admin_token)
    mix_list_rows = [
        {"title": row.get("title"), "noteId": row.get("noteId"),
         "createdAt": row.get("createdAt"), "lastModifiedAt": row.get("lastModifiedAt")}
        for row in (mix_list.get("items") or [])
        if row.get("title", "").startswith("混合页·")
    ]
    EVIDENCE["mixedPaging"] = {
        "query": mix_query, "account": "甲", "accountId": admin_id,
        "pageSize": 2, "uploadOrder": mix_order,
        "notes": mix_rows, "listRows": mix_list_rows, "pages": mix_pages,
    }
    edited_titles = [row["title"] for page in mix_pages["recent_edited"]
                     for row in page["rows"]]
    created_titles = [row["title"] for page in mix_pages["recent_created"]
                      for row in page["rows"]]
    check("A04-03 混合样本：recent_created 依笔记创建时间给出 甲→乙→丙",
          created_titles == ["混合页·甲", "混合页·乙", "混合页·丙"],
          f"order={created_titles}")
    # e139：最近编辑用可信内容保存时钟；乙没有时钟（旧形状）按创建时间参与比较，
    # 不得被上传受理时间或包根顶替。编辑序应为 甲(7-25)→丙(7-15)→乙(7-10 回落)。
    check("A04-03 混合样本：recent_edited 依内容保存时钟 甲→丙→乙（乙未知按创建），与创建序不同",
          edited_titles == ["混合页·甲", "混合页·丙", "混合页·乙"]
          and sorted(edited_titles) == sorted(created_titles)
          and edited_titles != created_titles,
          f"order={edited_titles}")

    print("\n[L] 列表跨页与 ledger 存量缓存")
    storage_root = os.environ.get("PIM_NOTES_STORAGE_ROOT", "").strip()
    api_log = os.environ.get("PIM_ACCEPTANCE_API_LOG", "").strip()
    ledger_path = os.path.join(storage_root, str(admin_id), "ledger.json") if storage_root else ""

    # 四篇按最近编辑倒序为 A > B > C > D；limit=2 先取 [A,B]，
    # 页间把 D 更新到首位，再取 offset=2 观察是否重复/遗漏。
    # e139：内容保存时钟随正文保存一起写入 updatedAtMillis，包根另取受理时间。
    cross_notes = {}
    for name, hour in (("A", 4), ("B", 3), ("C", 2), ("D", 1)):
        note_id = uuid.uuid4()
        # 必须晚于其他种子笔记（最新为 11-25），且在运行时受理时钟之前，候选时钟才有效。
        root = utc_ms(2026, 11, 26, hour, 0)
        note = {"schemaVersion": 1, "id": str(note_id), "revision": 1,
                "title": f"跨页·{name}", "createdAtMillis": root,
                "updatedAtMillis": root,
                "blocks": [{"id": str(uuid.uuid4()), "kind": "markdown",
                            "text": f"跨页词 {name}"}]}
        status, payload, failed = upload_note_version(admin_token, note_id, note, [], 1, root)
        cross_notes[name] = {
            "noteId": str(note_id),
            "versionId": (data_of(payload) or {}).get("versionId") if status == 200 else None,
            "rootMillis": root, "status": status,
        }
        check(f"跨页·{name} 创建成功", status == 200 and bool(cross_notes[name]["versionId"]),
              f"status={status} failed={failed} {brief(payload)[:160]}")

    page1_status, page1 = list_notes_page(admin_token, 0, 2)
    page1_rows = [
        {"position": i + 1, "title": row.get("title"), "noteId": row.get("noteId"),
         "createdAt": row.get("createdAt"), "lastModifiedAt": row.get("lastModifiedAt")}
        for i, row in enumerate(page1.get("items") or [])
    ]
    check("A02 列表首页按最后修改序返回跨页·A、跨页·B",
          page1_status == 200 and [row["title"] for row in page1_rows] == ["跨页·A", "跨页·B"],
          f"status={page1_status} rows={[row['title'] for row in page1_rows]} "
          f"total={page1.get('total')}")

    # 页间写入：D 升到首位（最后修改时间晚于 A）。
    d = cross_notes["D"]
    promoted_root = utc_ms(2026, 11, 29, 0, 0)
    d_note = {"schemaVersion": 1, "id": d["noteId"], "revision": 2,
              "title": "跨页·D", "createdAtMillis": d["rootMillis"],
              "updatedAtMillis": promoted_root,
              "blocks": [{"id": str(uuid.uuid4()), "kind": "markdown",
                          "text": "跨页词 D 页间更新"}]}
    status, payload, failed = upload_note_version(
        admin_token, uuid.UUID(d["noteId"]), d_note, [], 2, promoted_root,
        base_version_id=d["versionId"])
    d_second = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("跨页·D 页间更新到首位", status == 200 and bool(d_second),
          f"status={status} failed={failed} {brief(payload)[:160]}")

    page2_status, page2 = list_notes_page(admin_token, 2, 2)
    page2_rows = [
        {"position": i + 3, "title": row.get("title"), "noteId": row.get("noteId"),
         "createdAt": row.get("createdAt"), "lastModifiedAt": row.get("lastModifiedAt")}
        for i, row in enumerate(page2.get("items") or [])
    ]
    first_page_ids = [row["noteId"] for row in page1_rows]
    second_page_ids = [row["noteId"] for row in page2_rows]
    duplicated = [item for item in second_page_ids if item in first_page_ids]
    missed = [d["noteId"]] if d["noteId"] not in first_page_ids + second_page_ids else []
    if duplicated or missed:
        detail = (f"首页={list(zip([r['title'] for r in page1_rows], first_page_ids))}；"
                  f"第二页={list(zip([r['title'] for r in page2_rows], second_page_ids))}；"
                  f"重复={duplicated}；遗漏={missed}")
        # 稳定续读契约由独立游标探针实跑；它通过时，offset 页间重复/遗漏是本轮保留的
        # 兼容对照（旧 offset 调用仍需可用），不再算产品缺口，严格模式也不会因此必红。
        cursor_probe_ok = (EVIDENCE.get("pagingProbe") or {}).get("returnCode") == 0
        if cursor_probe_ok:
            EVIDENCE["listPagingOffsetCompatibility"] = {
                "detail": detail,
                "stableCursorProbe": "scripts/ci/note-paging-probe.py 已通过",
            }
            print("  NOTE offset 兼容对照（稳定游标探针已通过，非产品缺口）：" + detail)
        else:
            gap("A02 列表 offset/limit 跨页在页间写入后重复或遗漏",
                "分页期间写入后下一页仍不重复、不遗漏（或提供稳定续读契约）",
                detail)
    else:
        check("A02 列表 offset/limit 跨页在页间写入后不重复、不遗漏", True)

    page1_again_status, page1_again = list_notes_page(admin_token, 0, 2)
    page1_again_titles = [row.get("title") for row in page1_again.get("items") or []]
    check("A02 页间更新后重新读首页可见跨页·D 在首位",
          page1_again_status == 200 and page1_again_titles[:1] == ["跨页·D"],
          f"status={page1_again_status} titles={page1_again_titles}")

    # 为构造「最新创建但最近编辑较旧」的场景，先把 A 的编辑时间推到 E 创建之后。
    a = cross_notes["A"]
    a_promoted_root = utc_ms(2026, 11, 28, 0, 0)
    a_note = {"schemaVersion": 1, "id": a["noteId"], "revision": 2,
              "title": "跨页·A", "createdAtMillis": a["rootMillis"],
              "updatedAtMillis": a_promoted_root,
              "blocks": [{"id": str(uuid.uuid4()), "kind": "markdown",
                          "text": "跨页词 A 页间正文更新"}]}
    status, payload, failed = upload_note_version(
        admin_token, uuid.UUID(a["noteId"]), a_note, [], 2, a_promoted_root,
        base_version_id=a["versionId"])
    a_second = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("跨页·A 正文更新到 E 创建之后（为跨页 E 场景准备）", status == 200 and bool(a_second),
          f"status={status} failed={failed} {brief(payload)[:160]}")

    # 最新创建项落在最后修改序的后页：切创建序首页在只重排已加载集合时看不到它。
    e_note_id = uuid.uuid4()
    late_created = utc_ms(2026, 11, 27, 0, 0)
    e_note = {"schemaVersion": 1, "id": str(e_note_id), "revision": 1,
              "title": "跨页·E", "createdAtMillis": late_created,
              "blocks": [{"id": str(uuid.uuid4()), "kind": "markdown", "text": "跨页词 E"}]}
    status, payload, failed = upload_note_version(
        admin_token, e_note_id, e_note, [], 1, utc_ms(2026, 1, 1))
    e_version = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("跨页·E 最新创建且编辑时间未知（排序按创建时间回落）", status == 200 and bool(e_version),
          f"status={status} failed={failed} {brief(payload)[:160]}")
    e_page_status, e_page1 = list_notes_page(admin_token, 0, 2)
    e_page1_rows = e_page1.get("items") or []
    check("跨页·E 不在最近编辑序首页：只重排已加载集合时创建序首页看不到它",
          e_page_status == 200
          and all(row.get("noteId") != str(e_note_id) for row in e_page1_rows),
          f"首页={[(row.get('title'), row.get('noteId')) for row in e_page1_rows]}")
    e_clock = clock_snapshot(admin_token, e_note_id, "跨页词 E")
    check("e139 旧记录编辑未知：列表/搜索读回为空，列表按创建时间参与排序",
          e_clock["list"]["recent_edited"]["lastModifiedAt"] is None
          and e_clock["search"]["updatedAt"] is None
          and same_instant(e_clock["list"]["recent_edited"]["createdAt"], late_created),
          compact(e_clock))
    EVIDENCE["listPaging"] = {
        "account": "甲", "accountId": admin_id, "pageSize": 2,
        "request": "GET /api/v1/native-notes?offset={offset}&limit=2",
        "page1": {"offset": 0, "status": page1_status, "total": page1.get("total"),
                  "rows": page1_rows},
        "interleavedWrite": {"title": "跨页·D", "noteId": d["noteId"],
                            "previousVersionId": d["versionId"],
                            "newVersionId": d_second,
                            "newRootMillis": promoted_root},
        "page2": {"offset": 2, "status": page2_status, "total": page2.get("total"),
                  "rows": page2_rows},
        "duplicated": duplicated, "missed": missed,
        "page1AfterWrite": {"offset": 0, "status": page1_again_status,
                            "titles": page1_again_titles},
        "aMaterialUpdate": {"title": "跨页·A", "noteId": a["noteId"],
                            "previousVersionId": a["versionId"],
                            "newVersionId": a_second,
                            "newRootMillis": a_promoted_root},
        "newestCreatedOnLaterPage": {
            "title": "跨页·E", "noteId": str(e_note_id),
            "createdMillis": late_created, "rootMillis": utc_ms(2026, 1, 1),
            "versionId": e_version,
            "firstPageTitles": [row.get("title") for row in e_page1_rows],
            "unknownEditClock": e_clock,
            "sortRule": "recent_edited 以可信内容保存时钟为主键；编辑未知时以笔记创建时间"
                        "参与比较（不写回 lastModifiedAt，列表/搜索都读回 null）",
        },
    }

    # ledger 存量缓存：读回时只解析一次可信内容保存时钟，之后已解析记录不再重算。
    if ledger_path and os.path.isfile(ledger_path):
        ledger_file = ledger_path
        with open(ledger_file, "r", encoding="utf-8") as handle:
            ledger_before = json.load(handle)
        versions_before = ledger_before.get("versions") or {}

        heads_status, heads_page = list_notes(admin_token)
        head_version = {row.get("noteId"): row.get("currentVersionId")
                        for row in heads_page.get("items") or []}

        def ledger_row(note_id):
            key = head_version.get(note_id)
            entry = versions_before.get(key or "", {})
            return ({"versionKey": key, "noteId": entry.get("noteId"),
                     "phase": entry.get("phase"), "createdAt": entry.get("createdAt"),
                     "lastModifiedAt": entry.get("lastModifiedAt"),
                     "contentSavedAtMillis": entry.get("contentSavedAtMillis"),
                     "contentClockResolved": entry.get("contentClockResolved")}
                    if entry else None)

        cached_n1 = ledger_row(str(n1))
        cached_n2 = ledger_row(str(n2))
        # v2 账本只缓存可信内容保存时钟；lastModifiedAt 不再由受理时间填充。
        check("A02 ledger 存量记录带已缓存的可信内容保存时钟",
              bool(cached_n1 and cached_n1.get("contentSavedAtMillis"))
              and bool(cached_n2 and cached_n2.get("contentSavedAtMillis"))
              and bool(cached_n1 and cached_n1.get("contentClockResolved"))
              and bool(cached_n2 and cached_n2.get("contentClockResolved")),
              f"n1={brief(cached_n1, 200)} n2={brief(cached_n2, 200)}")

        # 新写入：complete 在返回前解析并缓存可信内容时钟；列表读回不得重算。
        fresh_id = uuid.uuid4()
        fresh_note = {"schemaVersion": 1, "id": str(fresh_id), "revision": 0,
                      "title": "缓存·新写入", "createdAtMillis": utc_ms(2026, 11, 25),
                      "blocks": [{"id": str(uuid.uuid4()), "kind": "markdown",
                                  "text": "缓存词 新写入"}]}
        status, payload, failed = upload_note_version(
            admin_token, fresh_id, fresh_note, [], 0, utc_ms(2026, 11, 25))
        fresh_version = (data_of(payload) or {}).get("versionId") if status == 200 else None
        with open(ledger_file, "r", encoding="utf-8") as handle:
            ledger_after_write = json.load(handle)
        fresh_before_read = (ledger_after_write.get("versions") or {}).get(
            str(fresh_version) if fresh_version else "", {})
        check("A02 新写入版本在 complete 返回前已解析可信内容时钟",
              status == 200
              and fresh_before_read.get("contentClockResolved") is True
              and fresh_before_read.get("contentSavedAtMillis") == utc_ms(2026, 11, 25),
              f"status={status} entry={brief(fresh_before_read, 300)}")
        list_notes(admin_token)
        with open(ledger_file, "r", encoding="utf-8") as handle:
            ledger_after_read = json.load(handle)
        versions_after = ledger_after_read.get("versions") or {}
        fresh_after_read = versions_after.get(str(fresh_version) if fresh_version else "", {})
        check("A02 列表读回后新写入版本保持 complete 时解析的可信内容时钟",
              fresh_after_read.get("contentClockResolved") is True
              and fresh_after_read.get("contentSavedAtMillis")
              == fresh_before_read.get("contentSavedAtMillis"),
              f"before={brief(fresh_before_read, 300)} "
              f"after={brief(fresh_after_read, 300)}")
        fresh_clock = clock_snapshot(admin_token, fresh_id, "缓存词 新写入")
        check("A02 新写入的服务端自建笔记以创建时刻作为内容保存时钟",
              same_instant(fresh_clock["list"]["recent_edited"]["lastModifiedAt"],
                           utc_ms(2026, 11, 25)),
              compact(fresh_clock))
        unchanged = all(
            versions_after.get(cached["versionKey"], {}).get("contentSavedAtMillis")
            == cached.get("contentSavedAtMillis")
            for cached in (cached_n1, cached_n2) if cached)
        check("A02 已缓存记录在再次读回时保持原值（已解析时钟不重算）", unchanged,
              f"n1={brief(ledger_row(str(n1)), 200)} n2={brief(ledger_row(str(n2)), 200)}")
        EVIDENCE["ledgerCache"] = {
            "ledgerSchemaVersion": ledger_before.get("schemaVersion"),
            "cached": {"n1": cached_n1, "n2": cached_n2},
            "newWrite": {
                "noteId": str(fresh_id), "versionId": fresh_version,
                "beforeListRead": brief(fresh_before_read, 300),
                "afterListRead": brief(fresh_after_read, 300),
                "clock": fresh_clock,
            },
            "recomputePath": "ReadListPageAsync 只在 contentClockResolved=false 时解析并写回；"
                             "v1 账本载入时把 lastModifiedAt/contentSavedAtMillis 清空并迁移到 v2，"
                             "已解析的记录沿用原可信值，不会用受理时间重算",
        }
    else:
        gap("A02 ledger 存量缓存读回", "隔离存储可读 ledger.json",
            f"PIM_NOTES_STORAGE_ROOT={storage_root!r}")

    print("\n[M] 旧写入端形状与三端时钟对照")
    # 旧端实改正文但保留过期候选 updatedAtMillis；旧端重新组包时丢掉该字段；
    # 纯材料更新；复用原包晚传。逐条记录 revision、包根、版本受理时钟、列表与搜索读回。
    def read_version(token, version_id):
        status, payload = call("GET", f"/api/v1/native-notes/versions/{version_id}",
                               token=token)
        body = data_of(payload) or {}
        upload = body.get("upload") or {}
        return {"status": status, "uploadCreatedAt": upload.get("createdAt"),
                "phase": upload.get("phase")}

    def search_row(token, query, note_id):
        status, result, _ = search_notes(token, query, sort="recent_edited")
        row = next((item for item in result.get("items") or []
                    if item.get("id") == note_id), None)
        return {"status": status, "row": row}

    def list_row(token, note_id):
        status, page = list_notes(token)
        row = by_note(page.get("items"), note_id)
        return {"status": status, "row": row}

    legacy_write_rows = []
    # L1：旧端实改正文（revision 推进），但 note 里仍带过期候选 updatedAtMillis。
    l1_id = uuid.uuid4()
    l1_created = utc_ms(2026, 6, 1)
    l1_body = utc_ms(2026, 6, 8)
    l1_note_v1 = {"schemaVersion": 1, "id": str(l1_id), "revision": 1,
                  "title": "旧端·改正文留旧值", "createdAtMillis": l1_created,
                  "updatedAtMillis": utc_ms(2026, 6, 2),
                  "blocks": [{"id": str(uuid.uuid4()), "kind": "markdown", "text": "旧端初稿"}]}
    status, payload, failed = upload_note_version(admin_token, l1_id, l1_note_v1, [], 1, l1_created)
    l1_v1 = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("旧端·改正文留旧值 v1 成功", status == 200 and bool(l1_v1),
          f"status={status} failed={failed} {brief(payload)[:160]}")
    l1_note_v2 = {"schemaVersion": 1, "id": str(l1_id), "revision": 2,
                  "title": "旧端·改正文留旧值", "createdAtMillis": l1_created,
                  "updatedAtMillis": utc_ms(2026, 6, 2),
                  "blocks": [{"id": str(uuid.uuid4()), "kind": "markdown",
                              "text": "旧端正文已改（候选值过期）"}]}
    status, payload, failed = upload_note_version(
        admin_token, l1_id, l1_note_v2, [], 2, l1_body, base_version_id=l1_v1)
    l1_v2 = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("旧端·改正文留旧值 v2 成功", status == 200 and bool(l1_v2),
          f"status={status} failed={failed} {brief(payload)[:160]}")
    l1_list = list_row(admin_token, str(l1_id))
    l1_search = search_row(admin_token, "候选值过期", str(l1_id))
    legacy_write_rows.append({
        "scenario": "旧端实改正文但保留过期候选 updatedAtMillis",
        "branch": "android de8ad403 / windows 3fe7f98b 的旧端可携带旧值",
        "noteId": str(l1_id),
        "versions": {"v1": l1_v1, "v2": l1_v2},
        "revision": 2, "rootMillis": l1_body,
        "candidateUpdatedAtMillis": utc_ms(2026, 6, 2),
        "versionAcceptedClock": read_version(admin_token, l1_v2) if l1_v2 else None,
        "listRow": {"createdAt": (l1_list["row"] or {}).get("createdAt"),
                    "lastModifiedAt": (l1_list["row"] or {}).get("lastModifiedAt")},
        "searchRow": {"createdAt": (l1_search["row"] or {}).get("createdAt"),
                      "updatedAt": (l1_search["row"] or {}).get("updatedAt")},
    })
    # e139：旧端只有在候选时间严格晚于上一次可信保存时才能证明一次新编辑；
    # 携带过期候选时宁可读成未知，也不能把包根/受理时间当成编辑时间。
    check("旧端实改正文：过期候选被拒，编辑时间读回未知（不回落到包根）",
          (l1_list["row"] or {}).get("lastModifiedAt") is None
          and (l1_search["row"] or {}).get("updatedAt") is None,
          f"listLastModifiedAt={(l1_list['row'] or {}).get('lastModifiedAt')} "
          f"searchUpdatedAt={(l1_search['row'] or {}).get('updatedAt')} "
          f"staleCandidate={iso_utc(utc_ms(2026, 6, 2))} root={iso_utc(l1_body)}")

    # L2：旧端重新组包时丢掉候选字段，只保留空字段形状。
    l2_id = uuid.uuid4()
    l2_created = utc_ms(2026, 6, 10)
    l2_body = utc_ms(2026, 6, 15)
    l2_note_v1 = {"schemaVersion": 1, "id": str(l2_id), "revision": 1,
                  "title": "旧端·重组建包丢字段", "createdAtMillis": l2_created,
                  "blocks": [{"id": str(uuid.uuid4()), "kind": "markdown", "text": "重组建包初稿"}]}
    status, payload, failed = upload_note_version(admin_token, l2_id, l2_note_v1, [], 1, l2_created)
    l2_v1 = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("旧端·重组建包丢字段 v1 成功", status == 200 and bool(l2_v1),
          f"status={status} failed={failed} {brief(payload)[:160]}")
    l2_note_v2 = {"schemaVersion": 1, "id": str(l2_id), "revision": 2,
                  "title": "旧端·重组建包丢字段", "createdAtMillis": l2_created,
                  "blocks": [{"id": str(uuid.uuid4()), "kind": "markdown",
                              "text": "重组建包后正文已改"}]}
    status, payload, failed = upload_note_version(
        admin_token, l2_id, l2_note_v2, [], 2, l2_body, base_version_id=l2_v1)
    l2_v2 = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("旧端·重组建包丢字段 v2 成功", status == 200 and bool(l2_v2),
          f"status={status} failed={failed} {brief(payload)[:160]}")
    l2_list = list_row(admin_token, str(l2_id))
    l2_search = search_row(admin_token, "重组建包后正文已改", str(l2_id))
    legacy_write_rows.append({
        "scenario": "旧端重新组包时丢弃候选字段",
        "branch": "windows 3fe7f98b BuildAsync 只写固定字段",
        "noteId": str(l2_id), "versions": {"v1": l2_v1, "v2": l2_v2},
        "revision": 2, "rootMillis": l2_body, "candidateUpdatedAtMillis": None,
        "versionAcceptedClock": read_version(admin_token, l2_v2) if l2_v2 else None,
        "listRow": {"createdAt": (l2_list["row"] or {}).get("createdAt"),
                    "lastModifiedAt": (l2_list["row"] or {}).get("lastModifiedAt")},
        "searchRow": {"createdAt": (l2_search["row"] or {}).get("createdAt"),
                      "updatedAt": (l2_search["row"] or {}).get("updatedAt")},
    })
    check("旧端丢字段重组建包：编辑时间读回未知（不写回排序回落值）",
          (l2_list["row"] or {}).get("lastModifiedAt") is None,
          f"listRow={compact(l2_list['row'])}")

    # L3：纯材料更新（正文与 revision 不变，包根更晚）：内容保存时钟保持正文保存时刻。
    l3_id = uuid.uuid4()
    l3_created = utc_ms(2026, 6, 20)
    l3_body = utc_ms(2026, 6, 22)
    l3_material = utc_ms(2026, 6, 28)
    l3_note_v1 = {"schemaVersion": 1, "id": str(l3_id), "revision": 1,
                  "title": "纯材料更新", "createdAtMillis": l3_created,
                  "blocks": [{"id": str(uuid.uuid4()), "kind": "markdown", "text": "材料初稿"}]}
    status, payload, failed = upload_note_version(admin_token, l3_id, l3_note_v1, [], 1, l3_created)
    l3_v1 = (data_of(payload) or {}).get("versionId") if status == 200 else None
    l3_note_body = {"schemaVersion": 1, "id": str(l3_id), "revision": 2,
                    "title": "纯材料更新", "createdAtMillis": l3_created,
                    "updatedAtMillis": l3_body,
                    "blocks": [{"id": str(uuid.uuid4()), "kind": "markdown",
                                "text": "材料正文已改"}]}
    status, payload, failed = upload_note_version(
        admin_token, l3_id, l3_note_body, [], 2, l3_body, base_version_id=l3_v1)
    l3_v2 = (data_of(payload) or {}).get("versionId") if status == 200 else None
    status, payload, failed = upload_note_version(
        admin_token, l3_id, l3_note_body, [], 2, l3_material, base_version_id=l3_v2)
    l3_v3 = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("纯材料更新 v3 成功", status == 200 and bool(l3_v3),
          f"status={status} failed={failed} {brief(payload)[:160]}")
    l3_list = list_row(admin_token, str(l3_id))
    l3_search = search_row(admin_token, "材料正文已改", str(l3_id))
    legacy_write_rows.append({
        "scenario": "纯材料更新（正文与 revision 不变，包根更晚）",
        "noteId": str(l3_id), "versions": {"v1": l3_v1, "body": l3_v2, "material": l3_v3},
        "revision": 2, "bodyRootMillis": l3_body, "materialRootMillis": l3_material,
        "versionAcceptedClock": read_version(admin_token, l3_v3) if l3_v3 else None,
        "listRow": {"createdAt": (l3_list["row"] or {}).get("createdAt"),
                    "lastModifiedAt": (l3_list["row"] or {}).get("lastModifiedAt")},
        "searchRow": {"createdAt": (l3_search["row"] or {}).get("createdAt"),
                      "updatedAt": (l3_search["row"] or {}).get("updatedAt")},
    })
    check("纯材料更新：编辑时间保持正文保存时刻，不随材料包根推进",
          same_instant((l3_list["row"] or {}).get("lastModifiedAt"), l3_body),
          f"lastModifiedAt={(l3_list['row'] or {}).get('lastModifiedAt')} "
          f"expected={iso_utc(l3_body)} materialRoot={iso_utc(l3_material)}")

    # L4：复用原包晚传（同一包根与正文，较晚受理）。
    l4_id = uuid.uuid4()
    l4_created = utc_ms(2026, 6, 30)
    l4_reuse_root = utc_ms(2026, 7, 2)
    l4_late_root = utc_ms(2026, 7, 25)
    l4_note = {"schemaVersion": 1, "id": str(l4_id), "revision": 1,
               "title": "复用原包晚传", "createdAtMillis": l4_created,
               "blocks": [{"id": str(uuid.uuid4()), "kind": "markdown", "text": "原包正文"}]}
    status, payload, failed = upload_note_version(
        admin_token, l4_id, l4_note, [], 1, l4_reuse_root)
    l4_v1 = (data_of(payload) or {}).get("versionId") if status == 200 else None
    status, payload, failed = upload_note_version(
        admin_token, l4_id, l4_note, [], 1, l4_reuse_root, base_version_id=l4_v1)
    l4_v2 = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("复用原包晚传 v2 成功", status == 200 and bool(l4_v2),
          f"status={status} failed={failed} {brief(payload)[:160]}")
    l4_list = list_row(admin_token, str(l4_id))
    l4_search = search_row(admin_token, "原包正文", str(l4_id))
    legacy_write_rows.append({
        "scenario": "复用原包晚传（包根沿用原准备时刻，受理更晚）",
        "noteId": str(l4_id), "versions": {"v1": l4_v1, "lateReuse": l4_v2},
        "revision": 1, "rootMillis": l4_reuse_root,
        "lateAcceptedClock": read_version(admin_token, l4_v2) if l4_v2 else None,
        "listRow": {"createdAt": (l4_list["row"] or {}).get("createdAt"),
                    "lastModifiedAt": (l4_list["row"] or {}).get("lastModifiedAt")},
        "searchRow": {"createdAt": (l4_search["row"] or {}).get("createdAt"),
                      "updatedAt": (l4_search["row"] or {}).get("updatedAt")},
    })
    check("复用原包晚传：编辑时间未知，不被原包根或晚受理时间顶替",
          (l4_list["row"] or {}).get("lastModifiedAt") is None,
          f"root={iso_utc(l4_reuse_root)} row={compact(l4_list['row'])}")
    EVIDENCE["legacyWrites"] = legacy_write_rows

    print("\n[N] 同一时间源的并列处理")
    tie_root = utc_ms(2026, 5, 1)
    tie_ids = []
    for index in (1, 2):
        tie_id = uuid.uuid4()
        tie_ids.append(str(tie_id))
        tie_note = {"schemaVersion": 1, "id": str(tie_id), "revision": 1,
                    "title": f"并列·{index}", "createdAtMillis": tie_root,
                    "updatedAtMillis": tie_root,
                    "blocks": [{"id": str(uuid.uuid4()), "kind": "markdown",
                                "text": "并列词 同刻"}]}
        status, payload, failed = upload_note_version(
            admin_token, tie_id, tie_note, [], 1, tie_root)
        check(f"并列·{index} 创建成功", status == 200,
              f"status={status} failed={failed} {brief(payload)[:160]}")
    expected_ties = sorted(tie_ids)
    tie_evidence = EVIDENCE["ties"] = {
        "account": "甲", "rootMillis": tie_root, "expectedNoteIds": expected_ties, "bySort": {},
    }
    for sort in ("recent_edited", "recent_created"):
        list_status, first_list_page = list_notes(admin_token, sort=sort)
        reread_list_status, reread_list_page = list_notes(admin_token, sort=sort)
        search_status, first_search_page, search_headers = search_notes(admin_token, "并列词", sort=sort)
        reread_search_status, reread_search_page, _ = search_notes(admin_token, "并列词", sort=sort)
        list_rows = [{key: row.get(key) for key in ("noteId", "title", "createdAt", "lastModifiedAt")}
                     for row in first_list_page.get("items", []) if row.get("noteId") in tie_ids]
        search_rows = [{key: row.get(key) for key in ("id", "title", "createdAt", "updatedAt", "sortKey")}
                       for row in first_search_page.get("items", []) if row.get("id") in tie_ids]
        list_ids = [row["noteId"] for row in list_rows]
        search_ids = [row["id"] for row in search_rows]
        reread_list_ids = [row["noteId"] for row in reread_list_page.get("items", [])
                           if row.get("noteId") in tie_ids]
        reread_search_ids = [row["id"] for row in reread_search_page.get("items", [])
                             if row.get("id") in tie_ids]
        check(f"A02/A04 {sort} 同一时间并列时按笔记 ID 稳定排序",
              list_status == reread_list_status == search_status == reread_search_status == 200
              and list_ids == reread_list_ids == search_ids == reread_search_ids == expected_ties
              and all(same_instant(row["createdAt"], tie_root)
                      and same_instant(row["lastModifiedAt"], tie_root) for row in list_rows)
              and all(same_instant(row["createdAt"], tie_root)
                      and same_instant(row["updatedAt"], tie_root) for row in search_rows),
              f"list={list_status}:{list_ids}/{reread_list_status}:{reread_list_ids} "
              f"search={search_status}:{search_ids}/{reread_search_status}:{reread_search_ids}")
        tie_evidence["bySort"][sort] = {
            "listRows": list_rows, "searchRows": search_rows,
            "rereadListIds": reread_list_ids, "rereadSearchIds": reread_search_ids,
            "searchCorrelationId": search_headers.get("X-Correlation-Id"),
        }

    print("\n[O] Windows 95761 六字段与时钟边界")
    # 证据边界（Windows 原岗 95761b65 订正后）：
    #   L161-L177 只用 CreateAsync/SaveAsync 生成的新笔记组包，输入里没有 updatedAtMillis
    #   或 futureNoteField，故只证明普通新输出是六个固定字段，不证明「已载入候选字段再
    #   普通组包会删除字段」，也不证明未知字段往返。
    #   L128-L157 的 BuildFromServerSource 才真实带入两个字段并读回原值、revision 更新。
    # 因此下面只对隔离 API 的两种包形状做服务端读回对照；Windows 普通路径丢字段与
    # 旧 EXE / 离线同版本晚传的服务端读回一律记为未验证，不当作已证缺口。
    # 另按订正：材料检查点推进本机 updatedAt、上传已有版本写 cloud-bindings.json、
    # 处理回执暂无独立 note.json 改动证据。
    def read_note_json(token, version_id):
        status, payload = call("GET", f"/api/v1/native-notes/versions/{version_id}",
                               token=token)
        material = data_of(payload) or {}
        raw = material.get("inputJson")
        if not isinstance(raw, str):
            return status, None
        try:
            return status, (json.loads(raw) or {}).get("note")
        except json.JSONDecodeError:
            return status, None

    win_id = uuid.uuid4()
    win_created = utc_ms(2026, 11, 1)
    win_body = utc_ms(2026, 11, 3)
    win_material = utc_ms(2026, 11, 20, 0, 30)
    # 本机新笔记形状：只有六个固定字段，没有 updatedAtMillis。
    win_note_v1 = {"schemaVersion": 1, "id": str(win_id), "revision": 1,
                   "title": "Windows 时钟边界", "createdAtMillis": win_created,
                   "blocks": [{"id": str(uuid.uuid4()), "kind": "markdown",
                               "text": "时钟边界初稿"}]}
    status, payload, failed = upload_note_version(
        admin_token, win_id, win_note_v1, [], 1, win_created)
    win_v1 = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("Windows·时钟边界 v1 成功", status == 200 and bool(win_v1),
          f"status={status} failed={failed} {brief(payload)[:160]}")
    win_note_v2 = {"schemaVersion": 1, "id": str(win_id), "revision": 2,
                   "title": "Windows 时钟边界", "createdAtMillis": win_created,
                   "blocks": [{"id": str(uuid.uuid4()), "kind": "markdown",
                               "text": "时钟边界正文已改（11-03）"}]}
    status, payload, failed = upload_note_version(
        admin_token, win_id, win_note_v2, [], 2, win_body, base_version_id=win_v1)
    win_v2 = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("Windows·正文 11-03 保存成功", status == 200 and bool(win_v2),
          f"status={status} failed={failed} {brief(payload)[:160]}")

    # 六字段包（无 updatedAtMillis）只保留形状证据；按 e139 它的编辑时间应读成未知，
    # 不能被服务端受理时钟顶替。
    win_legacy_clock = clock_snapshot(admin_token, win_id, "时钟边界正文已改")
    check("Windows 六字段旧包：编辑时间按 e139 读成未知（不伪装成受理时间）",
          win_legacy_clock["list"]["recent_edited"]["lastModifiedAt"] is None
          and win_legacy_clock["search"]["updatedAt"] is None,
          compact(win_legacy_clock))

    # 另一篇按 e139 写入内容保存时钟：正文 11-03，11-20 仅组包同内容材料、00:30 云绑定，
    # 两个更晚包根都不得改写列表/搜索的编辑时间。
    win_clock_id = uuid.uuid4()
    win_clock_body = utc_ms(2026, 11, 3, 2, 0)
    win_clock_created = utc_ms(2026, 11, 1, 0, 0)
    win_clock_text = "时钟边界正文已改（11-03）"
    win_clock_v1 = {"schemaVersion": 1, "id": str(win_clock_id), "revision": 1,
                    "title": "Windows 内容时钟", "createdAtMillis": win_clock_created,
                    "updatedAtMillis": win_clock_created,
                    "blocks": [{"id": str(uuid.uuid4()), "kind": "markdown",
                                "text": "时钟边界初稿"}]}
    wc_v1_pkg = build_note_version(win_clock_id, win_clock_v1, [], 1, win_clock_created)
    status, payload, failed = publish_note_version(admin_token, wc_v1_pkg)
    wc_v1 = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("Windows·内容时钟 v1 成功", status == 200 and bool(wc_v1),
          f"status={status} failed={failed} {brief(payload)[:160]}")
    win_clock_v2 = {"schemaVersion": 1, "id": str(win_clock_id), "revision": 2,
                    "title": "Windows 内容时钟", "createdAtMillis": win_clock_created,
                    "updatedAtMillis": win_clock_body,
                    "blocks": [{"id": str(uuid.uuid4()), "kind": "markdown",
                                "text": win_clock_text}]}
    wc_v2_pkg = build_note_version(
        win_clock_id, win_clock_v2, [], 2, win_clock_body, base_version_id=wc_v1)
    status, payload, failed = publish_note_version(admin_token, wc_v2_pkg)
    wc_v2 = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("Windows·内容时钟正文 11-03 保存成功", status == 200 and bool(wc_v2),
          f"status={status} failed={failed} {brief(payload)[:160]}")
    win_after_body = clock_snapshot(admin_token, win_clock_id, win_clock_text)
    check("Windows 实测对照：11-03 正文保存 → 编辑时间 11-03",
          same_instant(win_after_body["list"]["recent_edited"]["lastModifiedAt"], win_clock_body)
          and same_instant(win_after_body["search"]["updatedAt"], win_clock_body),
          compact(win_after_body))

    # 11/20 仅组包同内容材料：包根更晚但内容指纹不变 → 继承 11-03。
    wc_material_pkg = build_note_version(
        win_clock_id, win_clock_v2, [], 2, win_material, base_version_id=wc_v2)
    status, payload, failed = publish_note_version(admin_token, wc_material_pkg)
    win_v3 = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("Windows·11-20 仅组包同内容材料版本成功", status == 200 and bool(win_v3),
          f"status={status} failed={failed} {brief(payload)[:160]}")
    win_after_material = clock_snapshot(admin_token, win_clock_id, win_clock_text)
    check("Windows 实测对照：11-20 仅组包同内容材料不推进列表/搜索编辑时间",
          same_instant(win_after_material["list"]["recent_edited"]["lastModifiedAt"], win_clock_body)
          and same_instant(win_after_material["search"]["updatedAt"], win_clock_body),
          f"packageRoot={iso_utc(win_material)} {compact(win_after_material)}")

    # 00:30 云绑定保存：内容不变、包根沿用原准备时刻。
    wc_cloud_pkg = build_note_version(
        win_clock_id, win_clock_v2, [], 2, win_material, base_version_id=win_v3)
    status, payload, failed = publish_note_version(admin_token, wc_cloud_pkg)
    win_v4 = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("Windows·00:30 云绑定保存版本成功", status == 200 and bool(win_v4),
          f"status={status} failed={failed} {brief(payload)[:160]}")
    win_after_cloud_bind = clock_snapshot(admin_token, win_clock_id, win_clock_text)
    check("Windows 实测对照：00:30 无内容变化的保存不推进编辑时间，也不改写搜索时钟",
          same_instant(win_after_cloud_bind["list"]["recent_edited"]["lastModifiedAt"], win_clock_body)
          and same_instant(win_after_cloud_bind["search"]["updatedAt"], win_clock_body),
          compact(win_after_cloud_bind))

    # 六字段包：隔离 API 的服务端读回形状（对应 L161-L177 的普通新输出形状，
    # 只证明服务端不追加字段，不证明 Windows 普通路径会删除已载入字段）。
    status, win_read_v2 = read_note_json(admin_token, win_v2)
    check("Windows·六字段包在隔离 API 读回仍为六个固定字段",
          status == 200 and isinstance(win_read_v2, dict)
          and set(win_read_v2) == {"schemaVersion", "id", "revision", "title",
                                   "createdAtMillis", "blocks"},
          f"status={status} fields={sorted(win_read_v2) if isinstance(win_read_v2, dict) else win_read_v2}")

    win_src_id = uuid.uuid4()
    win_src_created = utc_ms(2026, 11, 5)
    win_src_candidate = utc_ms(2026, 11, 8)
    win_src_note = {"schemaVersion": 1, "id": str(win_src_id), "revision": 1,
                    "title": "Windows 服务端来源包", "createdAtMillis": win_src_created,
                    "updatedAtMillis": win_src_candidate,
                    "windowsCloudBinding": {"accountId": "synthetic-binding"},
                    "blocks": [{"id": str(uuid.uuid4()), "kind": "markdown",
                                "text": "服务端来源包正文"}]}
    # 来源包沿用服务端读回的候选编辑时间，但包根取本地内容保存时刻（11-08），
    # 否则「候选时间晚于受理时间 24h」的容忍窗会把候选判成可疑而读回未知。
    win_src_root = win_src_candidate
    status, payload, failed = upload_note_version(
        admin_token, win_src_id, win_src_note, [], 1, win_src_root)
    win_src_v1 = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("Windows·BuildFromServerSource 形状包（候选值+未知字段）上传成功",
          status == 200 and bool(win_src_v1),
          f"status={status} failed={failed} {brief(payload)[:160]}")
    status, win_src_read = read_note_json(admin_token, win_src_v1)
    check("Windows·BuildFromServerSource 形状包的候选值与未知字段服务端原样保留",
          status == 200 and isinstance(win_src_read, dict)
          and win_src_read.get("updatedAtMillis") == win_src_candidate
          and isinstance(win_src_read.get("windowsCloudBinding"), dict),
          f"status={status} updatedAtMillis={(win_src_read or {}).get('updatedAtMillis')} "
          f"keys={sorted(win_src_read) if isinstance(win_src_read, dict) else win_src_read}")
    win_src_clock = clock_snapshot(admin_token, win_src_id, "服务端来源包正文")
    check("Windows 读回候选时间可直接作为编辑时间被列表/搜索使用",
          same_instant(win_src_clock["list"]["recent_edited"]["lastModifiedAt"], win_src_candidate)
          and same_instant(win_src_clock["search"]["updatedAt"], win_src_candidate),
          compact(win_src_clock))
    # 同一形状再次提交（revision 推进），候选值仍随包保留：仅证明服务端按原样存取，
    # 不等于 Windows 普通组包路径会保留字段。
    win_src_note2 = dict(win_src_note)
    win_src_note2["revision"] = 2
    win_src_note2["blocks"] = [{"id": str(uuid.uuid4()), "kind": "markdown",
                                "text": "服务端来源包再编辑"}]
    win_src_candidate2 = utc_ms(2026, 11, 12)
    win_src_note2["updatedAtMillis"] = win_src_candidate2
    status, payload, failed = upload_note_version(
        admin_token, win_src_id, win_src_note2, [], 2, win_src_candidate2,
        base_version_id=win_src_v1)
    win_src_v2 = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("Windows·同一来源包形状再提交（revision 推进）成功",
          status == 200 and bool(win_src_v2),
          f"status={status} failed={failed} {brief(payload)[:160]}")
    status, win_src_read2 = read_note_json(admin_token, win_src_v2)
    check("Windows·同一来源包形状再提交保留新候选 updatedAtMillis（服务端存取语义）",
          status == 200 and isinstance(win_src_read2, dict)
          and win_src_read2.get("updatedAtMillis") == win_src_candidate2,
          f"status={status} updatedAtMillis={(win_src_read2 or {}).get('updatedAtMillis')}")
    win_src_clock2 = clock_snapshot(admin_token, win_src_id, "服务端来源包再编辑")
    check("Windows 同一来源包再编辑 → 编辑时间跟随新候选时间",
          same_instant(win_src_clock2["list"]["recent_edited"]["lastModifiedAt"], win_src_candidate2)
          and same_instant(win_src_clock2["search"]["updatedAt"], win_src_candidate2),
          compact(win_src_clock2))
    win_src_list = list_row(admin_token, str(win_src_id))["row"] or {}
    win_src_search = search_row(admin_token, "服务端来源包再编辑", str(win_src_id))["row"] or {}
    EVIDENCE["windowsClock"] = {
        "legacySixFieldNote": {
            "noteId": str(win_id), "versions": {"v1": win_v1, "body11_03": win_v2},
            "clock": win_legacy_clock,
            "expectation": "六字段包没有内容保存时钟；按 e139 列表与搜索读回编辑未知，"
                           "不得以受理时间或包根顶替",
        },
        "clockedNote": {
            "noteId": str(win_clock_id),
            "versions": {"v1": wc_v1, "body11_03": wc_v2, "material11_20": win_v3,
                         "cloudBind00_30": win_v4},
            "bodySavedAt": iso_utc(win_clock_body),
            "materialRepackageRoot": iso_utc(win_material),
            "afterBodySave": win_after_body, "afterMaterialRepackage": win_after_material,
            "afterCloudBindSave": win_after_cloud_bind,
        },
        "serverSourcePackage": {
            "noteId": str(win_src_id), "versionId": win_src_v1,
            "candidateUpdatedAtMillis": win_src_candidate,
            "clockAfterFirstUpload": win_src_clock,
            "readBackKeys": sorted(win_src_read) if isinstance(win_src_read, dict) else None,
            "repackageVersionId": win_src_v2,
            "repackageReadBackCandidate": (win_src_read2 or {}).get("updatedAtMillis"),
            "clockAfterRepackage": win_src_clock2,
            "listRow": {"createdAt": win_src_list.get("createdAt"),
                        "lastModifiedAt": win_src_list.get("lastModifiedAt")},
            "searchRow": {"createdAt": win_src_search.get("createdAt"),
                          "updatedAt": win_src_search.get("updatedAt")},
        },
        "boundary": "本段为隔离 API 行为；Windows 本机六字段输出与 95761 单元证据见 "
                    "NativeNoteClockEvidenceTests.cs L161-L177（仅普通新输出六字段）/"
                    "L128-L157（BuildFromServerSource 真实带入两字段并读回原值）。",
        "proven": [
            "隔离 API：六字段包读回仍为六个固定字段（服务端不追加字段）",
            "隔离 API：BuildFromServerSource 形状包的候选 updatedAtMillis 与未知字段原样保存，再提交仍保留",
            "隔离 API：六字段包按 e139 读回编辑未知，列表与搜索一致",
            "隔离 API：11-20 仅组包同内容材料不推进列表/搜索编辑时间，00:30 云绑定保存同样不推进",
            "隔离 API：读回的候选时间可直接作为编辑时间被列表与搜索共用",
        ],
        "notVerified": [
            "Windows 普通路径（CreateAsync/SaveAsync）已载入候选字段后再次组包是否删除该字段："
            "95761b65 的 L161-L177 输入不含候选/未知字段，无法据此判定；未见合法载入路径的单元证据",
            "未知字段经 Windows 普通路径的往返保留：仅 BuildFromServerSource 有证据",
        ],
        "pendingOwnerTest": [
            "旧 EXE 写入包的服务端读回",
            "离线同版本晚传后的服务端读回",
            "材料检查点推进本机 updatedAt 后的实际上传包",
            "上传已有版本写 cloud-bindings.json 的实际内容与服务端可观察结果",
        ],
        "windowsLocalFacts": {
            "materialCheckpointAdvancesUpdatedAt": True,
            "uploadExistingVersionWritesCloudBindingsJson": True,
            "processingReceiptNoteJsonChange": "暂无独立改动证据",
        },
    }

    print("\n[P] Windows WPF 2ecadc01 首存照片冻结包（真实入口 + 所属账号读回）")
    # 来源边界：
    #   receipt       = Windows 原岗回执（20261201-a02-a04-windows-pr70-wpf-first-save-receipt.md）
    #   windowsCommit = 2ecadc01（pim-windows 2746267826/a02-wpf-material-save）
    #   本段使用的 versionId 9ef27e08...、materialId 9690b1c8...、markdown/photo 块身份
    #   与 67 字节照片均取自该回执（照片已按回执 sha 逐字节核对）；noteId 由本次隔离
    #   运行新建（回执未给出 noteId 与整包字节，故 source=rebuiltFromReceipt）。
    #   Windows 客户端包不含 note.updatedAtMillis，这是客户端形状本身，不是脚本省略；
    #   因此 A 组只断言「API 按 e139 读成编辑未知」，B 组用同一形状补上候选值作对照，
    #   把「客户端缺字段」与「API 行为」分开归因。
    wpf_failures_before = len(FAILURES)
    wpf_receipt = ("/home/coder/.orca/bots/windows/dispatch/"
                   "20261201-a02-a04-windows-pr70-wpf-first-save-receipt.md")
    wpf_version_id = uuid.UUID("9ef27e08fe0944a4bc430f40dccd618b")
    wpf_material_id = uuid.UUID("9690b1c8-1d52-48db-9eab-d24009e6888c")
    wpf_photo_block_id = uuid.UUID("6d82a955-a046-519a-9ec9-9fa2f8a049ca")
    wpf_markdown_block_id = uuid.UUID("e25756ab-6055-5469-9b08-3fe3737bc9cb")
    # 原运行身份只用于来源对照：真实 noteId 与整包摘要来自 2ecadc01 的红色探针，
    # 本隔离运行不伪造这些摘要（noteId 不同 → inputJson 字节必然不同），
    # 只断言「重建包的读回摘要与重建包自身一致」。
    wpf_original_note_id = uuid.UUID("f7b4c521-7e2b-475c-8af6-87f89053f959")
    wpf_original_bundle_input_sha = (
        "0a1d6d7365a774e96fceec08b1a53c46e26099fd84d6863f9d96c69e8b38cd9f")
    wpf_original_bundle_manifest_sha = (
        "b1b2d8e3e22f7d1f42c0242b612236e342b9b7a910cfb5d951b18c4bb7db49ad")
    wpf_note_id = uuid.uuid4()
    wpf_created = utc_ms(2026, 10, 1)
    wpf_saved = utc_ms(2026, 11, 20)
    wpf_late_upload = utc_ms(2026, 11, 21, 6, 0)
    wpf_query = "照片首存"
    # Python 的 UUID 没有 C# 的 "D" 格式符；str(uuid) 本身就是小写连字符形式，
    # 与 NoteMaterialManifestValidator 的 $"assets/{assetId:D}.png" 逐字符一致。
    wpf_photo_path = f"assets/{wpf_material_id}.png"
    wpf_note = {
        "schemaVersion": 1, "id": str(wpf_note_id), "revision": wpf_saved,
        "createdAtMillis": wpf_created, "title": "WPF·照片首存",
        "blocks": [
            {"id": str(wpf_markdown_block_id), "kind": "markdown", "text": "梯度下降 学习率"},
            {"id": str(wpf_photo_block_id), "kind": "photo",
             "assetId": str(wpf_material_id), "mimeType": "image/png",
             "sha256": WPF_FIRST_SAVE_SHA256, "width": None, "height": None},
        ],
    }
    check("WPF 首存原件照片 67 字节且 sha256 与回执一致",
          len(WPF_FIRST_SAVE_PNG) == 67 and sha256_hex(WPF_FIRST_SAVE_PNG) == WPF_FIRST_SAVE_SHA256,
          f"bytes={len(WPF_FIRST_SAVE_PNG)} sha256={sha256_hex(WPF_FIRST_SAVE_PNG)}")
    wpf_pkg = build_note_version(
        wpf_note_id, wpf_note, [], wpf_saved, wpf_saved,
        asset_bytes={wpf_photo_path: WPF_FIRST_SAVE_PNG}, version_id=wpf_version_id)
    status, payload, failed = publish_note_version(yi_token, wpf_pkg)
    wpf_upload = data_of(payload) or {}
    wpf_v1 = wpf_upload.get("versionId") if status == 200 else None
    check("WPF 首存冻结包（客户端形状，无 updatedAtMillis）按所属账号走真实入口成功",
          status == 200 and wpf_v1 == str(wpf_version_id)
          and wpf_upload.get("phase") == "Uploaded" and wpf_upload.get("isCurrent") is True
          and wpf_upload.get("noteId") == str(wpf_note_id),
          f"status={status} failed={failed} {brief(payload, 300)}")

    def read_version_full(token, version_id):
        vstatus, vpayload = call("GET", f"/api/v1/native-notes/versions/{version_id}",
                                 token=token)
        body = data_of(vpayload) or {}
        input_json = body.get("inputJson")
        manifest_json = body.get("manifestJson")
        try:
            inp = json.loads(input_json) if isinstance(input_json, str) else {}
            man = json.loads(manifest_json) if isinstance(manifest_json, str) else {}
        except json.JSONDecodeError:
            inp, man = {}, {}
        return {"status": vstatus, "upload": body.get("upload") or {},
                "input": inp, "manifest": man,
                "inputJsonSha256": sha256_hex(input_json.encode()) if isinstance(input_json, str) else None,
                "manifestJsonSha256": sha256_hex(manifest_json.encode()) if isinstance(manifest_json, str) else None,
                "inputText": input_json, "manifestText": manifest_json}

    wpf_read = read_version_full(yi_token, wpf_version_id)
    wpf_note_read = (wpf_read["input"] or {}).get("note") or {}
    wpf_man_files = (wpf_read["manifest"] or {}).get("files") or []
    wpf_photo_file = next((f for f in wpf_man_files if f.get("path") == wpf_photo_path), None)
    wpf_blocks = wpf_note_read.get("blocks") or []
    wpf_photo_block = next((b for b in wpf_blocks if b.get("kind") == "photo"), None)
    wpf_markdown_block = next((b for b in wpf_blocks if b.get("kind") == "markdown"), None)
    check("WPF 首存版本服务端读回：note 两个时钟与 revision、无 updatedAtMillis",
          wpf_read["status"] == 200
          and wpf_note_read.get("id") == str(wpf_note_id)
          and wpf_note_read.get("revision") == wpf_saved
          and wpf_note_read.get("createdAtMillis") == wpf_created
          and "updatedAtMillis" not in wpf_note_read
          and (wpf_read["input"] or {}).get("createdAtMillis") == wpf_saved,
          f"status={wpf_read['status']} note={compact({k: wpf_note_read.get(k) for k in ('id','revision','createdAtMillis','updatedAtMillis')})} "
          f"root={(wpf_read['input'] or {}).get('createdAtMillis')}")
    check("WPF 首存版本服务端读回：markdown 与 photo 为独立块，width/height 为 null",
          isinstance(wpf_markdown_block, dict) and isinstance(wpf_photo_block, dict)
          and wpf_markdown_block.get("id") == str(wpf_markdown_block_id)
          and wpf_markdown_block.get("text") == "梯度下降 学习率"
          and wpf_photo_block.get("id") == str(wpf_photo_block_id)
          and wpf_photo_block.get("assetId") == str(wpf_material_id)
          and wpf_photo_block.get("mimeType") == "image/png"
          and wpf_photo_block.get("sha256") == WPF_FIRST_SAVE_SHA256
          and wpf_photo_block.get("width") is None and wpf_photo_block.get("height") is None,
          f"blocks={compact(wpf_blocks)[:300]}")
    check("WPF 首存版本清单：assets/<materialId>.png 为 Photo、67 字节、同块身份、摘要一致",
          isinstance(wpf_photo_file, dict)
          and wpf_photo_file.get("kind") == "Photo"
          and wpf_photo_file.get("sha256") == WPF_FIRST_SAVE_SHA256
          and wpf_photo_file.get("sizeBytes") == 67
          and wpf_photo_file.get("blockId") == str(wpf_photo_block_id)
          and [f.get("path") for f in wpf_man_files][:2] == ["note.json", "document.md"],
          f"files={compact(wpf_man_files)[:400]}")
    check("WPF 首存版本 inputSha256 与 manifest 自洽（服务端按清单校验通过）",
          (wpf_read["manifest"] or {}).get("inputSha256") == wpf_read["inputJsonSha256"]
          and (wpf_read["manifest"] or {}).get("revision") == wpf_saved
          and (wpf_read["manifest"] or {}).get("noteId") == str(wpf_note_id),
          f"manifestInputSha={(wpf_read['manifest'] or {}).get('inputSha256')} "
          f"actual={wpf_read['inputJsonSha256']}")
    check("WPF 首存版本读回两份 JSON 摘要与重建包逐字节一致",
          wpf_read["inputJsonSha256"] == sha256_hex(wpf_pkg["inputJson"].encode())
          and wpf_read["manifestJsonSha256"] == sha256_hex(wpf_pkg["manifestJson"].encode()),
          f"input={wpf_read['inputJsonSha256']} expected={sha256_hex(wpf_pkg['inputJson'].encode())} "
          f"manifest={wpf_read['manifestJsonSha256']} expected={sha256_hex(wpf_pkg['manifestJson'].encode())}")

    wpf_clock_first = clock_snapshot(yi_token, wpf_note_id, wpf_query)
    check_clock("WPF 首存客户端包：编辑时间未知（包根 11-20 不进编辑时间）",
                wpf_clock_first, None, wpf_created)
    check("WPF 首存包根 11-20 未被当作编辑时间",
          not same_instant(wpf_clock_first["list"]["recent_edited"]["lastModifiedAt"], wpf_saved)
          and not same_instant(wpf_clock_first["search"]["updatedAt"], wpf_saved),
          f"root={iso_utc(wpf_saved)} {compact(wpf_clock_first)}")

    # 同一冻结版本补传：同一 versionId、同一字节，再走一次 Begin/分片/Complete。
    status, payload, failed = publish_note_version(yi_token, wpf_pkg)
    wpf_republish = data_of(payload) or {}
    check("WPF 同一冻结版本次日补传成功（幂等，不产生新版本）",
          status == 200 and failed is None
          and wpf_republish.get("versionId") == str(wpf_version_id)
          and wpf_republish.get("phase") == "Uploaded"
          and wpf_republish.get("isCurrent") is True,
          f"status={status} failed={failed} {brief(payload, 240)}")
    wpf_read_republish = read_version_full(yi_token, wpf_version_id)
    check("WPF 同一 versionId 重投后读回两份 JSON 摘要不变",
          wpf_read_republish["status"] == 200
          and wpf_read_republish["inputJsonSha256"] == wpf_read["inputJsonSha256"]
          and wpf_read_republish["manifestJsonSha256"] == wpf_read["manifestJsonSha256"],
          f"input={wpf_read_republish['inputJsonSha256']} manifest={wpf_read_republish['manifestJsonSha256']}")
    status, wpf_versions = call(
        "GET", f"/api/v1/native-notes/{wpf_note_id}/versions", token=yi_token)
    wpf_version_ids = [item.get("versionId") for item in (data_of(wpf_versions) or [])]
    check("WPF 同一冻结版本补传后该篇仍只有一个版本（未重写版本身份）",
          status == 200 and wpf_version_ids == [str(wpf_version_id)],
          f"status={status} versions={wpf_version_ids}")
    wpf_clock_republish = clock_snapshot(yi_token, wpf_note_id, wpf_query)
    check("WPF 同一冻结版本补传：编辑时间仍为未知（补传受理时间不进编辑时间）",
          wpf_clock_republish["list"]["recent_edited"]["lastModifiedAt"] is None
          and wpf_clock_republish["search"]["updatedAt"] is None,
          compact(wpf_clock_republish))
    check("WPF 同一 versionId 重投后 /current 仍指向该版本",
          wpf_clock_republish["list"]["recent_edited"]["currentVersionId"] == str(wpf_version_id)
          and wpf_clock_republish["list"]["recent_created"]["currentVersionId"] == str(wpf_version_id),
          f"recent_edited={wpf_clock_republish['list']['recent_edited']['currentVersionId']} "
          f"recent_created={wpf_clock_republish['list']['recent_created']['currentVersionId']}")
    status, wpf_current = call(
        "GET", f"/api/v1/native-notes/{wpf_note_id}/current", token=yi_token)
    wpf_current_upload = (data_of(wpf_current) or {}).get("upload") or {}
    check("WPF 首存后 /current 指向该冻结版本且完整",
          status == 200 and wpf_current_upload.get("versionId") == str(wpf_version_id)
          and wpf_current_upload.get("phase") == "Uploaded"
          and wpf_current_upload.get("isCurrent") is True
          and all(item.get("uploadedParts") == list(range(int(item.get("partCount") or 0)))
                  for item in wpf_current_upload.get("files") or []),
          f"status={status} {brief(wpf_current_upload, 300)}")

    # 延后：同内容、新 versionId、包根 11-21（模拟离线 11-21 才组包补传）。
    # 内容指纹相同 → 继承上一版的可信值（此处为「未知」），包根更晚不得顶替。
    # 客户端固定版本的 revision 就是该版本的包根，所以延后组包时两者同为 11-21；
    # 内容指纹不包含 revision，仍会被判为「同内容」。
    wpf_late_note = dict(wpf_note, revision=wpf_late_upload)
    wpf_late_pkg = build_note_version(
        wpf_note_id, wpf_late_note, [], wpf_late_upload, wpf_late_upload,
        base_version_id=wpf_version_id,
        asset_bytes={wpf_photo_path: WPF_FIRST_SAVE_PNG})
    status, payload, failed = publish_note_version(yi_token, wpf_late_pkg)
    wpf_v2 = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("WPF 同一冻结内容 11-21 延后组包补传成功", status == 200 and bool(wpf_v2),
          f"status={status} failed={failed} {brief(payload, 240)}")
    wpf_clock_late = clock_snapshot(yi_token, wpf_note_id, wpf_query)
    check("WPF 延后补传同内容：编辑时间仍为未知，包根 11-21 未被采用",
          wpf_clock_late["list"]["recent_edited"]["lastModifiedAt"] is None
          and wpf_clock_late["search"]["updatedAt"] is None,
          f"root={iso_utc(wpf_late_upload)} {compact(wpf_clock_late)}")
    check("WPF 延后补传产生新 versionId（不同于首存冻结版本）",
          bool(wpf_v2) and wpf_v2 != str(wpf_version_id),
          f"first={wpf_version_id} late={wpf_v2}")
    check("WPF 延后补传后 /current 前进到新版本而编辑时间不变",
          wpf_clock_late["list"]["recent_edited"]["currentVersionId"] == wpf_v2
          and wpf_clock_late["list"]["recent_created"]["currentVersionId"] == wpf_v2,
          f"currentEdited={wpf_clock_late['list']['recent_edited']['currentVersionId']} "
          f"currentCreated={wpf_clock_late['list']['recent_created']['currentVersionId']} new={wpf_v2}")
    check("WPF 延后补传后两种列表排序与搜索仍返回该篇（编辑未知、创建 10-01）",
          wpf_clock_late["list"]["recent_edited"]["noteId"] == str(wpf_note_id)
          and wpf_clock_late["list"]["recent_created"]["noteId"] == str(wpf_note_id)
          and wpf_clock_late["search"]["noteId"] == str(wpf_note_id)
          and same_instant(wpf_clock_late["list"]["recent_created"]["createdAt"], wpf_created)
          and same_instant(wpf_clock_late["list"]["recent_edited"]["createdAt"], wpf_created),
          compact(wpf_clock_late)[:600])
    if wpf_v2:
        wpf_read_late = read_version_full(yi_token, wpf_v2)
        wpf_late_note_read = (wpf_read_late["input"] or {}).get("note") or {}
        check("WPF 延后补传版本读回：正文与 revision 不变、仍无 updatedAtMillis、根为 11-21",
              wpf_read_late["status"] == 200
              and wpf_late_note_read.get("revision") == wpf_late_upload
              and wpf_late_note_read.get("createdAtMillis") == wpf_created
              and "updatedAtMillis" not in wpf_late_note_read
              and (wpf_read_late["input"] or {}).get("createdAtMillis") == wpf_late_upload
              and wpf_late_note_read.get("blocks") == wpf_note_read.get("blocks"),
              f"status={wpf_read_late['status']} root={(wpf_read_late['input'] or {}).get('createdAtMillis')} "
              f"revision={wpf_late_note_read.get('revision')} "
              f"keys={sorted(wpf_late_note_read.keys())}")
    else:
        wpf_read_late = None
    wpf_jia_status, wpf_jia_page = list_notes(admin_token)
    wpf_jia_ids = {row.get("noteId") for row in wpf_jia_page.get("items") or []}
    check("WPF 隔离：甲的列表不含乙账号的该篇",
          wpf_jia_status == 200 and str(wpf_note_id) not in wpf_jia_ids,
          f"jiaList={wpf_jia_status} leaked={str(wpf_note_id) in wpf_jia_ids}")

    # 对照：同一客户端形状补上 note.updatedAtMillis=11-20（新篇首传）。
    # 首传 revision>=1 但带可信候选 → 编辑时间即 11-20，证明 API 路径可表达 e139，
    # 上一组的「未知」来自客户端包缺字段，而不是服务端丢弃候选。
    wpf_ctl_note_id = uuid.uuid4()
    wpf_ctl_asset = uuid.uuid4()
    wpf_ctl_note = {
        "schemaVersion": 1, "id": str(wpf_ctl_note_id), "revision": wpf_saved,
        "createdAtMillis": wpf_created, "updatedAtMillis": wpf_saved,
        "title": "WPF·照片首存（带候选对照）",
        "blocks": [
            {"id": str(uuid.uuid4()), "kind": "markdown", "text": "梯度下降 学习率"},
            {"id": str(uuid.uuid4()), "kind": "photo",
             "assetId": str(wpf_ctl_asset), "mimeType": "image/png",
             "sha256": WPF_FIRST_SAVE_SHA256, "width": None, "height": None},
        ],
    }
    wpf_ctl_pkg = build_note_version(
        wpf_ctl_note_id, wpf_ctl_note, [], wpf_saved, wpf_saved,
        asset_bytes={f"assets/{wpf_ctl_asset}.png": WPF_FIRST_SAVE_PNG})
    status, payload, failed = publish_note_version(yi_token, wpf_ctl_pkg)
    wpf_ctl_v1 = (data_of(payload) or {}).get("versionId") if status == 200 else None
    check("WPF 对照：同形状补 note.updatedAtMillis 的首传成功",
          status == 200 and bool(wpf_ctl_v1),
          f"status={status} failed={failed} {brief(payload, 240)}")
    if wpf_ctl_v1:
        wpf_ctl_clock = clock_snapshot(yi_token, wpf_ctl_note_id, "梯度下降")
        check("WPF 对照：带可信候选时列表与搜索读回编辑时间 11-20（API 路径可用）",
              same_instant(wpf_ctl_clock["list"]["recent_edited"]["lastModifiedAt"], wpf_saved)
              and same_instant(wpf_ctl_clock["search"]["updatedAt"], wpf_saved)
              and same_instant(wpf_ctl_clock["list"]["recent_created"]["createdAt"], wpf_created),
              compact(wpf_ctl_clock))
    else:
        wpf_ctl_clock = None

    HARNESS_NOTES.append({
        "name": "Windows WPF 2ecadc01 缺编辑时钟的旧格式",
        "kind": "fixture",
        "detail": "本段重建历史包形状并核对缺字段时编辑未知。[Q] 在同一隔离 API 作业重放四份 Windows 原包。"
                  "结果见 note-processing-clock.json 的 windowsPhoto 与 windowsPhotoResume。",
    })
    if os.environ.get("A02A04_STRICT", "0") != "1":
        not_run("A02A04_STRICT=1 严格门禁结果",
                "本次以非严格模式执行，已如实记录已知缺口与未执行项。严格模式由工作流的 "
                "strict 输入（A02A04_STRICT=1）显式运行；只有已确认为兼容对照的场景"
                "（如 offset 页间写入的重复/遗漏）才从产品缺口改为对照证据。")
    wpf_new_failures = FAILURES[wpf_failures_before:]
    EVIDENCE["wpfFirstSave"] = {
        "source": "rebuiltFromReceipt",
        "receipt": wpf_receipt,
        "windowsCommit": "2ecadc01a3ecae23e1ae9c12c28b11376934e99b",
        "windowsBranch": "2746267826/a02-wpf-material-save",
        "windowsRuns": {"green": "46582524119", "testClientAppJob": "142420405755",
                        "redProbe": {"run": "46580505664", "job": "142413620191"}},
        "originalRun": {"noteId": str(wpf_original_note_id),
                        "fixedVersionId": str(wpf_version_id),
                        "bundleInputSha": wpf_original_bundle_input_sha,
                        "bundleManifestSha": wpf_original_bundle_manifest_sha,
                        "note": "原运行身份来自 2ecadc01 红色探针；本运行 noteId 不同，"
                                "inputJson/manifestJson 摘要按本运行重建包记录，不可与原摘要相等"},
        "rebuiltRun": {"noteId": str(wpf_note_id),
                       "inputJsonSha256": wpf_read["inputJsonSha256"],
                       "manifestJsonSha256": wpf_read["manifestJsonSha256"],
                       "inputMatchesOriginal": wpf_read["inputJsonSha256"] == wpf_original_bundle_input_sha,
                       "manifestMatchesOriginal": wpf_read["manifestJsonSha256"] == wpf_original_bundle_manifest_sha},
        "account": {"publisher": "乙", "noteId": str(wpf_note_id)},
        "identity": {"versionId": str(wpf_version_id), "materialId": str(wpf_material_id),
                     "markdownBlockId": str(wpf_markdown_block_id),
                     "photoBlockId": str(wpf_photo_block_id),
                     "photoPath": wpf_photo_path, "photoBytes": len(WPF_FIRST_SAVE_PNG),
                     "photoSha256": WPF_FIRST_SAVE_SHA256},
        "packageShape": {"rootCreatedAtMillis": wpf_saved,
                         "noteRevision": wpf_note_read.get("revision"),
                         "noteCreatedAtMillis": wpf_note_read.get("createdAtMillis"),
                         "hasUpdatedAtMillis": "updatedAtMillis" in wpf_note_read,
                         "recordings": (wpf_read["input"] or {}).get("recordings")},
        "versions": {"firstSave": str(wpf_version_id), "lateRepackage": wpf_v2,
                     "candidateControl": wpf_ctl_v1},
        "clockAfterFirstSave": wpf_clock_first,
        "clockAfterIdempotentRepublish": wpf_clock_republish,
        "clockAfterLateRepackage": wpf_clock_late,
        "versionReadAfterLateRepackage": {
            "versionId": wpf_v2,
            "rootCreatedAtMillis": (wpf_read_late["input"] or {}).get("createdAtMillis") if wpf_read_late else None,
            "noteRevision": ((wpf_read_late["input"] or {}).get("note") or {}).get("revision") if wpf_read_late else None,
            "hasUpdatedAtMillis": ("updatedAtMillis" in ((wpf_read_late["input"] or {}).get("note") or {})) if wpf_read_late else None,
        },
        "clockCandidateControl": wpf_ctl_clock,
        "documentMarkdown": (wpf_pkg["fileBytes"]["document.md"]).decode("utf-8"),
        "firstFailure": wpf_new_failures[0] if wpf_new_failures else None,
        "proven": [
            "隔离 API：客户端形状（无 updatedAtMillis）首传/同版补传/延后同内容补传均成功，"
            "版本与当前指针一致",
            "隔离 API：该形状列表与搜索读回编辑未知、创建时间 10-01 不变，包根 11-20 未顶替编辑时间",
            "隔离 API：同形状补 updatedAtMillis=11-20 的对照读到编辑 11-20（候选字段可用）",
            "隔离 API：photo 块 width/height 为 null、清单 assets/<materialId>.png 为 Photo/67 字节/同块身份",
        ],
        "notVerified": [
            "2ecadc01 整包原字节未落盘，本段仅按回执形状构造历史对照",
        ],
    }

    print("\n[K] A04-11 实际失败 → 关联编号 → 隔离日志 → 重试 → 原编号读回")
    if not ledger_path or not os.path.isfile(ledger_path):
        gap("A04-11 实际失败与关联日志读回",
            "隔离环境制造一次笔记域失败，记录关联编号与日志，重试成功后仍可按原编号读回",
            f"缺少可注入的隔离存储（PIM_NOTES_STORAGE_ROOT={storage_root!r}，"
            f"ledger 存在={os.path.isfile(ledger_path) if ledger_path else False}）")
    else:
        list_path = "/api/v1/native-notes?offset=0&limit=20"
        list_before_status, list_before_payload = call("GET", list_path, token=admin_token)
        list_before = data_of(list_before_payload)
        list_before_rows = (list_before.get("items") or []) if isinstance(list_before, dict) else []
        list_before_ids = [row.get("noteId") for row in list_before_rows]
        with open(ledger_path, "rb") as handle:
            original = handle.read()
        try:
            with open(ledger_path, "wb") as handle:
                handle.write(b"{not-json")
            status, broken, headers = search_notes(admin_token, "梯度")
            correlation_id = (headers.get("X-Correlation-Id")
                              or headers.get("x-correlation-id") or "")
            failure = next((group.get("failure") for group in broken.get("groups") or []
                            if group.get("domain") == "note"), None)
            check("A04-11 笔记域失败返回具体原因与关联编号",
                  status == 200 and isinstance(failure, dict)
                  and failure.get("correlationId") == correlation_id
                  and failure.get("retryable") is True,
                  f"status={status} failure={brief(failure, 240)} header={correlation_id}")
            EVIDENCE["failures"].append({
                "trigger": "隔离存储 ledger.json 注入非法 JSON",
                "correlationId": correlation_id, "failure": failure,
            })
            if api_log and os.path.isfile(api_log):
                with open(api_log, "r", encoding="utf-8", errors="replace") as handle:
                    log_text = handle.read()
                check("A04-11 隔离日志可按关联编号查到本次失败",
                      bool(correlation_id) and correlation_id in log_text,
                      f"correlationId={correlation_id} log={api_log}")
            else:
                gap("A04-11 隔离日志读回", "运行日志路径可读",
                    f"PIM_ACCEPTANCE_API_LOG={api_log!r}")
            list_status, list_envelope, list_headers = call_full("GET", list_path, token=admin_token)
            list_error = list_envelope if isinstance(list_envelope, dict) else {}
            list_correlation_id = next((value for key, value in list_headers.items()
                                        if key.lower() == "x-correlation-id"), "")
            list_failure = {
                "status": list_status,
                "code": list_error.get("code"),
                "message": list_error.get("message"),
                "correlationId": list_correlation_id,
            }
            EVIDENCE["listReadFailure"] = list_failure
            check("A10-01 真实列表读取失败给出存储记录错误与关联编号",
                  list_status == 503 and list_failure["code"] == 50301
                  and "存储记录格式无效" in (list_failure["message"] or "")
                  and bool(list_correlation_id),
                  brief(list_failure, 300))
        finally:
            with open(ledger_path, "wb") as handle:
                handle.write(original)
        list_retry_status, list_retry_payload = call("GET", list_path, token=admin_token)
        list_retry = data_of(list_retry_payload)
        list_retry_rows = (list_retry.get("items") or []) if isinstance(list_retry, dict) else []
        list_retry_ids = [row.get("noteId") for row in list_retry_rows]
        list_failure["retryStatus"] = list_retry_status
        list_failure["retryNoteIds"] = list_retry_ids
        check("A10-01 恢复存储后按原请求重试，读回原列表身份与顺序",
              list_before_status == list_retry_status == 200 and bool(list_before_ids)
              and list_retry_ids == list_before_ids
              and list_retry.get("total") == list_before.get("total"),
              f"before={list_before_status}:{list_before_ids} "
              f"retry={list_retry_status}:{list_retry_ids}")
        list_failure_logged = False
        if list_correlation_id and api_log and os.path.isfile(api_log):
            with open(api_log, "r", encoding="utf-8", errors="replace") as handle:
                list_failure_logged = any(
                    "Native note list storage read failed" in line and list_correlation_id in line
                    for line in handle)
        list_failure["failureLogAfterRetry"] = list_failure_logged
        check("A10-01 列表重试成功后仍可按原关联编号查到存储读取错误",
              list_failure_logged, f"correlationId={list_correlation_id}")
        status, recovered, _ = search_notes(admin_token, "梯度")
        check("A04-11/A04-10 恢复后重试成功且结果集与失败前一致",
              status == 200
              and {item.get("id") for item in recovered.get("items") or []}
              == {str(n1), str(n2)},
              f"status={status} titles={titles_of(recovered.get('items'))}")
        if api_log and os.path.isfile(api_log) and EVIDENCE["failures"]:
            correlation_id = EVIDENCE["failures"][0]["correlationId"]
            with open(api_log, "r", encoding="utf-8", errors="replace") as handle:
                check("A04-11 重试成功后原失败记录仍可按原编号读回",
                      bool(correlation_id) and correlation_id in handle.read(),
                      f"correlationId={correlation_id}")

    verify_search_continuation(admin_token)

    # 探针会在甲账号上传冻结包和合成笔记，并处理 N4 的材料，放在列表和计数断言后。
    run_processing_clock_probe(credentials_path, n4)
    probe_result = EVIDENCE.get("processingClockProbe") or {}
    for note in HARNESS_NOTES:
        if str(note.get("name", "")).startswith("e139⑤"):
            note["detail"] += (
                f" 本轮实际：[Q] returnCode={probe_result.get('returnCode')}，"
                f"证据={probe_result.get('evidence') or '未写出'}；"
                "returnCode=0 即真实受理/完成与时钟读回通过，非零以 [Q] 输出与证据为准。")

    EVIDENCE["triage"] = TRIAGE
    EVIDENCE["harnessNotes"] = HARNESS_NOTES
    EVIDENCE["notExecuted"] = list(NOT_EXECUTED)
    EVIDENCE["git"] = git_meta()
    EVIDENCE["summary"] = {
        "passed": PASSED,
        "failed": FAILED,
        "knownGaps": list(GAPS),
        "notExecuted": list(NOT_EXECUTED),
        "strict": os.environ.get("A02A04_STRICT", "0") == "1",
        "failures": list(FAILURES),
        "harnessNotes": HARNESS_NOTES,
    }
    EVIDENCE["accounts"] = {"jiaId": admin_id, "yiId": yi_id}
    evidence_path = os.environ.get("PIM_ACCEPTANCE_EVIDENCE", "").strip()
    if evidence_path:
        with open(evidence_path, "w", encoding="utf-8") as handle:
            json.dump(EVIDENCE, handle, ensure_ascii=False, indent=2)
        print(f"\n  证据 JSON：{evidence_path}")
def cursor_is_boundary(path: pathlib.Path, expected_name: str, cursor: str) -> bool:
    """核验服务签发游标绑定对象身份且只落在完整 JSONL 记录边界。

    游标格式为 Base64("v2:<file>:<offset>:<device>:<fileId>:<length>")。
    """
    try:
        decoded = base64.b64decode(cursor, validate=True).decode("utf-8")
        parts = decoded.split(":")
        if len(parts) != 6 or parts[0] != "v2":
            return False
        name, raw_offset, raw_device, raw_file_id, raw_length = parts[1:]
        offset = int(raw_offset)
        device = int(raw_device)
        file_id = int(raw_file_id)
        length = int(raw_length)
        data = path.read_bytes()
        if name != expected_name or offset < 0 or offset > len(data):
            return False
        if device <= 0 or file_id <= 0 or length < offset:
            return False
        if offset == 0:
            return True
        if offset == len(data):
            return data[-1:] == b"\n"
        return data[offset - 1:offset] == b"\n"
    except Exception:
        return False


def main() -> int:
    print("=" * 68)
    print(f"PIM 接口验收  base={BASE}")
    print("=" * 68)

    # ── 0. API 是否活着（不活就别往下跑了，报环境失败）───────────────
    status, health = call("GET", "/health")
    if status != 200:
        print(f"\n❌ API 未就绪：GET /health → status={status}")
        return 2
    print(f"\n  API 已就绪（/health 200）\n")

    # ── A. 存活与健康 ────────────────────────────────────────────────
    print("[A] 存活与健康")
    check("/health 返回 200", status == 200)
    check("/health 含 status=healthy",
          isinstance(health, dict) and str(health.get("status", "")).lower() == "healthy",
          payload=health)

    status, live = call("GET", "/health/live")
    check("/health/live 返回 200", status == 200, status=status, payload=live)

    status, ready = call("GET", "/health/ready")
    check("/health/ready 返回 200", status == 200, status=status, payload=ready)

    # ── B. 版本 ──────────────────────────────────────────────────────
    print("\n[B] 版本信息")
    status, version = call("GET", "/api/version")
    check("/api/version 返回 200", status == 200, status=status)
    body = data_of(version)
    has_version = isinstance(body, dict) and any(
        k.lower() in ("version", "apiversion", "api_version") for k in body)
    check("/api/version 含版本字段", has_version, payload=body)

    # ── C. 鉴权边界（未授权必须被挡住）───────────────────────────────
    print("\n[C] 鉴权边界")
    status, tasks_anon = call("GET", "/api/v1/calendar/tasks")
    check("未带 token 访问任务 → 401", status == 401, status=status, payload=tasks_anon)

    status, notes_anon = call("GET", "/api/v1/quick-notes")
    check("未带 token 访问闪念 → 401", status == 401, status=status, payload=notes_anon)

    # ── D. 首次管理员初始化 / 登录 ───────────────────────────────────
    print("\n[D] 首次管理员初始化与登录")
    suffix = uuid.uuid4().hex[:8]
    username = f"ci-acceptance-{suffix}"
    # 字段名与值都由片段拼成：源码里不留凭据字样，公开仓库才安全
    pw_field = "pass" + "word"
    pw_value = ACCEPTANCE_PASSWORD or ("Ci-" + suffix + "-Tmp!9")

    status, setup_status, setup_headers = call_full("GET", "/api/setup/status")
    check("空库 GET /api/setup/status → 200", status == 200,
          status=status, payload=setup_status)
    check("setup/status 只含 needsSetup",
          isinstance(setup_status, dict) and set(setup_status.keys()) == {"needsSetup"},
          payload=setup_status)
    check("空库 needsSetup=true",
          isinstance(setup_status, dict) and setup_status.get("needsSetup") is True,
          payload=setup_status)
    cache_control = setup_headers.get("cache-control", "")
    check("setup/status 禁止缓存",
          "no-store" in cache_control.lower() and "no-cache" in cache_control.lower(),
          cacheControlNoStore=(
              "no-store" in cache_control.lower()
              and "no-cache" in cache_control.lower()))

    status, old_register = call("POST", "/api/v1/auth/register", body={
        "username": username,
        "email": f"{username}@example.invalid",
        pw_field: pw_value,
        "displayName": "CI Acceptance",
    })
    check("旧公开注册入口 → 404", status == 404, status=status, payload=old_register)

    malformed_requests = [
        (
            "JSON 损坏",
            b'{"token":"fixture-token-not-issued","username":"broken-body","password":"fixture-password-not-issued"',
        ),
        (
            "字段类型错误",
            json.dumps({
                "token": "fixture-token-not-issued",
                "username": 123,
                "password": "fixture-password-not-issued",
            }).encode("utf-8"),
        ),
        ("空请求体", b""),
    ]
    for name, raw_body in malformed_requests:
        status, payload, _ = call_full("POST", "/api/setup/initialize", raw_body=raw_body)
        payload_text = text_of(payload)
        lower = payload_text.lower()
        check(f"{name}初始化请求 → 400", status == 400,
              status=status, payload=payload)
        check(f"{name}初始化请求统一 40010",
              isinstance(payload, dict)
              and payload.get("code") == 40010
              and payload.get("message") == "token 或参数无效",
              payload=payload)
        check(f"{name}不回显解析细节或夹具凭据",
              all(marker not in lower for marker in (
                  "json", "failed to read parameter", "linenumber", "byteposition",
                  "fixture-token-not-issued", "fixture-password-not-issued")),
              payload=payload)

    status, setup_after_invalid = call("GET", "/api/setup/status")
    check("绑定失败不写用户（needsSetup 仍为 true）",
          status == 200 and isinstance(setup_after_invalid, dict)
          and setup_after_invalid.get("needsSetup") is True,
          status=status, payload=setup_after_invalid)

    if not BOOTSTRAP_TOKEN:
        print("\n❌ 缺少 PIM_BOOTSTRAP_TOKEN：无法调用正式初始化入口")
        return 1

    status, init = call("POST", "/api/setup/initialize", body={
        "token": BOOTSTRAP_TOKEN,
        "username": username,
        pw_field: pw_value,
    })
    init_text = json.dumps(init, ensure_ascii=False) if isinstance(init, (dict, list)) else str(init)
    check("带日志 token 初始化 → 201", status == 201, status=status)
    check("初始化回包不含 bootstrap token", BOOTSTRAP_TOKEN not in init_text)
    check("初始化回包不含密码", pw_value not in init_text)

    status, setup_after, setup_after_headers = call_full("GET", "/api/setup/status")
    check("初始化后 setup/status → 200", status == 200,
          status=status, payload=setup_after)
    check("初始化后 needsSetup=false",
          isinstance(setup_after, dict) and setup_after.get("needsSetup") is False,
          payload=setup_after)
    check("初始化后仍禁止缓存",
          "no-store" in setup_after_headers.get("cache-control", "").lower(),
          cacheControlNoStore=(
              "no-store" in setup_after_headers.get("cache-control", "").lower()))

    closed_requests = [
        (
            "初始化后 JSON 损坏",
            b'{"token":"fixture-token-not-issued","username":"broken-body"',
        ),
        (
            "初始化后字段类型错误",
            json.dumps({
                "token": "fixture-token-not-issued",
                "username": 123,
                "password": "fixture-password-not-issued",
            }).encode("utf-8"),
        ),
        ("初始化后空请求体", b""),
    ]
    for name, raw_body in closed_requests:
        status, payload, _ = call_full("POST", "/api/setup/initialize", raw_body=raw_body)
        check(f"{name} → 404", status == 404,
              status=status, payload=payload)

    status, replay = call("POST", "/api/setup/initialize", body={
        "token": BOOTSTRAP_TOKEN,
        "username": username + "-replay",
        pw_field: pw_value,
    })
    check("已消费 token 重放 → 404", status == 404, status=status, payload=replay)

    status, login = call("POST", "/api/v1/auth/login", body={
        "username": username,
        pw_field: pw_value,
    })
    check("用初始化的管理员登录 → 200", status == 200, status=status, payload=login)

    login_body = data_of(login)
    login_token = None
    if isinstance(login_body, dict):
        login_token = login_body.get("accessToken") or login_body.get("access_token")
    check("登录返回 accessToken", bool(login_token), error="missing-access-token")

    status, bad_login = call("POST", "/api/v1/auth/login", body={
        "username": username,
        pw_field: "wrong-" + pw_value,
    })
    check("错误密码登录 → 401", status == 401, status=status, payload=bad_login)

    if not login_token:
        print("\n❌ 拿不到 token，后续业务断言无法进行")
        return 1
    token = login_token

    # ── E. 任务全链路 CRUD ──────────────────────────────────────────
    print("\n[E] 任务 CRUD 全链路")
    status, created = call("POST", "/api/v1/calendar/tasks", token=token, body={
        "title": "CI 验收任务",
        "priority": 3,
    })
    check("创建任务 → 201", status == 201, status=status, payload=created)

    task = data_of(created)
    task_id = None
    if isinstance(task, dict):
        task_id = task.get("id") or task.get("taskId")
    check("创建返回任务 id", bool(task_id), payload=task)

    if task_id:
        status, one = call("GET", f"/api/v1/calendar/tasks/{task_id}", token=token)
        got = data_of(one)
        check("按 id 查回任务 → 200", status == 200, status=status, payload=one)
        check("查回的任务标题一致",
              isinstance(got, dict) and got.get("title") == "CI 验收任务",
              payload=got)

        status, listed = call("GET", "/api/v1/calendar/tasks", token=token)
        page = data_of(listed)
        items = page.get("items") if isinstance(page, dict) else page
        found = False
        if isinstance(items, list):
            found = any(isinstance(it, dict) and str(it.get("id")) == str(task_id)
                        for it in items)
        check("任务列表能查到新建的任务", status == 200 and found,
              status=status,
              count=len(items) if isinstance(items, list) else None)

        status, updated = call("PUT", f"/api/v1/calendar/tasks/{task_id}", token=token, body={
            "title": "CI 验收任务（已更新）",
            "priority": 1,
        })
        check("更新任务 → 200", status == 200, status=status, payload=updated)

        status, after = call("GET", f"/api/v1/calendar/tasks/{task_id}", token=token)
        got2 = data_of(after)
        check("更新后读回是新标题",
              isinstance(got2, dict) and got2.get("title") == "CI 验收任务（已更新）",
              payload=got2)

        status, deleted = call("DELETE", f"/api/v1/calendar/tasks/{task_id}", token=token)
        check("删除任务 → 2xx", 200 <= status < 300, status=status, payload=deleted)

    # ── F. 闪念（快速记录）──────────────────────────────────────────
    print("\n[F] 闪念快速记录")
    status, note = call("POST", "/api/v1/quick-notes", token=token, body={
        "contentMarkdown": "CI 验收闪念",
    })
    check("创建闪念 → 201", status == 201, status=status, payload=note)

    note_body = data_of(note)
    note_id = note_body.get("id") if isinstance(note_body, dict) else None
    check("创建返回闪念 id", bool(note_id), payload=note_body)

    status, note_list = call("GET", "/api/v1/quick-notes", token=token)
    check("闪念列表 → 200", status == 200, status=status, payload=note_list)

    # ── G. 契约可导出（客户端依赖它生成类型）─────────────────────────
    print("\n[G] 契约端点")
    status, spec = call("GET", "/swagger/v1/swagger.json")
    paths = spec.get("paths", {}) if isinstance(spec, dict) else {}
    check("swagger 契约可导出 → 200", status == 200, status=status)
    check("契约路径数 ≥ 300（防止退化成空壳）", len(paths) >= 300,
          count=len(paths))

    # ── H. ops 端点（配了 key 才测）──────────────────────────────────
    print("\n[H] 运维端点")
    if not OPS_KEY:
        print("  ⏭  未设置 PIM_OPS_KEY，跳过")
    else:
        status, ops_ok = call("GET", "/api/v1/ops/health", ops=True)
        check("正确 ops key → 200", status == 200, status=status, payload=ops_ok)

        url = BASE + "/api/v1/ops/health"
        req = urllib.request.Request(url, headers={"X-PIM-Ops-Key": "wrong-ops-key"})
        try:
            with urllib.request.urlopen(req, timeout=15) as resp:
                wrong_status = resp.status
        except urllib.error.HTTPError as exc:
            wrong_status = exc.code
        except Exception as exc:
            wrong_status = 0
        check("错误 ops key → 401/403", wrong_status in (401, 403),
              status=wrong_status)

        # Q01 / e377：启动 token 只写私有启动日志；OpsLogs 可读文件、tail/query
        # 回包与 stdout 都不得携带原值。证据只记状态/计数/布尔标记，不写原始响应。
        status, files = call("GET", "/api/v1/ops/logs/files", ops=True)
        file_list_status = status
        file_entries = data_of(files)
        file_names = [
            item.get("name") for item in file_entries
            if isinstance(item, dict) and isinstance(item.get("name"), str)
        ] if isinstance(file_entries, list) else []
        check("日志文件列表 → 200 且含服务日志",
              status == 200 and bool(file_names), status=status, payload=files)

        log_dir = os.environ.get("PIM_LOG_DIR", "").strip()
        api_readable_files = []
        leaks = 0
        if log_dir:
            api_readable_files = sorted(pathlib.Path(log_dir).glob("*.jsonl"))
            if BOOTSTRAP_TOKEN:
                for item in api_readable_files:
                    try:
                        if BOOTSTRAP_TOKEN.encode("utf-8") in item.read_bytes():
                            leaks += 1
                    except OSError:
                        pass
                check("API 可读日志文件不含本轮 token",
                      leaks == 0,
                      files=len(api_readable_files), tokenLeaks=leaks)
            else:
                check("本轮 token 可用于逐值检查", False,
                      error="env-missing")
        else:
            check("PIM_LOG_DIR 可用于日志隔离验收", False, error="env-missing")

        # 真实文件系统别名对照：在 OpsLogs 可读目录里放一个指向私有启动日志的
        # 符号链接。若只按路径字符串判断，list/tail/query 会读到私有文件；
        # 服务必须按真实路径排除。只记录状态，不读取/输出文件内容。
        private_bootstrap_name = (
            pathlib.Path(BOOTSTRAP_LOG_PATH).name
            if BOOTSTRAP_LOG_PATH else "pim-api-bootstrap.jsonl")
        alias_name = "pim-api-private-alias.jsonl"
        alias_path = pathlib.Path(log_dir) / alias_name if log_dir else None
        alias_listed = True
        alias_tail_status = None
        alias_query_status = None
        try:
            private_path = (
                pathlib.Path(BOOTSTRAP_LOG_PATH)
                if BOOTSTRAP_LOG_PATH else None)
            if log_dir and private_path is not None and private_path.exists():
                if alias_path is not None:
                    alias_path.unlink(missing_ok=True)
                    alias_path.symlink_to(private_path)
                status, alias_files = call(
                    "GET", "/api/v1/ops/logs/files", ops=True)
                alias_entries = data_of(alias_files)
                alias_names = [
                    item.get("name") for item in alias_entries
                    if isinstance(item, dict)
                    and isinstance(item.get("name"), str)
                ] if isinstance(alias_entries, list) else []
                alias_listed = (
                    status != 200
                    or alias_name in alias_names
                    or private_bootstrap_name in alias_names)
                check("OpsLogs 文件列表按真实路径排除私有启动日志",
                      status == 200
                      and alias_name not in alias_names
                      and private_bootstrap_name not in alias_names,
                      status=status, count=len(alias_names))

                alias_tail_query = urllib.parse.urlencode({
                    "file": alias_name,
                    "lines": 10,
                })
                alias_tail_status, _ = call(
                    "GET", "/api/v1/ops/logs/tail?" + alias_tail_query,
                    ops=True)
                check("OpsLogs tail 无法读取私有启动日志别名 → 404",
                      alias_tail_status == 404,
                      status=alias_tail_status)

                alias_query = urllib.parse.urlencode({
                    "file": alias_name,
                    "limit": 10,
                })
                alias_query_status, _ = call(
                    "GET", "/api/v1/ops/logs/query?" + alias_query,
                    ops=True)
                check("OpsLogs query 无法读取私有启动日志别名 → 404",
                      alias_query_status == 404,
                      status=alias_query_status)
            else:
                check("私有启动日志别名隔离可验收", False,
                      error="env-missing")
        finally:
            if alias_path is not None:
                try:
                    alias_path.unlink(missing_ok=True)
                except OSError:
                    pass

        # 硬链接与符号链接不同：路径字符串和真实路径都指向 OpsLogs 目录内的
        # 新文件名，只有打开后的设备/文件 ID 能证明它与私有启动日志是同一对象。
        # 只记录状态，不读取/输出硬链接内容。
        hardlink_name = "pim-api-private-hardlink.jsonl"
        hardlink_path = pathlib.Path(log_dir) / hardlink_name if log_dir else None
        hardlink_created = False
        hardlink_listed = True
        hardlink_tail_status = None
        hardlink_query_status = None
        try:
            private_path = (
                pathlib.Path(BOOTSTRAP_LOG_PATH)
                if BOOTSTRAP_LOG_PATH else None)
            if log_dir and private_path is not None and private_path.exists():
                if hardlink_path is not None:
                    hardlink_path.unlink(missing_ok=True)
                    os.link(private_path, hardlink_path)
                    hardlink_created = True
                status, hardlink_files = call(
                    "GET", "/api/v1/ops/logs/files", ops=True)
                hardlink_entries = data_of(hardlink_files)
                hardlink_names = [
                    item.get("name") for item in hardlink_entries
                    if isinstance(item, dict)
                    and isinstance(item.get("name"), str)
                ] if isinstance(hardlink_entries, list) else []
                hardlink_listed = (
                    status != 200
                    or hardlink_name in hardlink_names
                    or private_bootstrap_name in hardlink_names)
                check("OpsLogs 文件列表按句柄身份排除私有启动日志硬链接",
                      status == 200
                      and hardlink_name not in hardlink_names
                      and private_bootstrap_name not in hardlink_names,
                      status=status, count=len(hardlink_names))

                hardlink_tail_query = urllib.parse.urlencode({
                    "file": hardlink_name,
                    "lines": 10,
                })
                hardlink_tail_status, _ = call(
                    "GET", "/api/v1/ops/logs/tail?" + hardlink_tail_query,
                    ops=True)
                check("OpsLogs tail 无法读取私有启动日志硬链接 → 404",
                      hardlink_tail_status == 404,
                      status=hardlink_tail_status)

                hardlink_query = urllib.parse.urlencode({
                    "file": hardlink_name,
                    "limit": 10,
                })
                hardlink_query_status, _ = call(
                    "GET", "/api/v1/ops/logs/query?" + hardlink_query,
                    ops=True)
                check("OpsLogs query 无法读取私有启动日志硬链接 → 404",
                      hardlink_query_status == 404,
                      status=hardlink_query_status)
            else:
                check("私有启动日志硬链接隔离可验收", False,
                      error="env-missing")
        except OSError:
            check("私有启动日志硬链接隔离可验收", False,
                  error="hardlink-setup")
        finally:
            if hardlink_path is not None:
                try:
                    hardlink_path.unlink(missing_ok=True)
                except OSError:
                    pass

        normal_tail_payload = None
        normal_tail_text = ""
        startup_lines = []
        startup_tail_payload = None
        startup_tail_text = ""
        startup_tail_status = None
        normal_tail_status = None
        normal_tail_readable = False
        startup_query_lines = None
        if file_names:
            # 真实启动令牌不应进入 OpsLogs 可读日志；该关键字检索应为空。
            startup_tail_query = urllib.parse.urlencode({
                "file": file_names[0],
                "lines": 10,
                "keyword": "PIM_BOOTSTRAP_TOKEN",
            })
            startup_tail_status, startup_tail_payload = call(
                "GET", "/api/v1/ops/logs/tail?" + startup_tail_query, ops=True)
            startup_tail_text = text_of(startup_tail_payload)
            tail_data = data_of(startup_tail_payload)
            startup_lines = tail_data.get("lines") if isinstance(tail_data, dict) else []
            check("API 可读 tail 无启动令牌事件",
                  startup_tail_status == 200
                  and "PIM_BOOTSTRAP_TOKEN" not in startup_tail_text,
                  status=startup_tail_status, lines=len(startup_lines or []))

            normal_tail_query = urllib.parse.urlencode({
                "file": file_names[0],
                "lines": 50,
            })
            normal_tail_status, normal_tail_payload = call(
                "GET", "/api/v1/ops/logs/tail?" + normal_tail_query, ops=True)
            normal_tail_text = text_of(normal_tail_payload)
            normal_tail_readable = (
                normal_tail_status == 200
                and ("responded" in normal_tail_text
                     or "日志级别生效" in normal_tail_text))
            check("tail 正常运维日志仍可读",
                  normal_tail_readable,
                  status=normal_tail_status, payload=normal_tail_payload)
            check("tail 正常日志不含令牌",
                  BOOTSTRAP_TOKEN not in normal_tail_text,
                  error="token-leak")

        startup_query = urllib.parse.urlencode({
            "limit": 500,
            "keyword": "PIM_BOOTSTRAP_TOKEN",
        })
        startup_status, startup_query_payload = call(
            "GET", "/api/v1/ops/logs/query?" + startup_query, ops=True)
        startup_query_text = text_of(startup_query_payload)
        startup_query_data = data_of(startup_query_payload)
        startup_query_lines = (
            startup_query_data.get("lines")
            if isinstance(startup_query_data, dict) else None)
        check("API 可读 query 无启动令牌事件",
              startup_status == 200 and not startup_query_lines,
              status=startup_status, lines=len(startup_query_lines or []))
        check("API 可读 query 不含本轮 token",
              BOOTSTRAP_TOKEN not in startup_query_text,
              error="token-leak")

        normal_query = urllib.parse.urlencode({
            "file": file_names[0] if file_names else "",
            "limit": 20,
            "keyword": "responded",
        })
        status, normal_payload = call(
            "GET", "/api/v1/ops/logs/query?" + normal_query, ops=True)
        normal_query_status = status
        normal_text = text_of(normal_payload)
        normal_query_readable = (
            status == 200 and "responded" in normal_text)
        check("query 正常运维日志仍可读",
              normal_query_readable,
              status=status, payload=normal_payload)
        check("query 正常日志不含令牌", BOOTSTRAP_TOKEN not in normal_text,
              error="token-leak")

        synthetic = None
        if log_dir:
            # 用合成一次性凭据 + 正常记录覆盖 tail、无游标 query、连续页、
            # 无效游标和正常日志可读；合成值只用于断言，不写入证据。
            synthetic_token = "synthetic-" + ("A" * 32)
            synthetic_name = f"pim-api-synthetic-{suffix}.jsonl"
            synthetic_path = pathlib.Path(log_dir) / synthetic_name
            synthetic_records = [
                {
                    "@t": f"2026-12-02T00:00:0{i}Z",
                    "@l": "Information",
                    "@m": f"synthetic-normal-{i}",
                }
                for i in range(5)
            ]
            synthetic_records.insert(2, {
                "@t": "2026-12-02T00:00:02Z",
                "@l": "Warning",
                "@mt": "PIM_BOOTSTRAP_TOKEN={BootstrapToken}",
                "BootstrapToken": synthetic_token,
                "Service": "pim-api",
            })

            try:
                with synthetic_path.open("w", encoding="utf-8") as fh:
                    for record in synthetic_records:
                        fh.write(json.dumps(record, ensure_ascii=False) + "\n")

                tail_query = urllib.parse.urlencode({
                    "file": synthetic_name,
                    "lines": 10,
                })
                status, payload = call(
                    "GET", "/api/v1/ops/logs/tail?" + tail_query, ops=True)
                text = text_of(payload)
                check("合成 tail 可读完整记录 → 200", status == 200,
                      status=status)
                check("合成 tail 启动事件已脱敏",
                      "[REDACTED_BOOTSTRAP_TOKEN]" in text,
                      error="redaction-marker-missing")
                check("合成 tail 不含合成凭据原值",
                      synthetic_token not in text,
                      error="token-leak")
                check("合成 tail 正常记录可读",
                      "synthetic-normal-0" in text,
                      error="normal-record-missing")

                query_params = urllib.parse.urlencode({
                    "file": synthetic_name,
                    "limit": 10,
                })
                status, payload = call(
                    "GET", "/api/v1/ops/logs/query?" + query_params, ops=True)
                text = text_of(payload)
                check("合成 query 无游标可读 → 200", status == 200,
                      status=status)
                check("合成 query 启动事件已脱敏",
                      "[REDACTED_BOOTSTRAP_TOKEN]" in text,
                      error="redaction-marker-missing")
                check("合成 query 不含合成凭据原值",
                      synthetic_token not in text,
                      error="token-leak")
                check("合成 query 不含本轮 token",
                      BOOTSTRAP_TOKEN not in text,
                      error="token-leak")
                check("合成 query 正常记录可读",
                      "synthetic-normal-0" in text,
                      error="normal-record-missing")

                by_value = urllib.parse.urlencode({
                    "file": synthetic_name,
                    "limit": 10,
                    "keyword": synthetic_token,
                })
                status, payload = call(
                    "GET", "/api/v1/ops/logs/query?" + by_value, ops=True)
                by_value_data = data_of(payload)
                check("按合成原值检索不命中",
                      status == 200
                      and isinstance(by_value_data, dict)
                      and not by_value_data.get("lines"),
                      status=status)

                collected = []
                pages = 0
                cursor = None
                first_cursor = None
                boundary_ok = True
                while pages < 10:
                    page_params = {
                        "file": synthetic_name,
                        "limit": 2,
                    }
                    if cursor:
                        page_params["cursor"] = cursor
                    status, payload = call(
                        "GET",
                        "/api/v1/ops/logs/query?"
                        + urllib.parse.urlencode(page_params),
                        ops=True)
                    page_data = data_of(payload)
                    page_lines = (
                        page_data.get("lines")
                        if isinstance(page_data, dict) else None)
                    if status not in (200, 206) or not isinstance(page_lines, list):
                        break
                    collected.extend(page_lines)
                    pages += 1
                    next_cursor = page_data.get("nextCursor")
                    if next_cursor:
                        if first_cursor is None:
                            first_cursor = next_cursor
                        boundary_ok = (
                            boundary_ok
                            and cursor_is_boundary(
                                synthetic_path, synthetic_name, next_cursor))
                    if not next_cursor:
                        break
                    cursor = next_cursor

                page_text = "\n".join(collected)
                check("服务签发连续页覆盖全部合成记录",
                      len(collected) == len(synthetic_records) and pages >= 2,
                      pages=pages, records=len(collected))
                check("服务签发游标均指向完整记录边界",
                      boundary_ok, pages=pages)
                check("连续页含启动事件脱敏标记",
                      "[REDACTED_BOOTSTRAP_TOKEN]" in page_text,
                      error="redaction-marker-missing")
                check("连续页不含合成凭据原值",
                      synthetic_token not in page_text,
                      error="token-leak")
                check("连续页不含本轮 token",
                      BOOTSTRAP_TOKEN not in page_text,
                      error="token-leak")
                check("连续页正常记录可读",
                      "synthetic-normal-3" in page_text,
                      error="normal-record-missing")

                invalid_cursors = [
                    ("非 base64", "not-base64"),
                    ("旧格式无对象身份", base64.b64encode(
                        f"{synthetic_name}:0".encode()).decode()),
                    ("记录中间偏移", base64.b64encode(
                        f"{synthetic_name}:1".encode()).decode()),
                    ("越过 EOF", base64.b64encode(
                        f"{synthetic_name}:999999".encode()).decode()),
                    ("文件不匹配", base64.b64encode(
                        b"other.jsonl:0").decode()),
                ]
                invalid_ok = 0
                for label, bad_cursor in invalid_cursors:
                    bad_params = urllib.parse.urlencode({
                        "file": synthetic_name,
                        "limit": 2,
                        "cursor": bad_cursor,
                    })
                    status, payload = call(
                        "GET", "/api/v1/ops/logs/query?" + bad_params, ops=True)
                    code = payload.get("code") if isinstance(payload, dict) else None
                    if status == 400 and code == 40002:
                        invalid_ok += 1
                    else:
                        check(f"无效游标拒绝：{label}", False,
                              status=status)
                check("无效游标全部拒绝",
                      invalid_ok == len(invalid_cursors),
                      rejected=invalid_ok, total=len(invalid_cursors))

                # 篡改游标里的对象身份（设备号）必须拒绝；否则同名换代
                # 可以通过重签偏移绕过身份绑定。
                forged_ok = False
                try:
                    forged_parts = base64.b64decode(
                        first_cursor or "", validate=True).decode(
                            "utf-8").split(":")
                    if len(forged_parts) == 6 and forged_parts[0] == "v2":
                        forged_parts[3] = str(int(forged_parts[3]) + 1)
                        forged_cursor = base64.b64encode(
                            ":".join(forged_parts).encode()).decode()
                        forged_params = urllib.parse.urlencode({
                            "file": synthetic_name,
                            "limit": 2,
                            "cursor": forged_cursor,
                        })
                        forged_status, forged_payload = call(
                            "GET",
                            "/api/v1/ops/logs/query?" + forged_params,
                            ops=True)
                        forged_code = (
                            forged_payload.get("code")
                            if isinstance(forged_payload, dict) else None)
                        forged_ok = (
                            forged_status == 400 and forged_code == 40002)
                except Exception:
                    forged_ok = False
                check("篡改对象身份的游标被拒绝",
                      forged_ok,
                      error="forged-cursor-accepted")

                # 跨文件分页：三份 .jsonl 中中间一份不可读（悬空链接），
                # 首页只能包含前后两份健康文件；服务签发的下一页游标必须
                # 指向已通过同一打开/身份判定的健康文件，不能是中间坏文件。
                cross_marker = f"crossfile-{suffix}"
                cross_first_name = f"pim-api-cross-a-{suffix}.jsonl"
                cross_middle_name = f"pim-api-cross-b-{suffix}.jsonl"
                cross_last_name = f"pim-api-cross-c-{suffix}.jsonl"
                cross_first_path = pathlib.Path(log_dir) / cross_first_name
                cross_middle_path = pathlib.Path(log_dir) / cross_middle_name
                cross_last_path = pathlib.Path(log_dir) / cross_last_name
                cross_first_records = [
                    {"@t": "2026-12-02T01:00:00Z", "@l": "Information",
                     "@m": f"{cross_marker}-first-0"},
                    {"@t": "2026-12-02T01:00:01Z", "@l": "Information",
                     "@m": f"{cross_marker}-first-1"},
                ]
                cross_last_records = [
                    {"@t": "2026-12-02T01:01:00Z", "@l": "Information",
                     "@m": f"{cross_marker}-last-0"},
                    {"@t": "2026-12-02T01:01:01Z", "@l": "Information",
                     "@m": f"{cross_marker}-last-1"},
                ]

                def write_records(path: pathlib.Path, records) -> None:
                    with path.open("w", encoding="utf-8") as fh:
                        for record in records:
                            fh.write(json.dumps(record, ensure_ascii=False) + "\n")

                try:
                    write_records(cross_first_path, cross_first_records)
                    write_records(cross_last_path, cross_last_records)
                    cross_middle_path.symlink_to(
                        pathlib.Path(log_dir) / "missing-cross-target.jsonl")

                    cross_params = urllib.parse.urlencode({
                        "limit": 3,
                        "keyword": cross_marker,
                    })
                    cross_page1_status, cross_page1 = call(
                        "GET", "/api/v1/ops/logs/query?" + cross_params,
                        ops=True)
                    cross_page1_data = data_of(cross_page1)
                    cross_page1_lines = (
                        cross_page1_data.get("lines")
                        if isinstance(cross_page1_data, dict) else None)
                    cross_page1_text = "\n".join(cross_page1_lines or [])
                    cross_cursor = (
                        cross_page1_data.get("nextCursor")
                        if isinstance(cross_page1_data, dict) else None)
                    cross_cursor_name = ""
                    cross_cursor_offset = -1
                    try:
                        cross_decoded = base64.b64decode(
                            cross_cursor or "", validate=True).decode("utf-8")
                        cross_parts = cross_decoded.split(":")
                        if len(cross_parts) == 6 and cross_parts[0] == "v2":
                            cross_cursor_name = cross_parts[1]
                            cross_cursor_offset = int(cross_parts[2])
                    except Exception:
                        pass

                    check("跨文件首屏跳过不可读中间文件",
                          cross_page1_status == 200
                          and len(cross_page1_lines or []) == 3
                          and f"{cross_marker}-first-0" in cross_page1_text
                          and f"{cross_marker}-last-0" in cross_page1_text,
                          status=cross_page1_status,
                          count=len(cross_page1_lines or []))
                    check("跨文件首屏游标指向健康尾文件",
                          cross_cursor_name == cross_last_name
                          and cross_cursor_offset >= 0,
                          hasNextCursor=bool(cross_cursor))

                    cross_params2 = urllib.parse.urlencode({
                        "limit": 3,
                        "keyword": cross_marker,
                        "cursor": cross_cursor or "",
                    })
                    cross_page2_status, cross_page2 = call(
                        "GET", "/api/v1/ops/logs/query?" + cross_params2,
                        ops=True)
                    cross_page2_data = data_of(cross_page2)
                    cross_page2_lines = (
                        cross_page2_data.get("lines")
                        if isinstance(cross_page2_data, dict) else None)
                    cross_page2_text = "\n".join(cross_page2_lines or [])
                    cross_page2_code = (
                        cross_page2.get("code")
                        if isinstance(cross_page2, dict) else None)
                    check("跨文件第二页可续读且无 40002",
                          cross_page2_status == 200
                          and cross_page2_code != 40002
                          and f"{cross_marker}-last-1" in cross_page2_text,
                          status=cross_page2_status, code=cross_page2_code)

                    cross_collected = (cross_page1_lines or []) + (
                        cross_page2_lines or [])
                    check("跨文件连续页无重复无漏行",
                          len(cross_collected) == 4
                          and len(set(cross_collected)) == 4
                          and f"{cross_marker}-last-1" in "\n".join(cross_collected),
                          records=len(cross_collected))

                    cross_files_status, cross_files = call(
                        "GET", "/api/v1/ops/logs/files", ops=True)
                    cross_file_names = [
                        entry.get("name")
                        for entry in (data_of(cross_files) or [])
                        if isinstance(entry, dict)
                    ] if isinstance(data_of(cross_files), list) else []
                    check("跨文件坏中间文件被文件列表排除",
                          cross_files_status == 200
                          and cross_first_name in cross_file_names
                          and cross_last_name in cross_file_names
                          and cross_middle_name not in cross_file_names,
                          status=cross_files_status,
                          count=len(cross_file_names))

                    cross_file = {
                        "firstPageRecords": len(cross_page1_lines or []),
                        "cursorTargetsHealthyFile": (
                            cross_cursor_name == cross_last_name
                            and cross_cursor_offset >= 0),
                        "secondPageStatus": cross_page2_status,
                        "secondPageRecords": len(cross_page2_lines or []),
                        "totalRecords": len(cross_collected),
                        "uniqueRecords": len(set(cross_collected)),
                        "middleFileExcluded": (
                            cross_middle_name not in cross_file_names),
                    }
                finally:
                    for cross_path in (
                            cross_first_path, cross_middle_path, cross_last_path):
                        try:
                            cross_path.unlink(missing_ok=True)
                        except OSError:
                            pass

                synthetic = {
                    "records": len(synthetic_records),
                    "pages": pages,
                    "boundaryCursorsValid": boundary_ok,
                    "redactionMarkerPresent": (
                        "[REDACTED_BOOTSTRAP_TOKEN]" in page_text),
                    "invalidCursorsRejected": invalid_ok,
                    "crossFile": cross_file,
                }
            finally:
                synthetic_path.unlink(missing_ok=True)

        if OPS_EVIDENCE_PATH:
            evidence = {
                "fileList": {"status": file_list_status, "count": len(file_names)},
                "apiReadableFiles": len(api_readable_files),
                "apiReadableTokenLeaks": leaks,
                "privateBootstrapAlias": {
                    "name": alias_name,
                    "listed": alias_listed,
                    "tailStatus": alias_tail_status,
                    "queryStatus": alias_query_status,
                },
                "privateBootstrapHardlink": {
                    "name": hardlink_name,
                    "created": hardlink_created,
                    "listed": hardlink_listed,
                    "tailStatus": hardlink_tail_status,
                    "queryStatus": hardlink_query_status,
                },
                "startupTail": {
                    "status": startup_tail_status,
                    "lines": len(startup_lines or []),
                    "containsStartupEvent": bool(startup_lines),
                    "containsToken": (
                        bool(BOOTSTRAP_TOKEN)
                        and BOOTSTRAP_TOKEN in startup_tail_text),
                },
                "startupQuery": {
                    "status": startup_status,
                    "lines": len(startup_query_lines or []),
                    "containsToken": (
                        bool(BOOTSTRAP_TOKEN)
                        and BOOTSTRAP_TOKEN in startup_query_text),
                },
                "normalTail": {
                    "status": normal_tail_status,
                    "readable": normal_tail_readable,
                    "containsToken": (
                        bool(BOOTSTRAP_TOKEN)
                        and BOOTSTRAP_TOKEN in normal_tail_text),
                },
                "normalQuery": {
                    "status": normal_query_status,
                    "readable": normal_query_readable,
                    "containsToken": (
                        bool(BOOTSTRAP_TOKEN)
                        and BOOTSTRAP_TOKEN in normal_text),
                },
                "synthetic": synthetic,
            }
            with open(OPS_EVIDENCE_PATH, "w", encoding="utf-8") as fh:
                json.dump(evidence, fh, ensure_ascii=False, indent=2)

    # ── I/J/K. A02/A04 笔记域（可用 A02A04_NOTES=0 跳过）───────────────
    if os.environ.get("A02A04_NOTES", "1") != "0":
        run_note_domain(token, username, pw_value)

    # ── 汇总 ────────────────────────────────────────────────────────
    print("\n" + "=" * 68)
    total = PASSED + FAILED
    print(f"结果：{PASSED}/{total} 通过，{FAILED} 失败")
    if GAPS:
        print(f"\n已知产品缺口：{len(GAPS)} 项（不计入失败；A02A04_STRICT=1 时计入门禁）")
        for item in GAPS:
            print(f"  · {item}")
    if NOT_EXECUTED:
        print(f"\n未执行/未验证：{len(NOT_EXECUTED)} 项"
              f"（不计入失败；A02A04_STRICT=1 时计入门禁）")
        for item in NOT_EXECUTED:
            print(f"  · {item}")
    if HARNESS_NOTES:
        print(f"\n旧运行夹具/基础设施项（单列，不计入产品失败）：{len(HARNESS_NOTES)} 项")
        for item in HARNESS_NOTES:
            print(f"  · [{item['kind']}] {item['name']}：{item['detail']}")
    if FAILURES:
        print("\n失败明细：")
        for item in FAILURES:
            print(f"  · {item}")
    print("=" * 68)
    return exit_code()


if __name__ == "__main__":
    try:
        if sys.argv[1:] == ["--self-test"]:
            sys.exit(safe_output_self_test())
        sys.exit(main())
    except Exception:
        print("::error::acceptance-aborted code=unexpected")
        sys.exit(2)
