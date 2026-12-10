"""Seed through the Test API, compare model-side input with the released DTOs, then drive Chromium."""
import base64
import importlib.util
import json
import os
from pathlib import Path
import secrets
import subprocess
import sys
from urllib.request import Request, urlopen
import uuid

from provider import ModelFixture, digest, start

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[3]
sys.path.insert(0, str(ROOT / "scripts/ci"))
spec = importlib.util.spec_from_file_location("acceptance", ROOT / "scripts/ci/api-acceptance.py")
api = importlib.util.module_from_spec(spec)
spec.loader.exec_module(api)

AI = "/api/v1/ai"
NOTES = "/api/v1/native-notes"
MODEL = "http://127.0.0.1:55990/v1/"
PROMPT = "J03 合成转写：按当前音频输出一句话。"
PHOTOS = [
    "iVBORw0KGgoAAAANSUhEUgAAAAIAAAACCAIAAAD91JpzAAAAFklEQVR4nGP8oKHBwMDAxMDAwMDAAAAP8gFEwVJxKAAAAABJRU5ErkJggg==",
    "iVBORw0KGgoAAAANSUhEUgAAAAIAAAACCAIAAAD91JpzAAAAFklEQVR4nGPUCPjAwMDAxMDAwMDAAAAQQgFsd1MS4gAAAABJRU5ErkJggg==",
]


def guid():
    return str(uuid.uuid4())


def request(method, path, token=None, body=None):
    status, payload, _ = api.call_full(method, path, token=token, body=body)
    if status not in (200, 201):
        code = payload.get("code") if isinstance(payload, dict) else None
        raise RuntimeError(f"{method} {path} HTTP {status}, code {code if isinstance(code, int) else 'unknown'}")
    return api.data_of(payload)


def blob(path, token):
    req = Request(api.BASE + path, headers={"Authorization": "Bearer " + token})
    with urlopen(req, timeout=15) as result:
        return result.read()


def model(token, name, identifier, capabilities, key, **options):
    return request("POST", AI + "/models", token, {"name": name, "model": identifier, "baseUrl": MODEL,
                   "enabled": True, "capabilities": capabilities, "timeoutSeconds": 30, "maxOutputTokens": 8192,
                   "apiKey": key, **options})


def ordinary_batch(owner, voice, api_container):
    token = owner["accessToken"]
    prefs = NOTES + "/processing/preferences"
    request("PUT", prefs, token, {"expectedRevision": request("GET", prefs, token)["revision"],
                                  "autoProcessingEnabled": False})
    config_path = NOTES + "/asr-routing/config"
    config = request("PUT", config_path, token, {"expectedRevision": request("GET", config_path, token)["revision"],
                     "defaultRoute": "cloud-multimodal", "cloudModelId": voice["id"], "consentVersion": "j03-test"})
    note_id, task_id = guid(), guid()
    clock = api.utc_ms(2026, 12, 1)
    note = {"schemaVersion": 1, "id": note_id, "title": "J03 四项核对", "revision": 1,
            "createdAtMillis": clock, "updatedAtMillis": clock, "blocks": [
                {"id": guid(), "kind": "markdown", "text": "四段合成音频"}]}
    sizes = [16000, 32000, 48000, 64000]
    recording = {"schemaVersion": 1, "id": guid(), "noteId": note_id, "createdAtMillis": clock,
                 "currentSegment": 1, "phase": "Completed", "chunks": [
                     {"segment": 1, "index": i + 1, "samples": size, "format": "wav", "mimeType": "audio/wav"}
                     for i, size in enumerate(sizes)]}
    recording["chunks"][1].update(format="opus", mimeType="audio/ogg")
    package = api.build_note_version(note_id, note, [recording], 1, clock)
    manifest = json.loads(package["manifestJson"])
    chunk = next(f for f in manifest["files"] if f.get("chunkIndex") == 2)
    source_wav = package["fileBytes"].pop(chunk["path"])
    ffmpeg = ["docker", "exec", "-i", api_container, "ffmpeg", "-nostdin", "-loglevel", "error", "-i", "pipe:0"]
    opus = subprocess.check_output([*ffmpeg, "-c:a", "libopus", "-f", "ogg", "pipe:1"], input=source_wav)
    decoded = subprocess.check_output([*ffmpeg, "-ac", "1", "-ar", "16000", "-f", "s16le", "pipe:1"], input=opus)
    assert len(decoded) == sizes[1] * 2
    chunk.update(path=chunk["path"].removesuffix(".wav") + ".opus", sizeBytes=len(opus), sha256=digest(opus))
    package["fileBytes"][chunk["path"]] = opus
    package["manifestJson"] = api.compact(manifest)
    status, _, stage = api.publish_note_version(token, package)
    assert status == 200, f"synthetic note: {stage}, HTTP {status}"
    consent = {"modelId": voice["id"], "modelRevision": voice["revision"], "endpoint": MODEL + "chat/completions",
               "presetId": "mimo-multimodal", "presetVersion": "1", "confirmed": True}
    tasks = NOTES + "/asr-tasks"
    shared = {"route": "cloud-multimodal", "executionMode": "batch", "confirmed": True, "batchScopeConfirmed": True}
    task = request("POST", tasks, token, {"taskId": task_id, "expectedUserId": owner["user"]["id"],
                   "versionId": package["versionId"], "consent": consent, "language": "zh",
                   "route": {**shared, "configRevision": config["revision"], "consentVersion": config["consentVersion"]}})
    assert task["totalSegments"] == len(sizes)
    job = request("POST", tasks + "/" + task_id + "/batch-from-task", token, {
        "clientTaskId": task_id, "sourceTaskId": task_id, "expectedUserId": owner["user"]["id"],
        "expectedSourceRevision": task["revision"], "route": {**shared, "expectedConfigRevision": config["revision"],
        "expectedConsentVersion": config["consentVersion"]}, "target": {"modelId": voice["id"],
        "modelRevision": voice["revision"], "consentRef": config["consentVersion"], "confirmed": True,
        "batchScopeConfirmed": True, "completionWindow": "24h"}, "reason": {"kind": "manual", "text": "合成审计"}
    })["job"]
    batch_path = NOTES + "/asr-routing/batches/" + job["id"]
    request("POST", batch_path + "/poll", token, {})
    saved = request("GET", batch_path, token)
    assert saved["taskId"] == task_id and saved["attemptId"] == task["attemptId"] and saved["outputImported"]
    expected_ids = [f"seg-{i}" for i in range(len(sizes))]
    assert list(ModelFixture.batch) == expected_ids
    assert ModelFixture.control == ["upload", "create", "poll"]
    items = json.loads(saved["resultJson"])["Items"]
    assert [item["CustomId"] for item in items] == expected_ids
    assert [item["Disposition"] for item in items] == [1, 1, 8, 5]
    segments = request("GET", tasks + "/" + task_id + "/segments?offset=0&limit=10", token)["items"]
    assert len(segments) == len(items)
    observed = []
    for item, size, segment in zip(items, sizes, segments, strict=True):
        ident = item["CustomId"]
        sent = ModelFixture.batch[ident]
        source = package["fileBytes"][segment["sourcePath"]]
        assert (size, digest(source)) == (segment["samples"], segment["sourceSha256"])
        expected_wire = source_wav[:44] + decoded if source == opus else source
        assert sent["format"] == "wav" and sent["bytes"] == len(expected_wire) and sent["reference"] == digest(expected_wire)
        assert sent["model"] == voice["model"] and sent["limit"] == 8192 and PROMPT in sent["prompt"]
        if item["Disposition"] == 1:
            expected_text = "0-1 | A: 合成分片 " + digest(expected_wire)[:12]
            assert item["Content"] == expected_text == segment["transcript"]
            assert segment["receiptKind"] == "batch" and segment["providerHandle"] == saved["batchId"] and segment["evidenceId"]
            assert json.loads(item["RawBody"])["choices"][0]["message"]["content"] == expected_text
        else:
            assert item["RawBody"] is None and item["Content"] is None
        observed.append({"id": ident, "samples": size, "sha256": digest(source), "wireSha256": sent["reference"],
                         "sourcePath": segment["sourcePath"], "sourceOffsetSamples": segment["sourceOffsetSamples"], "status": item["StatusCode"],
                         "outcome": item["Disposition"], "text": item["Content"], "raw": item["RawBody"]})
    return {"noteId": note_id, "batchId": job["id"], "batchPath": batch_path, "items": observed,
            "itemFields": sorted({field for item in items for field in item})}


def own_history(admin, images, voice, model_key):
    token, owner = admin["accessToken"], admin["user"]["id"]
    prompt = "J03 合成双图提示 password=普通业务文本 " + model_key
    sent = request("POST", AI + "/vision-calls", token, {"clientRequestId": guid(), "expectedUserId": owner,
                   "prompt": prompt, "systemPrompt": "J03 合成系统提示", "modelId": images["id"], "imageCount": 2,
                   "images": [{"name": name, "base64": value, "contentType": "image/png"}
                              for name, value in zip(["红图.png", "蓝图.png"], PHOTOS)],
                   "consent": {"modelId": images["id"], "modelRevision": images["revision"],
                               "endpoint": images["baseUrl"], "confirmed": True}})
    assert sent["status"] == "Succeeded", "vision call did not succeed"
    path = AI + "/requests/" + sent["logId"]
    detail = request("GET", path, token)
    assert detail["userId"] == owner and detail["responseText"] == "J03 合成双图回复"
    assert detail["contentRedacted"] and model_key not in json.dumps(detail)
    messages = json.loads(detail["requestMessagesJson"])
    assert "password=普通业务文本" in messages[-1]["content"][0]["text"]
    manifest = request("GET", path + "/images", token)
    assert len(manifest) == 2 and [m["index"] for m in manifest] == [0, 1]
    assert [m["sha256"] for m in manifest] == ModelFixture.images
    for index, material in enumerate(manifest):
        assert material["stored"] and material["sha256"] == digest(base64.b64decode(PHOTOS[index]))
        assert messages[-1]["content"][index + 1]["image_url"]["url"] == "pim-ai-image:" + material["id"]
        assert digest(blob(path + "/images/" + material["id"], token)) == material["sha256"]

    wav = api.wav_bytes(16000)
    result = request("POST", AI + "/asr-calls", token, {"clientRequestId": guid(), "expectedUserId": owner,
                     "modelId": voice["id"], "language": "zh",
                     "audio": {"name": "合成试听.wav", "format": "wav", "base64": base64.b64encode(wav).decode()},
                     "consent": {"modelId": voice["id"], "modelRevision": voice["revision"], "confirmed": True,
                                 "presetId": "mimo-multimodal", "presetVersion": "1", "endpoint": MODEL + "chat/completions"}})
    assert result["status"] == "Succeeded", "standalone ASR call did not succeed"
    audio_path = AI + "/requests/" + result["logId"]
    audio = request("GET", audio_path + "/audio", token)
    assert audio["stored"] and ModelFixture.audio == [audio["sha256"]] == [digest(wav)]
    assert blob(audio_path + "/audio/content", token) == wav
    return {"visionId": sent["logId"], "visionName": images["name"], "images": manifest,
            "audioId": result["logId"], "audioName": voice["name"], "audio": audio}


def main():
    api_container, directory = sys.argv[1:]
    assert api.BASE == "http://127.0.0.1:15993"
    start(Path(directory))
    password = "J03!" + secrets.token_hex(16)
    private_log = subprocess.check_output(["docker", "exec", api_container, "cat", "/j03/private/bootstrap.jsonl"])
    init = json.loads(private_log)["BootstrapToken"]
    request("POST", "/api/setup/initialize", body={"username": "j03-admin", "password": password, "token": init})
    admin = request("POST", "/api/v1/auth/login", body={"username": "j03-admin", "password": password})
    for name, role in [("j03-member", "user"), ("j03-diagnostics", "admin")]:
        request("POST", "/api/v1/admin/users", admin["accessToken"], {"username": name, "email": name + "@example.invalid",
                "displayName": name, "password": password, "role": role})
    member = request("POST", "/api/v1/auth/login", body={"username": "j03-member", "password": password})
    model_key = secrets.token_hex(24)
    images = model(admin["accessToken"], "J03 双图核对", "j03-vision", ["Text", "Vision"], model_key)
    voice = model(admin["accessToken"], "J03 音频核对", "mimo-v2.6-flash", ["Transcription"], secrets.token_hex(24),
                  asrPresetId="mimo-multimodal", asrPrompt=PROMPT, asrBatchBaseUrl="https://batch-api-j03.test:55991/")
    settings = AI + "/model-settings"
    request("PUT", settings, admin["accessToken"], {"expectedRevision": request("GET", settings, admin["accessToken"])["revision"],
            "enabled": True, "textModelId": images["id"], "visionModelId": images["id"], "transcriptionModelId": voice["id"]})
    history = own_history(admin, images, voice, model_key)
    batch = ordinary_batch(member, voice, api_container)
    assert api.call_full("GET", AI + "/requests", token=member["accessToken"])[0] == 403
    assert api.call_full("GET", batch["batchPath"], token=admin["accessToken"])[0] == 404
    print("J03 model-side/API readback", json.dumps({"head": os.environ["GITHUB_SHA"],
          "control": ModelFixture.control, "prompt": PROMPT, "itemFields": batch["itemFields"], "items": [
              {k: v for k, v in item.items() if k != "raw"} for item in batch["items"]],
          "vision": history["visionId"], "imageDigests": ModelFixture.images, "audioDigest": ModelFixture.audio[0],
          "memberHistory": 403, "foreignBatch": 404}, ensure_ascii=False), flush=True)
    # Pass login inputs in memory. Only the fixed outcome and non-secret synthetic identifiers are printed.
    subprocess.run(["node", str(HERE / "browser.mjs")], input=json.dumps({
        "base": api.BASE, "password": password, **history, **batch}), text=True, check=True)


if __name__ == "__main__":
    main()
