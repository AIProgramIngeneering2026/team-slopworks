#!/usr/bin/env python3
"""Merge Cobertura coverage reports across test projects and enforce line coverage thresholds."""

from __future__ import annotations

import argparse
import posixpath
import sys
import xml.etree.ElementTree as ET
from pathlib import Path


def normalize_path(raw_path: str) -> str:
    """Normalize path separators and collapse redundant segments for cross-platform merging."""
    normalized = raw_path.replace("\\", "/").strip()
    if not normalized:
        return ""
    return posixpath.normpath(normalized)


def resolve_filename(sources: list[str], raw_filename: str) -> str:
    """Resolve a Cobertura class filename against report <sources> to avoid duplicate keys."""
    norm_raw = normalize_path(raw_filename)
    if not norm_raw:
        return ""

    # Already an absolute POSIX or Windows path.
    if norm_raw.startswith("/") or (len(norm_raw) >= 3 and norm_raw[1:3] == ":/"):
        return norm_raw

    if len(sources) == 1:
        base = sources[0].replace("\\", "/").rstrip("/")
        return normalize_path(f"{base}/{norm_raw}")

    for src in sources:
        candidate = Path(src) / raw_filename
        if candidate.exists():
            return normalize_path(str(candidate))

    if sources:
        base = sources[0].replace("\\", "/").rstrip("/")
        return normalize_path(f"{base}/{norm_raw}")

    return norm_raw


def is_excluded_file(normalized_filename: str) -> bool:
    """Exclude EF migrations and generated AssemblyInfo files from coverage calculation."""
    if "/Migrations/" in normalized_filename or normalized_filename.startswith("Migrations/"):
        return True
    if normalized_filename.endswith("AssemblyInfo.cs"):
        return True
    return False


def collect_coverage(results_dir: Path) -> tuple[list[Path], dict[tuple[str, str, int], int]]:
    """Parse and merge all Cobertura XML files under results_dir using max hits per line."""
    report_files = sorted(results_dir.rglob("coverage.cobertura.xml"))
    merged_lines: dict[tuple[str, str, int], int] = {}

    for report_path in report_files:
        tree = ET.parse(report_path)
        root = tree.getroot()
        sources = [
            (source.text or "").strip()
            for source in root.findall("./sources/source")
            if (source.text or "").strip()
        ]
        for package in root.findall("./packages/package"):
            package_name = (package.get("name") or "").strip()
            if not package_name:
                continue
            for cls in package.findall("./classes/class"):
                raw_filename = cls.get("filename") or ""
                norm_filename = resolve_filename(sources, raw_filename)
                if is_excluded_file(norm_filename):
                    continue
                for line in cls.findall("./lines/line"):
                    number_raw = line.get("number")
                    hits_raw = line.get("hits")
                    if number_raw is None or hits_raw is None:
                        continue
                    line_number = int(number_raw)
                    hits = int(hits_raw)
                    key = (package_name, norm_filename, line_number)
                    previous = merged_lines.get(key)
                    if previous is None or hits > previous:
                        merged_lines[key] = hits

    return report_files, merged_lines


def aggregate_by_assembly(
    merged_lines: dict[tuple[str, str, int], int],
) -> dict[str, tuple[int, int]]:
    """Aggregate merged line hits into (covered_lines, valid_lines) per assembly."""
    stats: dict[str, list[int]] = {}
    for (package_name, _filename, _line_number), hits in merged_lines.items():
        covered, valid = stats.get(package_name, [0, 0])
        valid += 1
        if hits > 0:
            covered += 1
        stats[package_name] = [covered, valid]
    return {name: (counts[0], counts[1]) for name, counts in sorted(stats.items())}


def calc_pct(covered: int, valid: int) -> float:
    return (covered / valid * 100.0) if valid > 0 else 0.0


def parse_args(argv: list[str] | None = None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(
        description="Check merged Cobertura line coverage against project thresholds."
    )
    parser.add_argument(
        "--results-dir",
        default="TestResults",
        help="Directory containing Cobertura XML coverage reports (default: TestResults).",
    )
    parser.add_argument(
        "--min-total",
        type=float,
        default=80.0,
        help="Minimum required total line coverage percentage (default: 80.0).",
    )
    parser.add_argument(
        "--min-core",
        type=float,
        default=85.0,
        help="Minimum required line coverage percentage for core assemblies (default: 85.0).",
    )
    parser.add_argument(
        "--core-assemblies",
        default="TeamSlopworks.Domain,TeamSlopworks.Application",
        help=(
            "Comma-separated list of core assembly names "
            "(default: TeamSlopworks.Domain,TeamSlopworks.Application)."
        ),
    )
    return parser.parse_args(argv)


def main(argv: list[str] | None = None) -> int:
    args = parse_args(argv)
    results_dir = Path(args.results_dir)
    if not results_dir.exists():
        print(
            f"COVERAGE GATE FAILED: results directory not found: {results_dir}",
            file=sys.stderr,
        )
        return 1

    report_files, merged_lines = collect_coverage(results_dir)
    if not report_files:
        print(
            f"COVERAGE GATE FAILED: no coverage.cobertura.xml files found in {results_dir}",
            file=sys.stderr,
        )
        return 1

    assembly_stats = aggregate_by_assembly(merged_lines)
    if not assembly_stats:
        print(
            f"COVERAGE GATE FAILED: no measurable source lines found in {len(report_files)} report(s)",
            file=sys.stderr,
        )
        return 1

    core_assemblies = [
        name.strip() for name in args.core_assemblies.split(",") if name.strip()
    ]
    core_set = set(core_assemblies)

    total_covered = sum(covered for covered, _ in assembly_stats.values())
    total_valid = sum(valid for _, valid in assembly_stats.values())
    total_pct = calc_pct(total_covered, total_valid)

    name_width = max(len("Assembly"), max(len(name) for name in assembly_stats))
    print(f"{'Assembly':<{name_width}}  {'Covered':>7}  {'Valid':>5}  {'Line %':>7}  Threshold")
    for assembly_name, (covered, valid) in assembly_stats.items():
        pct = calc_pct(covered, valid)
        threshold_str = f">= {args.min_core:.1f}%" if assembly_name in core_set else ""
        print(
            f"{assembly_name:<{name_width}}  {covered:>7}  {valid:>5}  {pct:>6.1f}%  {threshold_str}".rstrip()
        )
    print(
        f"{'TOTAL':<{name_width}}  {total_covered:>7}  {total_valid:>5}  {total_pct:>6.1f}%  >= {args.min_total:.1f}%"
    )

    failures: list[str] = []
    if total_valid == 0 or total_pct < args.min_total:
        failures.append(
            f"TOTAL line coverage {total_pct:.1f}% is below minimum {args.min_total:.1f}%"
        )

    for core_name in core_assemblies:
        if core_name not in assembly_stats:
            failures.append(f"core assembly '{core_name}' is missing from coverage report")
            continue
        covered, valid = assembly_stats[core_name]
        pct = calc_pct(covered, valid)
        if valid == 0 or pct < args.min_core:
            failures.append(
                f"core assembly '{core_name}' line coverage {pct:.1f}% is below minimum {args.min_core:.1f}%"
            )

    if failures:
        print(f"COVERAGE GATE FAILED: {'; '.join(failures)}")
        return 1

    print("COVERAGE GATE PASSED")
    return 0


if __name__ == "__main__":
    sys.exit(main())
