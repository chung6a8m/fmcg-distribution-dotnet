using System.Text.Json;
using System.Text.Json.Serialization;
using FmcgDms.Api.Persistence;

namespace FmcgDms.Demo;

internal sealed record App03DevHost(HttpClient Client, string WebUrl, string SourceToken, int ApiPid, int VitePid,
    string PeerToken, string FinanceToken, string ExpiredToken, string ReceiverToken, string CashierToken, string QaToken, IReadOnlyDictionary<string, string>? FinanceCredentials = null,
    IReadOnlyDictionary<string, string>? CloseCredentials = null,
    string? CommercialCheckerToken = null, string? PeerCommercialCheckerToken = null,
    string? PeerReceiverToken = null, Func<string, Task<string?>>? TrialCaseCredential = null);

internal sealed class App03DevSession
{
    private const string ManifestVersion = "APP-03-session-v1";
    private const string SchemaVersion = "C5+F01+F03+F04+F05/v1";
    private const string FieldSchemaVersion = "C5+F01+F03+F04+F05+D1+D2+Field/v1";
    private const string SettlementSchemaVersion = "C5+F01-F05+F07+D1-D3+Field+Settlement/v1";
    private const string FinanceSchemaVersion = "APP-03.6+D4+F06+F08/v1";
    private const string CloseReadinessSchemaVersion = "APP-03.7+APP-05.1/v1";
    private const string SuccessorSchemaVersion = "APP-05.2+APP-05.3/v1";
    private const string TripClosureSchemaVersion = "APP-05.1+APP-05.2/v1";
    internal static readonly DateOnly FinanceRollover = new(2026, 12, 1);
    private const string LegacySeedVersion = "APP-03-C2-F05-v1";
    private readonly string folder;
    private readonly string manifestPath;
    private readonly string lockPath;
    private readonly string signalName;
    private readonly string source;
    private readonly Manifest expected;

    internal DemoRun RunId { get; }
    internal bool Resume { get; }
    internal bool VerifyHandoff { get; private init; }
    internal bool VerifyField { get; private init; }
    internal bool SplitSuccessorLots { get; private init; }
    internal bool OwnerB01WarehouseQualification { get; private init; }
    internal string? OwnerTrialPreparation { get; private set; }
    internal string? TrialCaseWorkVersion { get; private set; }
    internal bool UsesBusinessDay { get; private set; } = true;
    internal bool UsesField { get; private set; }
    internal bool UsesSettlement { get; private set; }
    internal bool UsesFinance { get; private set; }
    internal bool UsesCloseReadiness { get; private set; }
    internal bool UsesTripClosure { get; private set; }
    internal bool UsesSuccessor { get; private set; }
    internal string Profile => UsesSuccessor ? App03A1Profile.SuccessorName
        : UsesTripClosure ? App03A1Profile.TripClosureName
        : UsesCloseReadiness ? App03A1Profile.CloseReadinessName
        : UsesFinance ? App03A1Profile.FinanceName : UsesSettlement ? App03A1Profile.SettlementName
        : UsesField ? App03A1Profile.FieldName : App03A1Profile.Name;
    private string Schema => UsesSuccessor ? SuccessorSchemaVersion
        : UsesTripClosure ? TripClosureSchemaVersion
        : UsesCloseReadiness ? CloseReadinessSchemaVersion
        : UsesFinance ? FinanceSchemaVersion : UsesSettlement ? SettlementSchemaVersion
        : UsesField ? FieldSchemaVersion : SchemaVersion;
    internal string ClockPath => Path.Combine(folder, "clock.utc");
    internal int WebPort { get; private set; }
    internal CancellationToken StopToken { get; private set; }

    private App03DevSession(string id, string source, bool resume, bool startBeforeField,
        bool settlement, bool finance, bool closeReadiness, bool tripClosure, bool successor,
        string? ownerTrialPreparation = null, string? trialCaseWorkVersion = null)
    {
        this.source = source;
        OwnerTrialPreparation = ownerTrialPreparation;
        TrialCaseWorkVersion = trialCaseWorkVersion;
        Resume = resume;
        UsesField = !startBeforeField;
        UsesSuccessor = successor;
        UsesTripClosure = tripClosure || successor;
        UsesCloseReadiness = closeReadiness || UsesTripClosure;
        if (startBeforeField && UsesCloseReadiness)
            throw new ArgumentException("APP-05 requires the APP-03 finance predecessor.");
        UsesSettlement = UsesField && (settlement || UsesCloseReadiness);
        UsesFinance = UsesSettlement && (finance || UsesCloseReadiness);
        RunId = new DemoRun(id);
        string home = Directory.CreateDirectory(Home).FullName;
        folder = Path.Combine(home, id);
        manifestPath = Path.Combine(folder, "session.json");
        lockPath = Path.Combine(home, id + ".lock");
        signalName = $@"Local\FmcgDms.APP03.{id}";
        expected = new Manifest(ManifestVersion, id, DemoRun.Instance,
            new Binding("tenant-a", RunId.Name("tenant-a"), id), new Binding("tenant-b", RunId.Name("tenant-b"), id),
            Profile, Schema, App03DayBootstrap.Version,
            App03DayBootstrap.Clock(App03DayBootstrap.FirstDay), source, WebPort: 0, Ready: false, OwnerTrialPreparation: ownerTrialPreparation,
            TrialCaseWorkVersion: trialCaseWorkVersion);
    }

    private static string Home => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FmcgDms", "App03Dev");

    internal static bool HasManifest(string id) => File.Exists(Path.Combine(Home, new DemoRun(id).Id, "session.json"));

    internal static async Task Run(string operation, string root, string source, string? id = null,
        Func<App03DevHost, Task>? observe = null, DateOnly? businessDate = null, bool verifyHandoff = false,
        bool verifyField = false, bool startBeforeField = false, bool settlement = false, bool finance = false,
        bool closeReadiness = false, bool tripClosure = false, bool successor = false, bool splitSuccessorLots = false,
        bool catalogWitness = false, App03SettlementHttpWitness.Context? resumeWitness = null,
        string resumeCheckpoint = "", bool ownerB01WarehouseQualification = false,
        string? ownerTrialPreparation = null, bool trialCaseWorkCandidate = false)
    {
        // No public Start flag, no existing-session conversion, no qualification authority.
        if (trialCaseWorkCandidate && (operation is not ("Start" or "Resume") || id is null || observe is null ||
            ownerB01WarehouseQualification || splitSuccessorLots ||
            (operation == "Start" && (ownerTrialPreparation is null || !successor)) ||
            (operation == "Resume" && ownerTrialPreparation is not null)))
            throw new InvalidOperationException("Trial CASE work candidate requires the dedicated evidence runner.");
        if (ownerTrialPreparation is not null)
        {
            App03OwnerTrialPreparation.RequireFreshStart(operation, source, successor,
                ownerB01WarehouseQualification, ownerTrialPreparation);
        }
        if (operation == "VerifyB01E4Preparation")
        {
            await B01E4PreparationEvidence.Run(root, source);
            return;
        }
        if (operation == "Verify") { await App03DevSessionEvidence.Run(root, source); return; }
        if (operation == "VerifyWorkspace") { await App03WorkspaceEvidence.Run(root, source); return; }
        if (operation == "VerifyAcceptance")
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("APP-03 requires Windows LocalDB.");
            await App03AcceptanceEvidence.Run(root, source);
            return;
        }
        if (operation == "VerifyCloseReadiness")
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("APP-05.1 requires Windows LocalDB.");
            await App05ReadinessEvidence.Run(root, source);
            return;
        }
        if (operation == "VerifyCloseReadinessUpgrade")
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("APP-05.1 requires Windows LocalDB.");
            await App05UpgradeEvidence.Run(root, source);
            return;
        }
        if (operation == "VerifyB01E3OwnerPreparation")
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("B01E.3 Owner preparation requires Windows LocalDB.");
            await B01E3OwnerPreparationEvidence.Run(root, source);
            return;
        }
        if (operation == "VerifyB01E3OwnerWarehouse")
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("B01E.3 warehouse requires Windows LocalDB.");
            await B01E3OwnerWarehouseEvidence.Run(root, source);
            return;
        }
        if (operation == "VerifyB01E3W1Address")
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("B01E.3 W1 requires Windows LocalDB.");
            await B01E3W1AddressEvidence.Run(root, source);
            return;
        }
        if (operation == "VerifyB01E3W2Cash")
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("B01E.3 W2 requires Windows LocalDB.");
            await B01E3W2CashEvidence.Run(root, source);
            return;
        }
        if (operation == "VerifyB01E3W3DIntegrated")
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("B01E.3 W3D requires Windows LocalDB.");
            await B01E3W3BProductEvidence.Run(root,source,w3c:true,w3d:true);
            await B01E3W3BProductEvidence.Run(root,source,positiveMode:"b-only");
            await B01E3W3BProductEvidence.Run(root,source,positiveMode:"mixed");
            return;
        }
        if (operation == "VerifyB01E3W3CProduct")
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("B01E.3 W3C requires Windows LocalDB.");
            await B01E3W3BProductEvidence.Run(root,source,w3c:true);
            return;
        }
        if (operation == "VerifyB01E3W3BProduct")
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("B01E.3 W3B requires Windows LocalDB.");
            await B01E3W3BProductEvidence.Run(root, source);
            return;
        }
        if (operation == "VerifyB01E3Admission")
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("B01E.3 requires Windows LocalDB.");
            await B01E3AdmissionEvidence.Run(root, source);
            return;
        }
        if (operation == "VerifyDailyClose")
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("APP-05.7 requires Windows LocalDB.");
            await App05DailyCloseEvidence.Run(root, source);
            return;
        }
        if (operation is "VerifyTripClosure" or "VerifyASuccessor")
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("APP-05.2 requires Windows LocalDB.");
            await App05TripClosureEvidence.Run(root, source, successor: operation == "VerifyASuccessor");
            return;
        }
        if (operation == "VerifyFinance") { await App03FinanceEvidence.Run(root, source); return; }
        if (operation == "VerifySettlement") { await App03WorkspaceEvidence.Run(root, source, settlement: true); return; }
        if (operation == "VerifyField") { await App03WorkspaceEvidence.Run(root, source, field: true); return; }
        if (operation == "VerifyHandoff") { await App03WorkspaceEvidence.Run(root, source, handoff: true); return; }
        if (operation is not ("Start" or "Resume" or "Remove" or "NextDay" or "AdvanceTrialCutoff") || (id is null && operation != "Start")
            || (operation is ("NextDay" or "AdvanceTrialCutoff")) != businessDate.HasValue)
            throw new ArgumentException("Expected Start, Resume, Remove, NextDay or AdvanceTrialCutoff. Clock actions require the business date.");
        if (ownerB01WarehouseQualification && (observe is null || id is null || !successor || operation is not ("Start" or "Resume")))
            throw new InvalidOperationException("Owner warehouse qualification is restricted to the dedicated evidence runner.");
        var session = new App03DevSession(id ?? Guid.NewGuid().ToString("N"), source, operation == "Resume",
            startBeforeField, settlement, finance, closeReadiness, tripClosure, successor, ownerTrialPreparation,
            trialCaseWorkCandidate ? B01E4TrialCaseAdmission.Version : null)
        {
            VerifyHandoff = verifyHandoff,
            VerifyField = verifyField,
            SplitSuccessorLots = splitSuccessorLots,
            OwnerB01WarehouseQualification = ownerB01WarehouseQualification
        };

        using var sessionLock = session.Acquire();
        if (operation == "Remove")
        {
            var metadata = await session.Read();
            if (metadata.Ready)
            {
                // Preserve the existing missing-ready-tenant rejection before any
                // connection to either tenant or owned-resource removal.
                foreach (string tenant in DemoRun.Tenants)
                    if (!await session.RunId.Exists(tenant))
                        throw new InvalidOperationException(
                            $"Ready APP-03 session is missing {tenant}; Remove requires both databases. Manifest retained.");
                await session.VerifyBindings(metadata, requireExactSource: false);
            }
            await session.RunId.Remove(app03Session: true, allowUnbound: !metadata.Ready);
            File.Delete(session.ClockPath);
            File.Delete(session.ClockPath + ".pending");
            File.Delete(session.manifestPath + ".pending");
            File.Delete(session.manifestPath);
            if (!Directory.EnumerateFileSystemEntries(session.folder).Any())
                Directory.Delete(session.folder, recursive: false);
            Console.WriteLine($"APP-03 DEV removed {session.RunId.Id}.");
            return;
        }
        if (operation == "NextDay")
        {
            await session.Advance(businessDate!.Value);
            return;
        }
        if (operation == "AdvanceTrialCutoff")
        {
            await session.AdvanceTrialCutoff(businessDate!.Value);
            return;
        }

        using var stopEvent = new EventWaitHandle(false, EventResetMode.ManualReset, session.signalName, out bool created);
        if (!created) throw new InvalidOperationException("APP-03 Stop signal is already in use.");
        using var stop = new CancellationTokenSource();
        using var finished = new ManualResetEvent(false);
        var watchStop = Task.Run(() =>
        {
            if (WaitHandle.WaitAny([stopEvent, finished]) == 0) stop.Cancel();
        });
        try
        {
            session.StopToken = stop.Token;
            if (operation == "Start") await session.Begin();
            else await session.Verify(trialCaseWorkCandidate);
            await App02c1Dev.Run("Interactive", root, source, "App03A1", session, observe, catalogWitness,
                resumeWitness, resumeCheckpoint);
        }
        finally
        {
            finished.Set();
            await watchStop;
        }
    }

    internal async Task MarkReady()
    {
        if (OwnerTrialPreparation is { } mode)
        {
            // Only fresh Start reaches this branch. Publish Ready after BOTH
            // nonce-owned databases carry the matching preparation marker.
            foreach (string tenant in DemoRun.Tenants)
            {
                await RunId.Verify(tenant, app03Session: true);
                await App03OwnerTrialPreparation.Install(RunId.Connection(tenant), RunId.Id,
                    tenant, source, mode, TrialCaseWorkVersion);
            }
            // Verify the complete pair again before publishing Ready; no repair or
            // promotion of an incomplete session on Resume.
            await VerifyBindings(expected);
        }
        await Write(expected with { WebPort = WebPort, Ready = true });
    }

    private async Task Begin()
    {
        if (Directory.Exists(folder))
            throw new InvalidOperationException("APP-03 session directory already exists.");
        foreach (string tenant in DemoRun.Tenants)
            if (await RunId.Exists(tenant))
                throw new InvalidOperationException("An APP-03 session target database already exists.");
        Directory.CreateDirectory(folder);
        WebPort = App02c1Dev.FreePort();
        await Write(expected with { WebPort = WebPort });
        await File.WriteAllTextAsync(ClockPath, expected.ClockUtc.ToString("O"));
        Console.WriteLine($"APP-03 DEV RunId {RunId.Id}");
        if (OwnerTrialPreparation is not null) Console.WriteLine($"B01E.4 {OwnerTrialPreparation} PREPARATION_ONLY / OWNER_LOT_WRITE_DISABLED.");
    }

    private async Task Verify(bool trialCaseWorkCandidate)
    {
        var metadata = await Read();
        if (!metadata.Ready)
            throw new InvalidOperationException("APP-03 session is not ready. Remove the incomplete synthetic session before starting a new one.");
        await VerifyBindings(metadata);
        if (metadata.OwnerTrialPreparation is not null && OwnerB01WarehouseQualification)
            throw new InvalidOperationException("Trial preparation cannot use qualification-only authority.");
        if ((metadata.TrialCaseWorkVersion is not null) != trialCaseWorkCandidate)
            throw new InvalidOperationException("Trial CASE work candidate Resume requires the dedicated evidence runner and matching persisted mode.");
        OwnerTrialPreparation = metadata.OwnerTrialPreparation;
        TrialCaseWorkVersion = metadata.TrialCaseWorkVersion;
        UsesBusinessDay = metadata.Seed == App03DayBootstrap.Version;
        if (!UsesBusinessDay)
        {
            if (UsesCloseReadiness)
                throw new InvalidOperationException("APP-05 requires the APP-03 business day seed.");
            UsesField = false;
            UsesSettlement = false;
            UsesFinance = false;
            if (await File.ReadAllTextAsync(ClockPath) != metadata.ClockUtc.ToString("O"))
                throw new InvalidOperationException("APP-03 session clock does not match its manifest.");
            // Legacy APP-03.1a sessions also require additive profile migrations.
            // VerifyBindings has checked both owned nonce-bound databases; do not reseed or advance their clock.
            foreach (string tenant in DemoRun.Tenants)
                ScratchMigrator.MigrateApp03A1(RunId.Connection(tenant), tenant, RunId.Id, LogLevel.Warning);
        }
        else
        {
            UseManifestProfile(metadata);
            // Persist the upgrade target before either owned tenant changes. If it is
            // interrupted, a plain Resume continues the same exact migration chain.
            if (UsesCloseReadiness) await PublishFieldUpgrade(metadata);
            await PrepareFieldDay(metadata.ClockUtc);
            if (!UsesCloseReadiness) await PublishFieldUpgrade(metadata);
        }
        WebPort = metadata.WebPort;
        Console.WriteLine($"APP-03 DEV resuming {RunId.Id} from {metadata.CreatedSource}, runtime {source}.");
        if (OwnerTrialPreparation is not null) Console.WriteLine($"B01E.4 {OwnerTrialPreparation} PREPARATION_ONLY / OWNER_LOT_WRITE_DISABLED.");
    }

    // Internal W3D qualification operation only, not a public launcher switch.
    // Stop is required by the same exclusive manifest lock used by NextDay.
    // Publish the new instant first: Resume will converge clock.utc from the
    // manifest if interrupted. Never rewrite a running host's clock.
    internal sealed class W3DCutoffInterrupted(DateTime manifestUtc, string clockFile)
        : Exception("Controlled interruption after W3D manifest publication")
    {
        internal DateTime ManifestUtc { get; } = manifestUtc;
        internal string ClockFile { get; } = clockFile;
    }

    internal static async Task<DateTime> AdvanceW3DCutoff(string source, string id, DateOnly day,
        bool interruptAfterPublish = false)
    {
        var session = new App03DevSession(id, source, true, false, true, true, true, true, true);
        using var sessionLock = session.Acquire();
        var metadata = await session.Read();
        if (!metadata.Ready || metadata.Profile != App03A1Profile.SuccessorName ||
            metadata.OwnerTrialPreparation is not null || metadata.Seed != App03DayBootstrap.Version || metadata.CreatedSource != source ||
            DateOnly.FromDateTime(metadata.ClockUtc) != day || day > App03DayBootstrap.LastDay)
            throw new InvalidOperationException("W3D cutoff requires its ready, source-bound owned successor session.");
        await session.VerifyBindings(metadata);
        session.UseManifestProfile(metadata);
        DateTime target = App03DayBootstrap.Clock(day).AddHours(1);
        if (metadata.ClockUtc != App03DayBootstrap.Clock(day) && metadata.ClockUtc != target)
            throw new InvalidOperationException("Unsupported W3D intra-day transition.");
        if (metadata.ClockUtc != target)
        {
            await session.Write(metadata with { ClockUtc = target });
            // Qualification-only interruption, after actual durable manifest move and
            // before any clock file update; no direct file mutation by the runner.
            if (interruptAfterPublish)
                throw new W3DCutoffInterrupted((await session.Read()).ClockUtc,
                    await File.ReadAllTextAsync(session.ClockPath));
        }
        await session.PrepareFieldDay(target);
        if (await File.ReadAllTextAsync(session.ClockPath) != target.ToString("O") ||
            (await session.Read()).ClockUtc != target)
            throw new InvalidOperationException("W3D clock publication did not converge.");
        return target;
    }

    internal static async Task<DateTime> ReadW3DClock(string source, string id)
    {
        var session = new App03DevSession(id, source, true, false, true, true, true, true, true);
        using var sessionLock = session.Acquire();
        var metadata = await session.Read();
        if (!metadata.Ready || metadata.Profile != App03A1Profile.SuccessorName ||
            metadata.OwnerTrialPreparation is not null || metadata.CreatedSource != source)
            throw new InvalidOperationException("W3D clock read requires its source-bound owned session.");
        await session.VerifyBindings(metadata);
        if (await File.ReadAllTextAsync(session.ClockPath) != metadata.ClockUtc.ToString("O"))
            throw new InvalidOperationException("W3D clock file differs from durable manifest.");
        return metadata.ClockUtc;
    }

    private async Task Advance(DateOnly target)
    {
        var metadata = await Read();
        if (!metadata.Ready || metadata.Seed != App03DayBootstrap.Version)
            throw new InvalidOperationException("NextDay requires a ready APP-03.2 bootstrap session.");
        var current = DateOnly.FromDateTime(metadata.ClockUtc);
        UseManifestProfile(metadata);
        var last = UsesFinance ? FinanceRollover : App03DayBootstrap.LastDay;
        if (target < current || target > last || target.DayNumber > current.DayNumber + 1)
            throw new InvalidOperationException("NextDay must name the current date (retry) or the next date in the bootstrap period.");
        await VerifyBindings(metadata);
        if (UsesCloseReadiness) await PublishFieldUpgrade(metadata);
        // A same-date retry must preserve a published intra-day cutoff.
        DateTime clock = target == current ? metadata.ClockUtc : App03DayBootstrap.Clock(target);

        // Publish the requested date before preparing either tenant. A crash can leave one tenant
        // prepared; NextDay and Resume both finish the same date before a host can serve it.
        if (target != current)
        {
            await PrepareFieldDay(metadata.ClockUtc);
            await Write(WithFieldProfile(metadata) with { ClockUtc = clock });
        }
        await PrepareFieldDay(clock);
        if (target == current) await PublishFieldUpgrade(metadata);
        Console.WriteLine($"APP-03 DEV {RunId.Id} prepared {target:yyyy-MM-dd} at {clock.AddHours(7):HH:mm} ICT.");
    }

    // Called only under the existing stopped-session lock (or before the
    // newly acquired session launches). No W3D interruption switch is exposed.
    // Separate explicit operator action; never called by Start/Resume/NextDay or by an API route.
    internal static async Task ProvisionTrialCaseRoles(string source, string id, string tenant, Guid trip,
        bool trialCaseWorkCandidate = false)
    {
        if (tenant is not ("tenant-a" or "tenant-b") || trip == Guid.Empty)
            throw new InvalidOperationException("Select a valid preparation tenant and trip.");
        var session = new App03DevSession(id, source, false, false, true, true, true, true, true);
        using var sessionLock = session.Acquire();
        var metadata = await session.Read();
        if (!metadata.Ready || metadata.OwnerTrialPreparation is null ||
            metadata.Profile != App03A1Profile.SuccessorName)
            throw new InvalidOperationException("CASE provisioning requires a ready B01E.4 preparation session.");
        await session.VerifyBindings(metadata);
        if ((metadata.TrialCaseWorkVersion is not null) != trialCaseWorkCandidate)
            throw new InvalidOperationException("CASE work candidate role provisioning requires the dedicated evidence runner.");
        bool created = await App03TrialCaseRoles.Provision(session.RunId, tenant, trip,
            metadata.ClockUtc.Date, metadata.CreatedSource, metadata.OwnerTrialPreparation, metadata.TrialCaseWorkVersion);
        Console.WriteLine($"B01E.4 CASE role provisioning {(created ? "CREATED" : "UNCHANGED")} for {tenant}/{trip:D}; OWNER_LOT_WRITE_DISABLED.");
    }

    private async Task AdvanceTrialCutoff(DateOnly day)
    {
        var metadata = await Read();
        if (!metadata.Ready || metadata.OwnerTrialPreparation is null ||
            metadata.Profile != App03A1Profile.SuccessorName)
            throw new InvalidOperationException("Cutoff requires a ready B01E.4 preparation session.");
        await VerifyBindings(metadata);
        if (day < App03DayBootstrap.FirstDay || day > App03DayBootstrap.LastDay ||
            DateOnly.FromDateTime(metadata.ClockUtc) != day)
            throw new InvalidOperationException("Cutoff requires the current bootstrap business date.");
        DateTime target = App03OwnerTrialPreparation.Cutoff(metadata.ClockUtc, App03DayBootstrap.Clock(day));
        // Publish durable intent first. Resume or a same-date retry converges
        // clock.utc without re-seeding or advancing to a new business date.
        if (metadata.ClockUtc != target)
            await Write(metadata with { ClockUtc = target });
        await PublishClock(target);
        if (await File.ReadAllTextAsync(ClockPath) != target.ToString("O") ||
            (await Read()).ClockUtc != target)
            throw new InvalidOperationException("Trial cutoff publication did not converge.");
        Console.WriteLine($"B01E.4 PREPARATION_ONLY {RunId.Id} {day:yyyy-MM-dd} 10:00 ICT.");
    }

    private async Task VerifyBindings(Manifest metadata, bool requireExactSource = true)
    {
        if (metadata.OwnerTrialPreparation is not null && requireExactSource)
            App03OwnerTrialPreparation.RequireSource(metadata.CreatedSource, source);
        foreach (string tenant in DemoRun.Tenants)
        {
            await RunId.Verify(tenant, app03Session: true);
            await App03OwnerTrialPreparation.Verify(RunId.Connection(tenant), RunId.Id,
                tenant, metadata.CreatedSource, metadata.OwnerTrialPreparation, metadata.TrialCaseWorkVersion);
        }
    }

    private void UseManifestProfile(Manifest value)
    {
        UsesSuccessor |= value.Profile == App03A1Profile.SuccessorName;
        UsesTripClosure |= UsesSuccessor || value.Profile == App03A1Profile.TripClosureName;
        UsesCloseReadiness |= UsesTripClosure || value.Profile == App03A1Profile.CloseReadinessName;
        UsesFinance |= UsesCloseReadiness || value.Profile == App03A1Profile.FinanceName;
        UsesSettlement |= UsesFinance || value.Profile == App03A1Profile.SettlementName;
        UsesField |= UsesSettlement || value.Profile == App03A1Profile.FieldName;
    }

    private Manifest WithFieldProfile(Manifest value) => value with
    {
        Profile = UsesField ? Profile : App03A1Profile.FieldName,
        Schema = UsesField ? Schema : FieldSchemaVersion
    };

    private Task PublishFieldUpgrade(Manifest value) =>
        value == WithFieldProfile(value) ? Task.CompletedTask : Write(WithFieldProfile(value));

    private async Task PrepareFieldDay(DateTime clock)
    {
        foreach (string tenant in DemoRun.Tenants)
        {
            var day = DateOnly.FromDateTime(clock);
            ScratchMigrator.MigrateApp03A1(RunId.Connection(tenant), tenant, RunId.Id, LogLevel.Warning, field: true,
                settlement: UsesSettlement, finance: UsesFinance, closeReadiness: UsesCloseReadiness, tripClosure: UsesTripClosure, successor: UsesSuccessor);
            if (day <= App03DayBootstrap.LastDay)
            {
                await App03DayBootstrap.PrepareDay(RunId, tenant, day, StopToken, secondTrip: UsesSuccessor);
                await App03FieldBootstrap.Prepare(RunId, tenant, day, StopToken);
            }
            if (UsesSettlement) await App03SettlementBootstrap.Prepare(RunId, tenant, StopToken);
            if (UsesFinance) await App03FinanceBootstrap.Prepare(RunId, tenant, day, StopToken);
            if (UsesCloseReadiness) await App05CloseBootstrap.Prepare(RunId, tenant, StopToken);
        }
        await PublishClock(clock);
    }

    private async Task PublishClock(DateTime clock)
    {
        string value = clock.ToString("O");
        if (!File.Exists(ClockPath) || await File.ReadAllTextAsync(ClockPath) != value)
        {
            await File.WriteAllTextAsync(ClockPath + ".pending", value);
            File.Move(ClockPath + ".pending", ClockPath, overwrite: true);
        }
    }

    private async Task<Manifest> Read()
    {
        if (!File.Exists(manifestPath))
            throw new InvalidOperationException("APP-03 session manifest does not exist.");
        if (File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidOperationException("APP-03 session directory cannot be a reparse point.");
        App03OwnerTrialPreparation.RequireRegularPaths(manifestPath, manifestPath + ".pending", ClockPath, ClockPath + ".pending");
        var loaded = JsonSerializer.Deserialize<Manifest>(await File.ReadAllTextAsync(manifestPath));
        if (loaded is null || string.IsNullOrWhiteSpace(loaded.CreatedSource)
            || loaded.WebPort is < 1024 or > 65535 or App02c1Dev.ApiPort
            || !ValidClock(loaded)
            || !ValidProfile(loaded)
            || (loaded.OwnerTrialPreparation is not null &&
                (!App03OwnerTrialPreparation.ValidMode(loaded.OwnerTrialPreparation) ||
                 !App03OwnerTrialPreparation.ValidSource(loaded.CreatedSource) ||
                 loaded.Profile != App03A1Profile.SuccessorName || loaded.Seed != App03DayBootstrap.Version))
            || (loaded.TrialCaseWorkVersion is not null &&
                (loaded.OwnerTrialPreparation is null || loaded.TrialCaseWorkVersion != B01E4TrialCaseAdmission.Version))
            || loaded != expected with { CreatedSource = loaded.CreatedSource, Ready = loaded.Ready,
                WebPort = loaded.WebPort, Seed = loaded.Seed, ClockUtc = loaded.ClockUtc,
                Profile = loaded.Profile, Schema = loaded.Schema, OwnerTrialPreparation = loaded.OwnerTrialPreparation,
                TrialCaseWorkVersion = loaded.TrialCaseWorkVersion })
            throw new InvalidOperationException("APP-03 session manifest does not match its run, bindings, profile, schema, seed or clock.");
        return loaded;
    }

    private static bool ValidProfile(Manifest value) =>
        value is { Profile: App03A1Profile.Name, Schema: SchemaVersion }
        or { Profile: App03A1Profile.FieldName, Schema: FieldSchemaVersion, Seed: App03DayBootstrap.Version }
        or { Profile: App03A1Profile.SettlementName, Schema: SettlementSchemaVersion, Seed: App03DayBootstrap.Version }
        or { Profile: App03A1Profile.FinanceName, Schema: FinanceSchemaVersion, Seed: App03DayBootstrap.Version }
        or { Profile: App03A1Profile.CloseReadinessName, Schema: CloseReadinessSchemaVersion, Seed: App03DayBootstrap.Version }
        or { Profile: App03A1Profile.TripClosureName, Schema: TripClosureSchemaVersion, Seed: App03DayBootstrap.Version }
        or { Profile: App03A1Profile.SuccessorName, Schema: SuccessorSchemaVersion, Seed: App03DayBootstrap.Version };

    private static bool ValidClock(Manifest metadata)
    {
        if (metadata.ClockUtc.Kind != DateTimeKind.Utc) return false;
        if (metadata.Seed == LegacySeedVersion) return metadata.ClockUtc == DevF05Evidence.FixtureUtc;
        var date = DateOnly.FromDateTime(metadata.ClockUtc);
        return metadata.Seed == App03DayBootstrap.Version
            && date >= App03DayBootstrap.FirstDay
            && date <= (metadata.Profile is App03A1Profile.FinanceName or App03A1Profile.CloseReadinessName or App03A1Profile.TripClosureName or App03A1Profile.SuccessorName
                ? FinanceRollover : App03DayBootstrap.LastDay)
            && (metadata.Ready || date == App03DayBootstrap.FirstDay)
            && (metadata.ClockUtc == App03DayBootstrap.Clock(date) ||
                (metadata.Ready && metadata.Profile == App03A1Profile.SuccessorName &&
                    date <= App03DayBootstrap.LastDay && metadata.ClockUtc == App03DayBootstrap.Clock(date).AddHours(1)));
    }

    private async Task Write(Manifest value)
    {
        string pending = manifestPath + ".pending";
        await File.WriteAllTextAsync(pending, JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(pending, manifestPath, overwrite: true);
    }

    private FileStream Acquire()
    {
        try { return OpenLock(); }
        catch (IOException ex) { throw new InvalidOperationException("APP-03 session is in use. Stop it before Resume or Remove.", ex); }
    }

    private FileStream OpenLock() => File.Open(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    private sealed record Binding(string TenantId, string Database, string Nonce);
    private sealed record Manifest(string Format, string RunId, string Instance, Binding TenantA, Binding TenantB,
        string Profile, string Schema, string Seed, DateTime ClockUtc, string CreatedSource, int WebPort, bool Ready,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? OwnerTrialPreparation = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? TrialCaseWorkVersion = null);
}
