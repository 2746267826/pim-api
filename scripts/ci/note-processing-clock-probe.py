#!/usr/bin/env python3
"""Exercise e139 upload recovery and processing on the disposable acceptance API."""

from datetime import datetime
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
VERSIONS = "/api/v1/native-notes/versions"
ASR_TASKS = "/api/v1/native-notes/asr-tasks"
ROUTING = "/api/v1/native-notes/asr-routing/config"
MODEL_SETTINGS = "/api/v1/ai/model-settings"
CREATED = api.utc_ms(2026, 10, 1)
EDITED = api.utc_ms(2026, 11, 20)
PACKAGED = api.utc_ms(2026, 11, 22)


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


def check_search_hit(token, note_id, query, field):
    status, row = api.search_row_for(token, query, note_id)
    locations = (row or {}).get("fieldLocations") or []
    require(status == 200 and row and any(location["field"] == field for location in locations) and
            api.same_instant(row["updatedAt"], EDITED),
            f"Search did not read {field} with the frozen edit time: HTTP {status}")
    return {key: row[key] for key in ("id", "fieldLocations", "updatedAt")}


def publish_with_resume(token, package, evidence):
    version_id = package["versionId"]
    note_id = package["noteId"]
    version_path = f"{VERSIONS}/{version_id}"
    begin = {key: package[key] for key in (
        "versionId", "noteId", "baseVersionId", "inputJson", "manifestJson",
    )}
    begin["storageConsent"] = True

    def put_part(file, part):
        raw = package["fileBytes"][file["path"]]
        piece = raw[part * api.NOTE_PART_SIZE:(part + 1) * api.NOTE_PART_SIZE]
        sha = api.sha256_hex(piece)
        path = f"{version_path}/files/{file['index']}/parts/{part}?sha256={sha}"
        status, payload, headers = api.call_full("PUT", path, token=token, raw=piece)
        receipt = response_error(status, payload, headers)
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
    audio = [file for file in started["files"] if file["kind"] == "AudioChunk"]
    require(len(audio) == 1 and audio[0]["partCount"] == 2 and
            not any(file["uploadedParts"] for file in started["files"]),
            "Expected a fresh upload with two parts of one audio material")
    first_part = evidence["firstPart"] = put_part(audio[0], 0)
    expected_parts = [{key: first_part[key] for key in ("fileIndex", "partIndex")}]
    evidence["acceptanceAt"] = started["createdAt"]
    saved = request("GET", version_path, token)["upload"]
    evidence["uploadedPartsAfterFirstPut"] = uploaded_parts(saved)
    require(saved["versionId"] == version_id and saved["noteId"] == note_id and
            saved["phase"] == "Uploading" and not saved["isCurrent"] and
            evidence["uploadedPartsAfterFirstPut"] == expected_parts,
            "Version detail did not read back the acknowledged part in the uploading version")

    incomplete = api.call_full("POST", f"{version_path}/complete", token=token)
    evidence["incompleteComplete"] = response_error(*incomplete)
    missing_current = api.call_full("GET", f"/api/v1/native-notes/{note_id}/current", token=token)
    evidence["currentWhileIncomplete"] = response_error(*missing_current)
    require(evidence["incompleteComplete"]["status"] == 409 and
            evidence["incompleteComplete"]["code"] == 40901 and
            evidence["incompleteComplete"]["correlationId"],
            "Incomplete material did not retain an identifiable failure receipt")
    require(evidence["currentWhileIncomplete"]["status"] == 404 and
            evidence["currentWhileIncomplete"]["code"] == 40401,
            "Partial upload unexpectedly appeared as the current note")

    resumed = request("POST", VERSIONS, token, begin)
    present = uploaded_parts(resumed)
    evidence["uploadedPartsAtResume"] = present
    require(resumed["noteId"] == note_id and resumed["versionId"] == version_id and
            resumed["phase"] == "Uploading" and resumed["createdAt"] == started["createdAt"] and
            present == expected_parts,
            "Resuming the frozen version did not recognize the original part")
    remaining = evidence["resumedParts"] = []
    for file in resumed["files"]:
        for part in range(file["partCount"]):
            if part not in file["uploadedParts"]:
                remaining.append(put_part(file, part))
    require(any(receipt["fileIndex"] == audio[0]["index"] and receipt["partIndex"] == 1
                for receipt in remaining), "Resume did not upload the missing audio part")
    completed = request("POST", f"{version_path}/complete", token)
    evidence["completed"] = upload_identity(completed)
    require(completed["noteId"] == note_id and
            completed["versionId"] == completed["currentVersionId"] == version_id and
            completed["phase"] == "Uploaded" and completed["isCurrent"] and
            completed["createdAt"] == started["createdAt"],
            "Completed resume did not publish the same version and acceptance time")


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


def read_transcript_source(token, done, search_hit, query):
    task_id = done["asr"]["taskId"]
    task_path = f"{ASR_TASKS}/{task_id}"
    task = request("GET", task_path, token)
    require(task["taskId"] == task_id and task["noteId"] == done["noteId"] and
            task["versionId"] == done["versionId"] and task["phase"] == "Succeeded" and
            task["totalSegments"] == 1,
            "ASR task did not bind the successful fixture to the same note/version")
    page = request("GET", f"{task_path}/segments?offset=0&limit=1", token)
    require(page["total"] == 1 and len(page["items"]) == 1,
            "Expected exactly one ASR segment in the fixture")
    segment = page["items"][0]
    transcript = segment.get("transcript") or ""
    require(segment["index"] == 0 and segment["status"] == "Succeeded" and query in transcript,
            "Search term did not come from the successfully transcribed segment")
    locations = [location for location in search_hit["fieldLocations"]
                 if location["field"] == "transcript"]
    identified = [location for location in locations if any(
        location.get(key) is not None for key in ("versionId", "taskId", "segmentIndex"))]
    if identified:
        require(any(location.get("taskId") == task_id and
                    location.get("versionId") == task["versionId"] and
                    location.get("segmentIndex") == segment["index"] and
                    (location.get("evidenceId") is None or
                     location["evidenceId"] == segment.get("evidenceId"))
                    for location in identified),
                "Search location does not identify the segment returned by the ASR API")
    return {"noteId": task["noteId"], "versionId": task["versionId"], "taskId": task_id,
            "segmentIndex": segment["index"], "status": segment["status"],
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
    version_id = package["versionId"]
    evidence.update({"noteId": note_id, "versionId": version_id,
                     "recordingIds": [recording["id"] for recording in recordings]})
    if with_audio:
        publish_with_resume(token, package, evidence.setdefault("uploadResume", {}))
    else:
        status, payload, failed_at = api.publish_note_version(token, package)
        require(status == 200, f"Frozen upload {failed_at} {response_error(status, payload, {})}")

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
        transcript_query = "真实浏览器核对"
        evidence["transcriptSearch"] = check_search_hit(token, note_id, transcript_query, "transcript")
        evidence["transcriptSource"] = read_transcript_source(
            token, done, evidence["transcriptSearch"], transcript_query)
        if os.environ.get("A02A04_STRICT") == "1":
            require(evidence["transcriptSource"]["locationIncludesIdentity"],
                    "Strict acceptance requires versionId, taskId and segmentIndex in the search hit")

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
