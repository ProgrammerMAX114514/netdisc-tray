#!/usr/bin/env python3
"""Repository text hygiene gate.

Rules, applied to every tracked file:

* ASCII only, unless the file name contains ".zh" (Chinese documentation).
* No UTF-8 byte order mark.
* Valid UTF-8 for Chinese documentation.
* Final newline present.
* No trailing whitespace, including the CRLF form.
* LF line endings, except for Windows batch files.

Exit code 0 means clean, 1 means at least one problem was reported.
"""

import subprocess
import sys

BINARY_SUFFIXES = ()
BATCH_SUFFIXES = (".cmd", ".bat")
CHINESE_MARKER = ".zh"
BOM = b"\xef\xbb\xbf"


def tracked_files():
    raw = subprocess.run(
        ["git", "ls-files", "-z"],
        check=True,
        stdout=subprocess.PIPE,
    ).stdout
    return [name for name in raw.split(b"\0") if name]


def check(name, data):
    base = name.rsplit("/", 1)[-1]
    chinese = CHINESE_MARKER in base
    problems = []

    if data.startswith(BOM):
        problems.append("byte-order-mark")

    if chinese:
        try:
            data.decode("utf-8")
        except UnicodeDecodeError:
            problems.append("invalid-utf8")
    elif any(byte > 127 for byte in data):
        problems.append("non-ascii")

    if data and not data.endswith(b"\n"):
        problems.append("missing-final-newline")

    if b" \n" in data or b"\t\n" in data or b" \r\n" in data or b"\t\r\n" in data:
        problems.append("trailing-whitespace")

    if b"\r\n" in data and not base.endswith(BATCH_SUFFIXES):
        problems.append("crlf-line-endings")

    return problems


def main():
    problems = []
    files = tracked_files()

    for raw_name in files:
        name = raw_name.decode("utf-8", "surrogateescape")
        with open(name, "rb") as handle:
            data = handle.read()
        for problem in check(name, data):
            problems.append((problem, name))

    for problem, name in problems:
        print("{0}: {1}".format(problem, name))

    print("checked {0} files, {1} problem(s)".format(len(files), len(problems)))
    return 1 if problems else 0


if __name__ == "__main__":
    sys.exit(main())
