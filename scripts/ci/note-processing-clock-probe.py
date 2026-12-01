#!/usr/bin/env python3
"""Exercise e139 processing with the disposable acceptance API and a loopback model."""

import importlib.util
import json
import os
from pathlib import Path
import subprocess
import sys
import time
from urllib.error import URLError
from urllib.parse import urlsplit
from urllib.request import urlopen
import uuid


HERE = Path(__file__).resolve().parent
spec = importlib.util.spec_from_file_location("api_acceptance", HERE / "api-acceptance.py")
api = importlib.util.module_from_spec(spec)
spec.loader.exec_module(api)

UPSTREAM = "http://127.0.0.1:55999"
PROCESSING = "/api/v1/native-notes/processing"
ROUTING = "/api/v1/native-notes/asr-routing/config"
MODEL_SETTINGS = "/api/v1/ai/model-settings"
CREATED = api.utc_ms(2026, 10, 1)
EDITED = api.utc_ms(2026, 11, 20)
PACKAGED = api.utc_ms(2026, 11, 22)


def require(condition, reason):
    if not condition:
        raise ValueError(reason)


def response_error(status, payload):
    body = payload if isinstance(payload, dict) else {}
    return {"status": status, "code": body.get("code"),
            "correlationId": body.get("correlationId")}


def request(method, path, token=None, body=None):
    status, payload, headers = api.call_full(method, path, token=token, body=body)
    error = response_error(status, payload)
    error["correlationId"] = error["correlationId"] or headers.get("X-Correlation-Id")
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
    text = add_model(token, "e139-acceptance-text", ["Text"])
    asr = add_model(token, "mimo-v2.5-asr", ["Transcription"], asrPresetId="mimo-asr")
    settings = request("GET", MODEL_SETTINGS, token)
    request("PUT", MODEL_SETTINGS, token, {
        "expectedRevision": settings["revision"], "enabled": True,
        "textModelId": text, "noteOrganizationModelId": text, "transcriptionModelId": asr,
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
        "upload": {key: current["upload"][key] for key in
                   ("noteId", "versionId", "currentVersionId", "isCurrent", "phase", "createdAt")},
        "revision": source["note"]["revision"],
        "packageCreatedAt": source["createdAtMillis"],
        "inputSha256": api.sha256_hex(current["inputJson"].encode()),
        "manifestSha256": api.sha256_hex(current["manifestJson"].encode()),
        "clocks": api.clock_snapshot(token, note_id, query),
    }


def check_note(observed, package, stage):
    version_id = package["versionId"]
    upload = observed["upload"]
    require(upload["noteId"] == package["noteId"] and
            upload["versionId"] == upload["currentVersionId"] == version_id and
            upload["isCurrent"] and upload["phase"] == "Uploaded",
            f"{stage}: /current did not return the frozen version")
    require(observed["revision"] == 1 and observed["packageCreatedAt"] == PACKAGED and
            observed["inputSha256"] == api.sha256_hex(package["inputJson"].encode()) and
            observed["manifestSha256"] == api.sha256_hex(package["manifestJson"].encode()),
            f"{stage}: frozen revision or digests differ")
    require(upload["createdAt"] and
            not any(api.same_instant(upload["createdAt"], clock) for clock in (CREATED, EDITED, PACKAGED)),
            f"{stage}: service acceptance lacks a distinct clock")
    rows = [(row, "lastModifiedAt") for row in observed["clocks"]["list"].values()]
    rows.append((observed["clocks"]["search"], "updatedAt"))
    for row, field in rows:
        require(row["status"] == 200 and row["noteId"] == package["noteId"] and
                row.get("currentVersionId", version_id) == version_id and
                api.same_instant(row["createdAt"], CREATED) and api.same_instant(row[field], EDITED),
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


def check_search_hit(token, note_id, query, field):
    status, row = api.search_row_for(token, query, note_id)
    locations = (row or {}).get("fieldLocations") or []
    require(status == 200 and row and any(location["field"] == field for location in locations) and
            api.same_instant(row["updatedAt"], EDITED),
            f"Search did not read {field} with the frozen edit time: HTTP {status}")
    return {key: row[key] for key in ("id", "fieldLocations", "updatedAt")}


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
            "chunks": [{"segment": 1, "index": 1, "samples": 3 * api.AUDIO_SAMPLE_RATE,
                        "format": "wav", "mimeType": "audio/wav"}],
        })
    package = api.build_note_version(note_id, note, recordings, 1, PACKAGED)
    version_id = package["versionId"]
    evidence.update({"noteId": note_id, "versionId": version_id,
                     "recordingIds": [recording["id"] for recording in recordings]})
    status, payload, failed_at = api.publish_note_version(token, package)
    require(status == 200, f"Frozen upload {failed_at} {response_error(status, payload)}")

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

    deadline = time.monotonic() + (165 if with_audio else 90)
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
            not api.same_instant(done["updatedAt"], EDITED),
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
        evidence["transcriptSearch"] = check_search_hit(token, note_id, "真实浏览器核对", "transcript")

    # Selecting a generated candidate is a separate action from processing.
    path = f"/api/v1/native-notes/derived-artifacts/{record['artifactId']}/select"
    selected = request("POST", path, token, {
        "expectedHeadRevision": record["headRevision"], "versionId": record["versionId"],
    })
    require(selected["headVersionId"] == record["versionId"], "Record selection did not persist")
    evidence["selectedRecordSearch"] = check_search_hit(token, note_id, "固定文本响应", "record")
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
        credentials = json.loads(Path(os.environ["PIM_ACCEPTANCE_SEED_CREDENTIALS"]).read_text())["jia"]
        session = request("POST", "/api/v1/auth/login", body=credentials)
        token = session["accessToken"]
        with subprocess.Popen(
            ["node", str(HERE / "fake-ai-server.mjs")],
            env={**os.environ, "FAKE_AI_PORT": "55999", "FAKE_AI_LOG": ""},
            stdout=subprocess.DEVNULL,
        ) as upstream:
            try:
                wait_for_upstream(upstream)
                evidence["modelConfiguration"] = configure(token)
                for name, with_audio in (("text", False), ("recording", True)):
                    case = evidence["cases"][name] = {}
                    try:
                        exercise(token, with_audio, case)
                        print(f"PROCESSING OK {name} {case['versionId']}", flush=True)
                    except (OSError, ValueError, KeyError, TypeError) as error:
                        evidence["failures"].append(f"{name}: {error}")
                        if upstream.poll() is None:
                            case["lastModelCalls"] = read_upstream("/__calls")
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
