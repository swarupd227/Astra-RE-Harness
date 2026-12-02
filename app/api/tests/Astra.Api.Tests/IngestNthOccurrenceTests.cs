using Astra.Api.Ingest;
using Xunit;

namespace Astra.Api.Tests;

/// <summary>
/// A re-sync pairs each code unit with its previous version by file, name and which occurrence of that name it is.
/// SimpleBankProject's Main.java has an abstract `withdraw` (Account, line 21) and its body (Bank, line 42): keyed by
/// name alone both new units inherited the one signed spec.
/// </summary>
public class IngestNthOccurrenceTests
{
    [Fact]
    public void Same_named_units_get_their_own_occurrence_in_line_order()
    {
        var units = new List<(string Name, int LineStart)>
        {
            ("withdraw", 42), ("Account", 10), ("withdraw", 21), ("deposit", 20), ("deposit", 35),
        };
        var nth = IngestPipeline.NthOccurrence(units);
        Assert.Equal(new[] { 1, 0, 0, 0, 1 }, nth);
    }

    [Fact]
    public void Unique_names_are_all_first_occurrences()
    {
        var nth = IngestPipeline.NthOccurrence(new List<(string, int)> { ("a", 5), ("b", 1), ("c", 3) });
        Assert.All(nth, n => Assert.Equal(0, n));
    }
}
