"""
Option 1 - mock forms.

Two ways to use this folder of mock forms:

A) REAL handwriting (recommended, this is the test that matters)
   1. python make_mock_forms.py blank --out mock          -> prints blank shop-floor style forms (PNG)
   2. Print them, fill in by hand (or write on a tablet), scan or photograph them.
   3. Put the pictures in mock/ and run:  python make_mock_forms.py template --out mock
      which writes mock/manifest.csv listing the fields of every picture.
   4. Type the true value of each field in the 'expected' column and run:
        python run_eval.py manifest --manifest mock/manifest.csv

B) SMOKE TEST only (computer fonts, NOT handwriting): python make_mock_forms.py synthetic --out mock_synth --count 10
   Writes forms with known answers plus rotation/blur/noise so you can check the pipeline end to end.
   Scores from this are far better than real handwriting will be - never quote them as accuracy.
"""
import argparse
import csv
import random
from pathlib import Path

from PIL import Image, ImageDraw, ImageFilter, ImageFont

FIELDS = ["Operator", "Date", "Machine", "Part number", "Batch", "Quantity", "Scrap", "Shift"]
NAMES = ["Alex Morgan", "Sam Rivera", "Jo Kim", "Pat Lee", "Chris Novak", "Dana Ortiz"]
MACHINES = ["CNC-04", "PRESS-12", "LATHE-02", "MILL-07", "WELD-03"]


def _font(size):
    for name in ("arial.ttf", "segoeui.ttf", "calibri.ttf", "DejaVuSans.ttf", "LiberationSans-Regular.ttf"):
        try:
            return ImageFont.truetype(name, size)
        except OSError:
            continue
    try:
        return ImageFont.load_default(size=size)  # scalable built-in font (Pillow 10.1+)
    except TypeError:
        raise SystemExit("No scalable font found. Run: pip install --upgrade pillow")


def draw_form(values=None, width=1240, height=900):
    """Return a form image. With values, they are printed next to their labels."""
    img = Image.new("RGB", (width, height), "white")
    d = ImageDraw.Draw(img)
    d.text((60, 40), "PRODUCTION LOG SHEET", fill="black", font=_font(40))
    y = 140
    for field in FIELDS:
        d.text((60, y), f"{field}:", fill="black", font=_font(30))
        d.line((380, y + 38, width - 80, y + 38), fill="black", width=2)
        if values:
            d.text((400, y - 2), values[field], fill=(20, 20, 90), font=_font(32))
        y += 90
    return img


def degrade(img, rng):
    img = img.rotate(rng.uniform(-2.5, 2.5), expand=True, fillcolor="white")
    img = img.filter(ImageFilter.GaussianBlur(rng.uniform(0, 1.2)))
    px = img.load()
    for _ in range(img.width * img.height // 150):
        x, y = rng.randrange(img.width), rng.randrange(img.height)
        v = rng.randrange(120, 255)
        px[x, y] = (v, v, v)
    return img


def make_values(rng):
    return {
        "Operator": rng.choice(NAMES),
        "Date": f"{rng.randint(1, 28):02d}/{rng.randint(1, 12):02d}/2026",
        "Machine": rng.choice(MACHINES),
        "Part number": f"P-{rng.randint(10000, 99999)}",
        "Batch": f"B{rng.randint(100, 999)}",
        "Quantity": str(rng.randint(10, 500)),
        "Scrap": str(rng.randint(0, 20)),
        "Shift": rng.choice(["A", "B", "C"]),
    }


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("mode", choices=["blank", "synthetic", "template"])
    ap.add_argument("--out", default="mock")
    ap.add_argument("--count", type=int, default=10)
    ap.add_argument("--seed", type=int, default=1)
    a = ap.parse_args()

    out = Path(a.out)
    out.mkdir(parents=True, exist_ok=True)
    rng = random.Random(a.seed)

    if a.mode == "blank":
        draw_form().save(out / "blank_form.png")
        print(f"wrote {out / 'blank_form.png'} - print it and fill it in by hand")

    elif a.mode == "synthetic":
        with open(out / "manifest.csv", "w", newline="", encoding="utf-8") as f:
            w = csv.writer(f)
            w.writerow(["image", "expected", "category"])
            for i in range(1, a.count + 1):
                values = make_values(rng)
                name = f"synthetic_{i:03d}.png"
                degrade(draw_form(values), rng).save(out / name)
                for field, v in values.items():
                    w.writerow([name, v, field])
        print(f"wrote {a.count} forms and {out / 'manifest.csv'}")

    else:  # template
        pics = sorted(p for p in out.iterdir() if p.suffix.lower() in {".png", ".jpg", ".jpeg", ".pdf"}
                      and p.name != "blank_form.png")
        if not pics:
            raise SystemExit(f"No pictures found in {out}. Add your scans/photos first.")
        path = out / "manifest.csv"
        if path.exists():
            raise SystemExit(f"{path} already exists; not overwriting your answers.")
        with open(path, "w", newline="", encoding="utf-8") as f:
            w = csv.writer(f)
            w.writerow(["image", "expected", "category"])
            for p in pics:
                for field in FIELDS:
                    w.writerow([p.name, "", field])
        print(f"wrote {path}: fill in the 'expected' column (rows left empty are skipped)")


if __name__ == "__main__":
    main()