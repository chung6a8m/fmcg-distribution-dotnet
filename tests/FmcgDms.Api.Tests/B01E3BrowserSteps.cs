using System.Diagnostics;
using System.Text.Json;
using Xunit;

namespace FmcgDms.Api.Tests;

public sealed partial class B01BCommandJourneyTests
{
    private static bool IsB01E3BrowserPost(string stage) => stage is
        "browser-price-propose" or "browser-price-approve" or
        "witness-select" or "witness-bind" or "witness-propose" or "witness-verify" or
        "sale" or "offer" or "accept" or "return" or
        "accounting-receive" or "accounting-post" or "reconcile" or "assign-a" or "close" or
        "day2-bind" or "day2-transfer" or "day2-open-a" or "day2-load-a" or "day2-deliver-a" or
        "day2-unload" or "day2-accounting-receive" or "day2-accounting-post" or "day2-reconcile" or "day2-close";

    // The browser submits a real visible UI control. No route rewriting,
    // mocked responses, service writes or credential values in the receipt.
    private static async Task<JsonElement> RunB01E3BrowserStep(HttpClient client, string nonce, string tenant,
        string stage, string path, object input, CancellationToken ct)
    {
        string? root = AppContext.BaseDirectory;
        while (root is not null && !File.Exists(Path.Combine(root, "FmcgDms.slnx")))
            root = Directory.GetParent(root)?.FullName;
        if (root is null) throw new InvalidOperationException("Cannot locate solution root.");
        var folder = Path.Combine(root, "web", "test-results", "b01e3-browser", nonce);
        Directory.CreateDirectory(folder);
        var evidence = Path.Combine(folder, stage + ".json");
        if (File.Exists(evidence)) throw new InvalidOperationException("Duplicate browser step.");
        var start = new ProcessStartInfo("node")
        {
            WorkingDirectory = Path.Combine(root, "web"),
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true
        };
        start.ArgumentList.Add("e2e-b01e3-positive/step.mjs");
        start.Environment["B01E3_STEP"] = JsonSerializer.Serialize(new
        {
            origin = client.BaseAddress!.GetLeftPart(UriPartial.Authority), nonce, tenant, stage, path, input,
            sourceHeadSha = Environment.GetEnvironmentVariable("APP02A4_SOURCE_HEAD_SHA") ?? Environment.GetEnvironmentVariable("APP03_SOURCE_HEAD_SHA") ?? "LOCAL",
            workflowSha = Environment.GetEnvironmentVariable("GITHUB_SHA") ?? "LOCAL",
            runId = Environment.GetEnvironmentVariable("GITHUB_RUN_ID"), attempt = Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT")
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        start.Environment["B01E3_STEP_TOKEN"] = client.DefaultRequestHeaders.Authorization!.Parameter!;
        start.Environment["B01E3_STEP_RECEIPT"] = evidence;
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Cannot start Chromium step.");
        var stdout = child.StandardOutput.ReadToEndAsync();
        var stderr = child.StandardError.ReadToEndAsync();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(75));
        try
        {
            await child.WaitForExitAsync(deadline.Token);
            await Task.WhenAll(stdout, stderr);
            Assert.True(File.Exists(evidence), "Missing browser receipt: " + stage);
            using var json = JsonDocument.Parse(await File.ReadAllTextAsync(evidence, ct));
            var result = json.RootElement.Clone();
            Assert.True(child.ExitCode == 0 && result.GetProperty("completed").GetBoolean(),
                "Chromium step failed: " + stage + " / " + result.GetProperty("disposition").GetString());
            Assert.Equal(stage, result.GetProperty("stage").GetString());
            Assert.Equal(path, result.GetProperty("path").GetString());
            Assert.Equal(200, result.GetProperty("httpStatus").GetInt32());
            return result;
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync(CancellationToken.None);
            }
        }
    }
}
