namespace Astra.Api.Workflow;

// ─── What the closing report is built from (read by ClosingReportService; every field comes from a stored row) ──────

public sealed record ClosingRepository(
    string SourceType, string? SourceUrl, string? Branch, string? Commit, DateTimeOffset? IngestedAt,
    int Files, int Lines, int CodeUnits, IReadOnlyList<ClosingLanguage> Languages,
    int? CallEdges, int? SharedStorageEdges, int? Cycles, int? ExternalCallees,
    IReadOnlyList<ClosingExpectation> Expected);

public sealed record ClosingLanguage(string Language, int Files, int CodeUnits);

/// <summary>A count the project expected beside what the inventory found; <see cref="Found"/> null = not measured.</summary>
public sealed record ClosingExpectation(string Label, int? Found, int Expected);

public sealed record ClosingDocKind(string Kind, int Count, int Signed);

public sealed record ClosingAnalysis(
    string? PatternRunState, int Patterns, int MultiMemberPatterns, int UnitsInMultiMemberPatterns,
    IReadOnlyList<ClosingDocKind> Docs, string? Assessment,
    string? PlanStatus, string? PlanStrategy, int PlanWaves, int PlanUnits, string? PlanApprovedBy);

/// <summary>What a unit of the latest source version has beyond the workflow snapshot's statuses.</summary>
public sealed record ClosingUnitFacts(
    Guid Id, string Name, string Path, string Language,
    string? SignedBy = null, DateTimeOffset? SignedAt = null, string? SpecHash = null, bool SignedInBulk = false,
    string? TargetStack = null, Guid? ScaffoldId = null, string? Quality = null,
    string? CompileSummary = null, string? TestPackSummary = null, string? EquivalenceSummary = null);

public sealed record ClosingRequirement(string Ref, string Title, string Status, string Detail, IReadOnlyList<string> Units);

public sealed record ClosingAssemblyFacts(
    Guid Id, string Name, Guid? WaveId, string State, int Units, int Excluded, string? Compile, int TestsTotal, int TestsFailed,
    DateTimeOffset CreatedAt, string Summary, IReadOnlyList<ClosingRequirement> Requirements, int Conflicts = 0);

public sealed record ClosingDecision(
    int Version, string Label, string Rationale, string DecidedBy, DateTimeOffset DecidedAt, bool Superseded);

/// <summary>A <c>workflow.override</c> audit row, or a step the guard refused but did not block (log-only project).</summary>
public sealed record ClosingOverride(
    DateTimeOffset At, string By, string Action, string Gate, string GateReason, string? Reason, bool ViaGrant = false);

public sealed record ClosingGrant(
    string Covers, string Reason, string GrantedBy, DateTimeOffset GrantedAt, DateTimeOffset ExpiresAt, DateTimeOffset? RevokedAt, string? RevokedBy);

public sealed record ClosingDeferral(Guid UnitId, string Unit, string Reason, string By, DateTimeOffset At);

/// <param name="Current">The run reviewed is still the unit's latest equivalence run.</param>
public sealed record ClosingReview(string Unit, string Verdict, string Reason, string By, DateTimeOffset At, bool Current);

public sealed record ClosingAcceptedRisk(string Unit, string Rule, string File, string Decision, string Reason, string By, DateTimeOffset At);

public sealed record ClosingCostLine(string Category, int Calls, long InputTokens, long OutputTokens, decimal CostUsd);

/// <param name="Linked">Model-ledger rows this project's records point at, by kind of record (each call counted once).</param>
public sealed record ClosingCostFacts(
    IReadOnlyList<ClosingCostLine> Linked,
    int WorkRuns, int WorkRunCalls, decimal WorkRunCostUsd,
    int AcceptanceRuns, int AcceptanceCalls, decimal AcceptanceCostUsd,
    DateTimeOffset WindowFrom, DateTimeOffset WindowTo, int LedgerCalls, decimal LedgerCostUsd,
    int MockCalls = 0);

public sealed record ClosingInput
{
    public required WorkflowSnapshot Snapshot { get; init; }
    public required ProjectWorkflow Workflow { get; init; }
    public required ClosingRepository Repository { get; init; }
    public required ClosingAnalysis Analysis { get; init; }
    public required ClosingCostFacts Cost { get; init; }
    public IReadOnlyList<ClosingUnitFacts> Units { get; init; } = Array.Empty<ClosingUnitFacts>();
    public IReadOnlyList<ClosingAssemblyFacts> Assemblies { get; init; } = Array.Empty<ClosingAssemblyFacts>();
    public IReadOnlyList<ClosingDecision> Decisions { get; init; } = Array.Empty<ClosingDecision>();
    public IReadOnlyList<ClosingOverride> Overrides { get; init; } = Array.Empty<ClosingOverride>();
    public IReadOnlyList<ClosingOverride> LoggedRefusals { get; init; } = Array.Empty<ClosingOverride>();
    public IReadOnlyList<ClosingGrant> Grants { get; init; } = Array.Empty<ClosingGrant>();
    public IReadOnlyList<ClosingDeferral> Deferrals { get; init; } = Array.Empty<ClosingDeferral>();
    public IReadOnlyList<ClosingReview> Reviews { get; init; } = Array.Empty<ClosingReview>();
    public IReadOnlyList<ClosingAcceptedRisk> AcceptedRisks { get; init; } = Array.Empty<ClosingAcceptedRisk>();
    public int Version { get; init; } = 1;
    public DateTimeOffset GeneratedAt { get; init; }
    public string GeneratedBy { get; init; } = "";
    public string Build { get; init; } = "dev";
}

// ─── The report (closing-report/v1) ──────────────────────────────────────────────────────────────────────────────

public sealed record ClosingHeader(
    Guid CorpusId, string Project, int Version, DateTimeOffset GeneratedAt, string GeneratedBy, string Build,
    bool Complete, string Verdict, int WavesVerified, int Waves, int ThresholdPercent, bool Enforced);

/// <summary>One line of a table. <see cref="Measured"/> false = there is no measurement, and the text says so.</summary>
public sealed record ClosingRow(string Item, string Result, bool Measured = true);

public sealed record ClosingScopeSection(
    string? Decision, string? Rationale, IReadOnlyList<ClosingDecision> Decisions,
    int CodeUnits, int InScope, int OutOfScope, int InNoWave, int Deferred, IReadOnlyList<string> Left);

public sealed record ClosingSpecTally(int Units, int Drafted, int Signed, int SignedInBulk, int Deferred, int NotSigned, string Text);

/// <summary>One gate over the units that have code. <see cref="NotRun"/> units were not measured.</summary>
public sealed record ClosingGateTally(int Of, int Passed, int Failed, int Errored, int NotRun, string Text)
{
    public bool Measured => Passed + Failed + Errored > 0;
}

/// <param name="Of">Units with code whose language and target have a check that compares the package with the source.</param>
/// <param name="NoCheck">Units with code that have no such check: never counted as equivalent.</param>
public sealed record ClosingEquivalenceTally(
    int Of, int Same, int Differ, int Accepted, int MustFix, int Unreviewed, int Skipped, int NotMeasured, int NoCheck, string Text);

public sealed record ClosingBuildTally(int Of, int Passing, double? Percent, bool Met, string Text);

public sealed record ClosingTally(
    ClosingSpecTally Specs, ClosingGateTally Compile, ClosingGateTally TestPack, ClosingGateTally Quality,
    ClosingBuildTally Build, ClosingEquivalenceTally Equivalence);

public sealed record ClosingAcceptance(string Text, bool Measured, IReadOnlyList<ClosingRequirement> Requirements);

/// <param name="Number">The wave's number; null for the units worked without an approved plan.</param>
public sealed record ClosingWaveSection(
    int? Number, string Name, int Units, bool Verified, ClosingTally Tally, ClosingAcceptance Acceptance,
    string Assembly, Guid? AssemblyId, IReadOnlyList<string> Unmet);

public sealed record ClosingAssemblyRow(
    Guid Id, string Name, int? Wave, string State, int Units, int Excluded, string Result, DateTimeOffset CreatedAt, bool Latest);

public sealed record ClosingTotals(
    string Scope, ClosingTally Tally, ClosingRow Acceptance, IReadOnlyList<ClosingAssemblyRow> Assemblies,
    IReadOnlyList<ClosingRow> CompileFailures, IReadOnlyList<ClosingRow> TestFailures,
    IReadOnlyList<ClosingRow> Differences, IReadOnlyList<ClosingRow> SkippedReasons);

public sealed record ClosingGate(int Phase, string Title, bool Met, string Gate, IReadOnlyList<GateCheck> Checks);

public sealed record ClosingRefusalGroup(string Action, string Gate, int Count, DateTimeOffset Last);

public sealed record ClosingDeviations(
    IReadOnlyList<string> OutsideReasons, IReadOnlyList<ClosingOverride> Overrides, IReadOnlyList<ClosingGrant> Grants,
    IReadOnlyList<ClosingRefusalGroup> LoggedRefusals, IReadOnlyList<ClosingReview> EquivalenceReviews,
    IReadOnlyList<ClosingDeferral> Deferrals, IReadOnlyList<ClosingAcceptedRisk> AcceptedRisks, int BulkSignatures);

public sealed record ClosingCost(
    bool AttributedPerProject, string Statement, IReadOnlyList<ClosingCostLine> Linked, int LinkedCalls, decimal LinkedUsd,
    IReadOnlyList<ClosingRow> Other);

public sealed record ClosingOpenItem(string Area, string Detail);

public sealed record ClosingUnitRow(
    string Name, string File, string Language, int? Wave, string Spec, string Code, string Compile, string TestPack, string Equivalence);

public sealed record ClosingReport(
    string Schema,
    ClosingHeader Header,
    ClosingRepository Repository,
    IReadOnlyList<ClosingRow> Deliverables,
    ClosingScopeSection Scope,
    ClosingTotals Results,
    IReadOnlyList<ClosingWaveSection> Waves,
    IReadOnlyList<ClosingGate> Gates,
    ClosingDeviations Deviations,
    ClosingCost Cost,
    IReadOnlyList<ClosingOpenItem> NotDone,
    IReadOnlyList<ClosingUnitRow> Units,
    IReadOnlyList<ClosingRow> Sources)
{
    public const string SchemaId = "closing-report/v1";
}
