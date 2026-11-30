#!/usr/bin/env python3
"""Fail closed unless both PostgreSQL test projects ran and passed without skips."""

from __future__ import annotations

import sys
import xml.etree.ElementTree as ET
from pathlib import Path


EXPECTED_RESULTS = {
    "api/api-postgres.trx": "API",
    "worker/worker-postgres.trx": "worker",
}


def main() -> int:
    if len(sys.argv) != 2:
        print(f"Usage: {Path(sys.argv[0]).name} RESULTS_DIRECTORY", file=sys.stderr)
        return 2

    results_dir = Path(sys.argv[1])
    summary: list[str] = ["| Test project | Passed | Total | Skipped |", "| --- | ---: | ---: | ---: |"]
    failures: list[str] = []
    for relative_path, project in EXPECTED_RESULTS.items():
        result_path = results_dir / relative_path
        if not result_path.is_file():
            failures.append(f"{project}: missing test result {result_path}")
            continue

        try:
            root = ET.parse(result_path).getroot()
        except ET.ParseError as error:
            failures.append(f"{project}: invalid TRX report: {error}")
            continue

        counters = next((node for node in root.iter() if node.tag.endswith("Counters")), None)
        if counters is None:
            failures.append(f"{project}: TRX report has no counters")
            continue

        def count(name: str) -> int:
            return int(counters.attrib.get(name, "0"))

        total = count("total")
        passed = count("passed")
        skipped = count("notExecuted") + count("inconclusive") + count("notRunnable")
        summary.append(f"| {project} | {passed} | {total} | {skipped} |")
        if total == 0:
            failures.append(f"{project}: no PostgreSQL tests were selected")
        if skipped:
            failures.append(f"{project}: {skipped} PostgreSQL tests were skipped or not runnable")
        if count("failed") or count("error") or count("timeout") or count("aborted"):
            failures.append(f"{project}: one or more PostgreSQL tests failed")
        if passed != total:
            failures.append(f"{project}: passed {passed} of {total} selected PostgreSQL tests")

    (results_dir / "summary.md").write_text("\n".join(summary) + "\n", encoding="utf-8")
    print("\n".join(summary))
    if failures:
        print("\n".join(f"ERROR: {failure}" for failure in failures), file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
