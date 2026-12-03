#!/usr/bin/env python3
"""
SQL Server build catalogue refresh: writes Config/sql-build-catalogue.json from Microsoft's published sources.

INVARIANT: the catalogue is produced ONLY from Microsoft's published sources fetched in the same run, and every row is
cited. The refresh either writes a complete, fully dated, cited file or writes NOTHING and exits non-zero. A second
command re-proves the committed file against the live sources without writing:

    python scripts/update-build-catalogue.py            refresh: fetch, check, write Config/sql-build-catalogue.json
    python scripts/update-build-catalogue.py --verify   re-verify: fetch, compare with the committed file, write nothing

Sources (all fetched live, every run; there is no local fallback and no pinned date table):
  1. https://aka.ms/SQLServerbuilds -> SQLServerBuilds.xlsx on download.microsoft.com. One sheet of builds per version
     ('2025' ... '2008'), one 'Detailed Fixlist' sheet per version that has one (2025, 2022, 2019, 2017), and a
     'General info' sheet that names each version's lifecycle page.
  2. Each version's lifecycle page on learn.microsoft.com. Its 'Listing' table holds one row with Start Date, Mainstream
     End Date and Extended End Date as <local-time timezone="America/Los_Angeles" datetime="M/D/YYYY h:mm:ss AM">, the
     datetime in UTC. The stored date is the Los Angeles calendar date of that instant. The second 'Version / Start Date
     / End Date' table on the 2008-2016 pages (service packs, Extended Security Updates) is not read.

Exit codes:
  refresh   0 = written; 2 = a source could not be read or did not have the expected shape (nothing written);
            1 = the file could not be written (nothing written), or the catalogue was written but sp_triage's
            generated support list was not (the log says which); 3 = bad command line.

sp_triage's support list (lane bundle-sp-triage-and-alerts, 2026-11-25): after it writes the DEFAULT catalogue, the
refresh rewrites the generated block in scripts/SQLDBA.ORG.sp_triage.sql through scripts/generate-sp-triage-build-table.py
(write_sp_triage). With a non-default --catalogue it rewrites no sp_triage unless --sp-triage <path> is also given, and an
offline run may not name the repo's sp_triage, so the offline tests never rewrite a shipped file.
  --verify  0 = 'VERIFIED <n> versions against <url> at <utc>'; 1 = the committed file differs from the live sources
            (each difference listed; a missing or unreadable committed file counts as a difference);
            2 = a source could not be read or did not have the expected shape; 3 = bad command line.

Run with plain `python` (not `python -I`): openpyxl, requests and tzdata live in the user site-packages.
Tests: scripts/tests/test_update_build_catalogue.py. Docs: docs/BUILD-REFERENCE.md.
"""

import argparse
import io
import json
import os
import re
import sys
import tempfile
from datetime import datetime, timedelta, timezone
from html.parser import HTMLParser
from pathlib import Path

REQUIRED_VERSIONS = ["2008", "2008R2", "2012", "2014", "2016", "2017", "2019", "2022", "2025"]

VERSION_MAJOR_MAP = {
    "2008": 10, "2008R2": 10, "2012": 11, "2014": 12,
    "2016": 13, "2017": 14, "2019": 15, "2022": 16, "2025": 17,
}

VERSION_MINOR_MAP = {
    "2008": 0, "2008R2": 50, "2012": 0, "2014": 0,
    "2016": 0, "2017": 0, "2019": 0, "2022": 0, "2025": 0,
}

# Version key -> the workbook's build sheet for it.
VERSION_TO_SHEET = {
    "2025": "2025", "2022": "2022", "2019": "2019", "2017": "2017", "2016": "2016",
    "2014": "2014", "2012": "2012", "2008R2": "2008 R2", "2008": "2008",
}

# Version key -> the workbook's fix-list sheet. Microsoft publishes none for 2016 and older (fixSheet null).
VERSION_TO_FIX_SHEET = {
    "2025": "2025 Detailed Fixlist", "2022": "2022 Detailed Fixlist",
    "2019": "2019 Detailed Fixlist", "2017": "2017 Detailed Fixlist",
}

# The build-sheet columns this script reads. A missing one is a header change: refuse.
BUILD_HEADERS = {
    "build": "Build Number",
    "kb": "KB Number",
    "release_date": "Release Date",
    "sp": "Service Pack Level",
    "cu": "Cumulative Update or Security ID",
    "servicing": "Servicing Model",
}

# The fix-list sheet header, exactly (trailing empty header cells are ignored). Any other header: refuse.
FIX_HEADERS = ["VSTS_ID", "KB Article", "KB URL", "Description", "Feature", "Component", "Platform", "Version",
               "UpdateType", "Update", "Release Date", "Fix Build"]

GENERAL_INFO_SHEET = "General info"

XLSX_URL = "https://aka.ms/SQLServerbuilds"
REVERIFY_COMMAND = "python scripts/update-build-catalogue.py --verify"
OUTPUT_PATH = "Config/sql-build-catalogue.json"
SP_TRIAGE_PATH = "scripts/SQLDBA.ORG.sp_triage.sql"

LIFECYCLE_TZ_NAME = "America/Los_Angeles"
LIFECYCLE_DATETIME_FORMAT = "%m/%d/%Y %I:%M:%S %p"   # '1/12/2028 6:59:59 AM' (strptime accepts no leading zero)

SCRIPT_DIR = Path(__file__).resolve().parent
REPO_ROOT = SCRIPT_DIR.parent

EXIT_OK = 0
EXIT_DIFF_OR_WRITE = 1
EXIT_SOURCE = 2
EXIT_USAGE = 3


def log(msg):
    print(f"[update-build-catalogue] {msg}", file=sys.stderr)


class SourceRefused(Exception):
    """A source could not be read, or did not have the shape this script was written against."""


def _utc_now():
    return datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")


# ---------------------------------------------------------------------------
# Small normalisers
# ---------------------------------------------------------------------------

_WS = re.compile(r"\s+")   # str pattern: matches every Unicode whitespace, NO-BREAK SPACE (U+00A0) included


def trim_build(raw):
    """A build string with every Unicode whitespace removed ('14.0.3294.2\\xa0' -> '14.0.3294.2'); None or blank -> None."""
    if raw is None:
        return None
    s = _WS.sub("", str(raw))
    return s or None


def _blank(v):
    s = str(v).strip() if v is not None else ""
    return s.upper() in ("NA", "N/A", "NULL", "NONE", "")


def _cell_text(v):
    if v is None:
        return None
    s = str(v).strip()
    return s or None


def _normalize_kb(kb_raw):
    """KB number cell -> 'KB<n>', or None for blank / NA."""
    if kb_raw is None or _blank(kb_raw):
        return None
    try:
        return f"KB{int(kb_raw)}"
    except (ValueError, TypeError):
        s = str(kb_raw).strip()
        return s if s.upper().startswith("KB") else f"KB{s}"


def _normalize_date(date_raw):
    """A workbook date cell -> 'YYYY-MM-DD', or None when the cell is empty."""
    if date_raw is None:
        return None
    if isinstance(date_raw, datetime):
        return date_raw.strftime("%Y-%m-%d")
    s = str(date_raw).strip()
    if _blank(s):
        return None
    for fmt in ("%Y-%m-%d", "%Y/%m/%d", "%m/%d/%Y", "%B %d, %Y", "%b %d, %Y"):
        try:
            return datetime.strptime(s, fmt).strftime("%Y-%m-%d")
        except ValueError:
            continue
    raise SourceRefused(f"unreadable release date {s!r}")


def _classify_build_type(sp_level, cu_security_id, servicing_model):
    """Determine the build type from XLSX columns."""
    cu = str(cu_security_id).strip() if cu_security_id else ""
    svc = str(servicing_model).strip() if servicing_model else ""
    combined = f"{cu} {svc}".upper()

    if "GDR" in combined:
        return "GDR"
    # A QFE security row whose servicing model names a CU ('CU31 + GDR' style or 'Cumulative Update ...') is typed CU
    # here, before the SECURITY/QFE test below, on purpose: it is a CU-branch security update (G9).
    if "CU" in combined or "CUMULATIVE" in combined:
        return "CU"
    if "RTM" in combined:
        return "RTM"
    if "SP" in combined or "SERVICE PACK" in combined:
        return "SP"
    if "AZURE" in combined or "CONNECT" in combined:
        return "Azure"
    if "SECURITY" in combined or "QFE" in combined:
        return "GDR"
    return "Other"


def _build_label(sp_level, cu_security_id):
    """A label from the 'Service Pack Level' and 'Cumulative Update or Security ID' columns.

    The workbook repeats the SP column inside the update column for some rows (R9). Three real shapes, all 2016/2012:
    'SP3' + 'SP3 + GDR'; 'SP3' + 'SP3 Azure Connect Feature Pack';
    'SP3 Azure Connect Feature Pack' + 'SP3 Azure Connect Feature Pack + GDR'. The update column alone is the label then.
    Every other row keeps the SP-then-update join it always had.
    """
    sp = str(sp_level).strip() if sp_level else ""
    cu = str(cu_security_id).strip() if cu_security_id else ""
    sp_ok = sp and sp.upper() not in ("NA", "N/A", "NULL", "")
    cu_ok = cu and cu.upper() not in ("NA", "N/A", "NULL", "")

    if sp_ok and cu_ok and (cu == sp or cu.startswith(sp + " ")):
        return cu

    parts = []
    if sp_ok:
        parts.append(sp)
    if cu_ok:
        parts.append(cu)
    return " ".join(parts) if parts else cu if cu else ""


def _build_sort_key(b):
    return tuple(int(p) if p.isdigit() else 0 for p in b["build"].split("."))


# ---------------------------------------------------------------------------
# Lifecycle pages
# ---------------------------------------------------------------------------

def _fixed_us_pacific_offset(dt_utc):
    """UTC offset of US Pacific time from the fixed US DST rule (since 2007: second Sunday of March 02:00 local to
    first Sunday of November 02:00 local). Used ONLY when the tz database (tzdata) is not installed."""
    y = dt_utc.year
    if y < 2007:
        raise SourceRefused(f"no tz database and {dt_utc:%Y} is before the 2007 US DST rule; install tzdata")

    def nth_sunday(month, n):
        d = datetime(y, month, 1, tzinfo=timezone.utc)
        d += timedelta(days=(6 - d.weekday()) % 7)
        return d + timedelta(weeks=n - 1)

    dst_start_utc = nth_sunday(3, 2) + timedelta(hours=10)   # 02:00 PST = 10:00 UTC
    dst_end_utc = nth_sunday(11, 1) + timedelta(hours=9)     # 02:00 PDT = 09:00 UTC
    return timedelta(hours=-7) if dst_start_utc <= dt_utc < dst_end_utc else timedelta(hours=-8)


_TZ_NOTE_LOGGED = []


def utc_to_la_date(text, use_tz_database=True):
    """'1/12/2028 6:59:59 AM' (UTC) -> '2028-01-11', the America/Los_Angeles calendar date of that instant."""
    try:
        dt = datetime.strptime(text.strip(), LIFECYCLE_DATETIME_FORMAT).replace(tzinfo=timezone.utc)
    except ValueError as e:
        raise SourceRefused(f"unreadable lifecycle datetime {text!r}: {e}")
    if use_tz_database:
        try:
            from zoneinfo import ZoneInfo
            return dt.astimezone(ZoneInfo(LIFECYCLE_TZ_NAME)).strftime("%Y-%m-%d")
        except Exception as e:   # ZoneInfoNotFoundError when tzdata is missing (Windows without the tzdata package)
            if not _TZ_NOTE_LOGGED:
                log(f"NOTE: no tz database ({type(e).__name__}); using the fixed US Pacific DST rule (since 2007)")
                _TZ_NOTE_LOGGED.append(True)
    return (dt + _fixed_us_pacific_offset(dt)).strftime("%Y-%m-%d")


class _TableParser(HTMLParser):
    """Collects every <table> as rows of cells; a cell is {tag, text, times: [<local-time> attrs]}."""

    def __init__(self):
        super().__init__(convert_charrefs=True)
        self.tables = []
        self._table = None
        self._row = None
        self._cell = None

    def handle_starttag(self, tag, attrs):
        if tag == "table":
            self._table = []
            self.tables.append(self._table)
        elif tag == "tr" and self._table is not None:
            self._row = []
            self._table.append(self._row)
        elif tag in ("th", "td") and self._row is not None:
            self._cell = {"tag": tag, "text": "", "times": []}
            self._row.append(self._cell)
        elif tag == "local-time" and self._cell is not None:
            self._cell["times"].append(dict(attrs))

    def handle_endtag(self, tag):
        if tag == "table":
            self._table = self._row = self._cell = None
        elif tag == "tr":
            self._row = self._cell = None
        elif tag in ("th", "td"):
            self._cell = None

    def handle_data(self, data):
        if self._cell is not None:
            self._cell["text"] += data


def _norm_header(s):
    return _WS.sub(" ", s).strip().lower()


def parse_lifecycle_html(html):
    """The product's dates from a lifecycle page, read BY COLUMN HEADER from the one Listing table.

    Returns {listing, mainstreamSupportEnds, extendedSupportEnds}. Raises SourceRefused unless exactly one table has
    both 'Mainstream End Date' and 'Extended End Date' headers, it has exactly one data row, and each of those two
    cells holds exactly one America/Los_Angeles <local-time format="date"> with a readable datetime.
    """
    p = _TableParser()
    p.feed(html)
    p.close()

    listing_tables = []
    for t in p.tables:
        if not t:
            continue
        headers = [_norm_header(c["text"]) for c in t[0] if c["tag"] == "th"]
        if "mainstream end date" in headers and "extended end date" in headers:
            listing_tables.append((headers, t))
    if len(listing_tables) != 1:
        raise SourceRefused(f"expected one table with Mainstream End Date and Extended End Date headers, found "
                            f"{len(listing_tables)}")

    headers, table = listing_tables[0]
    data_rows = [r for r in table[1:] if any(c["tag"] == "td" for c in r)]
    if len(data_rows) != 1:
        raise SourceRefused(f"expected one row in the Listing table, found {len(data_rows)}")
    row = data_rows[0]
    if len(row) != len(headers):
        raise SourceRefused(f"Listing row has {len(row)} cells for {len(headers)} headers")

    def date_in(header):
        cell = row[headers.index(header)]
        times = cell["times"]
        if len(times) != 1:
            raise SourceRefused(f"'{header}' cell holds {len(times)} <local-time> elements, expected 1")
        attrs = times[0]
        if attrs.get("timezone") != LIFECYCLE_TZ_NAME or attrs.get("format") != "date" or not attrs.get("datetime"):
            raise SourceRefused(f"'{header}' <local-time> has unexpected attributes {attrs}")
        return utc_to_la_date(attrs["datetime"])

    return {
        "listing": _WS.sub(" ", row[0]["text"]).strip(),
        "mainstreamSupportEnds": date_in("mainstream end date"),
        "extendedSupportEnds": date_in("extended end date"),
    }


# ---------------------------------------------------------------------------
# Workbook
# ---------------------------------------------------------------------------

def _header_row(rows, sheet):
    if not rows:
        raise SourceRefused(f"sheet '{sheet}' is empty")
    return [str(h).strip() if h is not None else "" for h in rows[0]]


def _parse_build_sheet(rows, version):
    sheet = VERSION_TO_SHEET[version]
    headers = _header_row(rows, sheet)
    lower = [h.lower() for h in headers]
    col = {}
    for key, name in BUILD_HEADERS.items():
        if name.lower() not in lower:
            raise SourceRefused(f"sheet '{sheet}' has no '{name}' column (header now: {headers})")
        col[key] = lower.index(name.lower())

    def cell(row, key):
        i = col[key]
        return row[i] if i < len(row) else None

    major, minor = VERSION_MAJOR_MAP[version], VERSION_MINOR_MAP[version]
    builds, seen, other_version, duplicates = [], set(), 0, 0
    for row in rows[1:]:
        build = trim_build(cell(row, "build"))
        if build is None:
            continue
        parts = build.split(".")
        try:
            if int(parts[0]) != major or int(parts[1]) != minor:
                other_version += 1
                continue
        except (ValueError, IndexError):
            raise SourceRefused(f"sheet '{sheet}' has an unreadable build number {build!r}")
        if build in seen:
            duplicates += 1   # the sheet lists newest first; the first row for a build is kept
            continue
        seen.add(build)

        sp_raw, cu_raw = cell(row, "sp"), cell(row, "cu")
        entry = {
            "build": build,
            "label": _build_label(sp_raw, cu_raw),
            "releaseDate": _normalize_date(cell(row, "release_date")),
            "type": _classify_build_type(sp_raw, cu_raw, cell(row, "servicing")),
        }
        kb = _normalize_kb(cell(row, "kb"))
        if kb:
            entry["kb"] = kb
        builds.append(entry)

    if not builds:
        raise SourceRefused(f"sheet '{sheet}' yielded 0 builds for SQL Server {version}")
    if other_version or duplicates:
        log(f"  {version}: skipped {other_version} row(s) of another version and {duplicates} repeated build row(s)")
    builds.sort(key=_build_sort_key)
    return builds


def _parse_fix_sheet(rows, version):
    sheet = VERSION_TO_FIX_SHEET[version]
    headers = _header_row(rows, sheet)
    while headers and headers[-1] == "":
        headers.pop()
    if headers != FIX_HEADERS:
        raise SourceRefused(f"sheet '{sheet}' header changed: expected {FIX_HEADERS}, found {headers}")
    i = {h: n for n, h in enumerate(FIX_HEADERS)}

    fixes = []
    for row in rows[1:]:
        if all(v is None for v in row):
            continue
        vsts = row[i["VSTS_ID"]]
        if not isinstance(vsts, int) or isinstance(vsts, bool):
            raise SourceRefused(f"sheet '{sheet}' has a VSTS_ID that is not a whole number: {vsts!r}")   # F11
        fixes.append({
            "fixBuild": trim_build(row[i["Fix Build"]]),
            "update": _cell_text(row[i["Update"]]),   # for the F8 join only; not stored
            "fix": {
                "id": vsts,
                "kb": _normalize_kb(row[i["KB Article"]]),
                "kbUrl": _cell_text(row[i["KB URL"]]),
                "description": _cell_text(row[i["Description"]]),
                "feature": _cell_text(row[i["Feature"]]),
                "component": _cell_text(row[i["Component"]]),
            },
        })
    if not fixes:
        raise SourceRefused(f"sheet '{sheet}' has no fix rows")
    return fixes


def _parse_general_info(rows):
    headers = _header_row(rows, GENERAL_INFO_SHEET)
    if len(headers) < 2 or headers[0].lower() != "version" or not headers[1].lower().startswith("link to lifecy"):
        raise SourceRefused(f"sheet '{GENERAL_INFO_SHEET}' header changed: {headers}")
    urls = {}
    for row in rows[1:]:
        name = str(row[0]).strip() if row and row[0] else ""
        url = str(row[1]).strip() if len(row) > 1 and row[1] else ""
        m = re.fullmatch(r"SQL\s*Server\s*(\d{4})(\s*R2)?", name, re.IGNORECASE)
        if m and url:
            urls[m.group(1) + ("R2" if m.group(2) else "")] = url
    missing = [v for v in REQUIRED_VERSIONS if v not in urls]
    if missing:
        raise SourceRefused(f"sheet '{GENERAL_INFO_SHEET}' names no lifecycle page for {missing}")
    return urls


def parse_workbook(data):
    """Workbook bytes -> {versions: {ver: builds}, fixes: {ver: [fix rows]}, lifecycleUrls: {ver: url}}."""
    try:
        import openpyxl
        wb = openpyxl.load_workbook(io.BytesIO(data), read_only=True, data_only=True)
    except SourceRefused:
        raise
    except Exception as e:
        raise SourceRefused(f"the workbook could not be opened: {type(e).__name__}: {e}")
    try:
        def sheet_rows(name):
            if name not in wb.sheetnames:
                raise SourceRefused(f"required sheet '{name}' is missing (sheets now: {wb.sheetnames})")
            return list(wb[name].iter_rows(values_only=True))

        lifecycle_urls = _parse_general_info(sheet_rows(GENERAL_INFO_SHEET))
        builds = {v: _parse_build_sheet(sheet_rows(VERSION_TO_SHEET[v]), v) for v in REQUIRED_VERSIONS}
        fixes = {v: _parse_fix_sheet(sheet_rows(s), v) for v, s in VERSION_TO_FIX_SHEET.items()}
    finally:
        wb.close()
    return {"builds": builds, "fixes": fixes, "lifecycleUrls": lifecycle_urls}


def join_fixes(version, builds, fix_rows):
    """Attach every fix row to one build of the version's build sheet, or refuse. Returns (stored, by_label, by_kb).

    F1: the build its trimmed Fix Build names. F8: else the ONE build whose label equals the row's Update value
    (2019 CU9 rows name 15.0.4105.2, which the build sheet does not list). F9: else the ONE build with the row's KB.
    F10: a row still unjoined raises SourceRefused naming the version, the count and the unmatched keys.
    """
    by_build = {b["build"]: b for b in builds}
    by_label, by_kb = {}, {}
    for b in builds:
        b["fixes"] = []
        by_label.setdefault(b["label"], []).append(b)
        if b.get("kb"):
            by_kb.setdefault(b["kb"], []).append(b)
    stored, joined_by_label, joined_by_kb, unjoined = 0, 0, 0, {}
    for r in fix_rows:
        target = by_build.get(r["fixBuild"]) if r["fixBuild"] is not None else None
        if target is None:
            same_label = by_label.get(r["update"], []) if r["update"] else []
            same_kb = by_kb.get(r["fix"]["kb"], []) if r["fix"]["kb"] else []
            if len(same_label) == 1:
                target = same_label[0]
                joined_by_label += 1
            elif len(same_kb) == 1:
                target = same_kb[0]
                joined_by_kb += 1
        if target is None:
            key = (r["fixBuild"], r["update"], r["fix"]["kb"])
            unjoined[key] = unjoined.get(key, 0) + 1
            continue
        target["fixes"].append(r["fix"])
        stored += 1
    if unjoined:
        keys = "; ".join(f"Fix Build {fb}, Update {up}, {kb} (x{n})" for (fb, up, kb), n in sorted(unjoined.items(), key=str))
        raise SourceRefused(f"SQL Server {version}: {sum(unjoined.values())} fix row(s) of sheet "
                            f"'{VERSION_TO_FIX_SHEET[version]}' join no build of sheet '{VERSION_TO_SHEET[version]}' "
                            f"by Fix Build, Update label or KB: {keys}")
    return stored, joined_by_label, joined_by_kb


# ---------------------------------------------------------------------------
# Sources: live (the only kind that may write Config/) and offline (tests)
# ---------------------------------------------------------------------------

class LiveSources:
    offline = False

    def __init__(self):
        try:
            import requests
        except ImportError as e:
            raise SourceRefused(f"requests is not importable ({e}); run with plain python, not python -I")
        self._requests = requests

    def _get(self, url, timeout):
        try:
            resp = self._requests.get(url, timeout=timeout, allow_redirects=True, headers={
                "User-Agent": "SQLTriage-BuildCatalogue/2.0 (refresh script)"})
            resp.raise_for_status()
        except Exception as e:
            raise SourceRefused(f"{url} could not be read: {type(e).__name__}: {e}")
        return resp

    def xlsx(self):
        resp = self._get(XLSX_URL, 90)
        ctype = resp.headers.get("Content-Type", "").lower()
        if "html" in ctype or "text" in ctype or not resp.content.startswith(b"PK"):
            raise SourceRefused(f"{XLSX_URL} returned {ctype or 'no content type'} from {resp.url}, not a workbook")
        return resp.content, resp.url, _utc_now()

    def lifecycle(self, version, url):
        resp = self._get(url, 30)
        return resp.text, _utc_now()


class OfflineSources:
    """Reads a saved workbook and saved lifecycle pages (lifecycle-<version>.html). For tests; may not write Config/."""
    offline = True

    def __init__(self, xlsx_path, lifecycle_dir):
        self.xlsx_path, self.lifecycle_dir = Path(xlsx_path), Path(lifecycle_dir)

    def xlsx(self):
        try:
            return self.xlsx_path.read_bytes(), self.xlsx_path.resolve().as_uri(), _utc_now()
        except OSError as e:
            raise SourceRefused(f"{self.xlsx_path} could not be read: {e}")

    def lifecycle(self, version, url):
        p = self.lifecycle_dir / f"lifecycle-{version}.html"
        try:
            return p.read_text(encoding="utf-8"), _utc_now()
        except OSError as e:
            raise SourceRefused(f"{p} could not be read: {e}")


def build_catalogue(sources):
    """Fetch and check every source; return the complete catalogue dict, or raise SourceRefused."""
    data, resolved_url, retrieved = sources.xlsx()
    log(f"workbook: {len(data)} bytes from {resolved_url} at {retrieved}")
    wb = parse_workbook(data)

    versions = {}
    for ver in REQUIRED_VERSIONS:
        url = wb["lifecycleUrls"][ver]
        html, lc_retrieved = sources.lifecycle(ver, url)
        try:
            lc = parse_lifecycle_html(html)
        except SourceRefused as e:
            raise SourceRefused(f"SQL Server {ver} lifecycle page {url}: {e}")
        log(f"  {ver}: lifecycle row '{lc['listing']}': mainstream {lc['mainstreamSupportEnds']}, "
            f"extended {lc['extendedSupportEnds']}")

        builds = wb["builds"][ver]
        fix_sheet = VERSION_TO_FIX_SHEET.get(ver)
        if fix_sheet:
            stored, by_label, by_kb = join_fixes(ver, builds, wb["fixes"][ver])
            log(f"  {ver}: {stored} fix rows stored from '{fix_sheet}', {by_label} of them joined by Update label "
                f"and {by_kb} by KB (no Fix Build in sheet '{VERSION_TO_SHEET[ver]}')")
        latest = builds[-1]
        versions[ver] = {
            "majorBuild": VERSION_MAJOR_MAP[ver],
            "mainstreamSupportEnds": lc["mainstreamSupportEnds"],
            "extendedSupportEnds": lc["extendedSupportEnds"],
            "latestBuild": latest["build"],
            "latestReleaseDate": latest["releaseDate"],
            "sheet": VERSION_TO_SHEET[ver],
            "fixSheet": fix_sheet,
            "lifecycleUrl": url,
            "lifecycleListing": lc["listing"],
            "lifecycleRetrievedUtc": lc_retrieved,
            "builds": builds,
        }

    sources_block = {
        "xlsxUrl": XLSX_URL,
        "xlsxResolvedUrl": resolved_url,
        "retrievedUtc": retrieved,
        "reverify": REVERIFY_COMMAND,
    }
    if sources.offline:
        sources_block["offline"] = True
    catalogue = {"lastUpdated": retrieved, "sources": sources_block, "versions": versions}
    _assert_complete(catalogue)
    return catalogue


def _assert_complete(catalogue):
    """Last check before any write: every version present, built, dated, cited."""
    problems = []
    for ver in REQUIRED_VERSIONS:
        v = catalogue["versions"].get(ver)
        if not v:
            problems.append(f"{ver}: missing")
            continue
        for k in ("mainstreamSupportEnds", "extendedSupportEnds", "latestBuild", "sheet", "lifecycleUrl",
                  "lifecycleRetrievedUtc"):
            if not v.get(k):
                problems.append(f"{ver}: no {k}")
        if not v.get("builds"):
            problems.append(f"{ver}: 0 builds")
    if problems:
        raise SourceRefused("catalogue incomplete: " + "; ".join(problems))


def _fix_count(v):
    return sum(len(b.get("fixes") or []) for b in v.get("builds") or [])


def compare(committed, live):
    """Differences between the committed catalogue and the live one, on the fields --verify promises."""
    diffs = []
    cv, lv = committed.get("versions") or {}, live["versions"]
    for ver in REQUIRED_VERSIONS:
        c, l = cv.get(ver), lv[ver]
        if not c:
            diffs.append(f"{ver}: missing from the committed catalogue")
            continue
        checks = [
            ("latestBuild", c.get("latestBuild"), l["latestBuild"]),
            ("build count", len(c.get("builds") or []), len(l["builds"])),
            ("mainstreamSupportEnds", c.get("mainstreamSupportEnds"), l["mainstreamSupportEnds"]),
            ("extendedSupportEnds", c.get("extendedSupportEnds"), l["extendedSupportEnds"]),
            ("fix rows", _fix_count(c), _fix_count(l)),
        ]
        for name, cval, lval in checks:
            if cval != lval:
                diffs.append(f"{ver}: {name} committed {cval!r}, live {lval!r}")
    return diffs


def write_atomically(path, catalogue):
    path.parent.mkdir(parents=True, exist_ok=True)
    fd, tmp = tempfile.mkstemp(prefix=path.name + ".", suffix=".tmp", dir=str(path.parent))
    try:
        with os.fdopen(fd, "w", encoding="utf-8", newline="\n") as f:
            json.dump(catalogue, f, indent=2, ensure_ascii=False)
            f.write("\n")
        os.replace(tmp, path)
    except BaseException:
        if os.path.exists(tmp):
            os.unlink(tmp)
        raise


def _sp_triage_generator():
    """scripts/generate-sp-triage-build-table.py (a hyphenated file name, so loaded by path)."""
    import importlib.util
    spec = importlib.util.spec_from_file_location("generate_sp_triage_build_table",
                                                  str(SCRIPT_DIR / "generate-sp-triage-build-table.py"))
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod


class _Parser(argparse.ArgumentParser):
    def error(self, message):
        self.print_usage(sys.stderr)
        print(f"{self.prog}: error: {message}", file=sys.stderr)
        sys.exit(EXIT_USAGE)


def main(argv=None):
    ap = _Parser(description="Refresh or re-verify Config/sql-build-catalogue.json from Microsoft's published sources.")
    ap.add_argument("--verify", action="store_true",
                    help="re-fetch the sources and compare with the committed catalogue; write nothing")
    ap.add_argument("--catalogue", help=f"catalogue path (default {OUTPUT_PATH} under the repo root)")
    ap.add_argument("--offline-xlsx", help="TESTS ONLY: read this saved workbook instead of fetching")
    ap.add_argument("--offline-lifecycle-dir", help="TESTS ONLY: read lifecycle-<version>.html from this folder")
    ap.add_argument("--sp-triage", help=f"after the write, rewrite this sp_triage's generated support list (default: "
                                        f"{SP_TRIAGE_PATH}, and only when the default catalogue was written)")
    args = ap.parse_args(argv)

    default_path = (REPO_ROOT / OUTPUT_PATH).resolve()
    default_sp_triage = (REPO_ROOT / SP_TRIAGE_PATH).resolve()
    path = Path(args.catalogue).resolve() if args.catalogue else default_path
    offline = bool(args.offline_xlsx or args.offline_lifecycle_dir)
    if offline and not (args.offline_xlsx and args.offline_lifecycle_dir):
        ap.error("--offline-xlsx and --offline-lifecycle-dir go together")
    if offline and not args.verify and path == default_path:
        ap.error(f"an offline run may not write {OUTPUT_PATH}; pass --catalogue <test path>")
    sp_triage = Path(args.sp_triage).resolve() if args.sp_triage else (default_sp_triage if path == default_path else None)
    if offline and not args.verify and sp_triage == default_sp_triage:
        ap.error(f"an offline run may not write {SP_TRIAGE_PATH}; pass --sp-triage <test path>")

    try:
        sources = OfflineSources(args.offline_xlsx, args.offline_lifecycle_dir) if offline else LiveSources()
        live = build_catalogue(sources)
    except SourceRefused as e:
        log(f"REFUSED: {e}")
        log("Nothing written." if not args.verify else "Not verified: a source could not be read.")
        return EXIT_SOURCE

    if args.verify:
        try:
            committed = json.loads(path.read_text(encoding="utf-8"))
            diffs = compare(committed, live)
        except (OSError, ValueError, AttributeError) as e:
            diffs = [f"the committed catalogue {path} could not be read: {type(e).__name__}: {e}"]
        if diffs:
            print(f"DIFFERS: {len(diffs)} difference(s) between {path} and {XLSX_URL} at {live['sources']['retrievedUtc']}")
            for d in diffs:
                print(f"  {d}")
            return EXIT_DIFF_OR_WRITE
        print(f"VERIFIED {len(REQUIRED_VERSIONS)} versions against {XLSX_URL} at {live['sources']['retrievedUtc']}")
        return EXIT_OK

    try:
        write_atomically(path, live)
    except OSError as e:
        log(f"FAILED: {path} could not be written: {e}. Nothing written.")
        return EXIT_DIFF_OR_WRITE

    log(f"SUCCESS: wrote {path} ({path.stat().st_size} bytes), retrieved {live['sources']['retrievedUtc']}")
    for ver in REQUIRED_VERSIONS:
        v = live["versions"][ver]
        log(f"  {ver}: {len(v['builds'])} builds, latest {v['latestBuild']} ({v['latestReleaseDate']}), "
            f"fix rows {_fix_count(v)}, support ends {v['mainstreamSupportEnds']} / {v['extendedSupportEnds']}")
    if sp_triage is not None:
        try:
            changed = _sp_triage_generator().write_sp_triage(str(path), str(sp_triage))
        except Exception as e:  # the generator's Refused and BadTarget, OSError, ValueError: all reported, none silent
            log(f"FAILED: the catalogue was written, but the sp_triage support list in {sp_triage} was not: "
                f"{type(e).__name__}: {e}")
            return EXIT_DIFF_OR_WRITE
        log(f"  sp_triage support list {'rewritten' if changed else 'already current'}: {sp_triage}")
    return EXIT_OK


if __name__ == "__main__":
    sys.exit(main())
