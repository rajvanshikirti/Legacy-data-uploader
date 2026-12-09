"""
PaddleOCR microservice. Start with:  uvicorn main:app --port 8000

Optional environment variables:
  OCR_DEVICE           "cpu" (default) or "gpu:0" (needs paddlepaddle-gpu + CUDA)
  OCR_CPU_THREADS      CPU threads for inference (default: all cores)
  OCR_DOC_ORIENTATION  "1" to auto-rotate pages (helps with photographed forms)
  OCR_UNWARPING        "1" to flatten curved/skewed pages (slower)
  OCR_PDF_DPI          Render resolution for PDF pages (default 200)
"""
import os
import tempfile
import threading

import fitz  # PyMuPDF
import numpy as np
from fastapi import FastAPI, File, HTTPException, UploadFile
from paddleocr import PaddleOCR
from PIL import Image, ImageOps

DEVICE = os.getenv("OCR_DEVICE", "cpu")
CPU_THREADS = int(os.getenv("OCR_CPU_THREADS", os.cpu_count() or 4))
DOC_ORIENTATION = os.getenv("OCR_DOC_ORIENTATION", "0") == "1"
UNWARPING = os.getenv("OCR_UNWARPING", "0") == "1"
PDF_DPI = int(os.getenv("OCR_PDF_DPI", "200"))

app = FastAPI()

# If startup complains about an unknown argument, delete that line - the
# argument names differ slightly between PaddleOCR 3.x releases.
engine = PaddleOCR(
    lang="en",
    device=DEVICE,
    cpu_threads=CPU_THREADS,
    use_doc_orientation_classify=DOC_ORIENTATION,
    use_doc_unwarping=UNWARPING,
    use_textline_orientation=True,
    enable_mkldnn=False,  # workaround for the PaddlePaddle 3.x oneDNN bug on Windows CPU
)
lock = threading.Lock()  # one inference at a time; the predictor isn't guaranteed thread-safe

try:  # warm-up so the first real request isn't slow
    engine.predict(np.full((64, 256, 3), 255, dtype=np.uint8))
except Exception:
    pass


def _field(res, key):
    try:
        return res[key]
    except (KeyError, TypeError, IndexError):
        return None


def _boxes(res, count):
    """[left, top, right, bottom] for each recognised line, or None where unknown.

    PaddleOCR 3.x keeps the positions in rec_boxes / rec_polys (aligned with rec_texts).
    """
    for key in ("rec_boxes", "rec_polys"):
        arr = _field(res, key)
        if arr is None or len(arr) != count:
            continue
        out = []
        for b in arr:
            a = np.asarray(b, dtype=float)
            if a.size == 4:
                x1, y1, x2, y2 = a.reshape(4)
            else:
                pts = a.reshape(-1, 2)
                x1, y1 = pts.min(axis=0)
                x2, y2 = pts.max(axis=0)
            out.append([float(x1), float(y1), float(x2), float(y2)])
        return out
    return [None] * count


def _normalize_orientation(path: str) -> None:
    """Apply EXIF orientation tag if present so phone camera photos are upright."""
    try:
        with Image.open(path) as img:
            if img.getexif().get(274, 1) != 1:
                ImageOps.exif_transpose(img).save(path)
    except Exception:
        pass


def read_regions(path: str, page: int) -> list[dict]:
    regions = []
    for res in engine.predict(path):
        texts = res.get("rec_texts", []) if hasattr(res, "get") else res["rec_texts"]
        scores = res.get("rec_scores", []) if hasattr(res, "get") else res["rec_scores"]
        boxes = _boxes(res, len(texts))
        regions += [
            {"text": t, "confidence": float(s), "page": page, "box": b}
            for t, s, b in zip(texts, scores, boxes)
        ]
    return regions


# Plain "def" (not async): FastAPI runs it in a worker thread, so slow OCR
# never blocks the server's event loop (e.g. the /health check).
@app.post("/recognize")
def recognize(file: UploadFile = File(...)):
    data = file.file.read()
    if not data:
        raise HTTPException(400, "Empty file.")

    with tempfile.TemporaryDirectory() as tmp:
        paths = []
        if data[:4] == b"%PDF":
            with fitz.open(stream=data, filetype="pdf") as pdf:
                for i, page in enumerate(pdf, start=1):
                    out = os.path.join(tmp, f"page_{i}.png")
                    page.get_pixmap(dpi=PDF_DPI).save(out)
                    paths.append(out)
        else:
            suffix = os.path.splitext(file.filename or "")[1] or ".png"
            out = os.path.join(tmp, f"page_1{suffix}")
            with open(out, "wb") as f:
                f.write(data)
            _normalize_orientation(out)
            paths.append(out)

        regions = []
        with lock:
            for i, p in enumerate(paths, start=1):
                regions += read_regions(p, i)

    return {"pages": len(paths), "regions": regions}


@app.get("/health")
def health():
    return {"status": "ok", "device": DEVICE}