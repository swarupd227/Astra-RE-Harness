using System.Text.Json;
using Astra.Api.Assembly;
using Xunit;

namespace Astra.Api.Tests;

/// <summary>Many React + Python packages become one application: units side by side, screens from the call graph.</summary>
public class ReactPythonAssemblerTests
{
    private static UnitPackage Unit(string name, string route, bool frontend = true, string pins = "fastapi==0.115.5\npytest==9.0.3\n")
    {
        var files = new Dictionary<string, string>
        {
            ["backend/requirements.txt"] = pins,
            ["backend/pytest.ini"] = "[pytest]\ntestpaths = tests\n",
            ["backend/app/__init__.py"] = "",
            ["backend/app/api.py"] = $"from fastapi import APIRouter\nfrom app.service import calc\nrouter = APIRouter(prefix=\"{route}\")\n",
            ["backend/app/service.py"] = "def calc():\n    return 1\n",
            ["backend/app/main.py"] = "from fastapi import FastAPI\nfrom app.api import router\napp = FastAPI()\napp.include_router(router)\n",
            ["backend/tests/__init__.py"] = "",
            ["backend/tests/test_api.py"] = "from app.main import app\nimport app.service\n\ndef test_x(monkeypatch):\n    monkeypatch.setattr(\"app.service.calc\", lambda: 2)\n",
        };
        if (frontend)
        {
            files["frontend/package.json"] = """{"name":"x","dependencies":{"react":"18.3.1"},"devDependencies":{"vite":"6.4.4","jest":"29.7.0"}}""";
            files["frontend/tsconfig.json"] = "{}";
            files["frontend/src/main.tsx"] = "import { App } from './App';";
            files["frontend/src/App.tsx"] = "export function App() { return null; }";
            files["frontend/src/api.ts"] = $"const BASE = '{"/api" + route[4..]}';\nexport const f = () => fetch(`/api/x`);";
            files["frontend/src/styles.css"] = "body{}";
        }
        return new UnitPackage(Guid.NewGuid(), name, $"Book.xlsm/{name}.bas", Guid.NewGuid(), files);
    }

    [Fact]
    public void Units_sit_side_by_side_with_their_imports_rewritten_and_each_mounted_under_its_own_prefix()
    {
        var a = Unit("CalculateApiPremium", "/api/premium");
        var b = Unit("JsonString", "/api/premium", pins: "fastapi==0.115.6\npytest==9.0.3\n");
        var m = new ReactPythonAssembler().Assemble(new[] { a, b }, new AssemblyOptions("Travel rater", EntryUnits: new HashSet<Guid> { a.UnitId }));

        var api = m.Files["backend/units/calculateapipremium/app/api.py"];
        Assert.Contains("from units.calculateapipremium.app.service import calc", api);
        var test = m.Files["backend/units/jsonstring/tests/test_api.py"];
        Assert.Contains("from units.jsonstring.app.main import app", test);
        Assert.Contains("import units.jsonstring.app.service", test);
        Assert.Contains("\"units.jsonstring.app.service.calc\"", test);                // a monkeypatch target string
        var main = m.Files["backend/main.py"];
        Assert.Contains("app.mount(\"/u/calculateapipremium\", calculateapipremium_app)", main);
        Assert.Contains("app.mount(\"/u/jsonstring\", jsonstring_app)", main);          // same route prefix, no collision
        Assert.Contains("fastapi==0.115.6", m.Files["backend/requirements.txt"]);       // the higher pin
        Assert.Contains(m.Report.Conflicts, c => c.Name == "fastapi");
        Assert.Equal("[pytest]\ntestpaths = units\npythonpath = .\naddopts = -q\n", m.Files["backend/pytest.ini"]);
        Assert.True(m.Files.ContainsKey("backend/units/__init__.py") && m.Files.ContainsKey("backend/units/jsonstring/__init__.py"));
    }

    [Fact]
    public void Only_the_routines_nothing_calls_get_a_screen_and_their_api_urls_point_at_their_mount()
    {
        var entry = Unit("CalculateApiPremium", "/api/premium");
        var helper = Unit("JsonString", "/api/json");
        var m = new ReactPythonAssembler().Assemble(new[] { entry, helper }, new AssemblyOptions("Travel rater", EntryUnits: new HashSet<Guid> { entry.UnitId }));

        Assert.True(m.Files.ContainsKey("frontend/src/units/calculateapipremium/App.tsx"));
        Assert.DoesNotContain(m.Files.Keys, k => k.StartsWith("frontend/src/units/jsonstring/"));
        Assert.DoesNotContain(m.Files.Keys, k => k.EndsWith("units/calculateapipremium/main.tsx"));
        var apiTs = m.Files["frontend/src/units/calculateapipremium/api.ts"];
        Assert.Contains("'/u/calculateapipremium/api/premium'", apiTs);
        Assert.Contains("`/u/calculateapipremium/api/x`", apiTs);
        var app = m.Files["frontend/src/App.tsx"];
        Assert.Contains("import * as Unit0 from './units/calculateapipremium/App';", app);
        Assert.DoesNotContain("jsonstring", app);
        Assert.Contains("'/u'", m.Files["frontend/vite.config.ts"]);
        Assert.Contains(m.Report.Notes, n => n.Contains("JsonString") && n.Contains("no screen"));
        using var pkg = JsonDocument.Parse(m.Files["frontend/package.json"]);
        Assert.Equal("travel-rater", pkg.RootElement.GetProperty("name").GetString());
    }

    [Fact]
    public void The_page_is_titled_with_the_application_name_not_its_first_unit()
    {
        var u = Unit("Macro1", "/api/nav");
        var files = new Dictionary<string, string>(u.Files) { ["frontend/index.html"] = "<html><head><title>Macro1 — Navigate</title></head><body></body></html>" };
        var a = u with { Files = files };
        var m = new ReactPythonAssembler().Assemble(new[] { a }, new AssemblyOptions("Travel insurance app (15 routines)"));
        Assert.Contains("<title>Travel insurance app (15 routines)</title>", m.Files["frontend/index.html"]);
        Assert.DoesNotContain("Macro1", m.Files["frontend/index.html"]);
    }

    [Fact]
    public void Without_a_call_graph_every_unit_is_a_screen_and_names_stay_unique()
    {
        var m = new ReactPythonAssembler().Assemble(new[] { Unit("Q", "/api/q"), Unit("Q", "/api/q2") }, new AssemblyOptions("M"));
        Assert.True(m.Files.ContainsKey("backend/units/q/app/api.py"));
        Assert.True(m.Files.ContainsKey("backend/units/q_2/app/api.py"));
        Assert.Contains("./units/q_2/App", m.Files["frontend/src/App.tsx"]);
        Assert.Same(ModuleAssemblers.For("react-python")?.GetType(), typeof(ReactPythonAssembler));
    }

    /// <summary>Local only: assembles every package.json manifest ({files:[{path,content}], name}) in ASTRA_RP_UNITS into ASTRA_RP_UNITS/assembled.</summary>
    [Fact]
    public void Local_assembly_of_real_packages()
    {
        var dir = Environment.GetEnvironmentVariable("ASTRA_RP_UNITS");
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return;
        var units = new List<UnitPackage>();
        var entries = new HashSet<Guid>();
        var entryNames = (Environment.GetEnvironmentVariable("ASTRA_RP_ENTRIES") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries);
        foreach (var f in Directory.EnumerateFiles(dir, "*.json").OrderBy(f => f, StringComparer.Ordinal))
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(f));
            var name = doc.RootElement.GetProperty("name").GetString()!;
            var files = doc.RootElement.GetProperty("files").EnumerateArray().ToDictionary(x => x.GetProperty("path").GetString()!, x => x.GetProperty("content").GetString() ?? "");
            var u = new UnitPackage(Guid.NewGuid(), name, name, Guid.NewGuid(), files);
            units.Add(u);
            if (entryNames.Contains(name)) entries.Add(u.UnitId);
        }
        var m = new ReactPythonAssembler().Assemble(units, new AssemblyOptions("Travel rater", EntryUnits: entries.Count > 0 ? entries : null));
        var outDir = Path.Combine(dir, "assembled");
        foreach (var (path, content) in m.Files)
        {
            var abs = Path.Combine(outDir, path);
            Directory.CreateDirectory(Path.GetDirectoryName(abs)!);
            File.WriteAllText(abs, content);
        }
    }
}
