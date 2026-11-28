using System.Text.RegularExpressions;

namespace Astra.Api.Validation;

/// <summary>
/// Reads a <c>dotnet test</c> log whose run produced no test results and says whether that is because the tests did not
/// compile. That is the generated code's fault — a FAILED gate the fix loop can repair with the compiler errors in hand —
/// not the platform's (an ERRORED gate, which stops the loop). Pure: log in, verdict out.
/// </summary>
public static class TestBuildFailure
{
    private static readonly Regex CompilerError = new(@"error (CS\d{4}): ([^\[\r\n]+)", RegexOptions.Compiled);
    private static readonly Regex ErrorCount = new(@"^\s*(\d+) Error\(s\)", RegexOptions.Compiled | RegexOptions.Multiline);

    /// <summary>Errors and the first one in words, or false when the log shows no C# compiler error.</summary>
    public static bool TryRead(string? log, out int errors, out string first)
    {
        errors = 0;
        first = "";
        if (string.IsNullOrEmpty(log)) return false;
        var matches = CompilerError.Matches(log);
        if (matches.Count == 0) return false;
        // MSBuild prints each error twice (as it happens and in the summary); its own count is the honest number.
        var counted = ErrorCount.Match(log);
        errors = counted.Success && int.TryParse(counted.Groups[1].Value, out var n) && n > 0
            ? n
            : matches.Select(m => m.Value).Distinct().Count();
        first = $"{matches[0].Groups[1].Value} {matches[0].Groups[2].Value.Trim()}";
        return true;
    }

    /// <summary>"Tests did not compile: 23 errors — CS0246 The type or namespace name 'StringReader' could not be found …".</summary>
    public static string Summary(int errors, string first) =>
        $"Tests did not compile: {errors} error{(errors == 1 ? "" : "s")} — {Shorten(first, 160)}";

    private static string Shorten(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";
}
