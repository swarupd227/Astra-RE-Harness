using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Astra.Api.Workflow;

/// <summary>One block of the rendered closing report: a paragraph, a table or a list.</summary>
public abstract record ClosingBlock;
public sealed record ClosingParagraph(string Text) : ClosingBlock;
public sealed record ClosingTable(IReadOnlyList<string> Headers, IReadOnlyList<IReadOnlyList<string>> Rows) : ClosingBlock;
public sealed record ClosingList(IReadOnlyList<string> Items) : ClosingBlock;
public sealed record ClosingSubheading(string Text) : ClosingBlock;
public sealed record ClosingSection(string Heading, IReadOnlyList<ClosingBlock> Blocks);

/// <summary>
/// W6: the closing report as a document, rendered to Markdown and to HTML (and from the HTML to PDF with the same
/// renderer the quality report uses). One document model, so the two formats cannot disagree. Text may mark code
/// units with backticks; nothing else is markup.
/// </summary>
public static partial class ClosingReportRender
{
    /// <summary>How many code units the appendix lists; the report's JSON always holds all of them.</summary>
    public const int UnitsListed = 2000;

    public static string Title(ClosingReport r) => $"{r.Header.Project} — closing report";

    public static string Subtitle(ClosingReport r) =>
        $"Version {r.Header.Version} · generated {When(r.Header.GeneratedAt)} by {r.Header.GeneratedBy} · platform build {r.Header.Build}";

    public static IReadOnlyList<ClosingSection> Sections(ClosingReport r)
    {
        var sections = new List<ClosingSection>
        {
            new("Outcome", new ClosingBlock[]
            {
                new ClosingParagraph(r.Header.Verdict),
                new ClosingTable(new[] { "", "" }, Rows(
                    ("Report", r.Header.Complete ? "Complete (every wave verified)" : "Interim"),
                    ("Waves verified", r.Header.Waves == 0 ? "not measured — no approved plan" : $"{r.Header.WavesVerified} of {r.Header.Waves}"),
                    ("Pass threshold", $"{r.Header.ThresholdPercent}%"),
                    ("Workflow order", r.Header.Enforced ? "enforced" : "logged only"))),
            }),
            Repository(r),
            new("Analysis and planning deliverables", new ClosingBlock[] { RowTable("Deliverable", r.Deliverables) }),
            Scope(r),
            Results(r),
            Waves(r),
            Gates(r),
            Deviations(r),
            Cost(r),
            new("What is not done", r.NotDone.Count == 0
                ? new ClosingBlock[] { new ClosingParagraph("Nothing is recorded as not done.") }
                : new ClosingBlock[] { new ClosingTable(new[] { "Area", "Open" }, r.NotDone.Select(x => (IReadOnlyList<string>)new[] { x.Area, x.Detail }).ToList()) }),
            Appendix(r),
            new("Where the figures come from", new ClosingBlock[]
            {
                new ClosingParagraph("No model wrote this report. Each section is read from the platform's records at the time of generation:"),
                RowTable("Section", r.Sources),
            }),
        };
        return sections;
    }

    private static ClosingSection Repository(ClosingReport r)
    {
        var p = r.Repository;
        var rows = new List<(string, string)>
        {
            ("Source", p.SourceUrl is { Length: > 0 } url ? $"{url} ({p.SourceType})" : p.SourceType),
        };
        if (p.Branch is { Length: > 0 }) rows.Add(("Branch", p.Branch));
        rows.Add(("Commit", p.Commit is { Length: > 0 } c ? c : "not recorded"));
        if (p.IngestedAt is { } at) rows.Add(("Ingested", When(at)));
        rows.Add(("Size", $"{N(p.Files)} files · {N(p.Lines)} lines · {N(p.CodeUnits)} code units"));
        rows.Add(("Languages", p.Languages.Count == 0 ? "none recorded" : string.Join("; ", p.Languages.Select(l => $"{l.Language}: {N(l.CodeUnits)} code units in {N(l.Files)} files"))));
        var blocks = new List<ClosingBlock> { new ClosingTable(new[] { "", "" }, Rows(rows.ToArray())) };
        if (p.Expected.Count > 0)
            blocks.Add(new ClosingTable(new[] { "Expected count", "Expected", "Found" },
                p.Expected.Select(e => (IReadOnlyList<string>)new[] { e.Label, N(e.Expected), e.Found is { } f ? N(f) : "not measured" }).ToList()));
        else blocks.Add(new ClosingParagraph("No expected counts were set for this project."));
        return new("The repository", blocks);
    }

    private static ClosingSection Scope(ClosingReport r)
    {
        var s = r.Scope;
        var blocks = new List<ClosingBlock>
        {
            new ClosingTable(new[] { "", "" }, Rows(
                ("Decision", s.Decision ?? "no decision recorded"),
                ("Rationale", s.Rationale ?? "none given"),
                ("Code units", N(s.CodeUnits)),
                ("In the approved waves", s.InScope == 0 ? "not measured — no approved plan" : N(s.InScope)),
                ("Left out by the scope", N(s.OutOfScope)),
                ("In no wave", N(s.InNoWave)),
                ("Deferred", N(s.Deferred)))),
        };
        if (s.Decisions.Count > 0)
            blocks.Add(new ClosingTable(new[] { "Decision", "What", "By", "When", "State" }, s.Decisions.Select(d => (IReadOnlyList<string>)new[]
            {
                d.Version.ToString(CultureInfo.InvariantCulture), d.Label, d.DecidedBy, When(d.DecidedAt), d.Superseded ? "superseded" : "active",
            }).ToList()));
        if (s.Left.Count > 0) blocks.Add(new ClosingList(s.Left));
        return new("Scope and decision", blocks);
    }

    private static ClosingSection Results(ClosingReport r)
    {
        var t = r.Results;
        var blocks = new List<ClosingBlock>
        {
            new ClosingParagraph($"Over {t.Scope}."),
            new ClosingTable(new[] { "Stage", "Result" }, Rows(
                ("Specs", t.Tally.Specs.Text),
                ("Compile", t.Tally.Compile.Text),
                ("Test pack", t.Tally.TestPack.Text),
                ("Quality gate", t.Tally.Quality.Text),
                ("Build pass rate", t.Tally.Build.Text),
                ("Equivalence with the source", t.Tally.Equivalence.Text),
                (t.Acceptance.Item, t.Acceptance.Result))),
        };
        if (t.Assemblies.Count == 0)
            blocks.Add(new ClosingParagraph("Assembled application: not measured — nothing has been assembled."));
        else
        {
            blocks.Add(new ClosingSubheading("Assembled applications"));
            blocks.Add(new ClosingTable(new[] { "Application", "Wave", "Result", "When", "Download" }, t.Assemblies.Select(a => (IReadOnlyList<string>)new[]
            {
                a.Name + (a.Latest ? "" : " (earlier run)"), a.Wave?.ToString(CultureInfo.InvariantCulture) ?? "—", a.Result, When(a.CreatedAt),
                $"GET /api/v1/assemblies/{a.Id}/package.zip",
            }).ToList()));
        }
        void Detail(string heading, string first, IReadOnlyList<ClosingRow> rows)
        {
            if (rows.Count == 0) return;
            blocks.Add(new ClosingSubheading(heading));
            blocks.Add(RowTable(first, rows));
        }
        Detail("Code units that do not compile", "Code unit", t.CompileFailures);
        Detail("Code units whose test pack fails", "Code unit", t.TestFailures);
        Detail("Equivalence differences", "Code unit", t.Differences);
        Detail("Why code units could not be compared", "Code units", t.SkippedReasons);
        return new("Results, stage by stage", blocks);
    }

    private static ClosingSection Waves(ClosingReport r)
    {
        if (r.Waves.Count == 0)
            return new("Waves", new ClosingBlock[] { new ClosingParagraph("not measured — no wave and no code unit worked yet.") });
        var blocks = new List<ClosingBlock>
        {
            new ClosingTable(new[] { "Wave", "Verified", "Specs signed / deferred", "Compile", "Test pack", "Equivalence", "Acceptance", "Assembly" },
                r.Waves.Select(w => (IReadOnlyList<string>)new[]
                {
                    w.Number is { } n ? $"{n}" : "—", w.Verified ? "yes" : "no",
                    $"{w.Tally.Specs.Signed} of {w.Units} signed, {w.Tally.Specs.Deferred} deferred",
                    w.Tally.Compile.Text, w.Tally.TestPack.Text, w.Tally.Equivalence.Text, w.Acceptance.Text, w.Assembly,
                }).ToList()),
        };
        foreach (var w in r.Waves)
        {
            // A plan's wave names usually start with "Wave n" already.
            blocks.Add(new ClosingSubheading(w.Number is { } n && !w.Name.StartsWith($"Wave {n}", StringComparison.OrdinalIgnoreCase) ? $"Wave {n}: {w.Name}" : w.Name));
            blocks.Add(new ClosingParagraph($"{N(w.Units)} code unit{(w.Units == 1 ? "" : "s")}. {(w.Verified ? "Verified." : "Not verified.")} Build pass rate: {w.Tally.Build.Text}."));
            if (w.Unmet.Count > 0) blocks.Add(new ClosingList(w.Unmet));
            if (w.Acceptance.Requirements.Count > 0)
                blocks.Add(new ClosingTable(new[] { "Requirement", "Title", "Result", "Detail", "Code units" },
                    w.Acceptance.Requirements.Select(q => (IReadOnlyList<string>)new[]
                    {
                        q.Ref, q.Title, RequirementWord(q.Status), q.Detail, string.Join(", ", q.Units),
                    }).ToList()));
            else blocks.Add(new ClosingParagraph($"Acceptance per requirement: {w.Acceptance.Text}."));
        }
        return new("Waves", blocks);
    }

    private static string RequirementWord(string status) => status switch
    {
        Acceptance.RequirementStatus.Passed => "passed",
        Acceptance.RequirementStatus.Failed => "failed",
        Acceptance.RequirementStatus.NotCompiled => "not compiled (not measured)",
        Acceptance.RequirementStatus.NotRun => "not run (not measured)",
        Acceptance.RequirementStatus.NotGenerated => "no test (not measured)",
        Acceptance.RequirementStatus.NotCovered => "not covered (not measured)",
        _ => status,
    };

    private static ClosingSection Gates(ClosingReport r) => new("Gates",
        new ClosingBlock[]
        {
            new ClosingParagraph("Each phase's gate when the report was generated (phases 4 to 6 for the current wave). Close is met while this report matches the project's data."),
            new ClosingTable(new[] { "Phase", "Gate", "Checks" }, r.Gates.Select(g => (IReadOnlyList<string>)new[]
            {
                $"{g.Phase} · {g.Title}", g.Met ? "met" : "not met",
                string.Join("; ", g.Checks.Select(c => $"{(c.Met ? "met" : "unmet")}{(c.Required ? "" : " (not gating)")} — {c.Label}: {c.Detail}")),
            }).ToList()),
        });

    private static ClosingSection Deviations(ClosingReport r)
    {
        var d = r.Deviations;
        var blocks = new List<ClosingBlock>();
        if (d.OutsideReasons.Count > 0)
        {
            blocks.Add(new ClosingSubheading("Run outside the workflow"));
            blocks.Add(new ClosingList(d.OutsideReasons));
        }
        blocks.Add(new ClosingSubheading("Overrides"));
        blocks.Add(d.Overrides.Count == 0
            ? new ClosingParagraph("No step was run by overriding the workflow.")
            : new ClosingTable(new[] { "When", "By", "Step", "Gate overridden", "Why it was refused", "Reason given" }, d.Overrides.Select(o => (IReadOnlyList<string>)new[]
            {
                When(o.At), o.By, o.Action, o.Gate, o.GateReason, (o.Reason ?? "none recorded") + (o.ViaGrant ? " (standing override)" : ""),
            }).ToList()));
        if (d.Grants.Count > 0)
        {
            blocks.Add(new ClosingSubheading("Standing overrides granted"));
            blocks.Add(new ClosingTable(new[] { "Covers", "Granted by", "From", "Until", "Reason" }, d.Grants.Select(g => (IReadOnlyList<string>)new[]
            {
                g.Covers, g.GrantedBy, When(g.GrantedAt),
                g.RevokedAt is { } rv ? $"revoked {When(rv)}{(g.RevokedBy is null ? "" : " by " + g.RevokedBy)}" : $"expires {When(g.ExpiresAt)}", g.Reason,
            }).ToList()));
        }
        if (d.LoggedRefusals.Count > 0)
        {
            blocks.Add(new ClosingSubheading("Out-of-order steps logged but not refused"));
            blocks.Add(new ClosingTable(new[] { "Step", "Gate not met", "Times", "Last" }, d.LoggedRefusals.Select(g => (IReadOnlyList<string>)new[]
            {
                g.Action, g.Gate, N(g.Count), When(g.Last),
            }).ToList()));
        }
        blocks.Add(new ClosingSubheading("Equivalence differences reviewed"));
        blocks.Add(d.EquivalenceReviews.Count == 0
            ? new ClosingParagraph("No review is recorded.")
            : new ClosingTable(new[] { "Code unit", "Verdict", "Reason", "By", "When", "Applies to the latest run" }, d.EquivalenceReviews.Select(x => (IReadOnlyList<string>)new[]
            {
                x.Unit, x.Verdict == EquivalenceReviewRules.Accepted ? "accepted deviation" : "must fix", x.Reason, x.By, When(x.At), x.Current ? "yes" : "no (superseded by a newer run)",
            }).ToList()));
        blocks.Add(new ClosingSubheading("Deferred code units"));
        blocks.Add(d.Deferrals.Count == 0
            ? new ClosingParagraph("No code unit is deferred.")
            : new ClosingTable(new[] { "Code unit", "Reason", "By", "When" }, d.Deferrals.Select(x => (IReadOnlyList<string>)new[] { x.Unit, x.Reason, x.By, When(x.At) }).ToList()));
        if (d.AcceptedRisks.Count > 0)
        {
            blocks.Add(new ClosingSubheading("Quality findings decided by a person"));
            blocks.Add(new ClosingTable(new[] { "Code unit", "Rule", "File", "Decision", "Reason", "By" }, d.AcceptedRisks.Select(x => (IReadOnlyList<string>)new[]
            {
                x.Unit, x.Rule, x.File, x.Decision, x.Reason, x.By,
            }).ToList()));
        }
        blocks.Add(new ClosingParagraph($"Specs signed in a bulk sign-off: {N(d.BulkSignatures)}."));
        return new("Overrides and deviations", blocks);
    }

    private static ClosingSection Cost(ClosingReport r)
    {
        var c = r.Cost;
        var blocks = new List<ClosingBlock> { new ClosingParagraph(c.Statement) };
        if (c.Linked.Count > 0)
        {
            var rows = c.Linked.Select(l => (IReadOnlyList<string>)new[]
            {
                l.Category, N(l.Calls), l.InputTokens.ToString("N0", CultureInfo.InvariantCulture), l.OutputTokens.ToString("N0", CultureInfo.InvariantCulture), ClosingReportBuilder.Usd(l.CostUsd),
            }).ToList();
            rows.Add(new[] { "Linked to this project's records", N(c.LinkedCalls), "", "", ClosingReportBuilder.Usd(c.LinkedUsd) });
            blocks.Add(new ClosingTable(new[] { "Records", "Model calls", "Tokens in", "Tokens out", "Cost" }, rows));
        }
        blocks.Add(RowTable("Other measures", c.Other));
        return new("Cost", blocks);
    }

    private static ClosingSection Appendix(ClosingReport r)
    {
        if (r.Units.Count == 0)
            return new("Appendix: code units", new ClosingBlock[] { new ClosingParagraph("No code unit.") });
        var blocks = new List<ClosingBlock>
        {
            new ClosingTable(new[] { "Wave", "Code unit", "File", "Spec", "Code", "Compile", "Test pack", "Equivalence" },
                r.Units.Take(UnitsListed).Select(u => (IReadOnlyList<string>)new[]
                {
                    u.Wave?.ToString(CultureInfo.InvariantCulture) ?? "—", $"`{u.Name}`", u.File, u.Spec, u.Code, u.Compile, u.TestPack, u.Equivalence,
                }).ToList()),
        };
        if (r.Units.Count > UnitsListed)
            blocks.Add(new ClosingParagraph($"{N(r.Units.Count - UnitsListed)} more code units are in the report's JSON."));
        return new("Appendix: code units", blocks);
    }

    private static ClosingTable RowTable(string first, IReadOnlyList<ClosingRow> rows) =>
        new(new[] { first, "Result" }, rows.Select(x => (IReadOnlyList<string>)new[] { x.Item, x.Result }).ToList());

    private static IReadOnlyList<IReadOnlyList<string>> Rows(params (string, string)[] rows) =>
        rows.Select(x => (IReadOnlyList<string>)new[] { x.Item1, x.Item2 }).ToList();

    // ── Markdown ────────────────────────────────────────────────────────

    public static string Markdown(ClosingReport r)
    {
        var m = new StringBuilder();
        m.Append("# ").AppendLine(Line(Title(r))).AppendLine().AppendLine(Line(Subtitle(r)));
        var n = 0;
        foreach (var s in Sections(r))
        {
            m.AppendLine().Append("## ").Append(++n).Append(". ").AppendLine(s.Heading);
            foreach (var block in s.Blocks)
            {
                m.AppendLine();
                switch (block)
                {
                    case ClosingParagraph p:
                        m.AppendLine(Line(p.Text));
                        break;
                    case ClosingSubheading h:
                        m.Append("### ").AppendLine(Line(h.Text));
                        break;
                    case ClosingList l:
                        foreach (var item in l.Items) m.Append("- ").AppendLine(Line(item));
                        break;
                    case ClosingTable t:
                        m.Append("| ").Append(string.Join(" | ", t.Headers.Select(Cell))).AppendLine(" |");
                        m.Append('|').Append(string.Concat(t.Headers.Select(_ => "---|"))).AppendLine();
                        foreach (var row in t.Rows) m.Append("| ").Append(string.Join(" | ", row.Select(Cell))).AppendLine(" |");
                        break;
                }
            }
        }
        return m.ToString().ReplaceLineEndings("\n");
    }

    private static string Line(string text) => text.ReplaceLineEndings(" ").Replace("<", "&lt;");
    private static string Cell(string text) => Line(text).Replace("|", "\\|");

    // ── HTML (and PDF through weasyprint) ───────────────────────────────

    public static string Html(ClosingReport r)
    {
        var h = new StringBuilder();
        h.Append("<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\"><title>").Append(E(Title(r))).Append("</title><style>").Append(Css)
         .Append("</style></head><body><header><div class=\"brand\">Astra · Closing report</div><h1>").Append(E(r.Header.Project))
         .Append("</h1><div class=\"sub\">").Append(E(Subtitle(r))).Append("</div></header>");
        var n = 0;
        foreach (var s in Sections(r))
        {
            h.Append("<h2>").Append(++n).Append(". ").Append(E(s.Heading)).Append("</h2>");
            foreach (var block in s.Blocks)
                switch (block)
                {
                    case ClosingParagraph p:
                        h.Append("<p>").Append(Inline(p.Text)).Append("</p>");
                        break;
                    case ClosingSubheading sub:
                        h.Append("<h3>").Append(Inline(sub.Text)).Append("</h3>");
                        break;
                    case ClosingList l:
                        h.Append("<ul>");
                        foreach (var item in l.Items) h.Append("<li>").Append(Inline(item)).Append("</li>");
                        h.Append("</ul>");
                        break;
                    case ClosingTable t:
                        var keyed = t.Headers.All(x => x.Length == 0);
                        h.Append("<table class=\"").Append(keyed ? "kv" : t.Headers.Count > 5 ? "wide" : "grid").Append("\">");
                        if (!keyed)
                        {
                            h.Append("<thead><tr>");
                            foreach (var head in t.Headers) h.Append("<th>").Append(E(head)).Append("</th>");
                            h.Append("</tr></thead>");
                        }
                        h.Append("<tbody>");
                        foreach (var row in t.Rows)
                        {
                            h.Append("<tr>");
                            foreach (var cell in row) h.Append("<td>").Append(Inline(cell)).Append("</td>");
                            h.Append("</tr>");
                        }
                        h.Append("</tbody></table>");
                        break;
                }
        }
        h.Append("<footer>").Append(E(r.Schema)).Append(" · built from the platform's records, without a model.</footer></body></html>");
        return h.ToString();
    }

    private static string E(string? s) => WebUtility.HtmlEncode(s ?? "");

    private static string Inline(string text) => CodeSpan().Replace(E(text), "<code>$1</code>");

    [GeneratedRegex("`([^`]+)`")]
    private static partial Regex CodeSpan();

    private static string When(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);
    private static string N(int n) => n.ToString("N0", CultureInfo.InvariantCulture);

    // A printed document: its own light stylesheet, as the quality report and documentation exports have.
    private const string Css = """
        @page { size: A4 landscape; margin: 14mm; @bottom-right { content: counter(page) " / " counter(pages); font-size: 8pt; } }
        body { font-family: -apple-system, "Segoe UI", Helvetica, Arial, sans-serif; font-size: 9.5pt; line-height: 1.45; margin: 0 auto; max-width: 1180px; padding: 0 16px; }
        header { border-bottom: 2px solid currentColor; padding-bottom: 8px; margin-bottom: 8px; }
        .brand { font-size: 8pt; letter-spacing: .08em; text-transform: uppercase; opacity: .7; }
        h1 { margin: 4px 0; font-size: 20pt; }
        h2 { font-size: 13pt; margin: 18px 0 6px; border-bottom: 1px solid; padding-bottom: 3px; page-break-after: avoid; }
        h3 { font-size: 10.5pt; margin: 12px 0 4px; page-break-after: avoid; }
        .sub, footer { opacity: .75; font-size: 8.5pt; }
        table { border-collapse: collapse; width: 100%; margin: 6px 0; }
        th, td { border: 1px solid rgba(0,0,0,.25); padding: 3px 6px; text-align: left; vertical-align: top; overflow-wrap: anywhere; }
        table.kv td:first-child { width: 22%; font-weight: 600; }
        table.wide { font-size: 8pt; }
        thead { display: table-header-group; }
        tr { page-break-inside: avoid; }
        code { font-family: ui-monospace, Consolas, monospace; font-size: .92em; }
        footer { margin-top: 18px; border-top: 1px solid; padding-top: 6px; }
        """;
}
