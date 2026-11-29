"""Shared helpers for testing the OCR service against datasets that come with known answers.

Nothing here depends on the .NET API: the harness talks straight to the Python OCR service
(POST /recognize), so it measures the OCR engine itself, not the field-name parser.

Two scores are recorded for every value:
  lenient  ignores case, spaces and punctuation ("found", "near", "cer")
  strict   keeps case, minus signs, $ and punctuation; only runs of spaces are collapsed ("strict")
Each row also records the OCR confidence of the line the value was matched to, so you can check
whether low confidence really predicts a wrong value (see the confidence table in the summary).
"""
import csv
import json
import re
import statistics
import time
from collections import defaultdict
from datetime import datetime
from pathlib import Path

import requests

SHORT = 4          # values with fewer letters/digits than this are matched against whole lines only
AMBER, RED = 0.90, 0.75   # the review screen's confidence thresholds


# ---------------------------------------------------------------- text comparison
def norm(text: str) -> str:
    """Lower-case and keep only letters and digits, so case, spacing and punctuation never count as errors."""
    return re.sub(r"[^0-9a-z]", "", text.lower())


def collapse(text: str) -> str:
    """Strict form: keep case and punctuation, only collapse runs of whitespace."""
    return " ".join(text.split())


def edit_distance(a: str, b: str) -> int:
    """Classic Levenshtein distance (insertions, deletions, substitutions)."""
    if a == b:
        return 0
    if not a:
        return len(b)
    if not b:
        return len(a)
    prev = list(range(len(b) + 1))
    for i, ca in enumerate(a, 1):
        cur = [i]
        for j, cb in enumerate(b, 1):
            cur.append(min(prev[j] + 1, cur[j - 1] + 1, prev[j - 1] + (ca != cb)))
        prev = cur
    return prev[-1]


def approx_substring_distance(needle: str, haystack: str) -> int:
    """Smallest edit distance between `needle` and ANY substring of `haystack` (0 = found exactly).

    This lets us ask "did the OCR read this value somewhere on the page?" without knowing
    where the value sits. Sellers' algorithm: like edit distance, but a match may start and
    end anywhere in the haystack.
    """
    m = len(needle)
    if m == 0:
        return 0
    prev = list(range(m + 1))
    best = prev[m]
    for ch in haystack:
        cur = [0]
        for i in range(1, m + 1):
            cost = 0 if needle[i - 1] == ch else 1
            cur.append(min(prev[i - 1] + cost, prev[i] + 1, cur[i - 1] + 1))
        prev = cur
        best = min(best, prev[m])
    return best


# ---------------------------------------------------------------- OCR service client
class Line(str):
    """One recognised text line. Behaves like a normal string and also carries `.conf` (0-1)."""
    conf = None


class OcrClient:
    def __init__(self, base_url: str = "http://localhost:8000", timeout: int = 600):
        self.base_url = base_url.rstrip("/")
        self.timeout = timeout

    def check(self) -> None:
        requests.get(self.base_url + "/health", timeout=5).raise_for_status()

    def recognize(self, data: bytes, filename: str):
        """Send one image or PDF. Returns (list of recognised Line objects, seconds taken)."""
        start = time.time()
        response = requests.post(self.base_url + "/recognize",
                                 files={"file": (filename, data)}, timeout=self.timeout)
        response.raise_for_status()
        lines = []
        for region in response.json()["regions"]:
            line = Line(region["text"])
            line.conf = region.get("confidence")
            lines.append(line)
        return lines, time.time() - start

    def recognize_path(self, path):
        p = Path(path)
        return self.recognize(p.read_bytes(), p.name)


# ---------------------------------------------------------------- scoring
def _conf(line):
    return getattr(line, "conf", None)


def find_value(expected: str, lines):
    """How well does `expected` appear inside the OCR output? Returns (distance, best_line, confidence).

    Long values may sit anywhere inside a line (approximate substring match).
    Short values ("14", "B") would match by accident inside unrelated text (the "19" in a date),
    so they must match a WHOLE line, or the whole text after a colon ("Shift: B").
    """
    target = norm(expected)
    best_dist, best_line = len(target), None
    for line in lines:
        if len(target) >= SHORT:
            d = approx_substring_distance(target, norm(line))
        else:
            candidates = [norm(line)]
            if ":" in line:
                candidates.append(norm(line.split(":", 1)[1]))
            d = min(min(edit_distance(target, c), len(target)) for c in candidates)
        if d < best_dist:
            best_dist, best_line = d, line
            if d == 0:
                break
    return best_dist, (str(best_line) if best_line is not None else ""), _conf(best_line)


def strict_match(expected: str, lines) -> bool:
    """Exact match that keeps case, minus signs, $ and punctuation (same short-value rule as above)."""
    target = collapse(expected).strip(" -") if expected.strip().endswith("-") else collapse(expected)
    if not target:
        return False
    for line in lines:
        text = collapse(line)
        if len(norm(expected)) >= SHORT:
            # whole-token match: "6253" must not match inside "-6253" or "$6253"
            if re.search(r"(?<![\w$\-])" + re.escape(target) + r"(?!\w)", text):
                return True
        else:
            if text == target or (":" in text and text.split(":", 1)[1].strip() == target):
                return True
    return False


def _row(dataset, item, category, expected, best_line, dist, ref_len, seconds, near, conf, strict):
    c = min(1.0, dist / max(ref_len, 1))  # capped: extra text can't make a value "more than fully wrong"
    return {
        "dataset": dataset, "item": item, "category": category, "expected": expected,
        "best_line": best_line, "distance": dist, "cer": round(c, 4),
        "found": dist == 0, "near": c <= near,
        "strict": strict,
        "confidence": "" if conf is None else round(float(conf), 4),
        "seconds": round(seconds, 2),
    }


def value_row(dataset, item, expected, lines, seconds, category, near):
    """Score a value that may sit anywhere in the OCR text (full pages, table cells)."""
    dist, best, conf = find_value(expected, lines)
    return _row(dataset, item, category, expected, best, dist, len(norm(expected)), seconds, near,
                conf, strict_match(expected, lines))


def line_row(dataset, item, expected, lines, seconds, category, near):
    """Score a whole-line crop: compare the complete OCR text with the complete expected text."""
    ref, hyp = norm(expected), norm(" ".join(lines))
    confs = [c for c in (_conf(l) for l in lines) if c is not None]
    joined = " ".join(lines)
    strict = collapse(joined) == collapse(expected)
    return _row(dataset, item, category, expected, joined, edit_distance(ref, hyp),
                len(ref), seconds, near, statistics.mean(confs) if confs else None, strict)


def _pct(rows, key):
    return round(100 * sum(bool(r[key]) for r in rows) / len(rows), 1)


def summarize(rows):
    def stats(rs):
        return {
            "values": len(rs),
            "found_pct": _pct(rs, "found"),
            "strict_pct": _pct(rs, "strict"),
            "near_pct": _pct(rs, "near"),
            "mean_cer": round(statistics.mean(r["cer"] for r in rs), 4),
        }

    groups = defaultdict(list)
    for r in rows:
        groups[r["category"]].append(r)

    # Does low confidence predict a wrong value? (the review screen's amber/red thresholds)
    buckets = {f"red   (< {RED:.2f})": [], f"amber ({RED:.2f}-{AMBER:.2f})": [], f"green (>= {AMBER:.2f})": [],
               "no confidence": []}
    for r in rows:
        c = r["confidence"]
        if c == "":
            key = "no confidence"
        elif c < RED:
            key = f"red   (< {RED:.2f})"
        elif c < AMBER:
            key = f"amber ({RED:.2f}-{AMBER:.2f})"
        else:
            key = f"green (>= {AMBER:.2f})"
        buckets[key].append(r)
    by_conf = {k: {"values": len(v), "found_pct": _pct(v, "found"), "near_pct": _pct(v, "near")}
               for k, v in buckets.items() if v}

    per_image = {r["item"]: r["seconds"] for r in rows}
    return {
        "overall": stats(rows),
        "by_category": {k: stats(v) for k, v in sorted(groups.items())},
        "by_confidence": by_conf,
        "images": len(per_image),
        "mean_seconds_per_image": round(statistics.mean(per_image.values()), 2),
    }


def save_and_print(name, rows, out_dir="results"):
    out = Path(out_dir)
    out.mkdir(parents=True, exist_ok=True)
    stamp = datetime.now().strftime("%Y%m%d_%H%M%S")

    csv_path = out / f"{name}_{stamp}.csv"
    with csv_path.open("w", newline="", encoding="utf-8") as f:
        writer = csv.DictWriter(f, fieldnames=list(rows[0].keys()))
        writer.writeheader()
        writer.writerows(rows)

    summary = summarize(rows)
    (out / f"{name}_{stamp}_summary.json").write_text(json.dumps(summary, indent=2), encoding="utf-8")

    o = summary["overall"]
    print(f"\n=== {name}: {o['values']} values from {summary['images']} images ===")
    print(f"found (lenient)  : {o['found_pct']}%")
    print(f"strict           : {o['strict_pct']}%   (keeps case, minus signs, $ and punctuation)")
    print(f"near (CER<=thr)  : {o['near_pct']}%")
    print(f"mean CER         : {o['mean_cer']}")
    print(f"sec per image    : {summary['mean_seconds_per_image']}")

    print("\nBy category:")
    for cat, s in summary["by_category"].items():
        print(f"  {cat:<24} n={s['values']:<5} found={s['found_pct']:>5}%  strict={s['strict_pct']:>5}%  "
              f"near={s['near_pct']:>5}%  cer={s['mean_cer']}")

    print("\nBy OCR confidence (does low confidence predict errors?):")
    for key, s in summary["by_confidence"].items():
        print(f"  {key:<20} n={s['values']:<5} found={s['found_pct']:>5}%  near={s['near_pct']:>5}%")
    print("  -> if red/amber show clearly lower 'found' than green, the review colours are doing their job.")
    print(f"\nDetails: {csv_path}")