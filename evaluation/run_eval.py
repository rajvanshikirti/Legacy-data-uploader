"""
Test the OCR service against datasets with known answers.

The OCR service must be running first:   python -m uvicorn main:app --port 8000

    python run_eval.py sd6      --root D:\\datasets\\sd6 --limit 20
    python run_eval.py openhand --limit 200
    python run_eval.py uos      --root D:\\datasets\\UoS_Data_Rescue --images 3
    python run_eval.py manifest --manifest D:\\datasets\\mock\\manifest.csv

Results are written to ./results (a CSV of every value scored plus a JSON summary).
"""
import argparse
import csv
import io
import random
import sys
from pathlib import Path

import evalkit as ek

# Entry-field types listed in the SD6 documentation tables.
SD6_TYPES = {"A", "CA", "F", "I", "ICON", "FP", "FU", "FF", "FPER"}


# ============================================================ NIST SD6
def load_sd6_field_info(root: Path):
    """Map each entry-field id to (type, context) using the text tables shipped with SD6."""
    info = {}
    tables = root / "tables"
    if not tables.is_dir():
        return info
    for path in tables.rglob("*"):
        if not path.is_file():
            continue
        for line in path.read_text(encoding="utf-8", errors="ignore").splitlines():
            parts = line.split()
            if len(parts) >= 3 and parts[1] in SD6_TYPES:
                info[parts[0]] = (parts[1], parts[2])
    return info


def parse_fmt(path: Path):
    """Read an SD6 answer ('format') file.

    Line 1 is the form face id. Every later line is "<field id> <value>". Responses that span
    several entry fields continue on following lines that start with a tab.
    Returns (form_id, [(field_id, [value pieces])]).
    """
    lines = path.read_text(encoding="utf-8", errors="ignore").splitlines()
    if not lines:
        return "", []
    fields = []
    for raw in lines[1:]:
        if raw.startswith("\t") and fields:
            fields[-1][1].append(raw.strip())
            continue
        if not raw.strip():
            continue
        parts = raw.strip().split(None, 1)
        value = parts[1].strip() if len(parts) > 1 else ""
        fields.append((parts[0], [value] if value else []))
    return lines[0].strip(), fields


def run_sd6(args, client):
    root = Path(args.root)
    answer_files = sorted((root / "data").rglob("*.fmt"))
    if not answer_files:
        sys.exit(f"No .fmt answer files found under {root / 'data'}. Point --root at the extracted sd6 folder.")

    info = load_sd6_field_info(root)
    if not info:
        print("warning: no field tables found, so check-box (ICON) fields cannot be excluded")

    random.Random(args.seed).shuffle(answer_files)
    rows, done = [], 0
    for fmt in answer_files:
        if done >= args.limit:
            break
        image = fmt.with_suffix(".png")
        if not image.exists():
            continue

        _, fields = parse_fmt(fmt)
        expected = []
        for field_id, pieces in fields:
            ftype, context = info.get(field_id, ("?", "?"))
            if ftype == "ICON":
                continue  # check marks and signatures are not text
            for piece in pieces:
                if len(ek.norm(piece)) >= args.min_chars:  # very short values match by chance
                    expected.append((ftype, context, piece))
        if not expected:
            continue

        lines, seconds = client.recognize_path(image)
        done += 1
        print(f"[{done}/{args.limit}] {image.name}: {len(expected)} values, {seconds:.1f}s")
        for ftype, context, piece in expected:
            rows.append(ek.value_row("sd6", str(image.relative_to(root)), piece, lines, seconds,
                                     f"{ftype}/{context}", args.near))
    return rows


# ============================================================ OpenHand-Synth
def run_openhand(args, client):
    from datasets import load_dataset  # imported here so the other commands need no extra install

    # Streaming: only the rows actually used are downloaded.
    ds = load_dataset(args.dataset, split=args.split, streaming=True)
    ds = ds.shuffle(seed=args.seed, buffer_size=2000)
    wanted = {x for x in args.sources.split(",") if x}

    rows, seen, i = [], {}, 0
    for row in ds:
        seen[row["source"]] = seen.get(row["source"], 0) + 1
        if wanted and row["source"] not in wanted:
            if sum(seen.values()) > 20000:
                break
            continue
        i += 1
        buffer = io.BytesIO()
        row["image"].convert("RGB").save(buffer, format="PNG")
        lines, seconds = client.recognize(buffer.getvalue(), f"openhand_{i}.png")
        rows.append(ek.line_row("openhand", f"{row['source']}_{i}", row["text"], lines, seconds,
                                row["source"], args.near))
        if i % 25 == 0:
            print(f"{i}/{args.limit}")
        if i >= args.limit:
            break
    print("sources seen while sampling:", seen)
    return rows


# ============================================================ manifest (mock forms, UoS Data Rescue, CENTURIA)
def run_manifest(args, client):
    """Score any images listed in a CSV with columns: image, expected[, category].

    Image paths are relative to the manifest file. One image may appear on many rows (one row
    per value you expect to find in it); each image is sent to the OCR service only once.
    """
    manifest = Path(args.manifest)
    base = manifest.parent
    cache, rows = {}, []
    with manifest.open(newline="", encoding="utf-8-sig") as f:
        for record in csv.DictReader(f):
            image = base / record["image"]
            key = str(image)
            if key not in cache:
                if not image.exists():
                    print(f"missing image, skipped: {image}")
                    cache[key] = None
                    continue
                cache[key] = client.recognize_path(image)
                print(f"read {image.name} in {cache[key][1]:.1f}s")
            if cache[key] is None:
                continue
            expected = record["expected"]
            if len(ek.norm(expected)) < args.min_chars:
                continue
            lines, seconds = cache[key]
            rows.append(ek.value_row("manifest", record["image"], expected, lines, seconds,
                                     record.get("category") or "all", args.near))
    return rows


# ============================================================ UoS Data Rescue
def _clean_uos_text(text):
    """Cell text as the dataset stores it -> the plain value we expect to read.

    Dotted/underscored leaders ("2_ _ _ _ _") are not text, and line breaks become spaces."""
    text = text.replace("\n", " ")
    text = text.replace("_", " ")
    return " ".join(text.split())


def run_uos(args, client):
    """UoS Data Rescue: scanned weather tables with the true text of each cell and its box.

    --mode cells (default): every cell is cropped out and read on its own. This tests "can the
        engine read one field when we already know where the field is" - and is much faster.
    --mode page: the whole page is read once and each cell's value is searched for anywhere on
        it, like the SD6 test. Slow (minutes per page) and harder.
    """
    from PIL import Image

    root = Path(args.root)
    dataset = Path(args.dataset_json) if args.dataset_json else root / "UoS_Data_Rescue_TDE_dataset.json"
    if not dataset.exists():
        sys.exit(f"Annotation file not found: {dataset}. Use --dataset-json to point to it.")

    import json
    entries = json.loads(dataset.read_text(encoding="utf-8"))

    # find each image by file name, wherever the zip extracted it
    index = {}
    for ext in ("*.jpg", "*.jpeg", "*.png"):
        for p in root.rglob(ext):
            index.setdefault(p.name, p)
    usable = [e for e in entries if Path(e["img_path"]).name in index and e.get("cell_info")]
    if not usable:
        sys.exit(f"No annotated images found under {root}. Did you extract Images.zip?")

    rng = random.Random(args.seed)
    rng.shuffle(usable)
    rows = []
    for n, entry in enumerate(usable[:args.images], 1):
        image_path = index[Path(entry["img_path"]).name]
        cells = []
        for c in entry["cell_info"]:
            expected = _clean_uos_text(c.get("text", ""))
            if len(ek.norm(expected)) >= args.min_chars:
                cells.append((expected, c["cell"]))
        rng.shuffle(cells)
        cells = cells[:args.max_cells]
        if not cells:
            continue

        name = image_path.name
        if args.mode == "page":
            lines, seconds = client.recognize_path(image_path)
            print(f"[{n}/{args.images}] {name}: {len(cells)} cells, {seconds:.1f}s")
            for expected, _ in cells:
                kind = "number" if all(ch in "0123456789.,-+ " for ch in expected) else "text"
                rows.append(ek.value_row("uos-page", name, expected, lines, seconds, kind, args.near))
            continue

        page = Image.open(image_path).convert("RGB")
        w, h = page.size
        total = 0.0
        for expected, (x1, y1, x2, y2) in cells:
            pad = args.pad
            box = (max(0, x1 - pad), max(0, y1 - pad), min(w, x2 + pad), min(h, y2 + pad))
            if box[2] - box[0] < 8 or box[3] - box[1] < 8:
                continue
            crop = page.crop(box)
            framed = Image.new("RGB", (crop.width + 32, crop.height + 32), "white")  # white border helps the detector
            framed.paste(crop, (16, 16))
            buffer = io.BytesIO()
            framed.save(buffer, format="PNG")
            lines, seconds = client.recognize(buffer.getvalue(), f"{name}_cell.png")
            total += seconds
            kind = "number" if all(ch in "0123456789.,-+ " for ch in expected) else "text"
            rows.append(ek.line_row("uos-cells", name, expected, lines, seconds, kind, args.near))
        print(f"[{n}/{args.images}] {name}: {len(cells)} cells, {total:.0f}s")
    return rows


# ============================================================ command line
def main():
    common = argparse.ArgumentParser(add_help=False)
    common.add_argument("--ocr-url", default="http://localhost:8000", help="where the OCR service listens")
    common.add_argument("--out", default="results", help="folder for the result files")
    common.add_argument("--near", type=float, default=0.2,
                        help="a value counts as 'near' when its character error rate is at most this")

    parser = argparse.ArgumentParser(description="Test the OCR service against datasets with known answers.")
    sub = parser.add_subparsers(dest="cmd", required=True)

    s = sub.add_parser("sd6", parents=[common], help="NIST Special Database 6 (hand-printed form pages)")
    s.add_argument("--root", required=True, help="extracted sd6 folder (contains data/ and tables/)")
    s.add_argument("--limit", type=int, default=20, help="number of pages to test (pages are slow)")
    s.add_argument("--seed", type=int, default=1)
    s.add_argument("--min-chars", type=int, default=2, help="skip expected values shorter than this")

    o = sub.add_parser("openhand", parents=[common], help="OpenHand-Synth (synthetic handwritten line crops)")
    o.add_argument("--dataset", default="to-be/openhand-synth")
    o.add_argument("--split", default="test")
    o.add_argument("--sources", default="",
                   help="comma-separated values of the 'source' column to keep (default: all; "
                        "the run prints which sources exist, then you can filter)")
    o.add_argument("--limit", type=int, default=200)
    o.add_argument("--seed", type=int, default=1)

    u = sub.add_parser("uos", parents=[common], help="UoS Data Rescue (scanned weather tables, cell-level answers)")
    u.add_argument("--root", required=True, help="folder holding the dataset JSON and the extracted Images folder")
    u.add_argument("--dataset-json", default="", help="annotation file (default: <root>\\UoS_Data_Rescue_TDE_dataset.json)")
    u.add_argument("--mode", choices=["cells", "page"], default="cells")
    u.add_argument("--images", type=int, default=3, help="number of pages to sample")
    u.add_argument("--max-cells", type=int, default=30, help="cells to test per page")
    u.add_argument("--pad", type=int, default=4, help="pixels of margin kept around each cropped cell")
    u.add_argument("--min-chars", type=int, default=1, help="skip expected values shorter than this")
    u.add_argument("--seed", type=int, default=1)

    m = sub.add_parser("manifest", parents=[common], help="any images listed in a manifest CSV")
    m.add_argument("--manifest", required=True)
    m.add_argument("--min-chars", type=int, default=1, help="skip expected values shorter than this")

    args = parser.parse_args()

    client = ek.OcrClient(args.ocr_url)
    try:
        client.check()
    except Exception as error:
        sys.exit(f"The OCR service is not reachable at {args.ocr_url} ({error}). Start it first.")

    runner = {"sd6": run_sd6, "openhand": run_openhand, "manifest": run_manifest, "uos": run_uos}[args.cmd]
    rows = runner(args, client)
    if not rows:
        sys.exit("Nothing was scored. Check the paths and options.")
    ek.save_and_print(args.cmd, rows, args.out)


if __name__ == "__main__":
    main()