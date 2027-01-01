#!/usr/bin/env python3
"""VirusTotal gate for release artifacts.

Usage:
  python tools/vt_scan.py <artifact> [--upload] [--allowlist PATH]
                          [--json PATH] [--summary PATH] [--timeout SECONDS]

Environment:
  VT_API_KEY  VirusTotal API key; never printed or written to a report.

Exit codes:
  0  a valid report exists and every detection is covered by the allowlist
  1  usage, configuration, allowlist, API or report validation failure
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
NON_DETECTION_CATEGORIES = (
    "undetected",
    "harmless",
    "timeout",
    "confirmed-timeout",
    "failure",
    "type-unsupported",
)
KNOWN_CATEGORIES = DETECTION_CATEGORIES + NON_DETECTION_CATEGORIES
STAT_KEYS = KNOWN_CATEGORIES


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

    if not isinstance(document, dict):
        raise RuntimeError("Allowlist {0} is not a JSON object.".format(path))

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
        if not all(isinstance(name, str) and name.strip() for name in names):
            raise RuntimeError("Allowlist entry {0} has an invalid name.".format(index))
        if not isinstance(categories, list) or not categories:
            raise RuntimeError("Allowlist entry {0} has no categories.".format(index))
        if not all(isinstance(category, str) for category in categories):
            raise RuntimeError("Allowlist entry {0} has an invalid category.".format(index))

        normalized_categories = {category.strip().lower() for category in categories}
        unknown = sorted(
            category for category in normalized_categories if category not in DETECTION_CATEGORIES
        )
        if unknown:
            raise RuntimeError(
                "Allowlist entry {0} has unsupported categories: {1}".format(
                    index, ", ".join(unknown)
                )
            )

        engine = entry.get("engine", names[0].strip())
        if not isinstance(engine, str) or not engine.strip():
            raise RuntimeError("Allowlist entry {0} has an invalid engine.".format(index))

        reason = entry.get("reason", "")
        if not isinstance(reason, str):
            raise RuntimeError("Allowlist entry {0} has an invalid reason.".format(index))

        entries.append(
            {
                "engine": engine.strip(),
                "names": {name.strip().lower() for name in names},
                "categories": normalized_categories,
                "reason": reason.strip(),
            }
        )
    return entries


def validate_response(document, sha256):
    """Validates a VirusTotal file report.

    Returns (results, stats, invalid). ``invalid`` lists every structural
    problem found; an empty list means the response is coherent: the report id
    matches the local hash, every result entry has a known category, and the
    per-category stats equal the per-engine counts.
    """
    invalid = []

    if not isinstance(document, dict):
        return {}, {}, ["response_not_object"]

    data = document.get("data")
    if not isinstance(data, dict):
        return {}, {}, ["missing_data"]

    reported_id = data.get("id")
    if not isinstance(reported_id, str) or reported_id.strip().lower() != sha256.lower():
        invalid.append("data_id_mismatch")

    attributes = data.get("attributes")
    if not isinstance(attributes, dict):
        invalid.append("missing_attributes")
        return {}, {}, invalid

    raw_results = attributes.get("last_analysis_results")
    raw_stats = attributes.get("last_analysis_stats")

    if not isinstance(raw_results, dict) or not raw_results:
        invalid.append("results_missing_or_empty")
        raw_results = {}
    if not isinstance(raw_stats, dict):
        invalid.append("stats_not_object")
        raw_stats = {}

    results = {}
    counts = {}

    for engine in sorted(raw_results):
        value = raw_results[engine]
        if not isinstance(engine, str) or not engine.strip():
            invalid.append("invalid_engine_name")
            continue
        if not isinstance(value, dict):
            invalid.append("result_not_object:{0}".format(engine))
            continue
        raw_category = value.get("category")
        if not isinstance(raw_category, str):
            invalid.append("result_category_missing:{0}".format(engine))
            continue
        category = raw_category.strip().lower()
        if category not in KNOWN_CATEGORIES:
            invalid.append("unknown_category:{0}:{1}".format(engine, raw_category))
            continue
        result_text = value.get("result")
        if result_text is not None and not isinstance(result_text, str):
            invalid.append("result_text_not_string:{0}".format(engine))
            continue
        results[engine] = {
            "category": category,
            "result": result_text or "",
        }
        counts[category] = counts.get(category, 0) + 1

    stats = {}
    for key, value in raw_stats.items():
        if not isinstance(key, str) or key not in KNOWN_CATEGORIES:
            invalid.append("unknown_stats_key:{0}".format(key))
            continue
        if isinstance(value, bool) or not isinstance(value, int) or value < 0:
            invalid.append("invalid_stats_value:{0}".format(key))
            continue
        stats[key] = value

    # Every category present in either mapping is compared; a category missing
    # from one side counts as zero there.
    for category in sorted(set(stats) | set(counts)):
        reported = stats.get(category, 0)
        counted = counts.get(category, 0)
        if reported != counted:
            invalid.append(
                "stats_mismatch:{0}:reported={1},counted={2}".format(
                    category, reported, counted
                )
            )

    return results, stats, invalid


def evaluate(results, allowlist):
    allowed = []
    unexpected = []

    for engine in sorted(results):
        entry = results[engine]
        category = entry["category"]
        if category not in DETECTION_CATEGORIES:
            continue
        detection = {
            "engine": engine,
            "category": category,
            "result": entry.get("result") or "",
        }
        match = next(
            (
                allowed_entry
                for allowed_entry in allowlist
                if engine.strip().lower() in allowed_entry["names"]
                and category in allowed_entry["categories"]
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


def build_report(path, sha256, source, stats, allowed, unexpected, invalid):
    return {
        "artifact": path.name,
        "sha256": sha256,
        "link": "https://www.virustotal.com/gui/file/{0}".format(sha256),
        "source": source,
        "stats": {key: int(stats.get(key, 0)) for key in STAT_KEYS},
        "invalid": list(invalid),
        "allowed": allowed,
        "unexpected": unexpected,
        "result": "pass" if not unexpected and not invalid else "fail",
    }


def escape_cell(value):
    """Escapes a value for one Markdown table cell."""
    text = str(value if value is not None else "")
    text = text.replace("\r\n", "\n").replace("\r", "\n").replace("\n", "<br>")
    return text.replace("|", "\\|")


def render_summary(report):
    stats_text = ", ".join(
        "{0}={1}".format(key, report["stats"].get(key, 0)) for key in STAT_KEYS
    )
    lines = [
        "## VirusTotal scan",
        "",
        "- Artifact: `{0}`".format(report["artifact"]),
        "- SHA-256: `{0}`".format(report["sha256"]),
        "- Report: {0}".format(report["link"]),
        "- Report source: {0}".format(report["source"]),
        "- Stats: {0}".format(stats_text),
        "- Result: **{0}**".format("PASS" if report["result"] == "pass" else "FAIL"),
        "",
    ]

    if report.get("invalid"):
        lines.extend(["### Invalid report", ""])
        for problem in report["invalid"]:
            lines.append("- {0}".format(escape_cell(problem)))
        lines.append("")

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
                    escape_cell(detection["engine"]),
                    escape_cell(detection["category"]),
                    escape_cell(detection["result"] or "-"),
                    escape_cell(detection.get("allowlist_engine", "")),
                    escape_cell(detection.get("allowlist_reason", "")),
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
                    escape_cell(detection["engine"]),
                    escape_cell(detection["category"]),
                    escape_cell(detection["result"] or "-"),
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

        results, stats, invalid = validate_response(report_document, sha256)
        allowed, unexpected = evaluate(results, allowlist)
        report = build_report(
            artifact, sha256, source, stats, allowed, unexpected, invalid
        )
        write_report(report, arguments.json_path, arguments.summary_path)
    except RuntimeError as error:
        print(str(error), file=sys.stderr)
        return 1

    print("artifact: {0}".format(report["artifact"]))
    print("sha256: {0}".format(report["sha256"]))
    print("report: {0}".format(report["link"]))
    print(
        "stats: {0}".format(
            " ".join("{0}={1}".format(key, report["stats"][key]) for key in STAT_KEYS)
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
    for problem in report["invalid"]:
        print("INVALID: {0}".format(problem))
    print("result: {0}".format("PASS" if report["result"] == "pass" else "FAIL"))

    if report["unexpected"]:
        return 2
    if report["invalid"]:
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
