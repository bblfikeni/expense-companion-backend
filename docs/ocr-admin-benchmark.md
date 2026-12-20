# Admin OCR comparison

## Step 0 storage audit

This audit describes the existing expense OCR path before the comparison store was added.

| What is saved | Tesseract | PaddleOCR PP-OCRv5 |
| --- | --- | --- |
| Result identity | Own expense extraction and page rows tagged `Tesseract` | Own expense extraction and page rows tagged `PaddleOCR-PP-OCRv5` |
| Parsed fields | Vendor, date, total, VAT amount, VAT number, invoice reference, document type, tax validity, VAT classification and confidences | Same fields through the shared receipt parser. The shadow result carries no review requirement. |
| OCR text and geometry | TSV text and normalised word boxes exist in memory and are discarded | Sidecar text and line geometry are mapped to in-memory text and approximate word boxes and discarded |
| Latency and memory | Run start and completion timestamps, with no dedicated per-image latency, CPU time or memory | Same database timestamps. CPU, wall time and RSS are available from the sidecar but are discarded by expense processing. |
| Version | Engine name only | Engine name only. The HTTP protocol identifier alone does not identify the loaded packages. |
| Errors | Status, technical retry metadata and page failure reasons when a page result is saved | Same, plus a shadow failure when the original image set is unavailable. An exhausted attempt without a page result may only carry failed status. |

The two unique indexes are `(expense_id, image_set_hash, ocr_engine)` and `(expense_public_id, ocr_engine, image_set_hash)`. The migration defaults existing rows to Tesseract. Both results are persisted through the same mapping and written under the respective engine name. The expense read model explicitly selects Tesseract. [Engine-aware migration](../Companion.Data/Migrations/20261218091202_AddExtractionOcrEngine.cs) · [Expense and page write mapping](../Companion.Data/Repositories/ReceiptExtractionRepository.cs) · [Expense read mapping](../Companion.Data/Repositories/ExpenseExtractionReadRepository.cs)

The gaps were a fixture-only data boundary, per-image raw output and diagnostics, editable ground truth and verdicts, aggregate scoring and an admin review surface. Full diagnostics are collected in the benchmark store where receipt image provenance is controlled.

## Data and access

`benchmark_images.is_benchmark` is an explicit admission flag in a dedicated synthetic image table. The database restricts the source to `synthetic`. There is no customer image or expense foreign key, and there is no admin upload endpoint. The importer invokes the bundled synthetic corpus generator in a fresh temporary directory and accepts no image paths. The CLI and API query only flagged synthetic rows. The expense extraction schema and Tesseract authority are independent of the benchmark.

A ground truth row stores field values, labeller, UTC timestamp and notes. A verdict records the two attempt IDs reviewed along with the choice, reviewer, timestamp and notes. When either attempt changes, the prior verdict stays visible on the receipt and drops out of verdict filters and summary counts until it is reviewed again. Verdicts created before attempt IDs were introduced also require review. The latest per-image result is written by engine, with parsed values, raw OCR text, normalized word boxes, version, wall latency, CPU time, peak RSS and an error code. Upserts are fenced by start time. Pending or failed engines can be inspected without replacing the other engine's row.

The `platform-admin` role and `platform:*` permission are required on the API, including preview and export. The Settings link is shown after the access endpoint succeeds. API responses for admitted requests use `no-store`. Open the page at `/admin/ocr-benchmark` with a platform admin session.

## Run locally

1. Apply the gateway migrations. Use a database dedicated to the development or evaluation environment when running the fixture tools.
2. Build and publish the CLI and start the existing self-hosted PaddleOCR sidecar on a private network. Use the current sidecar image so its responses include package versions.
3. Run both commands in the Tesseract benchmark image. Set `ConnectionStrings__CompanionDb` in the environment. The driver must reach both the database and the sidecar on the chosen Docker network. Use the equivalent connection host and PaddleOCR origin for the deployment.

For the default local Compose project, set `OCR_NETWORK=sars-companion_ocr-shadow`. If the disposable database is the Compose `postgres` service, attach it to that network with `docker network connect --alias postgres "$OCR_NETWORK" "$(docker compose --profile app ps -q postgres)"` and use `Host=postgres` in the connection string.

```bash
dotnet publish Tools/Companion.OcrBenchmark -c Release -o /tmp/companion-ocr-admin
docker build -t companion-ocr-benchmark:local Tools/Companion.OcrBenchmark
docker compose --profile ocr-shadow up -d --build paddle-ocr

docker run --rm --network "$OCR_NETWORK" --cpus 1 --memory 1536m \
  -e ConnectionStrings__CompanionDb -v /tmp/companion-ocr-admin:/app:ro \
  companion-ocr-benchmark:local dotnet /app/Companion.OcrBenchmark.dll import-synthetic

docker run --rm --network "$OCR_NETWORK" --cpus 1 --memory 1536m \
  -e ConnectionStrings__CompanionDb -v /tmp/companion-ocr-admin:/app:ro \
  companion-ocr-benchmark:local dotnet /app/Companion.OcrBenchmark.dll rerun http://paddle-ocr:8080
```

The importer generates 30 labelled fictional South African receipts and adds them by content hash. Existing manual labels are preserved. Both engine pipelines get byte-identical copies of the normalized fixture JPEG. Tesseract and PaddleOCR still have their own model-internal processing. For each image the processes can run concurrently and use independent result writes. A command exit of 1 indicates one or more engine failures were recorded. The earlier sequential harness remains available for controlled CPU and wall-time comparisons.

Scores compare canonicalized vendor names, ISO dates, integer cents and exact VAT numbers. A blank label means the field is absent. A failed attempt scores zero on each labelled field and contributes to the failed count. Unattempted or unlabelled images do not enter the accuracy denominator. Timing and resource summaries use successful attempts. Tesseract peak RSS covers the process started for each receipt. PaddleOCR peak RSS covers the sidecar's lifetime through the recorded request, including model startup and earlier requests. The summary displays the two measures in separate rows. PaddleOCR word boxes are approximations from recognized line regions. CSV includes extracted and labelled values, match flags, performance, memory scope, errors and verdict status. It excludes images, box JSON and raw text.

## Verification commands

```bash
dotnet build SarsCompanion.slnx -c Release
dotnet test Tests/Companion.Api.Tests -c Release
cd web
npx playwright test --config tests/ocr-benchmark.playwright.config.ts
```

The browser test uses controlled API responses and covers list, a network retry, keyboard navigation, detail, ground truth, verdict and summary. The .NET integration test exercises the actual API against disposable PostgreSQL, including all endpoint permissions, filtering, an unflagged image, scoring, CSV and independent engine writes. Use the CLI commands for real-engine smoke tests.

On 20 December 2026, the real-engine smoke test applied the migration to disposable PostgreSQL 17, imported the synthetic set twice and ran both the failure and recovery scenarios. The first run deliberately used an unreachable PaddleOCR origin. The second used the self-hosted CPU sidecar.

```text
Processed 30 synthetic fixtures. Existing labels were preserved.
Processed 30 flagged images across two engines. Engine failures: 30.
Forced Paddle outage left 30 successful Tesseract rows.
Processed 30 flagged images across two engines. Engine failures: 0.
PaddleOCR-PP-OCRv5|30|30|30|30|0
Tesseract|30|30|30|30|0
```

The table output is ordered by engine, with row count followed by counts of versions, raw text, boxes and errors. The disposable database had zero expense images and zero expense extraction records after the run.
