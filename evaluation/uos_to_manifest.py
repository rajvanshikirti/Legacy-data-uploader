"""
Option 3 - University of Southampton (UoS) Data Rescue.

I could not open the dataset's repository from my environment, so I do NOT know its annotation
format. This script therefore does not guess silently: edit `read_annotations()` (the ONLY place
that depends on the format) after looking at the downloaded files, then run:

    python uos_to_manifest.py --root D:\\datasets\\uos --out D:\\datasets\\uos\\manifest.csv
    python run_eval.py manifest --manifest D:\\datasets\\uos\\manifest.csv

Whatever the format, `read_annotations` must yield tuples:  (image path relative to --root,
true text of ONE value, category such as the column or field name).

The default implementation handles the most common layout - one CSV somewhere under --root with
an image/file column and a text/transcription column - and otherwise stops and lists what it saw.
"""
import argparse
import csv
from pathlib import Path

IMAGE_COLUMNS = ("image", "file", "filename", "img", "path")
TEXT_COLUMNS = ("text", "transcription", "label", "value", "ground_truth", "gt")


def read_annotations(root: Path):
    # ---- ADAPT THIS FUNCTION TO THE REAL FORMAT --------------------------------------------
    csvs = sorted(root.rglob("*.csv"))
    if not csvs:
        raise SystemExit(f"No CSV found under {root}. Open the dataset README, then edit read_annotations().")
    for path in csvs:
        with open(path, newline="", encoding="utf-8-sig") as f:
            reader = csv.DictReader(f)
            cols = {c.lower(): c for c in (reader.fieldnames or [])}
            img = next((cols[c] for c in IMAGE_COLUMNS if c in cols), None)
            txt = next((cols[c] for c in TEXT_COLUMNS if c in cols), None)
            if not (img and txt):
                print(f"skipping {path.name}: columns {list(cols.values())}")
                continue
            cat = next((cols[c] for c in ("category", "field", "column", "type") if c in cols), None)
            for row in reader:
                image = (path.parent / row[img]).relative_to(root)
                yield str(image), row[txt], row[cat] if cat else "all"
            return
    raise SystemExit("No CSV had both an image column and a text column - edit read_annotations().")
    # -----------------------------------------------------------------------------------------


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--root", required=True)
    ap.add_argument("--out", required=True)
    ap.add_argument("--limit", type=int, default=0, help="stop after this many values (0 = all)")
    a = ap.parse_args()
    root = Path(a.root)
    n = 0
    with open(a.out, "w", newline="", encoding="utf-8") as f:
        w = csv.writer(f)
        w.writerow(["image", "expected", "category"])
        for image, text, category in read_annotations(root):
            if not text.strip():
                continue
            w.writerow([image, text.strip(), category])
            n += 1
            if a.limit and n >= a.limit:
                break
    print(f"wrote {n} rows to {a.out}")


if __name__ == "__main__":
    main()