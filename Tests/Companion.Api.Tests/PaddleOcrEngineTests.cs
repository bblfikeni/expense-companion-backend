using System.Net;
using System.Net.Http.Json;
using Companion.Extraction.Configuration;
using Companion.Extraction.Ocr;

namespace Companion.Api.Tests;

public sealed class PaddleOcrEngineTests
{
    [Theory]
    [InlineData(HttpStatusCode.OK, true, true)]
    [InlineData(HttpStatusCode.OK, false, false)]
    [InlineData(HttpStatusCode.ServiceUnavailable, true, false)]
    public async Task ReadinessRequiresAnAvailableMatchingSidecar(HttpStatusCode status, bool matchingProtocol, bool ready)
    {
        using var engine = CreateEngine(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("/ready", request.RequestUri?.AbsolutePath);
            return Response(status, matchingProtocol);
        });

        Assert.Equal(ready, await engine.IsReadyAsync(default));
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, typeof(InvalidDataException))]
    [InlineData(HttpStatusCode.RequestEntityTooLarge, typeof(InvalidDataException))]
    [InlineData(HttpStatusCode.TooManyRequests, typeof(OcrProcessException))]
    [InlineData(HttpStatusCode.ServiceUnavailable, typeof(OcrProcessException))]
    public async Task MapsImageRejectionSeparatelyFromTransientFailures(HttpStatusCode status, Type failure)
    {
        using var engine = CreateEngine(request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/ocr", request.RequestUri?.AbsolutePath);
            Assert.Equal("application/octet-stream", request.Content?.Headers.ContentType?.MediaType);
            return Response(status, true);
        });

        await Assert.ThrowsAsync(failure, () => engine.ExtractAsync([1]));
    }

    [Fact]
    public async Task RejectsOversizedSuccessResponses()
    {
        using var engine = CreateEngine(_ =>
        {
            var response = Response(HttpStatusCode.OK, true);
            response.Content = new ByteArrayContent(new byte[1024 * 1024 + 1]);
            return response;
        });

        await Assert.ThrowsAsync<OcrProcessException>(() => engine.ExtractAsync([1]));
    }

    [Fact]
    public async Task IgnoresMalformedBoxesWhilePreservingValidText()
    {
        using var engine = CreateEngine(_ =>
        {
            var response = Response(HttpStatusCode.OK, true);
            response.Content = JsonContent.Create(new
            {
                width = 100, height = 100,
                lines = new[]
                {
                    new { text = "Total", confidence = 0.9, box = new[] { 5, 10, 25, 20 } },
                    new { text = "R15.00", confidence = 0.9, box = new[] { 70, 10, 100, 20 } },
                    new { text = "Invalid", confidence = 0.9, box = new[] { 70, 10, 110, 20 } },
                },
            });
            return response;
        });

        var result = await engine.ExtractAsync([1]);
        Assert.Equal("Total R15.00", result.Text);
        Assert.Equal(2, Assert.Single(result.Lines).Words.Count);
    }

    private static PaddleOcrEngine CreateEngine(Func<HttpRequestMessage, HttpResponseMessage> respond)
        => new(new HttpClient(new StubHandler(respond)) { MaxResponseContentBufferSize = 1024 * 1024 }, new PaddleShadowOptions());

    private static HttpResponseMessage Response(HttpStatusCode status, bool matchingProtocol)
    {
        var response = new HttpResponseMessage(status);
        if (matchingProtocol)
            response.Headers.Add(PaddleOcrEngine.ProtocolHeader, PaddleOcrEngine.ProtocolVersion);
        return response;
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request));
    }
}
