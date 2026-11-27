using System.ComponentModel;
using System.Diagnostics;

namespace Digital_Pharma.Services;

public sealed class VisitReportPdf(IConfiguration configuration, IWebHostEnvironment environment,
    ILogger<VisitReportPdf> logger)
{
    private static readonly SemaphoreSlim RenderingSlots = new(2);

    public async Task<byte[]?> CreateAsync(string html, CancellationToken cancellationToken)
    {
        if (!await RenderingSlots.WaitAsync(0, cancellationToken)) return null;
        try { return await RenderAsync(html, cancellationToken); }
        finally { RenderingSlots.Release(); }
    }

    private async Task<byte[]?> RenderAsync(string html, CancellationToken cancellationToken)
    {
        var weasyPrint = configuration["VisitReports:WeasyPrintPath"];
        var useWeasyPrint = !string.IsNullOrWhiteSpace(weasyPrint);
        var renderer = useWeasyPrint ? weasyPrint : FindBrowser();
        if (renderer is null || !File.Exists(renderer))
        {
            logger.LogWarning("No PDF renderer is available for visit reports.");
            return null;
        }

        var directory = Directory.CreateTempSubdirectory("dp-report-");
        try
        {
            var input = Path.Combine(directory.FullName, "report.html");
            var output = Path.Combine(directory.FullName, "report.pdf");
            File.Copy(Path.Combine(environment.WebRootPath, "css", "visit-report.css"),
                Path.Combine(directory.FullName, "visit-report.css"));
            await File.WriteAllTextAsync(input, html, cancellationToken);

            var start = new ProcessStartInfo(renderer)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };
            if (useWeasyPrint)
            {
                start.ArgumentList.Add(input);
                start.ArgumentList.Add(output);
            }
            else
            {
                start.ArgumentList.Add("--headless");
                start.ArgumentList.Add("--disable-background-networking");
                start.ArgumentList.Add("--no-first-run");
                start.ArgumentList.Add("--no-pdf-header-footer");
                start.ArgumentList.Add("--user-data-dir=" + Path.Combine(directory.FullName, "profile"));
                start.ArgumentList.Add("--print-to-pdf=" + output);
                start.ArgumentList.Add(new Uri(input).AbsoluteUri);
            }

            using var process = Process.Start(start);
            if (process is null) return null;
            var drain = Task.WhenAll(process.StandardError.BaseStream.CopyToAsync(Stream.Null),
                process.StandardOutput.BaseStream.CopyToAsync(Stream.Null));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            try
            {
                await process.WaitForExitAsync(timeout.Token);
                await drain.WaitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync(CancellationToken.None);
                }
                cancellationToken.ThrowIfCancellationRequested();
                logger.LogWarning("Rendering the report PDF timed out.");
                return null;
            }

            if (process.ExitCode != 0 || !File.Exists(output))
            {
                logger.LogWarning("The PDF renderer exited without producing a report. Exit code: {ExitCode}", process.ExitCode);
                return null;
            }
            return await File.ReadAllBytesAsync(output, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or Win32Exception or UnauthorizedAccessException)
        {
            logger.LogWarning("The report PDF could not be generated ({ErrorType}).", ex.GetType().Name);
            return null;
        }
        finally
        {
            try { directory.Delete(recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning("The temporary PDF rendering directory could not be removed.");
            }
        }
    }

    private string? FindBrowser()
    {
        var configured = configuration["VisitReports:BrowserPath"];
        if (!string.IsNullOrWhiteSpace(configured)) return File.Exists(configured) ? configured : null;
        if (!OperatingSystem.IsWindows())
            return new[] { "/usr/bin/chromium", "/usr/bin/google-chrome" }.FirstOrDefault(File.Exists);

        var roots = new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) };
        return roots.Where(root => root.Length > 0).SelectMany(root => new[]
        {
            Path.Combine(root, "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(root, "Microsoft", "Edge", "Application", "msedge.exe")
        }).FirstOrDefault(File.Exists);
    }
}
