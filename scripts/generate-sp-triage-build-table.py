#!/usr/bin/env python3
"""generate-sp-triage-build-table.py: writes the generated support list in scripts/SQLDBA.ORG.sp_triage.sql from
Config/sql-build-catalogue.json.

Lane bundle-sp-triage-and-alerts, member hand-kept-build-reference-sp-triage-support-table, 2026-11-25; defect class
hand-kept-build-reference (meta defect-classes/hand-kept-build-reference.md).

INVARIANT. sp_triage judges a server's support status from ONE reference generated from Microsoft's published list, the
build catalogue. No hand-kept build range or support date sits in a shipped .sql. This script owns the lines from its
BEGIN GENERATED marker to its END GENERATED marker, both included, and nothing else in the file. The C# census
SpTriageBuildTableCensusTests ports build_block() and fails when the block in the script and the catalogue differ (drift),
and when its port and this script disagree on the fixture catalogue (parity: Tests/SQLTriage.Tests/Fixtures/
sp-triage-build-block-2026-11-10.sql is this script's --print output for Fixtures/sql-build-catalogue-2026-11-10.json).
If you change the block's shape here, change the port there and regenerate that fixture in the same commit.

USAGE (standard library only, so python -I works)
  python -I scripts/generate-sp-triage-build-table.py --catalogue <catalogue.json> --sp-triage <sp_triage.sql>
  python -I scripts/generate-sp-triage-build-table.py --catalogue <catalogue.json> --print
--sp-triage writes ONLY the file it is given, keeps that file's own line endings and BOM, and writes only when the block
changed. --print writes the block to stdout with LF line endings and one final newline. scripts/update-build-catalogue.py
calls write_sp_triage() after it wrote the DEFAULT catalogue, or when it is given --sp-triage.

EXIT 0 written or already current (or printed) | 2 the catalogue is refused (G1-G6 below); nothing written |
     3 bad command line, an unreadable file, or the markers missing, repeated or out of order; nothing written.

REFUSALS (exit 2; the message names the version; nothing is written):
  G1 a version with no builds; G2 a version whose builds span two (major, minor) pairs; G3 two versions with the same
  (major, minor); G4 mainstreamSupportEnds or extendedSupportEnds missing or not yyyy-mm-dd; G5 lastUpdated missing or
  not ISO 8601 UTC-or-offset; G6 a build string that is not four numeric parts.
"""
import argparse
import datetime
import json
import re
import sys

BEGIN_PREFIX = "/* BEGIN GENERATED: sql-build-catalogue"
END_PREFIX = "/* END GENERATED: sql-build-catalogue"
BEGIN = (BEGIN_PREFIX + " (scripts/generate-sp-triage-build-table.py, run by scripts/update-build-catalogue.py); "
         "do not edit by hand */")
END = END_PREFIX + " */"
INDENT = "\t"
INSERT = ("INSERT INTO @SupportList (VersionLabel, Major, Minor, MainstreamEnds, ExtendedEnds, CatalogueDate) "
          "VALUES (N'{label}', {major}, {minor}, '{mainstream}', '{extended}', '{catalogue}');")
TABLE = [
    "DECLARE @SupportList TABLE",
    "(",
    "\tVersionLabel [NVARCHAR] (20)",
    "\t, Major [INT]",
    "\t, Minor [INT]",
    "\t, MainstreamEnds [DATE]",
    "\t, ExtendedEnds [DATE]",
    "\t, CatalogueDate [DATE]",
    ");",
]

EXIT_OK = 0
EXIT_REFUSED = 2
EXIT_USAGE = 3

_DATE = re.compile(r"^\d{4}-\d{2}-\d{2}$")
_ISO = re.compile(r"^(\d{4}-\d{2}-\d{2})T\d{2}:\d{2}:\d{2}(\.\d+)?(Z|[+-]\d{2}:\d{2})$")
_BUILD = re.compile(r"^\d+\.\d+\.\d+\.\d+$")


class Refused(Exception):
    """The catalogue cannot give a trustworthy block (G1-G6)."""


class BadTarget(Exception):
    """The target file cannot take the block (markers missing, repeated or out of order)."""


def _date(value, what, version):
    if not isinstance(value, str) or not _DATE.match(value):
        raise Refused(f"G4: version {version}: {what} is {value!r}, not yyyy-mm-dd")
    try:
        datetime.date.fromisoformat(value)
    except ValueError:
        raise Refused(f"G4: version {version}: {what} is {value!r}, not a real date")
    return value


def rows(catalogue):
    """Validates the catalogue (G1-G6) and returns (catalogue date, [(label, major, minor, mainstream, extended)]),
    ordered by major then minor."""
    if not isinstance(catalogue, dict):
        raise Refused("the catalogue is not a JSON object")
    last = catalogue.get("lastUpdated")
    m = _ISO.match(last) if isinstance(last, str) else None
    if not m:
        raise Refused(f"G5: lastUpdated is {last!r}, not an ISO 8601 date and time")
    try:
        datetime.date.fromisoformat(m.group(1))
    except ValueError:
        raise Refused(f"G5: lastUpdated is {last!r}, not a real date")
    versions = catalogue.get("versions")
    if not isinstance(versions, dict) or not versions:
        raise Refused("the catalogue has no versions")
    out = []
    seen = {}
    for version, v in versions.items():
        builds = v.get("builds") if isinstance(v, dict) else None
        if not builds:
            raise Refused(f"G1: version {version} has no builds")
        pairs = set()
        for b in builds:
            text = b.get("build") if isinstance(b, dict) else None
            if not isinstance(text, str) or not _BUILD.match(text):
                raise Refused(f"G6: version {version}: build {text!r} is not four numeric parts")
            parts = text.split(".")
            pairs.add((int(parts[0]), int(parts[1])))
        if len(pairs) != 1:
            raise Refused(f"G2: version {version}: its builds span {len(pairs)} (major, minor) pairs: {sorted(pairs)}")
        pair = pairs.pop()
        if pair in seen:
            raise Refused(f"G3: versions {seen[pair]} and {version} share (major, minor) {pair}")
        seen[pair] = version
        mainstream = _date(v.get("mainstreamSupportEnds"), "mainstreamSupportEnds", version)
        extended = _date(v.get("extendedSupportEnds"), "extendedSupportEnds", version)
        label = re.sub(r"(\d)R2$", r"\1 R2", version)
        out.append((label, pair[0], pair[1], mainstream, extended))
    out.sort(key=lambda r: (r[1], r[2]))
    return m.group(1), out


def build_block(catalogue):
    """The block's lines joined with LF, no final newline. Ported to C# in SpTriageBuildTableCensusTests.BuildBlock."""
    date, versions = rows(catalogue)
    lines = [INDENT + BEGIN] + [INDENT + t for t in TABLE]
    for label, major, minor, mainstream, extended in versions:
        lines.append(INDENT + INSERT.format(label=label.replace("'", "''"), major=major, minor=minor,
                                            mainstream=mainstream, extended=extended, catalogue=date))
    lines.append(INDENT + END)
    return "\n".join(lines)


def rewrite(text, block):
    """Returns text with the marker lines and everything between them replaced by block, in text's own line endings."""
    nl = "\r\n" if "\r\n" in text else "\n"
    lines = text.split(nl)
    begins = [i for i, l in enumerate(lines) if l.strip().startswith(BEGIN_PREFIX)]
    ends = [i for i, l in enumerate(lines) if l.strip().startswith(END_PREFIX)]
    if len(begins) != 1 or len(ends) != 1 or begins[0] > ends[0]:
        raise BadTarget(f"expected one BEGIN and one END marker in that order; found {len(begins)} BEGIN and {len(ends)} END")
    return nl.join(lines[:begins[0]] + block.split("\n") + lines[ends[0] + 1:])


def write_sp_triage(catalogue_path, sp_triage_path):
    """Reads the catalogue, rewrites the block in sp_triage_path. Returns True when the file changed.
    Raises Refused, BadTarget, OSError or ValueError (bad JSON); writes nothing on any of them."""
    with open(catalogue_path, encoding="utf-8-sig") as f:
        catalogue = json.load(f)
    block = build_block(catalogue)
    with open(sp_triage_path, "rb") as f:
        raw = f.read()
    bom = raw.startswith(b"\xef\xbb\xbf")
    text = raw[3:].decode("utf-8") if bom else raw.decode("utf-8")
    new = rewrite(text, block)
    if new == text:
        return False
    with open(sp_triage_path, "wb") as f:
        f.write((b"\xef\xbb\xbf" if bom else b"") + new.encode("utf-8"))
    return True


def main(argv=None):
    ap = argparse.ArgumentParser(description="Write sp_triage's generated support list from the build catalogue.")
    ap.add_argument("--catalogue", required=True, help="the build catalogue JSON")
    target = ap.add_mutually_exclusive_group(required=True)
    target.add_argument("--sp-triage", help="the sp_triage .sql to rewrite (only this file is written)")
    target.add_argument("--print", action="store_true", help="print the block (LF) instead of writing")
    try:
        args = ap.parse_args(argv)
    except SystemExit as e:
        return EXIT_OK if e.code == 0 else EXIT_USAGE
    try:
        if args.print:
            with open(args.catalogue, encoding="utf-8-sig") as f:
                block = build_block(json.load(f))
            sys.stdout.buffer.write((block + "\n").encode("utf-8"))
            return EXIT_OK
        changed = write_sp_triage(args.catalogue, args.sp_triage)
    except Refused as e:
        print(f"REFUSED: {e}. Nothing written.", file=sys.stderr)
        return EXIT_REFUSED
    except (BadTarget, OSError, ValueError) as e:
        print(f"FAILED: {type(e).__name__}: {e}. Nothing written.", file=sys.stderr)
        return EXIT_USAGE
    print(f"{'WROTE' if changed else 'CURRENT'}: {args.sp_triage}")
    return EXIT_OK


if __name__ == "__main__":
    sys.exit(main())
