# HD2ED (Historical Data to Electronic Data)

Reads handwritten and printed shop-floor forms from images, PDFs or CSVs. A person reviews and
corrects the extracted fields on a web page, and the confirmed data is saved for later trend analysis.

**Status: work in progress.** The OCR has only been tested on public stand-in data and mock forms,
never on the real (confidential) forms. See "Test results" for what that does and doesn't show.

## How it fits together

```
Browser (wwwroot/index.html)
   |  upload file, review/correct fields, save
   v
ASP.NET Core API  (OCRPrototype)         <-- C#
   |  sends the file, gets text lines + confidence + position
   v
OCR service (ocr-service/main.py)        <-- Python, FastAPI + PaddleOCR
```

| Folder | What it is |
|---|---|
| `OCRPrototype/` | ASP.NET Core web app and API (port 5015) |
| `FormOCR.Core/` | Shared C# models and the parsers that turn OCR lines into labelled fields |
| `ocr-service/` | Python service that runs PaddleOCR (port 8000) |
| `evaluation/` | Scripts that test the OCR against datasets with known answers |
| `scripts/` | Early OCR engine experiments |
| `FormOCR_Study_Guide.pdf` | Background notes (being updated) |

## Is it MVC?

Roughly, but not classic MVC, because there are no server-rendered views:

- **Model**: `FormRecord` and `FormOcrDbContext` (`OCRPrototype/Data`), plus the form/field models in `FormOCR.Core`. Data is stored in SQLite (`formocr.db`, created on first run).
- **Controller**: `FormsController` (`OCRPrototype/Controllers`). Endpoints: `POST /api/forms/process` (OCR a file), `POST /api/forms` (save confirmed fields), `GET /api/forms`, `GET /api/forms/{id}`, `DELETE /api/forms/{id}`, `GET /api/health`.
- **View**: a single static page, `wwwroot/index.html`, that calls the API with JavaScript. It stands in for Razor views.

Services (`PaddleOcrHttpClient`) wrap the call to the Python OCR service, and the parsers in
`FormOCR.Core` hold the field-pairing logic.

## Running it

Needs: .NET SDK, Python 3.13 (3.10+ should work).

**1. OCR service** (first terminal)
```
cd ocr-service
python -m venv venv
venv\Scripts\Activate
pip install -r requirements.txt
python -m uvicorn main:app --port 8000
```
Don't use `--reload`: editing files would restart the service in the middle of a request. The first
run downloads the PaddleOCR models. The service reads one image at a time.

**2. Web app** (second terminal)
```
cd OCRPrototype
dotnet run
```
Open http://localhost:5015. Upload a form, check the amber/red fields, correct them, save. Saved
forms appear under History.

Review colours: green is confidence at least 0.90, amber 0.75 to 0.90, red below 0.75. Fields the
OCR couldn't pair with a value are left empty with confidence 0.

## Testing the OCR

The tests talk straight to the OCR service (`/recognize`), so they measure the OCR only, not the
.NET API or the field parsing. Start the OCR service first.

```
cd evaluation
python -m venv venv
venv\Scripts\Activate
pip install -r requirements.txt

python make_mock_forms.py blank --out mock          # print, fill in by hand, photograph
python make_mock_forms.py template --out mock       # writes mock\manifest.csv; fill in "expected"
python run_eval.py manifest --manifest mock\manifest.csv

python run_eval.py sd6 --root C:\datasets\sd06 --limit 50        # slow: about 280 s per page on CPU
python run_eval.py uos --root C:\datasets\UoS_Data_Rescue --images 3 --pad 0
python run_eval.py openhand --split validation --limit 100
```
Results go to `evaluation\results\` (a CSV of every value plus a JSON summary).

### Datasets (download separately, not in this repo)
- **NIST Special Database 6**: hand-printed form pages.
- **UoS Data Rescue**: scanned weather tables with cell-level text.
- **OpenHand-Synth** (`to-be/openhand-synth` on Hugging Face): synthetic handwritten lines, **CC BY 4.0, attribution required**. Streamed automatically.

Check each dataset's own licence before redistributing anything from it.

## Test results (so far)

| Test | Values | Found (lenient) | Strict | Near (CER <= 0.2) |
|---|---|---|---|---|
| Own handwritten mock forms (10) | | 94.9% | 92.4% | 98.7% |
| NIST SD6 (50 pages) | 935 | 63.7% | 36.9% | 81.8% |
| UoS cells (`--pad 0`) | | 65.6% | | |
| OpenHand-Synth | not run yet | | | |

- Lenient ignores case, spaces and punctuation. Strict keeps them. Much of the NIST lenient/strict gap comes from how SD6 splits dollars and cents into separate boxes.
- Confidence helps but is not a clean signal. At the 0.90 cut-off about 16% of NIST values are flagged, catching roughly a quarter to a third of the errors; some wrong values have high confidence. The review step is necessary.
- Strong on clean text and longer strings. Weak on tiny cells, single digits, decimals, and small handwritten words next to printed text.

## Known limits / next steps
- Not yet tested on real forms or messier handwriting. The 0.90/0.75 thresholds should be tuned on those.
- Field pairing uses box positions (same row to the right, then directly below). Unusual layouts may still mis-pair.
- Run OpenHand-Synth and a harder mock-form set; update the study guide.
- `Database.EnsureCreated()` won't change an existing schema. If `FormRecord` changes, delete `formocr.db` or move to EF migrations.

## Confidentiality
Never commit real forms, uploads, or `formocr.db`. The `.gitignore` excludes them; check `git status` before every commit.
