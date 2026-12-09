# All-in-one container for 24/7 deployment on Render, Railway, Fly.io, or Docker hosts.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY FormOCR.Core/FormOCR.Core.csproj FormOCR.Core/
COPY FormOCR.Api/FormOCR.Api.csproj FormOCR.Api/
RUN dotnet restore FormOCR.Api/FormOCR.Api.csproj

COPY FormOCR.Core/ FormOCR.Core/
COPY FormOCR.Api/ FormOCR.Api/
RUN dotnet publish FormOCR.Api/FormOCR.Api.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app

# System libs required by PaddleOCR (OpenCV/GL) and QuestPDF (fontconfig)
RUN apt-get update && apt-get install -y --no-install-recommends \
    python3 python3-venv python3-pip \
    libgl1 libglib2.0-0 libgomp1 libsm6 libxext6 libfontconfig1 libfreetype6 \
  && rm -rf /var/lib/apt/lists/*

# Set up Python OCR virtualenv
COPY ocr-service/requirements.txt /app/ocr-service/requirements.txt
RUN python3 -m venv /opt/ocr-venv \
  && /opt/ocr-venv/bin/pip install --no-cache-dir --upgrade pip \
  && /opt/ocr-venv/bin/pip install --no-cache-dir -r /app/ocr-service/requirements.txt

COPY ocr-service/main.py /app/ocr-service/main.py
# Pre-cache PaddleOCR English models inside image so cold boots don't time out
RUN /opt/ocr-venv/bin/python -c "from paddleocr import PaddleOCR; PaddleOCR(lang='en', device='cpu', use_textline_orientation=True, enable_mkldnn=False)" || true

COPY --from=build /app/publish /app
COPY docker/entrypoint.sh /app/entrypoint.sh
RUN sed -i 's/\r$//' /app/entrypoint.sh && chmod +x /app/entrypoint.sh

ENV ASPNETCORE_ENVIRONMENT=Production
ENV PORT=5015
VOLUME ["/app/data"]
EXPOSE 5015

ENTRYPOINT ["/app/entrypoint.sh"]
