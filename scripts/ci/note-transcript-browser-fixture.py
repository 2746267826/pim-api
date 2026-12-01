#!/usr/bin/env python3
"""Publish and transcribe a browser fixture using the job-local API and model."""

import importlib.util
import json
from pathlib import Path
import sys
import time
from urllib.parse import urlsplit
import uuid


spec = importlib.util.spec_from_file_location(
    "processing_clock", Path(__file__).with_name("note-processing-clock-probe.py"))
probe = importlib.util.module_from_spec(spec)
spec.loader.exec_module(probe)


def failure_detail(token, note_id, version_id, started, done, configured):
    detail = {
        "kind": "note-transcript-browser-fixture",
        "processingId": started.get("processingId"),
        "noteId": note_id,
        "versionId": version_id,
        "processingState": done.get("state"),
        "asrState": (done.get("asr") or {}).get("state"),
        "asrPhase": (done.get("asr") or {}).get("phase"),
        "asrTaskId": (done.get("asr") or {}).get("taskId"),
        "asrTotalItems": (done.get("asr") or {}).get("totalItems"),
        "asrCompletedItems": (done.get("asr") or {}).get("completedItems"),
        "asrFailedItems": (done.get("asr") or {}).get("failedItems"),
        "model": {
            "textModelId": configured.get("textModelId"),
            "asrModelId": configured.get("asrModelId"),
            "transcriptionModel": "mimo-v2.5-asr",
            "asrPreset": "mimo-asr",
            "executionMode": "realtime",
        },
    }
    task_id = detail["asrTaskId"]
    if not task_id:
        detail["classification"] = "missing-asr-task"
        return detail
    try:
        task = probe.request("GET", f"{probe.ASR_TASKS}/{task_id}", token)
        detail["asrTask"] = {key: task.get(key) for key in (
            "phase", "totalSegments", "completedSegments", "failedSegments",
            "stopRequested", "route", "executionMode", "attemptId")}
    except (KeyError, OSError, ValueError) as error:
        detail["asrTaskError"] = f"{type(error).__name__}: {error}"
    try:
        page = probe.request("GET",
                             f"{probe.ASR_TASKS}/{task_id}/segments?offset=0&limit=20", token)
        segments = [{
            "index": item.get("index"),
            "status": item.get("status"),
            "evidenceId": item.get("evidenceId"),
            "attemptStatuses": [attempt.get("status")
                                for attempt in item.get("attempts") or []],
        } for item in (page.get("items") or [])]
        detail["segments"] = segments
        detail["classification"] = (
            "provider-result-persisted-before-evidence-commit"
            if detail["asrState"] == "NeedsAttention"
            and not (detail.get("asrTask") or {}).get("stopRequested")
            and segments
            and all(item["status"] == "Succeeded" and item["evidenceId"] is None
                    for item in segments)
            else "terminal-or-other-failure")
    except (KeyError, OSError, ValueError) as error:
        detail["segmentsError"] = f"{type(error).__name__}: {error}"
        detail["classification"] = "segment-readback-failed"
    return detail


def create_fixture(token):
    probe.require(urlsplit(probe.api.BASE).hostname == "127.0.0.1",
                  "The browser fixture requires the job-local API")
    probe.require(probe.read_upstream("/health")["status"] == "ok",
                  "The browser fixture requires the job-local model")
    configured = probe.configure(token)

    note_id = str(uuid.uuid4())
    title = "甲·当前版转写定位"
    query = "真实浏览器核对"
    note = {
        "schemaVersion": 1, "id": note_id, "title": title, "revision": 1,
        "createdAtMillis": probe.CREATED, "updatedAtMillis": probe.EDITED,
        "blocks": [{"id": str(uuid.uuid4()), "kind": "markdown", "text": "这一词只出现在转写。"}],
    }
    recordings = [{
        "schemaVersion": 1, "id": str(uuid.uuid4()), "noteId": note_id,
        "createdAtMillis": probe.EDITED, "currentSegment": 1, "phase": "Completed",
        "chunks": [{"segment": 1, "index": 1, "samples": 35 * probe.api.AUDIO_SAMPLE_RATE,
                    "format": "wav", "mimeType": "audio/wav"}],
    }]
    package = probe.api.build_note_version(note_id, note, recordings, 1, probe.PACKAGED)
    version_id = package["versionId"]
    status, payload, stage = probe.api.publish_note_version(token, package)
    probe.require(status == 200,
                  f"Fixture upload {stage}: {probe.response_error(status, payload, {})}")

    started = probe.request("POST", probe.PROCESSING + "/start", token,
                            {"noteId": note_id, "versionId": version_id})
    probe.require(started["noteId"] == note_id and started["versionId"] == version_id,
                  "Processing did not accept the uploaded note and version")
    deadline = time.monotonic() + 165
    while True:
        done = probe.request("GET", f"{probe.PROCESSING}/{started['processingId']}", token)
        if done["state"] in ("Completed", "NeedsAttention") or time.monotonic() >= deadline:
            break
        time.sleep(2)
    if done["state"] != "Completed" or done["asr"]["state"] != "Succeeded":
        detail = failure_detail(token, note_id, version_id, started, done, configured)
        raise ValueError(json.dumps(detail, ensure_ascii=False, separators=(",", ":")))
    hit = probe.check_search_hit(
        token, note_id, query, "transcript", note["updatedAtMillis"])
    source = probe.read_transcript_source(token, done, hit, query)
    probe.require(source["locationIncludesIdentity"],
                  "The transcript search location needs the source version, task and segment")
    return {**source, "title": title, "query": query, "processingId": started["processingId"],
            "locations": hit["fieldLocations"], "upstream": "loopback-model",
            "modelKind": "mimo-v2.5-asr/mimo-asr/realtime"}


if __name__ == "__main__":
    try:
        print(json.dumps(create_fixture(json.load(sys.stdin)["access"]), ensure_ascii=False))
    except (KeyError, OSError, ValueError) as error:
        print(str(error), file=sys.stderr)
        sys.exit(1)
