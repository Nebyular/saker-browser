#!/usr/bin/env python3
"""Validate features.yaml and generate FEATURES.md.

Usage (from the repository root, or anywhere):
    uv run --with pyyaml python tools/features/generate.py          # write FEATURES.md
    uv run --with pyyaml python tools/features/generate.py --check  # fail if invalid or stale
"""
import argparse
import re
import sys
from pathlib import Path

import yaml

ROOT = Path(__file__).resolve().parents[2]
SOURCE = ROOT / "features.yaml"
OUTPUT = ROOT / "FEATURES.md"

STATUSES = ["done", "partial", "planned", "n/a", "unknown"]
SCOPES = ["shared", "windows", "macos"]
PRIORITIES = ["must", "should", "later"]
ENGINES = ["own-webkit", "system-webkit"]
PLATFORMS = [("windows", "Windows"), ("macos", "macOS")]
FEATURE_KEYS = {"id", "area", "title", "description", "scope", "counterpart", "priority", "target",
                "windows", "macos", "spec", "acceptance", "test", "differences", "depends_on",
                "privacy", "licensing", "issues"}
REQUIRED_KEYS = {"id", "area", "title", "description", "scope", "priority", "windows", "macos"}
PLATFORM_KEYS = {"status", "since", "engine", "notes"}
ID_RE = re.compile(r"^[a-z0-9]+(?:-[a-z0-9]+)*(?:\.[a-z0-9]+(?:-[a-z0-9]+)*)+$")


def validate(data):
    """Return a list of error strings; empty means valid."""
    errors = []
    if not isinstance(data, dict):
        return ["features.yaml: top level must be a mapping"]
    if data.get("schema") != 1:
        errors.append("schema: must be 1")

    legend = data.get("statuses")
    if not isinstance(legend, dict) or sorted(legend) != sorted(STATUSES):
        errors.append(f"statuses: must define exactly {STATUSES}")
    else:
        for name, entry in legend.items():
            if not isinstance(entry, dict) or not all(entry.get(k) for k in ("marker", "label", "meaning")):
                errors.append(f"statuses.{name}: needs marker, label and meaning")

    areas = data.get("areas")
    area_ids = set()
    if not isinstance(areas, list) or not areas:
        errors.append("areas: must be a non-empty list")
        areas = []
    for i, area in enumerate(areas):
        if not isinstance(area, dict) or not area.get("id") or not area.get("title") \
                or not isinstance(area.get("order"), int):
            errors.append(f"areas[{i}]: needs id, title and integer order")
            continue
        if area["id"] in area_ids:
            errors.append(f"areas[{i}]: duplicate id {area['id']!r}")
        area_ids.add(area["id"])

    features = data.get("features")
    if not isinstance(features, list) or not features:
        return errors + ["features: must be a non-empty list"]
    by_id = {}
    for i, f in enumerate(features):
        if not isinstance(f, dict):
            errors.append(f"features[{i}]: must be a mapping")
            continue
        fid = f.get("id", f"features[{i}]")
        where = f"feature {fid}"
        for key in sorted(REQUIRED_KEYS - f.keys()):
            errors.append(f"{where}: missing {key}")
        for key in sorted(f.keys() - FEATURE_KEYS):
            errors.append(f"{where}: unknown key {key}")
        if not isinstance(fid, str) or not ID_RE.match(fid):
            errors.append(f"{where}: id must be a dotted lower-case key like area.name")
        elif fid in by_id:
            errors.append(f"{where}: duplicate id")
        else:
            by_id[fid] = f
        if "area" in f and f["area"] not in area_ids:
            errors.append(f"{where}: unknown area {f['area']!r}")
        for key in ("title", "description"):
            if key in f and (not isinstance(f[key], str) or not f[key].strip() or "\n" in f[key].strip()):
                errors.append(f"{where}: {key} must be one non-empty line")
        if "scope" in f and f["scope"] not in SCOPES:
            errors.append(f"{where}: scope must be one of {SCOPES}")
        if "priority" in f and f["priority"] not in PRIORITIES:
            errors.append(f"{where}: priority must be one of {PRIORITIES}")
        for key, _ in PLATFORMS:
            p = f.get(key)
            if key not in f:
                continue
            if not isinstance(p, dict):
                errors.append(f"{where}: {key} must be a mapping")
                continue
            for k in sorted(p.keys() - PLATFORM_KEYS):
                errors.append(f"{where}: {key}: unknown key {k}")
            if p.get("status") not in STATUSES:
                errors.append(f"{where}: {key}.status must be one of {STATUSES}")
            if "engine" in p and p["engine"] not in ENGINES:
                errors.append(f"{where}: {key}.engine must be one of {ENGINES}")
        # A platform-specific feature does not exist on the other platform.
        other = {"windows": "macos", "macos": "windows"}.get(f.get("scope"))
        if other and isinstance(f.get(other), dict) and f[other].get("status") != "n/a":
            errors.append(f"{where}: scope {f['scope']} needs {other}.status n/a")
        if "depends_on" in f and not (isinstance(f["depends_on"], list)
                                      and all(isinstance(d, str) for d in f["depends_on"])):
            errors.append(f"{where}: depends_on must be a list of ids")

    for fid, f in by_id.items():
        for dep in f.get("depends_on") or []:
            if dep not in by_id:
                errors.append(f"feature {fid}: depends_on {dep!r} does not exist")
            elif dep == fid:
                errors.append(f"feature {fid}: depends on itself")
        cp = f.get("counterpart")
        if cp is not None:
            if f.get("scope") == "shared":
                errors.append(f"feature {fid}: a shared feature has no counterpart")
            elif cp not in by_id:
                errors.append(f"feature {fid}: counterpart {cp!r} does not exist")
            elif by_id[cp].get("scope") == f.get("scope") or by_id[cp].get("scope") == "shared":
                errors.append(f"feature {fid}: counterpart {cp!r} must be specific to the other platform")
    return errors


def cell(text):
    """Make text safe for one Markdown table cell."""
    return " ".join(str(text).split()).replace("|", "\\|")


def status_cell(legend, p):
    s = legend[p["status"]]
    out = f"{s['marker']} {s['label']}"
    if p.get("since"):
        out += f" ({p['since']})"
    return out


def render(data):
    legend = data["statuses"]
    areas = sorted(data["areas"], key=lambda a: a["order"])
    features = data["features"]
    lines = [
        "<!-- Generated from features.yaml by tools/features/generate.py. Do not edit by hand. -->",
        "",
        "# Features by platform",
        "",
        "One list for both Saker platforms, so they stay in step; it doubles as the roadmap. Windows is a C# WinUI 3 app",
        "on Saker's own WebKit build. macOS (planned) is a native Swift app on the system WebKit, with no shared code.",
        "Each feature is **shared** (both platforms should have it) or specific to one platform, in which case it names",
        "its counterpart on the other.",
        "",
        "A Windows feature is marked done or partial only with evidence from the project's test records; **Unknown**",
        "means it has not been measured yet.",
        "",
        "**To edit:** change [`features.yaml`](features.yaml), then run",
        "`uv run --with pyyaml python tools/features/generate.py` and commit both files. Pull requests run",
        "`generate.py --check`, which fails if the YAML is invalid or this page is out of date.",
        "Labels for issues and pull requests: `platform:windows`, `platform:macos`, `platform:both`.",
        "",
        "## Status legend",
        "",
        "| Status | Meaning |",
        "| --- | --- |",
    ]
    for name in STATUSES:
        s = legend[name]
        lines.append(f"| {s['marker']} {s['label']} | {cell(s['meaning'])} |")

    lines += ["", "## Summary", "",
              "| Area | Features | " + " | ".join(
                  f"{label} {legend[s]['marker']}" for _, label in PLATFORMS for s in ("done", "partial", "planned")
              ) + " |",
              "| --- | ---: | " + " | ".join("---:" for _ in range(6)) + " |"]
    totals = [0] * 7
    for area in areas:
        rows = [f for f in features if f["area"] == area["id"]]
        counts = [len(rows)] + [sum(1 for f in rows if f[k]["status"] == s)
                                for k, _ in PLATFORMS for s in ("done", "partial", "planned")]
        totals = [a + b for a, b in zip(totals, counts)]
        anchor = re.sub(r"[^a-z0-9 -]", "", area["title"].lower()).replace(" ", "-")
        lines.append(f"| [{cell(area['title'])}](#{anchor}) | " + " | ".join(map(str, counts)) + " |")
    lines.append("| **Total** | " + " | ".join(f"**{n}**" for n in totals) + " |")

    by_id = {f["id"]: f for f in features}
    for area in areas:
        rows = [f for f in features if f["area"] == area["id"]]
        if not rows:
            continue
        lines += ["", f"## {area['title']}", "",
                  "| Feature | Scope | Windows | macOS | Priority | Notes |",
                  "| --- | --- | --- | --- | --- | --- |"]
        for f in rows:
            title = f"[{cell(f['title'])}]({f['spec']})" if f.get("spec") else cell(f["title"])
            feature = f"**{title}**<br>{cell(f['description'])}"
            scope = {"shared": "Shared", "windows": "Windows only", "macos": "macOS only"}[f["scope"]]
            if f.get("counterpart"):
                scope += f"<br>pairs with {cell(by_id[f['counterpart']]['title'])}"
            priority = f["priority"].capitalize() + (f" ({cell(f['target'])})" if f.get("target") else "")
            notes = []
            for key, label in PLATFORMS:
                if f[key].get("notes"):
                    notes.append(f"**{label}:** {cell(f[key]['notes'])}")
            for key, label in (("differences", "Differences"), ("privacy", "Privacy"),
                               ("licensing", "Licensing"), ("acceptance", "Acceptance")):
                if f.get(key):
                    notes.append(f"**{label}:** {cell(f[key])}")
            if f.get("depends_on"):
                notes.append("**Needs:** " + ", ".join(cell(by_id[d]["title"]) for d in f["depends_on"]))
            if f.get("test"):
                notes.append(f"**Test:** {cell(f['test'])}")
            if f.get("issues"):
                issues = f["issues"] if isinstance(f["issues"], list) else [f["issues"]]
                notes.append("**Issues:** " + ", ".join(cell(i) for i in issues))
            lines.append(f"| {feature} | {scope} | {status_cell(legend, f['windows'])} | "
                         f"{status_cell(legend, f['macos'])} | {priority} | {'<br>'.join(notes)} |")
    return "\n".join(lines) + "\n"


def main():
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--check", action="store_true", help="fail if features.yaml is invalid or FEATURES.md is stale")
    args = parser.parse_args()

    with SOURCE.open(encoding="utf-8") as fh:
        data = yaml.safe_load(fh)
    errors = validate(data)
    if errors:
        for e in errors:
            print(f"error: {e}", file=sys.stderr)
        return 1
    text = render(data)
    if args.check:
        current = OUTPUT.read_text(encoding="utf-8").replace("\r\n", "\n") if OUTPUT.exists() else ""
        if current != text:
            print("error: FEATURES.md is out of date; run tools/features/generate.py and commit it", file=sys.stderr)
            return 1
        print(f"ok: {len(data['features'])} features, FEATURES.md is current")
        return 0
    OUTPUT.write_text(text, encoding="utf-8", newline="\n")
    print(f"wrote {OUTPUT.name}: {len(data['features'])} features")
    return 0


if __name__ == "__main__":
    sys.exit(main())
