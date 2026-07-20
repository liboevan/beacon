#!/usr/bin/env python3
"""Beacon test helper -- reads one sid-file JSON record and asserts a set of
key=value expectations against it (exact string comparison). Used by
tests/run.sh; not part of the shipped product.

Usage:
    assert_sid.py <path-to-sid-file.json> key=val [key=val ...]

Prints "OK" and exits 0 if every expectation matches. Prints "FAIL: ..." (one
line per mismatch) plus the actual record, and exits 1, otherwise. Exits 1
with a clear message if the file is missing or unreadable -- callers that
want to assert *absence* of a file should check for it themselves rather
than calling this helper (see tests/run.sh's assert_absent).
"""
import json
import sys


def main():
    if len(sys.argv) < 2:
        print("FAIL: usage: assert_sid.py <path> key=val [key=val ...]")
        return 1

    path = sys.argv[1]
    expectations = sys.argv[2:]

    try:
        with open(path) as f:
            rec = json.load(f)
    except FileNotFoundError:
        print(f"FAIL: sid file not found: {path}")
        return 1
    except Exception as e:
        print(f"FAIL: sid file unreadable: {path}: {e}")
        return 1

    if not isinstance(rec, dict):
        print(f"FAIL: sid file did not contain a JSON object: {path}")
        return 1

    failures = []
    for exp in expectations:
        if "=" not in exp:
            failures.append(f"malformed expectation (no '='): {exp!r}")
            continue
        key, val = exp.split("=", 1)
        actual = rec.get(key)
        actual_str = "" if actual is None else str(actual)
        if actual_str != val:
            failures.append(f"{key}: expected {val!r}, got {actual_str!r}")

    if failures:
        print("FAIL: " + "; ".join(failures))
        print("record: " + json.dumps(rec, sort_keys=True))
        return 1

    print("OK")
    return 0


if __name__ == "__main__":
    sys.exit(main())
