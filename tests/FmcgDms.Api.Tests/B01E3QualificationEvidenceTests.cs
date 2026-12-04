using System.Text.Json;
using Xunit;

namespace FmcgDms.Api.Tests;

public sealed class B01E3QualificationEvidenceTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), $"b01e3-evidence-{Guid.NewGuid():N}");
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private string EvidenceFolder => Path.Combine(folder, "TestResults", "LAB-E02");

    [Fact]
    public async Task Larger_qualification_receipt_is_complete_and_ordinary_diagnostic_cap_is_unchanged()
    {
        var payload = new string('x', 128 * 1024);
        var artifact = new { payload };
        Assert.Equal(96 * 1024, FailureDiagnostics.ArtifactByteLimit);
        var legacy = await Assert.ThrowsAsync<IOException>(() =>
            FailureDiagnostics.WriteAsync(folder, "ordinary-diagnostic", artifact, Ct));
        Assert.Equal("Failure diagnostic byte limit exceeded.", legacy.Message);
        Assert.False(Directory.Exists(EvidenceFolder));

        string file = await B01E3QualificationEvidence.WriteAsync(folder, "tenant-a", true, true, artifact, Ct);
        Assert.StartsWith("b01e3-browser-tenant-a-mixed-", Path.GetFileName(file));
        Assert.Equal(".json", Path.GetExtension(file));
        Assert.True(new FileInfo(file).Length > FailureDiagnostics.ArtifactByteLimit);
        using var json = JsonDocument.Parse(await File.ReadAllBytesAsync(file, Ct));
        Assert.Equal(payload, json.RootElement.GetProperty("payload").GetString());
        Assert.Equal(file, Assert.Single(Directory.GetFiles(EvidenceFolder)));
    }

    [Fact]
    public async Task Qualification_budget_is_bounded_in_bytes_and_never_publishes_a_partial_receipt()
    {
        Assert.Equal(256 * 1024, B01E3QualificationEvidence.ArtifactByteLimit);
        int overhead = JsonSerializer.SerializeToUtf8Bytes(new { payload = "" },
            new JsonSerializerOptions(JsonSerializerDefaults.Web)).Length;
        int payloadLength = B01E3QualificationEvidence.ArtifactByteLimit - overhead;
        string file = await B01E3QualificationEvidence.WriteAsync(folder, "tenant-b", true, false,
            new { payload = new string('x', payloadLength) }, Ct);
        Assert.StartsWith("b01e3-witness-tenant-b-mixed-", Path.GetFileName(file));
        Assert.Equal((long)B01E3QualificationEvidence.ArtifactByteLimit, new FileInfo(file).Length);
        var error = await Assert.ThrowsAsync<IOException>(() =>
            B01E3QualificationEvidence.WriteAsync(folder, "tenant-b", true, false,
                new { payload = new string('x', payloadLength + 1) }, Ct));
        Assert.Equal("B01E.3 qualification evidence byte limit exceeded.", error.Message);
        Assert.Equal(file, Assert.Single(Directory.GetFiles(EvidenceFolder)));
    }

    [Fact]
    public async Task Qualification_writer_honors_cancellation_without_creating_a_receipt()
    {
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            B01E3QualificationEvidence.WriteAsync(folder, "tenant-a", false, true,
                new { completed = false }, canceled.Token));
        Assert.False(Directory.Exists(EvidenceFolder));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Original_journey_failure_survives_finalization(bool exportFails)
    {
        var original = new InvalidOperationException("original assertion");
        bool writeAttempted = false, cleanupAttempted = false;
        var actual = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            Exception? primary = null;
            try
            {
                throw original;
            }
            catch (Exception error)
            {
                primary = error;
                throw;
            }
            finally
            {
                await JourneyEvidenceFinalizer.FinishAsync(primary, () =>
                {
                    writeAttempted = true;
                    return exportFails ? Task.FromException(new IOException("export failed")) : Task.CompletedTask;
                }, () =>
                {
                    cleanupAttempted = true;
                    throw new IOException("cleanup failed");
                });
            }
        });
        Assert.Same(original, actual);
        Assert.True(writeAttempted);
        Assert.True(cleanupAttempted);
    }

    [Fact]
    public async Task Export_failure_fails_an_otherwise_successful_journey_even_if_cleanup_also_fails()
    {
        var original = new IOException("export failed");
        bool cleanupAttempted = false;
        var actual = await Assert.ThrowsAsync<IOException>(() =>
            JourneyEvidenceFinalizer.FinishAsync(null, () => Task.FromException(original), () =>
            {
                cleanupAttempted = true;
                throw new InvalidOperationException("cleanup failed");
            }));
        Assert.Same(original, actual);
        Assert.True(cleanupAttempted);
    }

    [Fact]
    public async Task Cleanup_failure_alone_remains_a_failure()
    {
        var original = new IOException("cleanup failed");
        var actual = await Assert.ThrowsAsync<IOException>(() =>
            JourneyEvidenceFinalizer.FinishAsync(null, () => Task.CompletedTask, () => throw original));
        Assert.Same(original, actual);
    }

    [Fact]
    public async Task Successful_finalization_publishes_before_cleanup()
    {
        bool written = false, cleaned = false;
        await JourneyEvidenceFinalizer.FinishAsync(null, () =>
        {
            written = true;
            return Task.CompletedTask;
        }, () =>
        {
            Assert.True(written);
            cleaned = true;
        });
        Assert.True(cleaned);
    }

    public void Dispose()
    {
        if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
    }
}
