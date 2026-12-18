FROM python:3.11-slim-bookworm
ENV PYTHONUNBUFFERED=1 OMP_NUM_THREADS=1 OPENBLAS_NUM_THREADS=1 \
    FLAGS_enable_pir_api=0 PADDLE_PDX_DISABLE_MODEL_SOURCE_CHECK=True
RUN apt-get update && apt-get install -y --no-install-recommends libglib2.0-0 libgl1 \
    && rm -rf /var/lib/apt/lists/*
RUN pip install --no-cache-dir paddlepaddle==3.2.2 paddleocr==3.3.2 paddlex==3.3.13 "numpy<2"
WORKDIR /app
COPY server.py .
RUN python server.py --prepare-models
ENV HOME=/tmp
USER 10001:10001
EXPOSE 8080
CMD ["python", "server.py"]
