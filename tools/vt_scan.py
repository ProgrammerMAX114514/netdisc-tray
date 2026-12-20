#!/usr/bin/env python3
"""VirusTotal gate for release artifacts.

Usage:
  python tools/vt_scan.py <artifact> [--upload] [--allowlist PATH]
                          [--json PATH] [--summary PATH] [--timeout SECONDS]

Environment:
  VT_API_KEY  VirusTotal API key; never printed or written to a report.

Exit codes:
  0  a report exists and every detection is covered by the allowlist
  1  usage, configuration, allowlist or API failure
  2  at least one detection is not covered by the allowlist
  3  no report exists for the artifact and --upload was not given
"""

import argparse
import hashlib
import json
import os
import sys
import time
import urllib.error
import urllib.request
import uuid
from pathlib import Path

API_BASE = "https://www.virustotal.com/api/v3"
POLL_SECONDS = 20
REQUEST_TIMEOUT_SECONDS = 60
RETRYABLE_STATUS = (429, 500, 502, 503, 504)
DETECTION_CATEGORIES = ("malicious", "suspicious")
STAT_KEYS = ("malicious", "suspicious", "undetected", "harmless")


def sha256_file(path):
    digest = hashlib.sha256()
    with path.open("rb") as handle:
        for chunk in iter(lambda: handle.read(1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest()


def request_json(url, api_key, body=None, content_type=None):
    """Returns the decoded JSON response, or None for HTTP 404."""
    headers = {"x-apikey": api_key, "accept": "application/json"}
    if content_type:
        headers["Content-Type"] = content_type

    last_error = None
    for attempt in range(4):
        request = urllib.request.Request(
            url,
            data=body,
            headers=headers,
            method="POST" if body is not None else "GET",
        )
        try:
            with urllib.request.urlopen(request, timeout=REQUEST_TIMEOUT_SECONDS) as response:
                payload = response.read().decode("utf-8")
            return json.loads(payload)
        except urllib.error.HTTPError as error:
            if error.code == 404:
                return None
            if error.code in RETRYABLE_STATUS and attempt < 3:
                retry_after = error.headers.get("Retry-After") if error.headers else None
                delay = float(retry_after) if retry_after else 5.0 * (attempt + 1)
                time.sleep(max(delay, 5.0 * (attempt + 1)))
                last_error = error
                continue
            raise RuntimeError(
                "VirusTotal API error {0}: {1}".format(error.code, error.reason)
            ) from error
        except urllib.error.URLError as error:
            last_error = error
            if attempt < 3:
                time.sleep(5.0 * (attempt + 1))
                continue
            raise RuntimeError(
                "VirusTotal request failed: {0}".format(error.reason)
            ) from error

    raise RuntimeError("VirusTotal request failed: {0}".format(last_error))


def upload_file(path, api_key):
    boundary = "----vt-scan-{0}".format(uuid.uuid4().hex)
    filename = path.name.replace('"', "_")
    content = path.read_bytes()
    parts = [
        "--{0}".format(boundary).encode("ascii"),
        'Content-Disposition: form-data; name="file"; filename="{0}"'.format(filename).encode("ascii"),
        b"Content-Type: application/octet-stream",
        b"",
        content,
        "--{0}--".format(boundary).encode("ascii"),
        b"",
    ]
    body = b"\r\n".join(parts)
    response = request_json(
        API_BASE + "/files",
        api_key,
        body=body,
        content_type="multipart/form-data; boundary={0}".format(boundary),
    )
    if not response:
        raise RuntimeError("VirusTotal upload returned an empty response.")
    analysis_id = response.get("data", {}).get("id")
    if not analysis_id:
        raise RuntimeError("VirusTotal upload response has no analysis id.")
    return analysis_id


def wait_for_analysis(analysis_id, api_key, deadline):
    url = "{0}/analyses/{1}".format(API_BASE, analysis_id)
    while True:
        response = request_json(url, api_key)
        if response is None:
            raise RuntimeError("VirusTotal analysis {0} disappeared.".format(analysis_id))
        status = response.get("data", {}).get("attributes", {}).get("status")
        if status == "completed":
            return
        if time.monotonic() >= deadline:
            raise RuntimeError(
                "Timed out waiting for VirusTotal analysis {0} (last status: {1}).".format(
                    analysis_id, status
                )
            )
        remaining = max(0.0, deadline - time.monotonic())
        time.sleep(min(POLL_SECONDS, remaining))


def load_allowlist(path):
    try:
        document = json.loads(path.read_text(encoding="utf-8"))
    except (OSError, ValueError) as error:
        raise RuntimeError("Cannot read allowlist {0}: {1}".format(path, error)) from error

    engines = document.get("engines")
    if not isinstance(engines, list):
        raise RuntimeError("Allowlist {0} has no 'engines' list.".format(path))

    entries = []
    for index, entry in enumerate(engines):
        if not isinstance(entry, dict):
            raise RuntimeError("Allowlist entry {0} is not an object.".format(index))
        names = entry.get("names")
        categories = entry.get("categories")
        if not isinstance(names, list) or not names:
            raise RuntimeError("Allowlist entry {0} has no names.".format(index))
        if not isinstance(categories, list) or not categories:
            raise RuntimeError("Allowlist entry {0} has no categories.".format(index))
        unknown = [name for name in categories if name not in DETECTION_CATEGORIES]
        if unknown:
            raise RuntimeError(
                "Allowlist entry {0} has unsupported categories: {1}".format(
                    index, ", ".join(str(name) for name in unknown)
                )
            )
        entries.append(
            {
                "engine": str(entry.get("engine", names[0])).strip(),
                "names": {str(name).strip().lower() for name in names if str(name).strip()},
                "categories": {str(name).strip().lower() for name in categories},
                "reason": str(entry.get("reason", "")).strip(),
            }
        )
    return entries


def evaluate(results, allowlist):
    allowed = []
    unexpected = []

    for engine in sorted(results):
        result = results[engine]
        if not isinstance(result, dict):
            continue
        category = str(result.get("category", "")).strip().lower()
        if category not in DETECTION_CATEGORIES:
            continue
        detection = {
            "engine": engine,
            "category": category,
            "result": str(result.get("result") or ""),
        }
        match = next(
            (
                entry
                for entry in allowlist
                if engine.lower() in entry["names"] and category in entry["categories"]
            ),
            None,
        )
        if match is None:
            unexpected.append(detection)
        else:
            detection["allowlist_engine"] = match["engine"]
            detection["allowlist_reason"] = match["reason"]
            allowed.append(detection)

    return allowed, unexpected


def build_report(path, sha256, source, stats, allowed, unexpected):
    return {
        "artifact": path.name,
        "sha256": sha256,
        "link": "https://www.virustotal.com/gui/file/{0}".format(sha256),
        "source": source,
        "stats": {key: int(stats.get(key, 0) or 0) for key in STAT_KEYS},
        "allowed": allowed,
        "unexpected": unexpected,
        "result": "pass" if not unexpected else "fail",
    }


def render_summary(report):
    lines = [
        "## VirusTotal scan",
        "",
        "- Artifact: `{0}`".format(report["artifact"]),
        "- SHA-256: `{0}`".format(report["sha256"]),
        "- Report: {0}".format(report["link"]),
        "- Report source: {0}".format(report["source"]),
        "- Stats: malicious={0}, suspicious={1}, undetected={2}, harmless={3}".format(
            report["stats"]["malicious"],
            report["stats"]["suspicious"],
            report["stats"]["undetected"],
            report["stats"]["harmless"],
        ),
        "- Result: **{0}**".format("PASS" if report["result"] == "pass" else "FAIL"),
        "",
    ]

    if report["allowed"]:
        lines.extend(
            [
                "### Allowlisted detections",
                "",
                "| Engine | Category | Result | Allowlist entry | Reason |",
                "| --- | --- | --- | --- | --- |",
            ]
        )
        for detection in report["allowed"]:
            lines.append(
                "| {0} | {1} | {2} | {3} | {4} |".format(
                    detection["engine"],
                    detection["category"],
                    detection["result"] or "-",
                    detection.get("allowlist_engine", ""),
                    detection.get("allowlist_reason", ""),
                )
            )
        lines.append("")

    if report["unexpected"]:
        lines.extend(
            [
                "### Unexpected detections",
                "",
                "| Engine | Category | Result |",
                "| --- | --- | --- |",
            ]
        )
        for detection in report["unexpected"]:
            lines.append(
                "| {0} | {1} | {2} |".format(
                    detection["engine"], detection["category"], detection["result"] or "-"
                )
            )
        lines.append("")

    return "\n".join(lines) + "\n"


def write_report(report, json_path, summary_path):
    if json_path:
        json_path.parent.mkdir(parents=True, exist_ok=True)
        json_path.write_text(
            json.dumps(report, indent=2, sort_keys=False) + "\n", encoding="utf-8"
        )
    if summary_path:
        summary_path.parent.mkdir(parents=True, exist_ok=True)
        with summary_path.open("a", encoding="utf-8", newline="\n") as handle:
            handle.write(render_summary(report))


def parse_arguments(argv):
    parser = argparse.ArgumentParser(description="Check a release artifact on VirusTotal.")
    parser.add_argument("artifact", type=Path, help="file to check")
    parser.add_argument(
        "--upload",
        action="store_true",
        help="upload the artifact when no report exists for its hash",
    )
    parser.add_argument(
        "--allowlist",
        type=Path,
        default=Path(__file__).resolve().parent / "vt-allowlist.json",
        help="JSON file with accepted false-positive engines",
    )
    parser.add_argument("--json", dest="json_path", type=Path, help="write the report as JSON")
    parser.add_argument(
        "--summary", dest="summary_path", type=Path, help="append a Markdown summary to this file"
    )
    parser.add_argument(
        "--timeout",
        type=int,
        default=900,
        help="seconds to wait for an uploaded analysis (default: 900)",
    )
    return parser.parse_args(argv)


def main(argv=None):
    arguments = parse_arguments(sys.argv[1:] if argv is None else argv)

    api_key = os.environ.get("VT_API_KEY", "").strip()
    if not api_key:
        print("VT_API_KEY is not set.", file=sys.stderr)
        return 1

    artifact = arguments.artifact
    if not artifact.is_file():
        print("Artifact not found: {0}".format(artifact), file=sys.stderr)
        return 1

    try:
        allowlist = load_allowlist(arguments.allowlist)
        sha256 = sha256_file(artifact)
        report_document = request_json(
            "{0}/files/{1}".format(API_BASE, sha256), api_key
        )
        source = "existing"

        if report_document is None:
            if not arguments.upload:
                print(
                    "No VirusTotal report exists for {0}; rerun with --upload.".format(sha256),
                    file=sys.stderr,
                )
                return 3
            print("No report exists for {0}; uploading {1} ...".format(sha256, artifact.name))
            analysis_id = upload_file(artifact, api_key)
            wait_for_analysis(analysis_id, api_key, time.monotonic() + arguments.timeout)
            report_document = request_json(
                "{0}/files/{1}".format(API_BASE, sha256), api_key
            )
            if report_document is None:
                raise RuntimeError(
                    "Analysis {0} finished but the file report is still unavailable.".format(
                        analysis_id
                    )
                )
            source = "uploaded"

        attributes = report_document.get("data", {}).get("attributes", {})
        stats = attributes.get("last_analysis_stats", {})
        results = attributes.get("last_analysis_results", {})
        allowed, unexpected = evaluate(results, allowlist)
        report = build_report(artifact, sha256, source, stats, allowed, unexpected)
        write_report(report, arguments.json_path, arguments.summary_path)
    except RuntimeError as error:
        print(str(error), file=sys.stderr)
        return 1

    print("artifact: {0}".format(report["artifact"]))
    print("sha256: {0}".format(report["sha256"]))
    print("report: {0}".format(report["link"]))
    print(
        "stats: malicious={0} suspicious={1} undetected={2} harmless={3}".format(
            report["stats"]["malicious"],
            report["stats"]["suspicious"],
            report["stats"]["undetected"],
            report["stats"]["harmless"],
        )
    )
    for detection in report["allowed"]:
        print(
            "allowlisted: {0} ({1}: {2}) - {3}".format(
                detection["engine"],
                detection["category"],
                detection["result"] or "-",
                detection.get("allowlist_engine", ""),
            )
        )
    for detection in report["unexpected"]:
        print(
            "UNEXPECTED: {0} ({1}: {2})".format(
                detection["engine"], detection["category"], detection["result"] or "-"
            )
        )
    print("result: {0}".format("PASS" if report["result"] == "pass" else "FAIL"))
    return 0 if report["result"] == "pass" else 2


if __name__ == "__main__":
    sys.exit(main())
