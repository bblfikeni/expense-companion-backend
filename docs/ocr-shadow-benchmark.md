# PP-OCRv5 shadow mode

Tesseract remains the authoritative OCR engine. The Extraction worker writes its usual result and exposes only Tesseract suggestions for expense review. A separate hosted worker claims a PaddleOCR shadow job after Tesseract reaches a terminal result. A PaddleOCR timeout or retry leaves the Tesseract record and expense state intact. Both results and their page records carry an engine name. PostgreSQL enforces uniqueness on `(expense_id, image_set_hash, ocr_engine)`. Historical results default to `Tesseract`.

The shadow worker matches the original ordered image set by hash. If proof was appended after review, it recognises the matching original prefix. If the original image set is unavailable, it records a shadow failure. It uses a PostgreSQL advisory lock and leases to coordinate replicas and recover interrupted jobs. When enabled, it can also process historical results whose original images remain available.

Before claiming a job, the worker checks that the sidecar has a free inference slot and serves the expected OCR protocol. A busy or unavailable sidecar leaves pending jobs unclaimed. A transient page failure after claiming schedules a receipt retry even if other pages succeeded. After the final attempt, incomplete results retain their page diagnostics and are marked failed. Shadow attempts have their own budget based on the page count and PaddleOCR page timeout. The lease covers the maximum supported attempt budget across replicas. A 90-second process watchdog lets Compose restart the sidecar if a request gets stuck in native inference.

## Integration choice

The .NET worker calls a private HTTP sidecar running the official Python PaddleOCR 3.3.2 package and the PaddlePaddle 3.2.2 CPU runtime. This keeps native model loading and preprocessing on the upstream-supported path and avoids coupling the gateway to a third-party .NET wrapper or a separately maintained ONNX conversion. The worker reuses its .NET receipt parser for both engines. The sidecar uses one inference slot, one configured CPU thread, the `PP-OCRv5_mobile_det` detector with a 960-pixel maximum detection side, and the `latin_PP-OCRv5_mobile_rec` recogniser for English and Afrikaans. Model weights are fetched at image build time. Runtime requests stay on the internal Compose network. The service publishes no host port and handles receipt bytes in memory. [PaddleOCR Python integration](https://www.paddleocr.ai/v3.3.2/en/version3.x/pipeline_usage/OCR.html) · [PP-OCRv5 Latin recogniser](https://www.paddleocr.ai/latest/en/version3.x/inference_deployment/local_inference/cpp/OCR.html)

## Enable locally

1. Apply gateway migrations. The new migration grants the existing `extraction_svc` role permission to insert the engine column. If the database uses a custom restricted role, grant that role column-level `INSERT (ocr_engine)` on `public.expense_extractions`.
2. Set `COMPANION_EXTRACTION_ENABLED=true` and `COMPANION_PADDLE_SHADOW_ENABLED=true` with the normal Extraction database and broker settings.
3. Run `docker compose --profile app --profile ocr-shadow up -d --build extraction paddle-ocr`. For the shared Compose profile, use `--profile shared` and `companion-extraction`.

Shadow mode defaults to disabled. Disabling it also stops polling. The sidecar has a one-CPU quota, a 1,536 MiB memory limit, and a health check independent of Tesseract. When upgrading the HTTP protocol, rebuild the sidecar and Extraction worker together. An existing database containing shadow rows cannot directly roll back to the old uniqueness rules. Preserve or move those rows before attempting schema rollback.

## Benchmark

Run `bash Tools/Companion.OcrBenchmark/run.sh` with .NET 10 and Docker. It generates 30 deterministic, labelled **synthetic** South African-style receipts. There are 15 English and 15 Afrikaans samples, divided equally among standard, thermal, crumpled, fuel and mixed-rate receipts. No corpus of 30 labelled real receipts was available in the repository. Use approved real receipts before making an accuracy or rollout decision.

The harness runs both engines locally in containers on an internal Docker network. It warms each engine once and alternates run order. Both engines receive the same JPEGs and use the application's document classifier and field parser. It reports exact field matches, with case and whitespace normalisation for vendor names, plus latency, CPU time and resident memory by engine, document group and language. Amounts are compared as integer cents and dates as calendar dates. Failed runs count as incorrect. The emitted JSON includes each sample’s match flags and timings. For a real corpus, provide a JSON array using the generated manifest format. Run the compiled harness as `Companion.OcrBenchmark <labels.json> <PaddleOCR origin> <report.json>` in the benchmark image, mounting the labelled images next to the manifest.

CPU is single-engine process time for each receipt. Tesseract includes process startup and is measured with GNU time. PaddleOCR is a warm process and reports its CPU consumption for decoding and inference. Wall time also includes the .NET handoff and parser. PaddleOCR memory is the resident sidecar's high-water mark, while Tesseract memory is the maximum peak among its per-receipt processes. These are process measurements and exclude database overhead, queued work and the .NET worker's own memory.

### Measured on 18 December 2026

Apple M2 Pro host, Linux arm64 Docker, one CPU per container, Tesseract 5.3.4, PaddleOCR 3.3.2 with PaddleX 3.3.13 and PaddlePaddle 3.2.2. The detector and recogniser weight SHA-256 values were `afa1820cb16c1fd0dad589d0f8b389139061c1ef6d68019685fd07be997dda5b` and `53cdc8b481a7394bb108f96d0fb3432b0a8f392e22c7d18f06dbb2d42b8b25f9` respectively. Both engines completed all 30 fixtures.

| Metric | Tesseract | PP-OCRv5 mobile |
| --- | ---: | ---: |
| Vendor correct | 30/30 | 30/30 |
| Date correct | 28/30 | 30/30 |
| Total correct | 29/30 | 24/30 |
| VAT amount correct | 28/30 | 30/30 |
| VAT number correct | 28/30 | 30/30 |
| Median wall time | 222 ms | 1,815 ms |
| p95 wall time | 325 ms | 2,442 ms |
| Mean CPU per receipt | 212 ms | 1,864 ms |
| Peak resident memory | 54 MiB | 594 MiB |

| Receipt group | Date correct, Tesseract / PaddleOCR | Total correct, Tesseract / PaddleOCR | VAT amount correct, Tesseract / PaddleOCR |
| --- | --- | --- | --- |
| Standard | 6/6 · 6/6 | 6/6 · 6/6 | 6/6 · 6/6 |
| Thermal | 6/6 · 6/6 | 5/6 · 6/6 | 6/6 · 6/6 |
| Crumpled | 4/6 · 6/6 | 6/6 · 3/6 | 4/6 · 6/6 |
| Fuel | 6/6 · 6/6 | 6/6 · 3/6 | 6/6 · 6/6 |
| Mixed-rate | 6/6 · 6/6 | 6/6 · 6/6 | 6/6 · 6/6 |

Both engines initially missed all 15 Afrikaans VAT numbers. After the parser learned the `BTW-nommer` label and its nonbreaking hyphen variant, Tesseract matched 14/15 and PaddleOCR matched 15/15. English VAT-number accuracy stayed at 14/15 and 15/15 respectively. PaddleOCR improved dates and VAT amounts on these fixtures, while losing accuracy on totals for fuel and crumpled receipts.

The measured combined CPU cost was **2.08 CPU seconds per one-page receipt**, about **9.8 times** Tesseract alone on this setup. The extra 1.86 CPU seconds run outside the authoritative processing path. A single busy shadow worker therefore processed roughly half a receipt per second in this benchmark. Multi-page receipts and different hardware will change cost and queue depth.
