#!/usr/bin/env python3
"""Publish and recognize a materialOnly photo plus handwriting card for Web QA.

The fixture uses the job-local API and the loopback fake vision model exactly like
note-transcript-browser-fixture.py. It only creates synthetic note material; the
returned evidence carries IDs and digests, never credentials.
"""

import importlib.util
import json
from pathlib import Path
import sys
import time
import uuid


spec = importlib.util.spec_from_file_location(
    "processing_clock", Path(__file__).with_name("note-processing-clock-probe.py"))
probe = importlib.util.module_from_spec(spec)
spec.loader.exec_module(probe)

CREATED = probe.api.utc_ms(2026, 11, 22)
UPDATED = probe.api.utc_ms(2026, 11, 23)
PACKAGED = probe.api.utc_ms(2026, 11, 24)
PHOTO_TERM = "R27"
INK_TERM = "林岚"


def build_material_only_package(note_id, note, version_id):
    note_text = probe.api.compact(note)
    input_json = (
        '{"schemaVersion":1,"id":"' + str(version_id)
        + '","createdAtMillis":' + str(PACKAGED) + ',"note":' + note_text
        + ',"recordings":[]}'
    )
    document_parts = []
    files = []
    file_bytes = {}
    photo_identity = None
    ink_identity = None
    for block in note["blocks"]:
        if block["kind"] == "markdown":
            document_parts.append(block["text"])
        elif block["kind"] == "photo":
            photo_path = f"assets/{block['assetId']}.png"
            photo_identity = {
                "blockId": block["id"],
                "assetId": block["assetId"],
                "path": photo_path,
                "sha256": probe.api.sha256_hex(probe.api.PNG_1X1),
            }
            files.append({
                "path": photo_path,
                "kind": "Photo",
                "sha256": photo_identity["sha256"],
                "sizeBytes": len(probe.api.PNG_1X1),
                "blockId": block["id"],
            })
            file_bytes[photo_path] = probe.api.PNG_1X1
            if block.get("placement") != "materialOnly":
                document_parts.append(f"![照片]({photo_path})")
        elif block["kind"] == "ink":
            ink_text = probe.api.compact(block["ink"])
            ink_path = f"assets/{block['id']}-{probe.api.sha256_hex(ink_text.encode())}.png"
            document_parts.append(
                f"![手写卡片]({ink_path})\n"
                "<!-- 可编辑笔迹、身份和尺寸保存在同包 note.json 中 -->")
            ink_identity = {
                "blockId": block["id"],
                "path": ink_path,
                "sha256": probe.api.sha256_hex(probe.api.PNG_1X1),
            }
            files.append({
                "path": ink_path,
                "kind": "InkPreview",
                "sha256": ink_identity["sha256"],
                "sizeBytes": len(probe.api.PNG_1X1),
                "blockId": block["id"],
            })
            file_bytes[ink_path] = probe.api.PNG_1X1
        else:
            raise ValueError(f"unsupported block kind {block['kind']}")

    document = "\n\n".join(document_parts).encode("utf-8")
    note_raw = note_text.encode("utf-8")
    file_bytes["note.json"] = note_raw
    file_bytes["document.md"] = document
    files = [
        {
            "path": "note.json",
            "kind": "Document",
            "sha256": probe.api.sha256_hex(note_raw),
            "sizeBytes": len(note_raw),
        },
        {
            "path": "document.md",
            "kind": "Markdown",
            "sha256": probe.api.sha256_hex(document),
            "sizeBytes": len(document),
        },
        *files,
    ]
    manifest = {
        "schemaVersion": 1,
        "versionId": str(version_id),
        "noteId": str(note_id),
        "revision": note["revision"],
        "inputSha256": probe.api.sha256_hex(input_json.encode()),
        "files": files,
    }
    return {
        "versionId": str(version_id),
        "noteId": str(note_id),
        "baseVersionId": None,
        "inputJson": input_json,
        "manifestJson": probe.api.compact(manifest),
        "fileBytes": file_bytes,
        "document": document.decode("utf-8"),
        "photo": photo_identity,
        "ink": ink_identity,
    }


def source_location(token, note_id, query, field):
    status, result, _ = probe.api.search_notes(
        token, query, match="all", note_fields="body")
    items = result.get("items") or []
    matches = [item for item in items if item.get("id") == note_id]
    probe.require(status == 200 and len(matches) == 1,
                  f"Search {query!r} did not return exactly the material note")
    locations = [item for item in matches[0].get("fieldLocations") or []
                 if item.get("field") == field]
    probe.require(len(locations) == 1,
                  f"Search {query!r} did not return exactly one {field} location")
    return matches[0], locations[0]


def ensure_configured(token):
    """Reuse the settings the transcript fixture already created in this job."""
    settings = probe.request("GET", probe.MODEL_SETTINGS, token)
    if (settings.get("enabled") and settings.get("textModelId")
            and settings.get("visionModelId") and settings.get("transcriptionModelId")):
        return
    probe.configure(token)


def create_fixture(token):
    probe.require(probe.api.BASE.startswith("http://127.0.0.1"),
                  "The material fixture requires the job-local API")
    probe.require(probe.read_upstream("/health")["status"] == "ok",
                  "The material fixture requires the job-local model")
    ensure_configured(token)

    note_id = str(uuid.uuid4())
    version_id = str(uuid.uuid4())
    photo_block_id = str(uuid.uuid4())
    photo_asset_id = str(uuid.uuid4())
    ink_block_id = str(uuid.uuid4())
    note = {
        "schemaVersion": 1,
        "id": note_id,
        "revision": 1,
        "title": f"甲·材料只放卡片 {note_id[:8]}",
        "createdAtMillis": CREATED,
        "updatedAtMillis": UPDATED,
        "blocks": [
            {
                "id": str(uuid.uuid4()),
                "kind": "markdown",
                "text": "材料篇正文保持原样，图片文字与手写文字只从材料卡定位。",
            },
            {
                "id": photo_block_id,
                "kind": "photo",
                "assetId": photo_asset_id,
                "mimeType": "image/png",
                "sha256": probe.api.sha256_hex(probe.api.PNG_1X1),
                "placement": "materialOnly",
            },
            {
                "id": ink_block_id,
                "kind": "ink",
                "ink": {
                    "width": 400,
                    "height": 300,
                    "strokes": [{
                        "points": [{"x": 10, "y": 10}, {"x": 120, "y": 90}],
                    }],
                },
            },
        ],
    }
    package = build_material_only_package(note_id, note, version_id)
    probe.require("assets/" + photo_asset_id + ".png" not in package["document"],
                  "materialOnly photo must not be linked from document.md")
    status, payload, stage = probe.api.publish_note_version(token, package)
    probe.require(status == 200,
                  f"Material upload {stage}: {probe.response_error(status, payload, {})}")

    started = probe.request("POST", probe.PROCESSING + "/start", token, {
        "noteId": note_id,
        "versionId": version_id,
    })
    probe.require(started["noteId"] == note_id and started["versionId"] == version_id,
                  "Processing did not accept the material note and version")
    deadline = time.monotonic() + 120
    while True:
        done = probe.request(
            "GET", f"{probe.PROCESSING}/{started['processingId']}", token)
        if done["state"] in ("Completed", "NeedsAttention") or time.monotonic() >= deadline:
            break
        time.sleep(2)
    derived_state = (done.get("derived") or {}).get("state")
    probe.require(done["state"] == "Completed" and derived_state == "Succeeded",
                  f"Material fixture processing {done['state']} / derived {derived_state}")

    task_id = done["derived"]["taskId"]
    receipt = probe.request("GET", f"{probe.DERIVED_TASKS}/{task_id}/receipt", token)
    sources = {source["kind"]: source for source in receipt["sources"]
               if source["kind"] in ("Photo", "InkPreview")}
    probe.require(receipt["taskId"] == task_id
                  and receipt["noteId"] == note_id
                  and receipt["sourceVersionId"] == version_id
                  and set(sources) == {"Photo", "InkPreview"}
                  and len(receipt["batches"]) == 1,
                  "Derived receipt did not bind both material cards to this version")
    batch = receipt["batches"][0]
    evidence_id = batch["binding"]["aiCallLogId"]
    probe.require(batch["plannedImages"] == batch["actualImages"] == 2
                  and batch["binding"]["verified"] and evidence_id,
                  "Derived receipt did not verify the two-card vision call")

    photo_item, photo_location = source_location(token, note_id, PHOTO_TERM, "image")
    ink_item, ink_location = source_location(token, note_id, INK_TERM, "handwriting")
    expected = {
        "image": photo_location,
        "handwriting": ink_location,
    }
    material_blocks = {
        "image": photo_block_id,
        "handwriting": ink_block_id,
    }
    for field, location in expected.items():
        excerpt_matches = (
            PHOTO_TERM in (location.get("excerpt") or "")
            if field == "image"
            else INK_TERM in (location.get("excerpt") or "")
        )
        probe.require(
            location.get("versionId") == version_id
            and location.get("taskId") == task_id
            and location.get("evidenceId") == evidence_id
            and location.get("sourceId") == f"{field}:{material_blocks[field]}"
            and location.get("pending") is False
            and excerpt_matches,
            f"{field} location does not identify the exact card and evidence",
        )
    return {
        "noteId": note_id,
        "versionId": version_id,
        "title": note["title"],
        "body": note["blocks"][0]["text"],
        "processingId": started["processingId"],
        "taskId": task_id,
        "evidenceId": evidence_id,
        "modelUpstream": "loopback fake vision",
        "photo": {
            "term": PHOTO_TERM,
            "blockId": photo_block_id,
            "assetId": photo_asset_id,
            "path": package["photo"]["path"],
            "sha256": package["photo"]["sha256"],
            "sourceId": f"image:{photo_block_id}",
            "excerpt": photo_location.get("excerpt"),
            "index": photo_location.get("index"),
        },
        "ink": {
            "term": INK_TERM,
            "blockId": ink_block_id,
            "path": package["ink"]["path"],
            "sha256": package["ink"]["sha256"],
            "sourceId": f"handwriting:{ink_block_id}",
            "excerpt": ink_location.get("excerpt"),
            "index": ink_location.get("index"),
        },
        "document": {
            "sha256": probe.api.sha256_hex(package["document"].encode()),
            "text": package["document"],
        },
        "locations": {
            "image": photo_item["fieldLocations"],
            "handwriting": ink_item["fieldLocations"],
        },
        "documentHasPhotoLink": package["photo"]["path"] in package["document"],
        "documentHasInkLink": package["ink"]["path"] in package["document"],
    }


if __name__ == "__main__":
    try:
        print(json.dumps(create_fixture(json.load(sys.stdin)["access"]), ensure_ascii=False))
    except (KeyError, OSError, ValueError) as error:
        print(str(error), file=sys.stderr)
        sys.exit(1)
