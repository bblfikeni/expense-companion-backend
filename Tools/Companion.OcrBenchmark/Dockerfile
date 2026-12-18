FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble
RUN apt-get update \
    && apt-get install -y --no-install-recommends time tesseract-ocr tesseract-ocr-eng tesseract-ocr-afr python3-pil fonts-dejavu-core \
    && rm -rf /var/lib/apt/lists/*
