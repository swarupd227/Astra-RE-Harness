using Astra.Api.Assembly;
using Xunit;

namespace Astra.Api.Tests;

/// <summary>An assembled application is compared with its workbooks unit by unit, and the preview runner can serve it.</summary>
public class AssemblyEquivalenceTests
{
    private static AssemblyEquivalenceService.UnitResult U(string name, string status, string summary = "ok") => new(Guid.NewGuid(), name, status, summary, null);

    [Fact]
    public void A_difference_in_any_unit_fails_the_application_and_units_without_a_contract_are_named_not_counted()
    {
        var pass = AssemblyEquivalenceService.Verdict(new[] { U("CalculateApiPremium", "PASSED", "28 of 28 cases agree."), U("JsonString", "SKIPPED", "no signed workbook cell contract") });
        Assert.Equal("PASSED", pass.Status);
        Assert.Contains("CalculateApiPremium: 28 of 28 cases agree", pass.Summary);
        Assert.Contains("1 unit(s) have no cell contract", pass.Summary);

        var fail = AssemblyEquivalenceService.Verdict(new[] { U("A", "PASSED"), U("B", "FAILED") });
        Assert.Equal("FAILED", fail.Status);
        Assert.Contains("B", fail.Summary);

        Assert.Equal("SKIPPED", AssemblyEquivalenceService.Verdict(new[] { U("A", "SKIPPED") }).Status);
        Assert.Equal("ERRORED", AssemblyEquivalenceService.Verdict(new[] { U("A", "ERRORED") }).Status);
    }

    [Fact]
    public void The_units_come_from_the_assembly_report()
    {
        var id = Guid.NewGuid();
        var report = $$"""{"report":{"units":[{"unitId":"{{id}}","unitName":"CalculateApiPremium","package":"units.calculateapipremium"},{"unitId":"bad","package":"x"}]},"excluded":[]}""";
        var units = AssemblyEquivalenceService.ReportUnits(report);
        Assert.Equal((id, "CalculateApiPremium", "units.calculateapipremium"), Assert.Single(units));
        Assert.Empty(AssemblyEquivalenceService.ReportUnits(null));
    }

    [Fact]
    public void An_assembled_application_carries_app_main_and_uvicorn_so_the_preview_runner_serves_it_unchanged()
    {
        var u = new UnitPackage(Guid.NewGuid(), "Calc", "Book.xlsm/Calc.bas", Guid.NewGuid(), new Dictionary<string, string>
        {
            ["backend/requirements.txt"] = "fastapi==0.115.5\n",
            ["backend/app/main.py"] = "from fastapi import FastAPI\napp = FastAPI()\n",
        });
        var m = new ReactPythonAssembler().Assemble(new[] { u }, new AssemblyOptions("Travel"));
        Assert.Contains("from main import app", m.Files["backend/app/main.py"]);
        Assert.Equal("", m.Files["backend/app/__init__.py"]);
        Assert.Contains("uvicorn==0.32.1", m.Files["backend/requirements.txt"]);
        Assert.Contains("app.mount(\"/u/calc\", calc_app)", m.Files["backend/main.py"]);
    }
}
