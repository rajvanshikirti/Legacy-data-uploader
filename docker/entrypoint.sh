#!/usr/bin/env sh
set -eu

DATA_DIR="${DATA_DIR:-/app/data}"
mkdir -p "$DATA_DIR" "$DATA_DIR/keys" "$DATA_DIR/reports"

if [ ! -e /app/reports ]; then
  ln -s "$DATA_DIR/reports" /app/reports
fi

export ConnectionStrings__Default="${ConnectionStrings__Default:-Data Source=$DATA_DIR/formocr.db}"
export DataProtection__KeysPath="${DataProtection__KeysPath:-$DATA_DIR/keys}"
export OcrService__BaseUrl="${OcrService__BaseUrl:-http://127.0.0.1:8000}"

# Start Python PaddleOCR service in the background
/opt/ocr-venv/bin/uvicorn main:app --app-dir /app/ocr-service --host 127.0.0.1 --port 8000 &
OCR_PID=$!

cleanup() {
  kill "$OCR_PID" 2>/dev/null || true
}
trap cleanup INT TERM EXIT

# Start ASP.NET Core API + UI on the platform-assigned PORT
exec dotnet /app/FormOCR.Api.dll --urls "http://0.0.0.0:${PORT:-5015}"
