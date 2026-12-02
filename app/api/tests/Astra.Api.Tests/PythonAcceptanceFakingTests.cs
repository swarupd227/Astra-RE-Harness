using Astra.Api.Acceptance;
using Xunit;

namespace Astra.Api.Tests;

/// <summary>React + Python acceptance tests are shown how the unit fakes its outside calls, and run without the network.</summary>
public class PythonAcceptanceFakingTests
{
    private static readonly AcceptanceUnit Unit = new(Guid.NewGuid(), "CalculateApiPremium", "Book.xlsm/Api.bas", "units.calculateapipremium");

    private static AcceptanceApp App(Dictionary<string, string> files) =>
        new("Travel insurance app", "units", "backend/main.py", files, new[] { Unit }, AcceptanceRules.ReactPythonStack);

    [Fact]
    public void The_writer_sees_the_units_own_test_that_overrides_its_outside_port()
    {
        var app = App(new()
        {
            ["backend/units/calculateapipremium/app/main.py"] = "from fastapi import FastAPI\napp = FastAPI()\n",
            ["backend/units/calculateapipremium/app/api.py"] = "@router.post('/api/premiums')\ndef calc(port=Depends(get_port)): ...\n",
            ["backend/units/calculateapipremium/tests/test_util.py"] = "def test_x():\n    assert 1\n",
            ["backend/units/calculateapipremium/tests/test_api.py"] = "app.dependency_overrides[get_port] = lambda: FakePort()\n",
        });
        var block = AcceptanceWriter.PythonUnitBlock(app, Unit);
        Assert.Contains("own passing tests replace its outside calls", block);
        Assert.Contains("dependency_overrides[get_port]", block);
        Assert.DoesNotContain("def test_x", block);                   // only the file that fakes something

        var none = App(new() { ["backend/units/calculateapipremium/app/main.py"] = "app = FastAPI()\n" });
        Assert.Null(AcceptanceWriter.PythonFakingExample(none, Unit));
        Assert.DoesNotContain("own passing tests", AcceptanceWriter.PythonUnitBlock(none, Unit));
    }

    [Fact]
    public void The_run_blocks_the_network_beside_the_generated_tests()
    {
        var sources = PythonAcceptanceRunner.Sources(
            new Dictionary<string, string> { ["backend/main.py"] = "from fastapi import FastAPI\napp = FastAPI()\n" },
            new[] { new GeneratedTest("FR-001", "test_fr_001", "def test_a():\n    assert True\n", Array.Empty<AcceptanceCase>()) });
        var guard = sources[AcceptanceRules.PythonTestDir + "/conftest.py"];
        Assert.Contains("network is blocked in acceptance tests", guard);
        Assert.Contains("autouse=True", guard);
        Assert.Contains("127.0.0.1", guard);
        Assert.True(sources.ContainsKey(AcceptanceRules.PythonTestPath("test_fr_001")));
    }
}
