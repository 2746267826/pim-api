#!/usr/bin/env python3
"""Exercise e139 upload recovery and processing on the disposable acceptance API."""

import base64
from datetime import datetime
import importlib.util
import io
import json
import os
from pathlib import Path
import subprocess
import sys
import time
from urllib.error import URLError
from urllib.parse import urlsplit
from urllib.request import Request, urlopen
import uuid
from zipfile import BadZipFile, ZipFile


HERE = Path(__file__).resolve().parent
spec = importlib.util.spec_from_file_location("api_acceptance", HERE / "api-acceptance.py")
api = importlib.util.module_from_spec(spec)
spec.loader.exec_module(api)

UPSTREAM = "http://127.0.0.1:55999"
PROCESSING = "/api/v1/native-notes/processing"
VERSIONS = "/api/v1/native-notes/versions"
ASR_TASKS = "/api/v1/native-notes/asr-tasks"
DERIVED_TASKS = "/api/v1/native-notes/derived-tasks"
ROUTING = "/api/v1/native-notes/asr-routing/config"
MODEL_SETTINGS = "/api/v1/ai/model-settings"
CREATED = api.utc_ms(2026, 10, 1)
EDITED = api.utc_ms(2026, 11, 20)
PACKAGED = api.utc_ms(2026, 11, 22)
WPF_FIXTURE = HERE / "fixtures" / "wpf-note-photo.json"
RESUMED_TITLE = "甲·正文定位"
RESUMED_COMPARISON_TITLE = "甲·材料定位"
RESUMED_QUERY = "梯度"
RESUMED_SAVED = api.utc_ms(2026, 11, 21)
RESUMED_PACKAGED = api.utc_ms(2026, 11, 20, 22)


def upload_identity(upload):
    return {key: upload[key] for key in (
        "noteId", "versionId", "currentVersionId", "isCurrent", "phase", "createdAt",
    )}


def require(condition, reason):
    if not condition:
        raise ValueError(reason)


def response_error(status, payload, headers):
    body = payload if isinstance(payload, dict) else {}
    return {"status": status, "code": body.get("code"),
            "correlationId": next((value for name, value in headers.items()
                                   if name.lower() == "x-correlation-id"),
                                  body.get("correlationId"))}


def request(method, path, token=None, body=None):
    status, payload, headers = api.call_full(method, path, token=token, body=body)
    error = response_error(status, payload, headers)
    require(status == 200, f"{method} {path} {error}")
    return api.data_of(payload)


def read_upstream(path):
    with urlopen(UPSTREAM + path, timeout=2) as response:
        return json.load(response)


def wait_for_upstream(process):
    for _ in range(50):
        require(process.poll() is None, "Loopback model process exited during startup")
        try:
            if read_upstream("/health")["status"] == "ok":
                return
        except (URLError, TimeoutError):
            time.sleep(0.2)
    raise ValueError("Loopback model did not become ready")


def add_model(token, model, capabilities, **options):
    return request("POST", "/api/v1/ai/models", token, {
        "name": model, "model": model, "baseUrl": UPSTREAM + "/v1/", "enabled": True,
        "capabilities": capabilities, "timeoutSeconds": 30, "maxOutputTokens": 1024,
        "apiKey": uuid.uuid4().hex, **options,
    })["id"]


def configure(token):
    text = add_model(token, "e139-acceptance-text", ["Text", "Vision"])
    asr = add_model(token, "mimo-v2.5-asr", ["Transcription"], asrPresetId="mimo-asr")
    settings = request("GET", MODEL_SETTINGS, token)
    request("PUT", MODEL_SETTINGS, token, {
        "expectedRevision": settings["revision"], "enabled": True,
        "textModelId": text, "visionModelId": text, "noteOrganizationModelId": text,
        "transcriptionModelId": asr,
    })
    preferences = request("GET", PROCESSING + "/preferences", token)
    request("PUT", PROCESSING + "/preferences", token, {
        "expectedRevision": preferences["revision"], "autoProcessingEnabled": False,
    })
    routing = request("GET", ROUTING, token)
    request("PUT", ROUTING, token, {
        "expectedRevision": routing["revision"], "defaultRoute": "cloud-asr",
        "cloudModelId": asr, "consentVersion": "e139-acceptance-loopback",
    })
    return {"textModelId": text, "asrModelId": asr}


def read_note(token, note_id, query):
    current = request("GET", f"/api/v1/native-notes/{note_id}/current", token)
    source = json.loads(current["inputJson"])
    return {
        "upload": upload_identity(current["upload"]),
        "revision": source["note"]["revision"],
        "packageCreatedAt": source["createdAtMillis"],
        "inputSha256": api.sha256_hex(current["inputJson"].encode()),
        "manifestSha256": api.sha256_hex(current["manifestJson"].encode()),
        "clocks": api.clock_snapshot(token, note_id, query),
    }


def check_note(observed, package, stage):
    version_id = package["versionId"]
    source = json.loads(package["inputJson"])
    note = source["note"]
    upload = observed["upload"]
    require(upload["noteId"] == package["noteId"] and
            upload["versionId"] == upload["currentVersionId"] == version_id and
            upload["isCurrent"] and upload["phase"] == "Uploaded",
            f"{stage}: /current did not return the frozen version")
    require(observed["revision"] == note["revision"] and
            observed["packageCreatedAt"] == source["createdAtMillis"] and
            observed["inputSha256"] == api.sha256_hex(package["inputJson"].encode()) and
            observed["manifestSha256"] == api.sha256_hex(package["manifestJson"].encode()),
            f"{stage}: frozen revision or digests differ")
    require(datetime.fromisoformat(upload["createdAt"]).timestamp() * 1000 > source["createdAtMillis"],
            f"{stage}: service acceptance must be later than the offline package")
    rows = [(row, "lastModifiedAt") for row in observed["clocks"]["list"].values()]
    rows.append((observed["clocks"]["search"], "updatedAt"))
    for row, field in rows:
        require(row["status"] == 200 and row["noteId"] == package["noteId"] and
                row.get("currentVersionId", version_id) == version_id and
                api.same_instant(row["createdAt"], note["createdAtMillis"]) and
                api.same_instant(row[field], note["updatedAtMillis"]),
                f"{stage}: {field} readback differs: {row}")


def read_artifact(token, artifact, derived, package, source):
    path = f"/api/v1/native-notes/derived-artifacts/{artifact['artifactId']}"
    detail = request("GET", path, token)
    versions = [item for item in detail["versions"] if item["generationTaskId"] == derived["taskId"]]
    require(detail["noteId"] == package["noteId"] and len(versions) == 1,
            f"{artifact['kind']} has no unique version for this processing task")
    version_id = versions[0]["versionId"]
    version = request("GET", f"{path}/versions/{version_id}", token)
    require(version["artifactId"] == artifact["artifactId"] and version["versionId"] == version_id and
            version["kind"] == artifact["kind"] and version["author"] == "Model" and
            version["sourceVersionId"] == package["versionId"] and
            version["generationTaskId"] == derived["taskId"] and
            version["inputSha256"] == source["inputSha256"] and
            version["manifestSha256"] == source["manifestSha256"] and
            version["contentMarkdown"] and
            version["contentSha256"] == api.sha256_hex(version["contentMarkdown"].encode()),
            f"{artifact['kind']} was not read back from this processing task and source")
    return {"headRevision": detail["revision"], "headVersionId": detail["headVersionId"],
            **{key: version[key] for key in (
                "artifactId", "versionId", "kind", "sourceVersionId", "generationTaskId",
                "sourceCompleteRecordVersionId", "contentSha256", "inputSha256",
                "manifestSha256", "createdAt",
            )}}


def check_search_hit(token, note_id, query, field, edited_at):
    status, row = api.search_row_for(token, query, note_id)
    locations = (row or {}).get("fieldLocations") or []
    require(status == 200 and row and any(location["field"] == field for location in locations) and
            api.same_instant(row["updatedAt"], edited_at),
            f"Search did not read {field} with the frozen edit time: HTTP {status}")
    return {key: row[key] for key in ("id", "fieldLocations", "updatedAt")}


def publish_with_resume(token, package, evidence, *, material_kind="AudioChunk", part_count=2):
    version_id = package["versionId"]
    note_id = package["noteId"]
    version_path = f"{VERSIONS}/{version_id}"
    begin = {key: package[key] for key in (
        "versionId", "noteId", "baseVersionId", "inputJson", "manifestJson",
    )}
    begin["storageConsent"] = True

    def put_part(file, part, *, invalid_digest=False):
        raw = package["fileBytes"][file["path"]]
        piece = raw[part * api.NOTE_PART_SIZE:(part + 1) * api.NOTE_PART_SIZE]
        sha = api.sha256_hex(piece if not invalid_digest else piece + b"\0")
        path = f"{version_path}/files/{file['index']}/parts/{part}?sha256={sha}"
        status, payload, headers = api.call_full("PUT", path, token=token, raw=piece)
        receipt = response_error(status, payload, headers)
        if invalid_digest:
            require(status == 400 and receipt["code"] == 40001 and receipt["correlationId"],
                    f"Bad part digest returned {receipt}")
        else:
            require(status == 200 and receipt["code"] == 0 and api.data_of(payload) == "分块已保存",
                    f"PUT {path} {receipt}")
        return {"fileIndex": file["index"], "partIndex": part, "sha256": sha, **receipt}

    def uploaded_parts(version):
        return [{"fileIndex": file["index"], "partIndex": part}
                for file in version["files"] for part in file["uploadedParts"]]

    started = request("POST", VERSIONS, token, begin)
    require(started["noteId"] == note_id and started["versionId"] == version_id and
            started["phase"] == "Uploading" and not started["isCurrent"],
            "Initial upload did not reserve the exact frozen version")
    candidates = [file for file in started["files"] if file["kind"] == material_kind]
    require(len(candidates) == 1 and candidates[0]["partCount"] == part_count and
            not any(file["uploadedParts"] for file in started["files"]),
            f"Expected a fresh upload with one {material_kind} file of {part_count} parts")
    all_parts = [(file, part) for file in started["files"] for part in range(file["partCount"])]
    # The Windows photo flow closes with the document saved and the photo part still missing.
    partial = ([(file, part) for file, part in all_parts if file["kind"] != "Photo"]
               if material_kind == "Photo" else [(candidates[0], 0)])
    acknowledgements = evidence["initialParts"] = [put_part(file, part) for file, part in partial]
    evidence["firstPart"] = acknowledgements[0]
    expected_parts = [{"fileIndex": file["index"], "partIndex": part} for file, part in partial]
    evidence["acceptanceAt"] = started["createdAt"]
    saved = request("GET", version_path, token)["upload"]
    evidence["uploadedPartsAfterFirstPut"] = uploaded_parts(saved)
    require(saved["versionId"] == version_id and saved["noteId"] == note_id and
            saved["phase"] == "Uploading" and not saved["isCurrent"] and
            evidence["uploadedPartsAfterFirstPut"] == expected_parts,
            "Version detail did not read back the acknowledged part in the uploading version")

    incomplete = api.call_full("POST", f"{version_path}/complete", token=token)
    evidence["incompleteComplete"] = response_error(*incomplete)
    current = api.call_full("GET", f"/api/v1/native-notes/{note_id}/current", token=token)
    current_receipt = evidence["currentWhileIncomplete"] = response_error(*current)
    require(evidence["incompleteComplete"]["status"] == 409 and
            evidence["incompleteComplete"]["code"] == 40901 and
            evidence["incompleteComplete"]["correlationId"],
            "Incomplete material did not retain an identifiable failure receipt")
    if package["baseVersionId"] is None:
        require(current_receipt["status"] == 404 and current_receipt["code"] == 40401,
                "Partial upload unexpectedly appeared as the current note")
    else:
        require(current_receipt["status"] == 200, "Current parent could not be read during resume")
        current_receipt["upload"] = upload_identity(api.data_of(current[1])["upload"])
        require(current_receipt["upload"]["versionId"] == package["baseVersionId"],
                "Partial upload replaced the current parent")

    resumed = request("POST", VERSIONS, token, begin)
    present = uploaded_parts(resumed)
    evidence["uploadedPartsAtResume"] = present
    require(resumed["noteId"] == note_id and resumed["versionId"] == version_id and
            resumed["phase"] == "Uploading" and resumed["createdAt"] == started["createdAt"] and
            present == expected_parts,
            "Resuming the frozen version did not recognize the original part")
    if material_kind == "Photo":
        evidence["badPhotoDigest"] = put_part(candidates[0], 0, invalid_digest=True)
        after_bad_digest = request("GET", version_path, token)["upload"]
        require(uploaded_parts(after_bad_digest) == expected_parts,
                "A bad photo digest was acknowledged as saved")
    remaining = evidence["resumedParts"] = []
    for file in resumed["files"]:
        for part in range(file["partCount"]):
            if part not in file["uploadedParts"]:
                remaining.append(put_part(file, part))
    remaining_parts = [(part["fileIndex"], part["partIndex"]) for part in remaining]
    expected_remaining = [(file["index"], part) for file, part in all_parts
                          if {"fileIndex": file["index"], "partIndex": part} not in expected_parts]
    require(remaining_parts == expected_remaining,
            "Resume did not write exactly the remaining parts of the frozen version")
    completed = request("POST", f"{version_path}/complete", token)
    evidence["completed"] = upload_identity(completed)
    require(completed["noteId"] == note_id and
            completed["versionId"] == completed["currentVersionId"] == version_id and
            completed["phase"] == "Uploaded" and completed["isCurrent"] and
            completed["createdAt"] == started["createdAt"],
            "Completed resume did not publish the same version and acceptance time")


def windows_photo_package(receipt, base_version_id):
    raw_zip = base64.b64decode(receipt["zipBase64"], validate=True)
    require(api.sha256_hex(raw_zip) == receipt["sha256"], "Windows ZIP digest differs from its log receipt")
    with ZipFile(io.BytesIO(raw_zip)) as archive:
        input_bytes = archive.read("input.json")
        manifest_bytes = archive.read("manifest.json")
        manifest = json.loads(manifest_bytes)
        files = manifest["files"]
        require(sorted(archive.namelist()) == sorted(
            ["input.json", "manifest.json", *(f"files/{file['path']}" for file in files)]),
            "Windows ZIP entry list differs from the frozen manifest")
        file_bytes = {file["path"]: archive.read(f"files/{file['path']}") for file in files}
    source = json.loads(input_bytes)
    note = source["note"]
    require(receipt["versionId"] == source["id"] == manifest["versionId"] and
            receipt["noteId"] == note["id"] == manifest["noteId"] and
            manifest["inputSha256"] == api.sha256_hex(input_bytes) and
            note["revision"] == manifest["revision"] and
            api.same_instant(receipt["createdAt"], note["createdAtMillis"]) and
            api.same_instant(receipt["editedAt"], note["updatedAtMillis"]) and
            api.same_instant(receipt["versionCreatedAt"], source["createdAtMillis"]),
            "Windows log, frozen input and manifest disagree about the version or clocks")
    require(all(file["sizeBytes"] == len(file_bytes[file["path"]]) and
                file["sha256"] == api.sha256_hex(file_bytes[file["path"]]) for file in files),
            "A Windows file differs from its manifest size or digest")
    require(json.loads(file_bytes["note.json"]) == note and not source["recordings"],
            "Windows ZIP does not contain the expected photo fixture note")
    return {"noteId": note["id"], "versionId": source["id"], "baseVersionId": base_version_id,
            "inputJson": input_bytes.decode("utf-8"), "manifestJson": manifest_bytes.decode("utf-8"),
            "fileBytes": file_bytes}


def record_windows_provenance(fixture, evidence):
    evidence["provenance"] = {key: fixture[key] for key in ("commit", "run", "job")}
    evidence["provenance"]["fixtureSha256"] = api.sha256_hex(WPF_FIXTURE.read_bytes())


def windows_bundle_identity(receipt):
    return {key: receipt[key] for key in (
        "noteId", "versionId", "parentVersionId", "reason", "createdAt", "editedAt", "sha256",
    )}


def check_windows_readback(token, package, query, evidence, label):
    note_id = package["noteId"]
    version_id = package["versionId"]
    current = evidence["current"] = read_note(token, note_id, query)
    check_note(current, package, label)
    edited_at = json.loads(package["inputJson"])["note"]["updatedAtMillis"]
    evidence["search"] = {}
    for sort in ("recent_edited", "recent_created"):
        status, row = api.search_row_for(token, query, note_id, sort=sort)
        require(status == 200 and row and api.same_instant(row["updatedAt"], edited_at) and
                any(location.get("versionId") == version_id and location["field"] == "body"
                    for location in row.get("fieldLocations", [])),
                f"{label}: search {sort} did not reference the published body version")
        evidence["search"][sort] = {key: row[key] for key in ("id", "updatedAt", "fieldLocations")}


def check_windows_photo_download(token, package, evidence):
    version_path = f"{VERSIONS}/{package['versionId']}"
    version = request("GET", version_path, token)
    photos = [item for item in version["upload"]["files"] if item["kind"] == "Photo"]
    require(len(photos) == 1 and photos[0]["sha256"] == evidence["photo"]["sha256"],
            "Version detail did not identify the single frozen photo")
    file = photos[0]
    download = Request(f"{api.BASE}{version_path}/files/{file['index']}",
                       headers={"Authorization": f"Bearer {token}"})
    with urlopen(download, timeout=30) as response:
        raw = response.read()
        require(raw == package["fileBytes"][file["path"]] and
                api.sha256_hex(raw) == file["sha256"] == response.headers.get("X-Content-SHA256"),
                "Downloaded photo bytes do not match the Windows original")
        evidence["downloadedPhotoSha256"] = file["sha256"]


def exercise_windows_photo(token, evidence, fixture):
    record_windows_provenance(fixture, evidence)
    bundles = fixture["bundles"]
    versions = {}
    base_version_id = None
    photo_identity = None
    body_text = None
    query = "梯度下降"
    for label, reason, edited_at in (
        ("photo-body-parent", "ManualSave", api.utc_ms(2026, 11, 3, 2)),
        ("photo-material-checkpoint", "MaterialAdded", EDITED),
        ("photo-current-card", "ManualSave", EDITED),
    ):
        receipt = bundles[label]
        require(receipt["fixture"] == label and receipt["reason"] == reason and
                api.same_instant(receipt["editedAt"], edited_at) and
                (base_version_id is None or receipt["parentVersionId"] == base_version_id),
                f"{label}: Windows version lineage or known content save time differs")
        package = versions[label] = windows_photo_package(receipt, base_version_id)
        note = json.loads(package["inputJson"])["note"]
        manifest = json.loads(package["manifestJson"])
        case = evidence[label] = windows_bundle_identity(receipt)
        body = [block["text"] for block in note["blocks"] if block["kind"] == "markdown"]
        photos = [block for block in note["blocks"] if block["kind"] == "photo"]
        assets = [file for file in manifest["files"] if file["kind"] == "Photo"]
        if base_version_id is None:
            require(len(body) == 1 and query in body[0] and not photos and not assets,
                    "Windows body parent must precede the photo")
            body_text = body
        else:
            require(note["id"] == evidence["photo-body-parent"]["noteId"] and
                    note["createdAtMillis"] == CREATED and len(photos) == len(assets) == 1,
                    f"{label}: Windows photo is not attached to the original note")
            require(photos[0]["id"] == assets[0]["blockId"] and
                    assets[0]["path"] == f"assets/{photos[0]['assetId']}.png" and
                    photos[0]["mimeType"] == "image/png" and
                    photos[0]["sha256"] == assets[0]["sha256"],
                    f"{label}: Windows photo block and material do not match")
            photo = case["photo"] = {
                **{key: assets[0][key] for key in ("path", "sha256", "sizeBytes")},
                **{key: photos[0][key] for key in ("assetId", "mimeType")},
            }
            if label == "photo-material-checkpoint":
                require(body == body_text, "A pure-material checkpoint changed the source body")
                photo_identity = photo
            else:
                require(photo == photo_identity, "Inserting the card replaced the saved photo")
            case["photoBlockId"] = photos[0]["id"]
        base_version_id = package["versionId"]

    for label, package in versions.items():
        case = evidence[label]
        if label == "photo-material-checkpoint":
            publish_with_resume(token, package, case.setdefault("uploadResume", {}),
                                material_kind="Photo", part_count=1)
        else:
            status, payload, failed_at = api.publish_note_version(token, package)
            require(status == 200, f"{label}: upload {failed_at} {response_error(status, payload, {})}")
        check_windows_readback(token, package, query, case, label)
        if "photo" in case:
            check_windows_photo_download(token, package, case)

    material = evidence["photo-material-checkpoint"]["current"]["upload"]
    card = evidence["photo-current-card"]["current"]
    complete_again = evidence["repeatedMaterialComplete"] = upload_identity(
        request("POST", f"{VERSIONS}/{material['versionId']}/complete", token))
    require(complete_again == dict(material, isCurrent=False,
                                  currentVersionId=card["upload"]["versionId"]) and
            read_note(token, material["noteId"], query) == card,
            "A late repeat receipt for the material checkpoint changed the current note")


def exercise_windows_resume(token, evidence, fixture):
    label = "photo-window-reopen"
    query = "固定版补传词"
    receipt = fixture["bundles"][label]
    record_windows_provenance(fixture, evidence)
    evidence.update(windows_bundle_identity(receipt))
    # The Windows parent is local-only in this case. Replay the frozen bytes as first upload.
    package = windows_photo_package(receipt, None)
    source = json.loads(package["inputJson"])
    note = source["note"]
    require(receipt["fixture"] == label and receipt["reason"] == "ManualSave" and
            note["createdAtMillis"] == CREATED and note["updatedAtMillis"] == api.utc_ms(2026, 11, 20, 3) and
            any(block["kind"] == "markdown" and query in block["text"] for block in note["blocks"]),
            "The Windows resume fixture does not contain the original body and save clock")
    photos = [file for file in json.loads(package["manifestJson"])["files"] if file["kind"] == "Photo"]
    require(len(photos) == 1, "The Windows resume fixture must have exactly one frozen photo")
    evidence["photo"] = photos[0]
    upload_resume = evidence["uploadResume"] = {}
    publish_with_resume(token, package, upload_resume, material_kind="Photo", part_count=1)
    check_windows_readback(token, package, query, evidence, label)
    check_windows_photo_download(token, package, evidence)
    processing = evidence["processing"] = {}
    process_note(token, False, processing, package, query)
    task_id = processing["lastRead"]["derived"]["taskId"]
    derived = request("GET", f"{DERIVED_TASKS}/{task_id}/receipt", token)
    photo = photos[0]
    sources = [item for item in derived["sources"] if item["kind"] == "Photo"]
    batches = derived["batches"]
    evidence["photoProcessingReceipt"] = {
        "taskId": task_id, "sourceVersionId": derived["sourceVersionId"],
        "sources": sources, "batches": batches,
    }
    require(derived["taskId"] == task_id and derived["sourceVersionId"] == package["versionId"] and
            derived["noteId"] == package["noteId"] and len(sources) == len(batches) == 1 and
            sources[0]["sourcePath"] == photo["path"] and sources[0]["sourceSha256"] == photo["sha256"] and
            sources[0]["blockId"] == photo["blockId"] and sources[0]["status"] == "Consumed" and
            batches[0]["sourceIds"] == [sources[0]["sourceId"]] and
            batches[0]["plannedImages"] == batches[0]["actualImages"] == 1 and
            batches[0]["binding"]["verified"] and batches[0]["binding"]["aiCallLogId"],
            "Derived-task receipt did not verify the originally uploaded photo input")


def note_by_title(token, title):
    offset = 0
    while True:
        status, page = api.list_notes_page(token, offset, 50)
        require(status == 200, f"列表读取失败：HTTP {status}")
        items = page.get("items") or []
        row = next((item for item in items if item.get("title") == title), None)
        if row is not None:
            return row
        offset += len(items)
        total = page.get("total")
        require(items and (not isinstance(total, int) or offset < total),
                f"找不到播种笔记：{title}")


def audio_segments(manifest_json):
    manifest = json.loads(manifest_json or "{}")
    return {
        (item.get("recordingId"), item.get("segment")): item
        for item in manifest.get("files") or []
        if item.get("kind") == "AudioChunk"
    }


def exercise_resumed_save_clock(token, evidence):
    """Process the frozen resumed-recording version and read its clocks back."""
    note = note_by_title(token, RESUMED_TITLE)
    comparison = note_by_title(token, RESUMED_COMPARISON_TITLE)
    note_id = note["noteId"]
    comparison_id = comparison["noteId"]
    current = request("GET", f"/api/v1/native-notes/{note_id}/current", token)
    upload = current["upload"]
    source = json.loads(current["inputJson"])
    note_input = source["note"]
    segments = audio_segments(current["manifestJson"])
    recordings = {item["id"]: item for item in source.get("recordings") or []}
    chunk_count = sum(len(item.get("chunks") or []) for item in recordings.values())
    recording_id = next((
        item_id for item_id, item in recordings.items()
        if any(chunk.get("segment") == 2 for chunk in item.get("chunks") or [])), None)
    old_segment = segments.get((recording_id, 1))
    new_segment = segments.get((recording_id, 2))
    require(upload["versionId"] == upload["currentVersionId"] == note["currentVersionId"] and
            upload["isCurrent"] and upload["phase"] == "Uploaded",
            "播种的续录版不是当前版本")
    require(note_input["revision"] == 5 and note_input["updatedAtMillis"] == RESUMED_SAVED and
            source["createdAtMillis"] == RESUMED_PACKAGED and
            chunk_count == 3 and
            recording_id in recordings and old_segment is not None and new_segment is not None and
            old_segment.get("samples") == 45 * 60 * api.AUDIO_SAMPLE_RATE and
            new_segment.get("samples") == 5 * 60 * api.AUDIO_SAMPLE_RATE and
            recordings[recording_id].get("currentSegment") == 2,
            "续录包根/保存时钟/旧段/新增段身份不符")
    before_clocks = api.clock_snapshot(token, note_id, RESUMED_QUERY)
    require(api.same_instant(before_clocks["list"]["recent_edited"]["lastModifiedAt"],
                             RESUMED_SAVED) and
            api.same_instant(before_clocks["search"]["updatedAt"], RESUMED_SAVED) and
            before_clocks["list"]["recent_edited"]["currentVersionId"] == upload["versionId"],
            "处理前续录版编辑时钟或当前版本不符")
    before_order = api.order_snapshot(token, RESUMED_QUERY, [note_id, comparison_id])
    require(before_order["recent_edited"]["listOrder"] == [note_id, comparison_id] and
            before_order["recent_created"]["listOrder"] == [comparison_id, note_id],
            f"处理前两序不符：{api.brief(before_order, 500)}")

    package = {
        "noteId": note_id,
        "versionId": upload["versionId"],
        "inputJson": current["inputJson"],
        "manifestJson": current["manifestJson"],
    }
    evidence.update({
        "noteId": note_id,
        "comparisonNoteId": comparison_id,
        "versionId": upload["versionId"],
        "recordingId": recording_id,
        "resumedPackagedAt": RESUMED_PACKAGED,
        "resumedSavedAt": RESUMED_SAVED,
        "oldSegment": old_segment,
        "newSegment": new_segment,
        "chunkCount": chunk_count,
        "beforeOrder": before_order,
        "beforeClocks": before_clocks,
    })
    process_note(token, True, evidence, package, RESUMED_QUERY, expected_segments=None)

    after = evidence["afterCompletion"]
    after_clocks = after["clocks"]
    require(after["upload"]["versionId"] == upload["versionId"] and
            api.same_instant(after_clocks["list"]["recent_edited"]["lastModifiedAt"],
                             RESUMED_SAVED) and
            api.same_instant(after_clocks["search"]["updatedAt"], RESUMED_SAVED) and
            api.same_instant(after_clocks["list"]["recent_edited"]["createdAt"],
                             note_input["createdAtMillis"]),
            "处理完成后续录版版本或编辑时钟变化")
    after_order = api.order_snapshot(token, RESUMED_QUERY, [note_id, comparison_id])
    require(after_order["recent_edited"]["listOrder"] == [note_id, comparison_id] and
            after_order["recent_created"]["listOrder"] == [comparison_id, note_id],
            f"处理完成后两序不符：{api.brief(after_order, 500)}")
    done = evidence["lastRead"]
    evidence.update({
        "afterOrder": after_order,
        "completed": {
            "processingId": done["processingId"],
            "acceptedAt": evidence["accepted"]["createdAt"],
            "acceptedUpdatedAt": evidence["accepted"]["updatedAt"],
            "completedAt": done["updatedAt"],
            "asr": {key: done["asr"].get(key) for key in
                    ("taskId", "state", "revision", "phase", "totalItems",
                     "completedItems", "failedItems", "hasResult")},
            "derived": {key: done["derived"].get(key) for key in
                        ("taskId", "state", "revision", "phase", "totalItems",
                         "completedItems", "failedItems", "hasResult")},
        },
    })


def exercise_material_search(jia_token, yi_token, note_id, evidence):
    current = request("GET", f"/api/v1/native-notes/{note_id}/current", jia_token)
    upload = current["upload"]
    version_id = upload["versionId"]
    manifest = json.loads(current["manifestJson"])
    materials = {file["kind"]: file for file in manifest["files"]
                 if file["kind"] in ("Photo", "InkPreview")}
    evidence.update({"noteId": note_id, "versionId": version_id, "materials": materials,
                     "modelUpstream": "loopback fixture", "reads": []})
    require(upload["noteId"] == note_id and upload["isCurrent"] and
            set(materials) == {"Photo", "InkPreview"},
            "The current seeded note must contain a photo and a handwriting card")

    terms = {"image": "R27", "handwriting": "林岚"}
    expected_locations = {}

    def search(label, query, expected_fields=(), *, token=jia_token, note_fields="body"):
        status, result, _ = api.search_notes(token, query, match="all", note_fields=note_fields)
        items = result.get("items") or []
        groups = result.get("groups") or []
        count = int(bool(expected_fields))
        row = {"label": label, "query": query, "noteFields": note_fields, "status": status,
               "totalCount": result.get("totalCount"), "items": items, "groups": groups}
        evidence["reads"].append(row)
        require(status == 200 and result.get("totalCount") == count and len(items) == count and
                len(groups) == 1 and groups[0].get("domain") == "note" and
                groups[0].get("failure") is None and groups[0].get("totalCount") == count and
                groups[0].get("items") == items,
                f"{label}: unexpected search result {api.brief(row, 700)}")
        if expected_fields:
            locations = items[0].get("fieldLocations") or []
            require(items[0]["id"] == note_id and items[0].get("sourceState") == "server" and
                    items[0].get("hasConflict") is False and
                    sorted(location.get("field") for location in locations) == sorted(expected_fields),
                    f"{label}: search did not return the exact note and cards")
            for location in locations:
                field = location["field"]
                excerpt = location.get("excerpt") or ""
                require(all(location.get(key) == value
                            for key, value in expected_locations[field].items()) and
                        terms[field] in excerpt and
                        all(term not in excerpt for other, term in terms.items() if other != field),
                        f"{label}: {field} identity or excerpt does not match the derived source")

    for field, query in terms.items():
        search(f"{field} before processing", query)

    call_index = len(read_upstream("/__calls"))
    started = evidence["accepted"] = request("POST", PROCESSING + "/start", jia_token,
                                            {"noteId": note_id, "versionId": version_id})
    task_id = started["derived"]["taskId"]
    require(started["noteId"] == note_id and started["versionId"] == version_id and task_id,
            "The material fixture did not start a derived task for its current version")
    state_path = f"{PROCESSING}?noteId={note_id}&versionId={version_id}"
    deadline = time.monotonic() + 90
    while True:
        done = evidence["lastRead"] = request("GET", state_path, jia_token)
        if done["state"] in ("Completed", "NeedsAttention") or time.monotonic() >= deadline:
            break
        time.sleep(2)
    require(done["state"] == "Completed" and done["noteId"] == note_id and
            done["versionId"] == version_id and done["derived"]["taskId"] == task_id and
            done["derived"]["state"] == "Succeeded",
            f"The material fixture did not complete its derived task: {done['state']}")

    receipt = request("GET", f"{DERIVED_TASKS}/{task_id}/receipt", jia_token)
    sources = {item["kind"]: item for item in receipt["sources"] if item["kind"] in materials}
    batches = receipt["batches"]
    calls = evidence["modelCalls"] = read_upstream("/__calls")[call_index:]
    evidence["derivedReceipt"] = {"taskId": receipt["taskId"], "noteId": receipt["noteId"],
                                  "sourceVersionId": receipt["sourceVersionId"],
                                  "sources": sources, "batches": batches}
    require(receipt["noteId"] == note_id and receipt["sourceVersionId"] == version_id and
            receipt["taskId"] == task_id and receipt["complete"] and set(sources) == set(materials) and
            len(batches) == 1 and batches[0]["plannedImages"] == batches[0]["actualImages"] == 2 and
            set(batches[0]["sourceIds"]) == {source["sourceId"] for source in sources.values()} and
            batches[0]["binding"]["verified"] and batches[0]["binding"]["aiCallLogId"] and
            any(entry.get("vision") and entry.get("imageInputs") == 2 for entry in calls),
            "The recorded vision call did not consume both cards in the same source version")

    for kind, field, label in (("Photo", "image", "图片文字"), ("InkPreview", "handwriting", "手写文字")):
        material, source = materials[kind], sources[kind]
        require(source["blockId"] == material["blockId"] and source["sourcePath"] == material["path"] and
                source["sourceSha256"] == material["sha256"] and source["status"] == "Consumed",
                f"{kind} receipt does not identify its frozen file and card")
        expected_locations[field] = {"versionId": version_id, "taskId": task_id,
                                     "sourceId": f"{field}:{material['blockId']}",
                                     "evidenceId": batches[0]["binding"]["aiCallLogId"],
                                     "label": label, "index": source["ordinal"], "pending": False}
        query = terms[field]
        search(f"{field} exact card in original-note scope", query, [field])
        search(f"{field} automatic scope", query, [field], note_fields=None)
        search(f"{field} excluded with original-note scope removed", query, note_fields="title,summary")
        search(f"{field} invisible to other account", query, token=yi_token)
    search("both cards grouped under the same note", "R27 林岚", ["image", "handwriting"])


def exercise_late_receipt(token, evidence):
    note_id = str(uuid.uuid4())
    block_id = str(uuid.uuid4())
    marker = uuid.uuid4().hex[:12]
    note = {"schemaVersion": 1, "id": note_id, "title": "e139 完成回执",
            "createdAtMillis": CREATED}
    base_version = None
    for revision, edited_at, packaged_at in (
        (1, EDITED, PACKAGED),
        (2, api.utc_ms(2026, 11, 23), api.utc_ms(2026, 11, 24)),
    ):
        query = f"e139rev{revision}{marker}"
        draft = dict(note, revision=revision, updatedAtMillis=edited_at,
                     blocks=[{"id": block_id, "kind": "markdown", "text": query}])
        package = api.build_note_version(note_id, draft, [], revision, packaged_at,
                                         base_version_id=base_version)
        status, payload, failed_at = api.publish_note_version(token, package)
        require(status == 200, f"Revision {revision} upload {failed_at} {response_error(status, payload, {})}")
        receipt = upload_identity(api.data_of(payload))
        current = read_note(token, note_id, query)
        evidence[f"revision{revision}"] = {"receipt": receipt, "current": current}
        check_note(current, package, f"Revision {revision} publication")
        require(receipt == current["upload"], f"Revision {revision} receipt and readback differ")
        base_version = package["versionId"]

    first = evidence["revision1"]["receipt"]
    path = f"{VERSIONS}/{first['versionId']}/complete"
    repeated = evidence["repeatedOldComplete"] = upload_identity(request("POST", path, token))
    require(repeated == dict(first, currentVersionId=base_version, isCurrent=False),
            "Completing the old revision again did not preserve the newer publication")
    evidence["currentAfterOldComplete"] = read_note(token, note_id, query)
    require(evidence["currentAfterOldComplete"] == evidence["revision2"]["current"],
            "A repeated old completion changed the current body, list, or search readback")


def read_transcript_source(token, done, search_hit, query, expected_segments=1):
    task_id = done["asr"]["taskId"]
    task_path = f"{ASR_TASKS}/{task_id}"
    task = request("GET", task_path, token)
    require(task["taskId"] == task_id and task["noteId"] == done["noteId"] and
            task["versionId"] == done["versionId"] and task["phase"] == "Succeeded" and
            (expected_segments is None or task["totalSegments"] == expected_segments),
            "ASR task did not bind the successful fixture to the same note/version")
    total_segments = task["totalSegments"]
    require(isinstance(total_segments, int) and total_segments >= 1,
            "ASR task did not report a positive segment count")
    locations = [location for location in search_hit["fieldLocations"]
                 if location["field"] == "transcript"]
    identified = [location for location in locations if any(
        location.get(key) is not None for key in ("versionId", "taskId", "segmentIndex"))]
    def matches(segment):
        if segment["status"] != "Succeeded" or query not in (segment.get("transcript") or ""):
            return False
        if not identified:
            return True
        return any(
            location.get("taskId") == task_id and
            location.get("versionId") == task["versionId"] and
            location.get("segmentIndex") == segment["index"] and
            (location.get("evidenceId") is None or
             location["evidenceId"] == segment.get("evidenceId"))
            for location in identified)

    segment = None
    offset = 0
    while offset < total_segments:
        limit = min(20, total_segments - offset)
        page = request(
            "GET", f"{task_path}/segments?offset={offset}&limit={limit}", token)
        require(page.get("total") == total_segments and page.get("offset") == offset,
                "ASR segment page did not echo the task total and offset")
        items = page.get("items") or []
        require(len(items) <= limit, "ASR segment page exceeded its requested size")
        segment = next((item for item in items if matches(item)), None)
        if segment is not None:
            break
        if not items:
            break
        offset += len(items)
    require(segment is not None,
            "Search location does not identify any transcribed ASR segment")
    transcript = segment.get("transcript") or ""
    return {"noteId": task["noteId"], "versionId": task["versionId"], "taskId": task_id,
            "totalSegments": total_segments, "segmentIndex": segment["index"],
            "status": segment["status"],
            "evidenceId": segment.get("evidenceId"), "matchedText": query,
            "transcriptSha256": api.sha256_hex(transcript.encode()),
            "locationIncludesIdentity": bool(identified)}


def exercise(token, with_audio, evidence):
    note_id = str(uuid.uuid4())
    query = "e139clock" + uuid.uuid4().hex[:12]
    note = {
        "schemaVersion": 1, "id": note_id, "revision": 1, "title": "e139 仅处理",
        "createdAtMillis": CREATED, "updatedAtMillis": EDITED,
        "blocks": [{"id": str(uuid.uuid4()), "kind": "markdown", "text": query}],
    }
    recordings = []
    if with_audio:
        recordings.append({
            "schemaVersion": 1, "id": str(uuid.uuid4()), "noteId": note_id,
            "createdAtMillis": EDITED, "currentSegment": 1, "phase": "Completed",
            "chunks": [{"segment": 1, "index": 1, "samples": 35 * api.AUDIO_SAMPLE_RATE,
                        "format": "wav", "mimeType": "audio/wav"}],
        })
    package = api.build_note_version(note_id, note, recordings, 1, PACKAGED)
    evidence.update({"noteId": note_id, "versionId": package["versionId"],
                     "recordingIds": [recording["id"] for recording in recordings]})
    if with_audio:
        publish_with_resume(token, package, evidence.setdefault("uploadResume", {}))
    else:
        status, payload, failed_at = api.publish_note_version(token, package)
        require(status == 200, f"Frozen upload {failed_at} {response_error(status, payload, {})}")
    process_note(token, with_audio, evidence, package, query)


def process_note(token, with_audio, evidence, package, query, expected_segments=1):
    note_id = package["noteId"]
    version_id = package["versionId"]
    edited_at = json.loads(package["inputJson"])["note"]["updatedAtMillis"]
    state_path = f"{PROCESSING}?noteId={note_id}&versionId={version_id}"
    evidence["before"] = read_note(token, note_id, query)
    check_note(evidence["before"], package, "before processing")
    before = request("GET", state_path, token)
    evidence["stateBefore"] = before["state"]
    require(before["state"] == "PendingProcessing" and not before["derived"]["taskCreated"],
            f"Expected unprocessed source, got {before['state']}")

    call_index = len(read_upstream("/__calls"))
    started = request("POST", PROCESSING + "/start", token,
                      {"noteId": note_id, "versionId": version_id})
    evidence["accepted"] = started
    processing_id = started["processingId"]
    derived_id = started["derived"]["taskId"]
    require(processing_id and derived_id and started["derived"]["taskCreated"] and
            started["noteId"] == note_id and started["versionId"] == version_id,
            "Start did not produce the expected task identity")
    evidence["afterAcceptance"] = read_note(token, note_id, query)
    check_note(evidence["afterAcceptance"], package, "after start")

    deadline = time.monotonic() + (300 if with_audio else 90)
    while True:
        done = request("GET", state_path, token)
        evidence["lastRead"] = done
        if done["state"] in ("Completed", "NeedsAttention") or time.monotonic() >= deadline:
            break
        time.sleep(2)
    require(done["state"] == "Completed", f"Processing ended at {done['state']}")
    by_id = request("GET", f"{PROCESSING}/{processing_id}", token)
    require(by_id["processingId"] == done["processingId"] == processing_id and
            by_id["versionId"] == done["versionId"] == version_id and
            by_id["noteId"] == done["noteId"] == note_id and by_id["state"] == "Completed" and
            done["derived"]["taskId"] == derived_id and done["derived"]["state"] == "Succeeded" and
            not api.same_instant(done["updatedAt"], edited_at),
            "Completed processing receipt did not match the accepted task and source")

    if with_audio:
        require(done["asr"]["taskId"] and done["asr"]["taskId"] == started["asr"]["taskId"] and
                done["asr"]["state"] == "Succeeded" and done["asr"]["hasResult"],
                "Recording processing did not yield a successful ASR receipt")
    else:
        require(done["asr"]["state"] == "NotApplicable",
                "Text-only fixture unexpectedly created ASR work")

    evidence["afterCompletion"] = read_note(token, note_id, query)
    check_note(evidence["afterCompletion"], package, "after completion")
    require(evidence["before"] == evidence["afterAcceptance"] == evidence["afterCompletion"],
            "Source identity or either note clock changed during processing")

    artifacts = evidence["artifacts"] = [
        read_artifact(token, artifact, done["derived"], package, evidence["before"])
        for artifact in done["artifacts"]
    ]
    by_kind = {item["kind"]: item for item in artifacts}
    require(set(by_kind) == {"CompleteRecord", "IndependentAnalysis"},
            "Processing artifacts are incomplete")
    record = by_kind["CompleteRecord"]
    require(by_kind["IndependentAnalysis"]["sourceCompleteRecordVersionId"] == record["versionId"],
            "The analysis did not use this task's complete record")
    if with_audio:
        transcript_query = "真实浏览器核对"
        evidence["transcriptSearch"] = check_search_hit(token, note_id, transcript_query, "transcript", edited_at)
        evidence["transcriptSource"] = read_transcript_source(
            token, done, evidence["transcriptSearch"], transcript_query,
            expected_segments=expected_segments)
        if os.environ.get("A02A04_STRICT") == "1":
            require(evidence["transcriptSource"]["locationIncludesIdentity"],
                    "Strict acceptance requires versionId, taskId and segmentIndex in the search hit")

    # Selecting a generated candidate is a separate action from processing.
    path = f"/api/v1/native-notes/derived-artifacts/{record['artifactId']}/select"
    selected = request("POST", path, token, {
        "expectedHeadRevision": record["headRevision"], "versionId": record["versionId"],
    })
    require(selected["headVersionId"] == record["versionId"], "Record selection did not persist")
    evidence["selectedRecordSearch"] = check_search_hit(token, note_id, "固定文本响应", "record", edited_at)
    evidence["afterRecordSelection"] = read_note(token, note_id, query)
    check_note(evidence["afterRecordSelection"], package, "after record selection")

    calls = read_upstream("/__calls")[call_index:]
    evidence["modelCalls"] = calls
    kinds = [call.get("kind") for call in calls]
    require(kinds.count("text") >= 2 and ("audio" in kinds) == with_audio,
            f"Unexpected upstream calls for this scenario: {kinds}")


def main():
    evidence = {"cases": {}, "failures": []}
    output = Path(os.environ["PIM_PROCESSING_CLOCK_EVIDENCE"])
    try:
        require(urlsplit(api.BASE).hostname == "127.0.0.1", "Acceptance API must be job-local")
        credentials = json.loads(Path(os.environ["PIM_ACCEPTANCE_SEED_CREDENTIALS"]).read_text())
        session = request("POST", "/api/v1/auth/login", body=credentials["jia"])
        token = session["accessToken"]
        fixture = json.loads(WPF_FIXTURE.read_text(encoding="utf-8"))
        try:
            exercise_windows_photo(token, evidence["cases"].setdefault("windowsPhoto", {}), fixture)
            print("UPLOAD OK Windows original photo bundles and lineage", flush=True)
        except (OSError, ValueError, KeyError, TypeError, BadZipFile) as error:
            evidence["failures"].append(f"windowsPhoto: {error}")
        with subprocess.Popen(
            ["node", str(HERE / "fake-ai-server.mjs")],
            env={**os.environ, "FAKE_AI_PORT": "55999", "FAKE_AI_LOG": ""},
            stdout=subprocess.DEVNULL,
        ) as upstream:
            try:
                wait_for_upstream(upstream)
                evidence["modelConfiguration"] = configure(token)
                if material_note_id := os.environ.get("PIM_ACCEPTANCE_MATERIAL_NOTE_ID"):
                    case = evidence["cases"].setdefault("visionSearch", {})
                    try:
                        yi = request("POST", "/api/v1/auth/login", body=credentials["yi"])
                        exercise_material_search(token, yi["accessToken"], material_note_id, case)
                        print("SEARCH OK photo and handwriting sources and scope", flush=True)
                    except (OSError, ValueError, KeyError, TypeError) as error:
                        evidence["failures"].append(f"visionSearch: {error}")
                try:
                    exercise_windows_resume(token, evidence["cases"].setdefault("windowsPhotoResume", {}), fixture)
                    print("PROCESSING OK Windows original photo resume bundle", flush=True)
                except (OSError, ValueError, KeyError, TypeError, BadZipFile) as error:
                    evidence["failures"].append(f"windowsPhotoResume: {error}")
                try:
                    exercise_resumed_save_clock(
                        token, evidence["cases"].setdefault("resumedSaveClock", {}))
                    print("PROCESSING OK resumed recording save clock", flush=True)
                except (OSError, ValueError, KeyError, TypeError) as error:
                    evidence["failures"].append(f"resumedSaveClock: {error}")
                for name, with_audio in (("text", False), ("recording", True)):
                    case = evidence["cases"][name] = {}
                    try:
                        exercise(token, with_audio, case)
                        print(f"PROCESSING OK {name} {case['versionId']}", flush=True)
                    except (OSError, ValueError, KeyError, TypeError) as error:
                        evidence["failures"].append(f"{name}: {error}")
                        if upstream.poll() is None:
                            case["lastModelCalls"] = read_upstream("/__calls")
                exercise_late_receipt(token, evidence["cases"].setdefault("lateReceipt", {}))
                print("UPLOAD OK late receipt after publishing a newer revision", flush=True)
            finally:
                upstream.terminate()
                try:
                    upstream.wait(timeout=5)
                except subprocess.TimeoutExpired:
                    upstream.kill()
    except (OSError, ValueError, KeyError, TypeError) as error:
        evidence["failures"].append(str(error))
    finally:
        output.write_text(json.dumps(evidence, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    for failure in evidence["failures"]:
        print(f"PROCESSING FAIL {failure}", flush=True)
    return int(bool(evidence["failures"]))


if __name__ == "__main__":
    sys.exit(main())
