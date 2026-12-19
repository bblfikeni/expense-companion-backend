using System.Drawing;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Companion.Core.Interfaces;
using Companion.Extraction.Configuration;

namespace Companion.Extraction.Ocr;

public sealed class PaddleOcrEngine(HttpClient client, PaddleShadowOptions options) : IOcrEngine, IDisposable
{
    internal const string ProtocolHeader = "X-Companion-Ocr-Protocol";
    internal const string ProtocolVersion = "ppocr-v5-latin-mobile-v1";
    private readonly Uri _origin = new(options.Endpoint, UriKind.Absolute);

    internal static HttpClient CreateClient() => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    })
    {
        Timeout = Timeout.InfiniteTimeSpan,
        MaxResponseContentBufferSize = 1024 * 1024,
    };

    internal async Task<bool> IsReadyAsync(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            using var response = await client.GetAsync(new Uri(_origin, "/ready"), HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            return response.IsSuccessStatusCode && HasExpectedProtocol(response);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            return false;
        }
        catch (HttpRequestException)
        {
            return false;
        }
    }

    public async Task<OcrResult> ExtractAsync(byte[] imageBytes, CancellationToken cancellationToken = default)
        => (await ExtractMeasuredAsync(imageBytes, cancellationToken)).Result;

    internal async Task<PaddleMeasurement> ExtractMeasuredAsync(byte[] bytes, CancellationToken ct)
    {
        if (bytes.Length is <= 0 or > IImageStore.MaximumImageBytes)
            throw new InvalidDataException("Unsupported receipt image size.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(options.PageTimeoutSeconds));
        using var body = new ByteArrayContent(bytes);
        body.Headers.ContentType = new("application/octet-stream");
        try
        {
            using var response = await client.PostAsync(new Uri(_origin, "/ocr"), body, timeout.Token);
            if (response.StatusCode is System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.RequestEntityTooLarge)
                throw new InvalidDataException("The self-hosted PaddleOCR service rejected the receipt image.");
            if (!response.IsSuccessStatusCode)
                throw new OcrProcessException($"The self-hosted PaddleOCR service returned HTTP {(int)response.StatusCode}.");
            if (!HasExpectedProtocol(response))
                throw new OcrProcessException("The self-hosted PaddleOCR service returned an incompatible protocol.");
            var page = await response.Content.ReadFromJsonAsync<PaddlePage>(cancellationToken: timeout.Token);
            if (page is null || page.Width <= 0 || page.Height <= 0 || page.Lines is not { } lines)
                throw new InvalidDataException("PaddleOCR returned invalid page dimensions.");
            var version = response.Headers.TryGetValues("X-Companion-Ocr-Version", out var versions)
                ? versions.FirstOrDefault() : null;
            return new PaddleMeasurement(Normalize(page, lines), page.CpuMilliseconds, page.WallMilliseconds, page.PeakRssKiB, version);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            throw new OcrTimeout();
        }
        catch (HttpRequestException)
        {
            throw new OcrProcessException("The self-hosted PaddleOCR service could not be reached.");
        }
        catch (System.Text.Json.JsonException)
        {
            throw new InvalidDataException("PaddleOCR returned invalid JSON.");
        }
    }

    private static bool HasExpectedProtocol(HttpResponseMessage response) =>
        response.Headers.TryGetValues(ProtocolHeader, out var values) &&
        values.SequenceEqual([ProtocolVersion], StringComparer.Ordinal);

    public void Dispose() => client.Dispose();

    private static OcrResult Normalize(PaddlePage page, PaddleLine[] input)
    {
        var boxes = input.Where(line => line is not null && !string.IsNullOrWhiteSpace(line.Text) && line.Box is { Length: 4 } &&
                line.Left >= 0 && line.Top >= 0 && line.Right <= page.Width && line.Bottom <= page.Height &&
                line.Width > 0 && line.Height > 0 && line.Confidence is >= 0 and <= 1)
            .OrderBy(line => line.Center).ToArray();
        var rows = new List<List<PaddleLine>>();
        foreach (var box in boxes)
        {
            var current = rows.LastOrDefault();
            if (current is null || Math.Abs(box.Center - current[0].Center) > 0.5 * Math.Min(box.Height, current[0].Height))
                rows.Add([box]);
            else
                current.Add(box);
        }

        var lines = rows.Select(row =>
        {
            var leftToRight = row.OrderBy(box => box.Left).ToArray();
            var words = leftToRight.SelectMany(box => Regex.Matches(box.Text, @"\S+").Select(word => new OcrResult.OcrWordResult
            {
                Text = word.Value,
                Confidence = box.Confidence,
                BoundingBox = new RectangleF(
                    (box.Left + box.Width * (float)word.Index / box.Text.Length) / page.Width,
                    (float)box.Top / page.Height,
                    box.Width * (float)word.Length / box.Text.Length / page.Width,
                    (float)box.Height / page.Height),
            })).ToArray();
            return new OcrResult.OcrLineResult
            {
                Text = string.Join(' ', leftToRight.Select(box => box.Text)),
                Confidence = words.Average(word => word.Confidence),
                Words = words,
            };
        }).ToArray();
        return new OcrResult
        {
            Text = string.Join('\n', lines.Select(line => line.Text)),
            Lines = lines,
            MeanConfidence = lines.SelectMany(line => line.Words).Select(word => word.Confidence).DefaultIfEmpty().Average(),
        };
    }

    private sealed record PaddlePage(int Width, int Height, PaddleLine[]? Lines, double CpuMilliseconds,
        double WallMilliseconds, long PeakRssKiB);

    private sealed record PaddleLine(string Text, double Confidence, int[] Box)
    {
        public int Left => Box[0];
        public int Top => Box[1];
        public int Right => Box[2];
        public int Bottom => Box[3];
        public int Width => Right - Left;
        public int Height => Bottom - Top;
        public double Center => Top + Height / 2.0;
    }
}

internal sealed record PaddleMeasurement(OcrResult Result, double CpuMilliseconds, double WallMilliseconds, long PeakRssKiB,
    string? Version);
