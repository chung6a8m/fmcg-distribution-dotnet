namespace FmcgDms.Api.Tests;

// Only B01E.3 synthetic journey receipts use this larger budget. They carry
// complete raw SQL checkpoints and browser observations, not bounded failure logs.
internal static class B01E3QualificationEvidence
{
    internal const int ArtifactByteLimit = 256 * 1024;

    internal static Task<string> WriteAsync(string baseDirectory, string tenant, bool mixed,
        bool browserVerify, object artifact, CancellationToken ct)
    {
        if (tenant is not ("tenant-a" or "tenant-b"))
            throw new ArgumentException("Unknown qualification tenant.", nameof(tenant));
        string id = $"b01e3-{(browserVerify ? "browser" : "witness")}-{tenant}-{(mixed ? "mixed" : "b-only")}";
        return FailureDiagnostics.WriteBoundedAsync(baseDirectory, id, artifact, ArtifactByteLimit,
            "B01E.3 qualification evidence byte limit exceeded.", ct);
    }
}

internal static class JourneyEvidenceFinalizer
{
    // A successful journey must publish its receipt and clean up. When a
    // journey already failed, secondary export/cleanup faults must not replace
    // the original exception that the caller is rethrowing.
    internal static async Task FinishAsync(Exception? journeyFailure, Func<Task> writeReceipt, Action cleanup)
    {
        Exception? evidenceFailure = null;
        try
        {
            await writeReceipt();
        }
        catch (Exception error)
        {
            evidenceFailure = error;
            if (journeyFailure is null) throw;
            ReportSecondary("receipt export", error);
        }
        finally
        {
            try
            {
                cleanup();
            }
            catch (Exception error) when (journeyFailure is not null || evidenceFailure is not null)
            {
                ReportSecondary("cleanup", error);
            }
        }
    }

    private static void ReportSecondary(string phase, Exception error)
    {
        // Do not print arbitrary exception messages or payloads. Diagnostic
        // output itself must never hide the original failure.
        try
        {
            Console.Error.WriteLine($"Journey {phase} also failed ({error.GetType().Name}); original failure preserved.");
        }
        catch (Exception)
        {
            // Best-effort secondary diagnostic only.
        }
    }
}
