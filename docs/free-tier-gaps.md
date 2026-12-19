# Free-tier capabilities and receipt storage

Package licences checked on 18 December 2026. The versions below identify the archives examined. The application currently ships the browser image path, its own PDF and DOCX writers, and Tesseract with English and Afrikaans models.

| Capability | Free option and package licence evidence | Test coverage and gap |
| --- | --- | --- |
| Image preprocessing | The existing browser Canvas path and `browser-image-compression@2.0.2`. The installed package’s `LICENSE` is MIT. It permits commercial use and redistribution with the copyright and permission notices retained in copies or substantial portions. [Browser image compression package](https://www.npmjs.com/package/browser-image-compression/v/2.0.2) | Browser capture tests exercise supported image uploads and the compression path. The browser bounds dimensions, rotates pages and encodes WebP with a JPEG fallback. The API accepts JPEG, PNG and WebP and tests image headers and the byte cap. HEIC, HEIF and PDF are unsupported receipt inputs. Server-side contrast enhancement and comparison of OCR quality before and after enhancement remain untested. |
| Thumbnails | Use the browser’s existing image previews. If server-generated renditions are needed, the reviewed candidate is `SkiaSharp 4.159.0` with `SkiaSharp.NativeAssets.Linux.NoDependencies 4.159.0` on Linux. Both NuGet archives ship an MIT `LICENSE.txt` with a notice-preservation condition. Review the native dependencies’ notices before distributing a new image. [SkiaSharp package](https://www.nuget.org/packages/SkiaSharp/4.159.0) · [Linux native assets package](https://www.nuget.org/packages/SkiaSharp.NativeAssets.Linux.NoDependencies/4.159.0) | Capture preview tests exercise rendered thumbnails. The gallery loads the authenticated original image on demand. There is no separate thumbnail payload, so a gallery preview can still fetch a full-size image. No SkiaSharp decode, resize or deployment test is part of Companion. |
| PDF | Keep the built-in PDF writer and its standard Courier font reference. The writer is Companion code and adds no PDF package or bundled font. For the .NET APIs it uses, `Microsoft.NETCore.App.Ref 10.0.16` ships an MIT `LICENSE.TXT`. QuestPDF eligibility is documented below. [Microsoft .NET reference package](https://www.nuget.org/packages/Microsoft.NETCore.App.Ref/10.0.16) | API tests check the PDF response type and header, including access on Free. In a generated sample extracted with Poppler, `Café 漢字` became `Café ??` because the writer uses Windows-1252. PDF/A and visual pagination across readers remain untested. |
| DOCX | Keep the built-in ZIP/XML writer. The .NET reference package above covers those framework APIs. If a document library is needed, `DocumentFormat.OpenXml 3.1.1` declares MIT in the NuGet archive’s `DocumentFormat.OpenXml.nuspec`. That archive carries the SPDX expression and a link to the MIT terms. [Open XML SDK package](https://www.nuget.org/packages/DocumentFormat.OpenXml/3.1.1) · [MIT terms](https://licenses.nuget.org/MIT) | API tests open the ZIP and verify expense text in `word/document.xml`. The same `Café 漢字` sample stayed intact in the XML. The suite does not open the export in Microsoft Word or LibreOffice. Report layout is basic and receipt images are separate downloads. |
| OCR | Tesseract and the English and Afrikaans trained data. The Ubuntu 24.04 packages checked were `tesseract-ocr 5.3.4-1build5`, `tesseract-ocr-eng 1:4.1.0-2` and `tesseract-ocr-afr 1:4.1.0-2`. Each package’s `/usr/share/doc/<package>/copyright` states Apache-2.0. Preserve required licence and attribution notices when redistributing. [Tesseract upstream licence](https://github.com/tesseract-ocr/tesseract/blob/5.3.4/LICENSE) · [Language data upstream licence](https://github.com/tesseract-ocr/tessdata_fast/blob/4.1.0/LICENSE) | Process tests cover TSV, timeouts, cancellation and failures. The pipeline tests exercise the restricted database role, per-image reads and manual review. A Noble-container smoke test with `eng+afr` read the sample Karoo Hardware vendor, invoice reference and amounts, with spurious tokens around the text. Accuracy on real, low-light, skewed or mixed-language receipts remains unmeasured. |

## ImageSharp and QuestPDF

**ImageSharp 4.1.4.** The NuGet archive ships the Six Labors Split License 1.0 and `build/SixLabors.ImageSharp.targets`. The licence provides Apache-2.0 terms for open-source or source-available consumption, qualifying direct commercial use below USD 1 million annual gross revenue, qualifying nonprofits and charities, and qualifying transitive use. Other use requires commercial terms. A scratch Release project with a direct reference to 4.1.4 failed with the package’s missing-licence error. Companion had only a central version declaration and no project reference or ImageSharp implementation. The declaration was removed. Browser preprocessing remains the active implementation. [ImageSharp 4.1.4 package](https://www.nuget.org/packages/SixLabors.ImageSharp/4.1.4) · [Six Labors build-time licensing documentation](https://docs.sixlabors.com/articles/imagesharp/index.html)

**QuestPDF 2026.9.2.** The NuGet archive’s `LICENSE.md` includes the version 3.0 selection guide and Community terms effective 6 July 2026. Community covers qualifying personal projects, individual learning or evaluation, qualifying charities and academic institutions, OSI-licensed projects, qualifying small businesses and qualifying transitive consumers. For a business, eligibility requires consolidated annual gross revenue below USD 1 million, including entities under common control. Use the last completed fiscal year or a good-faith annualised estimate in the first year. Thin wrappers do not qualify for the transitive exception. Publicly traded companies and public-sector entities outside the qualifying academic category are excluded. Eligible users can build commercial applications and redistribute QuestPDF as a compiled component with its notices intact. The terms provide a 90-day transition after loss of eligibility. Ineligible organisations may evaluate internally for up to 60 days and need a paid licence for production. Companion has no QuestPDF dependency. The reviewed `PDFsharp 6.5.1` archive also declares `AGPL-3.0-only` in `PDFsharp.nuspec`, so this decision does not assume that release is an MIT alternative. [QuestPDF 2026.9.2 package](https://www.nuget.org/packages/QuestPDF/2026.9.2) · [PDFsharp 6.5.1 package](https://www.nuget.org/packages/PDFsharp/6.5.1)

## Receipt image retention

PostgreSQL stores image metadata in `expense_images` and bytes in `expense_image_blobs`. The API, OCR and the cleanup worker use `IImageStore`. A future Cloudflare R2 implementation can replace the storage registration while preserving the caller contract. It must preserve tenant authorisation and make remote image deletion durable when expiring a draft.

The hard ceiling is **5 MiB per image** and **10 images per expense**. The API’s `Images__MaxBytes` may lower the upload ceiling. The repository and PostgreSQL constraints enforce the hard ceiling even for callers outside the HTTP upload path.

| Setting | Default | Behaviour |
| --- | ---: | --- |
| `Images__DraftRetentionDays` | 7 | Inactivity before an unsubmitted draft qualifies for cleanup. Resuming a capture and accepted image changes refresh the activity timestamp. Existing drafts get a full retention period from the migration. |
| `Images__DraftCleanupIntervalMinutes` | 60 | The API sweeps at startup and at this interval. |
| `Images__DraftCleanupBatchSize` | 100 | Maximum drafts per database statement. The worker performs additional batches while there is work. |

Cleanup expires only `None` and `Uploaded` drafts. It locks eligible rows, skips any locked by an upload or submission, and removes image rows and blobs in the same database statement. Processing and recorded expenses are preserved. Expired drafts keep a minimal record and their capture request ID so old retries and the monthly allowance remain consistent. A confirmed expiry lets the browser restart the upload with a new request ID using its local pages. Browser drafts and backups have separate lifecycles. There is no automatic expiry for submitted receipts in this change.

## PostgreSQL growth estimate

Estimate live image payload with **workspaces × expenses per workspace per month × average images per expense × average stored MiB per image**. Use uploaded sizes after browser compression. These are planning scenarios, not measurements of production traffic.

| Scenario | Per workspace per month | At 500 workspaces per month |
| --- | ---: | ---: |
| 20 expenses, 2 images each, 0.5 MiB per image | 20 MiB | 9.8 GiB |
| Free cap filled with 10 images at 5 MiB each | 1,000 MiB | 488.3 GiB |

At the first rate, twelve months of retained payload total about **117.2 GiB** for 500 workspaces. Premium has no monthly expense ceiling, so use its observed upload rate. For abandoned drafts alone, 100 drafts a day with two 0.5 MiB images and seven-day retention produce about **700 MiB** of live payload at steady state, plus any cleanup backlog. These figures exclude TOAST overhead, metadata, indexes, dead tuples, WAL, replicas and backups. Autovacuum normally makes space from deleted rows reusable within the database. Database files and backups have their own retention and reclamation schedules. [PostgreSQL 17 documentation on vacuuming and disk space](https://www.postgresql.org/docs/17/routine-vacuuming.html)

```sql
SELECT count(*) AS images,
       coalesce(sum(size_bytes), 0) AS payload_bytes,
       pg_total_relation_size('public.expense_images')
         + pg_total_relation_size('public.expense_image_blobs') AS stored_relation_bytes
FROM public.expense_images;
```

## Admin OCR comparison

| Capability | Free option and package licence evidence | Observed gap |
| --- | --- | --- |
| Comparison UI and CSV | Reuses React 19.2.5, TanStack React Query 5.100.1 and Radix Tabs 1.1.13. Their installed `LICENSE` files carry MIT terms and require retention of the copyright and permission notices. CSV is written with framework APIs and adds no library. | The comparison is desktop-first. Receipt geometry is available as an overlay and field differences have explicit text labels. CSV contains field values and scores but does not carry images, raw OCR text or geometry. |
| Synthetic corpus | The runner uses Ubuntu's `python3-pil`. Its installed `/usr/share/doc/python3-pil/copyright` permits use, modification and distribution without a fee, with attribution and notice conditions. The existing generator creates fictional JPEGs. | Quality on real receipts, forms spanning multiple pages, and camera artefacts outside the generator remains unverified. |
| PaddleOCR diagnostics | The self-hosted `paddleocr 3.3.2`, `paddlepaddle 3.2.2` and `paddlex 3.3.13` installed wheel licence files contain Apache-2.0. Keep the applicable licence and attribution notices when redistributing. | Paddle word boxes are estimates derived from line detections. CPU and memory readings come from different process lifecycles for the two engines. Pinned runtime package licences were checked in the built image. |
| Browser verification | The installed `@playwright/test 1.65.1` package contains Apache-2.0 in its `LICENSE` file. Chromium runs locally. | The Playwright browser flow uses a controlled API fixture. PostgreSQL and API authorization are covered separately by the .NET integration suite. |
