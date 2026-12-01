namespace Astra.Api.Workflow;

/// <summary>The <c>closingReport</c> card and what the model reads about a stored closing report. Pure.</summary>
public static class ClosingReportCards
{
    public const int OpenItemsOnCard = 40;

    /// <summary>The download routes of one version, relative to the API.</summary>
    public static object Downloads(Guid corpusId, int version) => new
    {
        markdown = $"/api/v1/corpora/{corpusId}/closing-report.md?version={version}",
        html = $"/api/v1/corpora/{corpusId}/closing-report.html?version={version}",
        pdf = $"/api/v1/corpora/{corpusId}/closing-report.pdf?version={version}",
        evidencePack = $"/api/v1/corpora/{corpusId}/closing-report/evidence-pack.zip?version={version}",
    };

    public static object From(StoredClosingReport stored)
    {
        var r = stored.Report;
        var t = r.Results;
        return new
        {
            reportId = stored.Record.Id,
            corpusId = stored.Record.CorpusId,
            project = r.Header.Project,
            version = stored.Record.Version,
            generatedAt = r.Header.GeneratedAt,
            generatedBy = r.Header.GeneratedBy,
            complete = r.Header.Complete,
            current = stored.Current,
            verdict = r.Header.Verdict,
            results = new[]
            {
                new ClosingRow("Specs", t.Tally.Specs.Text, t.Tally.Specs.Units > 0),
                new ClosingRow("Compile", t.Tally.Compile.Text, t.Tally.Compile.Measured),
                new ClosingRow("Test pack", t.Tally.TestPack.Text, t.Tally.TestPack.Measured),
                new ClosingRow("Equivalence", t.Tally.Equivalence.Text, t.Tally.Equivalence.Same + t.Tally.Equivalence.Differ + t.Tally.Equivalence.Skipped > 0),
                new ClosingRow("Acceptance", t.Acceptance.Result, t.Acceptance.Measured),
            },
            waves = r.Waves.Select(w => new
            {
                number = w.Number,
                name = w.Name,
                units = w.Units,
                verified = w.Verified,
                specs = $"{w.Tally.Specs.Signed} of {w.Units} signed · {w.Tally.Specs.Deferred} deferred",
                compile = w.Tally.Compile.Text,
                testPack = w.Tally.TestPack.Text,
                equivalence = w.Tally.Equivalence.Text,
                acceptance = w.Acceptance.Text,
                requirements = w.Acceptance.Requirements.Select(q => new { q.Ref, q.Title, q.Status }).Take(60),
                assembly = w.Assembly,
            }),
            overrides = r.Deviations.Overrides.Count,
            overrideReasons = r.Deviations.Overrides.Select(o => new { o.Action, o.Reason, o.By }).Take(10),
            deferred = r.Deviations.Deferrals.Count,
            notDoneCount = r.NotDone.Count,
            notDone = r.NotDone.Take(OpenItemsOnCard),
            cost = new { r.Cost.Statement, linkedUsd = r.Cost.LinkedUsd, linkedCalls = r.Cost.LinkedCalls, attributedPerProject = r.Cost.AttributedPerProject },
            downloads = Downloads(stored.Record.CorpusId, stored.Record.Version),
        };
    }

    public static object ModelPayload(StoredClosingReport stored)
    {
        var r = stored.Report;
        return new
        {
            version = stored.Record.Version,
            r.Header.Complete,
            matchesCurrentData = stored.Current,
            note = stored.Current ? null : "Out of date: the project's data changed after this version was generated. An Admin generates a new one with \"" + ProjectWorkflowDeriver.GenerateClosingSentence + "\".",
            r.Header.Verdict,
            generatedBy = r.Header.GeneratedBy,
            generatedAt = r.Header.GeneratedAt,
            results = new
            {
                scope = r.Results.Scope,
                specs = r.Results.Tally.Specs.Text,
                compile = r.Results.Tally.Compile.Text,
                testPack = r.Results.Tally.TestPack.Text,
                buildPassRate = r.Results.Tally.Build.Text,
                equivalence = r.Results.Tally.Equivalence.Text,
                acceptance = r.Results.Acceptance.Result,
            },
            waves = r.Waves.Select(w => new { w.Number, w.Verified, unmet = w.Unmet.Take(5), acceptance = w.Acceptance.Text, w.Assembly }),
            overrides = r.Deviations.Overrides.Select(o => new { o.Action, o.Gate, o.Reason, o.By }).Take(10),
            notDone = r.NotDone.Take(15).Select(x => $"{x.Area}: {x.Detail}"),
            notDoneCount = r.NotDone.Count,
            cost = r.Cost.Statement,
            downloads = Downloads(stored.Record.CorpusId, stored.Record.Version),
        };
    }
}
