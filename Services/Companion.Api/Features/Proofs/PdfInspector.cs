using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Companion.Data.Models;

namespace Companion.Api.Features.Proofs;

internal sealed class PdfInspector
{
    private const int OutputLimit = 32 * 1024;
    private readonly SemaphoreSlim _slots = new(2);
    private readonly Func<ProcessStartInfo> _startInfo;
    private readonly TimeSpan _timeout;

    public PdfInspector() : this(StartInfo, TimeSpan.FromSeconds(5)) { }

    internal PdfInspector(Func<ProcessStartInfo> startInfo, TimeSpan timeout)
    {
        _startInfo = startInfo;
        _timeout = timeout;
    }

    public async Task<PdfInspection> InspectAsync(byte[] bytes, CancellationToken ct)
    {
        if (!await _slots.WaitAsync(0, ct)) return new(PdfInspectionOutcome.Unavailable);
        try
        {
            return await InspectProcessAsync(bytes, ct);
        }
        finally
        {
            _slots.Release();
        }
    }

    private async Task<PdfInspection> InspectProcessAsync(byte[] bytes, CancellationToken ct)
    {
        using var process = new Process { StartInfo = _startInfo() };
        try
        {
            if (!process.Start()) return new(PdfInspectionOutcome.Unavailable);
        }
        catch (Win32Exception)
        {
            return new(PdfInspectionOutcome.Unavailable);
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(_timeout);
        var token = deadline.Token;
        var output = ReadBoundedAsync(process.StandardOutput, token);
        var errors = ReadBoundedAsync(process.StandardError, token);
        var io = Task.WhenAll(output, errors, WriteInputAsync(process, bytes, token), process.WaitForExitAsync(token));
        try
        {
            await io.WaitAsync(token);
            return Classify(process.ExitCode, await output, await errors);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new(PdfInspectionOutcome.TimedOut);
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }
    }

    private static ProcessStartInfo StartInfo()
    {
        var info = new ProcessStartInfo("/usr/bin/prlimit")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
        };
        foreach (var argument in new[]
        {
            "--as=268435456", "--cpu=3", "--core=0", "--", "/usr/bin/pdfinfo", "-f", "1", "-l", "10", "-",
        })
            info.ArgumentList.Add(argument);
        info.Environment.Clear();
        info.Environment["LC_ALL"] = "C";
        return info;
    }

    private static async Task WriteInputAsync(Process process, byte[] bytes, CancellationToken ct)
    {
        try
        {
            await process.StandardInput.BaseStream.WriteAsync(bytes, ct);
            process.StandardInput.Close();
        }
        catch (IOException)
        {
            // pdfinfo may reject a document before consuming the stream.
        }
    }

    private static async Task<string?> ReadBoundedAsync(StreamReader reader, CancellationToken ct)
    {
        var text = new StringBuilder();
        var buffer = new char[4096];
        var exceeded = false;
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), ct)) != 0)
        {
            if (count > OutputLimit - text.Length) exceeded = true;
            if (!exceeded) text.Append(buffer, 0, count);
        }
        return exceeded ? null : text.ToString();
    }

    private static PdfInspection Classify(int exitCode, string? output, string? errors)
    {
        if (errors?.Contains("Incorrect password", StringComparison.OrdinalIgnoreCase) == true)
            return new(PdfInspectionOutcome.Encrypted);
        if (errors?.Contains("Invalid page count 0", StringComparison.OrdinalIgnoreCase) == true)
            return new(PdfInspectionOutcome.ZeroPages);
        if (errors?.StartsWith("prlimit:", StringComparison.Ordinal) == true)
            return new(PdfInspectionOutcome.Unavailable);
        if (exitCode != 0 || output is null || errors is not "" || !TryReadMetadata(output, out var pages, out var encrypted))
            return new(PdfInspectionOutcome.Corrupt);
        if (encrypted) return new(PdfInspectionOutcome.Encrypted);
        if (pages == 0) return new(PdfInspectionOutcome.ZeroPages);
        if (pages > ExpensePdf.MaximumPages) return new(PdfInspectionOutcome.TooManyPages);
        return new(PdfInspectionOutcome.Valid, pages);
    }

    private static bool TryReadMetadata(string output, out int pages, out bool encrypted)
    {
        pages = 0;
        encrypted = false;
        var foundPages = false;
        var foundEncryption = false;
        using var reader = new StringReader(output);
        while (reader.ReadLine() is { } line)
        {
            if (line.StartsWith("Pages:", StringComparison.Ordinal))
            {
                if (foundPages || !int.TryParse(line.AsSpan(6).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out pages))
                    return false;
                foundPages = true;
            }
            else if (line.StartsWith("Encrypted:", StringComparison.Ordinal))
            {
                var value = line.AsSpan(10).Trim();
                if (foundEncryption) return false;
                if (value.SequenceEqual("no")) encrypted = false;
                else if (value.StartsWith("yes (", StringComparison.Ordinal) || value.SequenceEqual("yes")) encrypted = true;
                else return false;
                foundEncryption = true;
            }
        }
        return foundPages && foundEncryption;
    }
}

internal readonly record struct PdfInspection(PdfInspectionOutcome Outcome, int PageCount = 0);
internal enum PdfInspectionOutcome { Valid, Corrupt, Encrypted, ZeroPages, TooManyPages, TimedOut, Unavailable }
