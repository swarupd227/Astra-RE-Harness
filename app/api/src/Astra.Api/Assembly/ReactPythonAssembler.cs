using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Astra.Api.Assembly;

/// <summary>
/// react-python: many per-unit React + Python packages become one application.
/// <list type="bullet">
/// <item>Back end: each unit's <c>backend/app</c>, <c>backend/data</c> and <c>backend/tests</c> move under
/// <c>backend/units/&lt;unit&gt;/</c>, their imports rewritten from <c>app.…</c> to <c>units.&lt;unit&gt;.app.…</c>; one
/// <c>backend/main.py</c> mounts every unit's own FastAPI application at <c>/u/&lt;unit&gt;</c> (so two units' routes can
/// never collide), and one pytest run covers every unit's tests. Requirements are merged (the higher pin wins, recorded).</item>
/// <item>Front end: one React app whose screens are the entry units — the routines nothing else in the project calls
/// (<see cref="AssemblyOptions.EntryUnits"/>, from the call graph); helpers stay code with no screen of their own. Each
/// screen's sources move under <c>frontend/src/units/&lt;unit&gt;/</c> with their <c>/api</c> URLs pointed at their unit's
/// mount, and a generated <c>App.tsx</c> lets the user switch between them.</item>
/// </list>
/// Deterministic and pure, like the other assemblers.
/// </summary>
public sealed class ReactPythonAssembler : IModuleAssembler
{
    public string TargetStack => "react-python";

    private static readonly Regex FromApp = new(@"(?m)^(?<i>[ \t]*)from[ \t]+(?<m>app|tests)(?<rest>(\.[\w.]+)?[ \t]+import\b)", RegexOptions.Compiled);
    private static readonly Regex ImportApp = new(@"(?m)^(?<i>[ \t]*)import[ \t]+(?<m>app|tests)\.", RegexOptions.Compiled);
    private static readonly Regex QuotedApp = new(@"(?<q>['""])(?<m>app|tests)\.", RegexOptions.Compiled);
    private static readonly Regex ApiUrl = new(@"(?<q>['""`])/api(?=[/'""`?$])", RegexOptions.Compiled);
    private static readonly Regex PageTitle = new(@"<title>[\s\S]*?</title>", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex Requirement = new(@"^\s*(?<name>[A-Za-z0-9_.\-\[\]]+)\s*(?<op>==|>=|~=)?\s*(?<ver>[^\s;#]*)", RegexOptions.Compiled);

    public AssembledModule Assemble(IReadOnlyList<UnitPackage> units, AssemblyOptions options)
    {
        var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var conflicts = new List<AssemblyConflict>();
        var shared = new List<SharedItem>();
        var notes = new List<string>();
        var assembled = new List<AssembledUnit>();
        var slug = ModuleAssemblers.Slug(options.ModuleName);

        // One python identifier per unit, unique and stable in the units' own order.
        var names = new Dictionary<Guid, string>();
        var taken = new HashSet<string>(StringComparer.Ordinal);
        foreach (var u in units)
        {
            var baseName = Regex.Replace(ModuleAssemblers.Slug(u.UnitName), "-", "_");
            if (baseName.Length == 0 || !char.IsLetter(baseName[0])) baseName = "u_" + baseName;
            var n = baseName; var i = 2;
            while (!taken.Add(n)) n = $"{baseName}_{i++}";
            names[u.UnitId] = n;
        }

        // ── back end ──
        var requirements = new List<(string Unit, string Text)>();
        var mounted = new List<(string Name, string Title)>();
        foreach (var u in units)
        {
            var n = names[u.UnitId];
            var count = 0;
            foreach (var (path, content) in u.Files)
            {
                if (!path.StartsWith("backend/", StringComparison.Ordinal)) continue;
                var rel = path["backend/".Length..];
                if (rel == "requirements.txt") { requirements.Add((u.UnitName, content)); continue; }
                if (rel == "pytest.ini" || rel.StartsWith(".", StringComparison.Ordinal)) continue;
                var text = rel.EndsWith(".py", StringComparison.Ordinal) ? RewritePython(content, n) : content;
                files[$"backend/units/{n}/{rel}"] = text;
                count++;
            }
            if (u.Files.ContainsKey("backend/app/main.py")) mounted.Add((n, u.UnitName));
            else notes.Add($"{u.UnitName} has no backend/app/main.py, so its routes are not mounted (its code and tests are still in the application).");
            files[$"backend/units/{n}/__init__.py"] = "";
            assembled.Add(new AssembledUnit(u.UnitId, u.UnitName, u.SourcePath, u.ScaffoldId, $"units.{n}", count));
        }
        files["backend/units/__init__.py"] = "";
        // The server to run it with, and app.main for whatever serves a single package that way (the preview runner).
        requirements.Add(("(assembly)", "uvicorn==0.32.1\n"));
        files["backend/app/__init__.py"] = "";
        files["backend/app/main.py"] = "\"\"\"The assembled application under the name a single package uses (app.main:app), for runners that expect it.\"\"\"\nfrom main import app  # noqa: F401\n";
        files["backend/requirements.txt"] = MergeRequirements(requirements, conflicts);
        files["backend/pytest.ini"] = "[pytest]\ntestpaths = units\npythonpath = .\naddopts = -q\n";
        files["backend/main.py"] = MainPy(options.ModuleName, mounted);

        // ── front end: the entry units' screens ──
        var entries = units.Where(u => options.EntryUnits is null || options.EntryUnits.Contains(u.UnitId)).ToList();
        if (entries.Count == 0) { entries = units.ToList(); notes.Add("No unit is an entry point by the call graph, so every unit gets a screen."); }
        var withFrontend = entries.Where(u => u.Files.Keys.Any(k => k.StartsWith("frontend/src/", StringComparison.Ordinal))).ToList();
        var screens = new List<(string Name, string Title)>();
        var packages = new List<(string Unit, string Json)>();
        foreach (var u in withFrontend)
        {
            var n = names[u.UnitId];
            if (u.Files.TryGetValue("frontend/package.json", out var pj)) packages.Add((u.UnitName, pj));
            foreach (var (path, content) in u.Files)
            {
                if (!path.StartsWith("frontend/src/", StringComparison.Ordinal)) continue;
                var rel = path["frontend/src/".Length..];
                if (rel is "main.tsx" or "main.ts") continue;
                var text = rel.EndsWith(".ts", StringComparison.Ordinal) || rel.EndsWith(".tsx", StringComparison.Ordinal)
                    ? ApiUrl.Replace(content, m => $"{m.Groups["q"].Value}/u/{n}/api") : content;
                files[$"frontend/src/units/{n}/{rel}"] = text;
            }
            screens.Add((n, u.UnitName));
        }
        var helpers = units.Count - entries.Count;
        if (helpers > 0)
            notes.Add($"{helpers} unit(s) are called by other units, so they are code in the application with no screen of their own: " +
                      string.Join(", ", units.Where(u => !entries.Contains(u)).Select(u => u.UnitName)) + ".");

        var first = withFrontend.FirstOrDefault() ?? units.FirstOrDefault(u => u.Files.ContainsKey("frontend/package.json"));
        if (first is not null)
        {
            foreach (var f in new[] { "frontend/tsconfig.json", "frontend/jest.config.cjs", "frontend/index.html" })
                if (first.Files.TryGetValue(f, out var c)) files[f] = c;
            // The page is the application, not its first unit: the browser tab names the application.
            if (files.TryGetValue("frontend/index.html", out var index))
                files["frontend/index.html"] = PageTitle.Replace(index, $"<title>{System.Net.WebUtility.HtmlEncode(options.ModuleName)}</title>", 1);
            files["frontend/package.json"] = MergePackageJson(packages.Count > 0 ? packages : new() { (first.UnitName, first.Files["frontend/package.json"]) }, slug, options.ModuleName, conflicts);
            if (first.Files.TryGetValue("frontend/src/styles.css", out var css)) files["frontend/src/styles.css"] = css;
            files["frontend/vite.config.ts"] =
                "import { defineConfig } from 'vite';\nimport react from '@vitejs/plugin-react';\n\n" +
                "// The API runs on :8000 (uvicorn main:app); each unit is mounted at /u/<unit>.\n" +
                "export default defineConfig({\n  plugins: [react()],\n  server: { proxy: { '/u': 'http://localhost:8000' } },\n});\n";
            files["frontend/src/main.tsx"] =
                "import { StrictMode } from 'react';\nimport { createRoot } from 'react-dom/client';\nimport { App } from './App';\nimport './styles.css';\n\n" +
                "createRoot(document.getElementById('root')!).render(\n  <StrictMode>\n    <App />\n  </StrictMode>,\n);\n";
            files["frontend/src/App.tsx"] = AppTsx(options.ModuleName, screens);
        }
        files["ASSEMBLY.md"] = Readme(options.ModuleName, assembled, screens, notes, conflicts);

        var report = new AssemblyReport(slug, "units", "backend/main.py", assembled, shared, conflicts, notes);
        return new AssembledModule(files, report);
    }

    internal static string RewritePython(string text, string unit)
    {
        text = FromApp.Replace(text, m => $"{m.Groups["i"].Value}from units.{unit}.{m.Groups["m"].Value}{m.Groups["rest"].Value}");
        text = ImportApp.Replace(text, m => $"{m.Groups["i"].Value}import units.{unit}.{m.Groups["m"].Value}.");
        return QuotedApp.Replace(text, m => $"{m.Groups["q"].Value}units.{unit}.{m.Groups["m"].Value}.");
    }

    internal static string MergeRequirements(IReadOnlyList<(string Unit, string Text)> files, List<AssemblyConflict> conflicts)
    {
        var chosen = new SortedDictionary<string, (string Line, string Version, string Unit)>(StringComparer.OrdinalIgnoreCase);
        foreach (var (unit, text) in files)
            foreach (var raw in text.Split('\n'))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith('#')) continue;
                var m = Requirement.Match(line);
                if (!m.Success) continue;
                var name = m.Groups["name"].Value;
                var ver = m.Groups["ver"].Value;
                if (!chosen.TryGetValue(name, out var have)) { chosen[name] = (line, ver, unit); continue; }
                if (have.Version == ver) continue;
                var keep = Newer(ver, have.Version) ? (line, ver, unit) : have;
                conflicts.Add(new AssemblyConflict("requirement", name, $"{have.Unit} pins {have.Version}, {unit} pins {ver}; the application uses {keep.Item2}.", new[] { have.Unit, unit }));
                chosen[name] = keep;
            }
        return string.Join("\n", chosen.Values.Select(v => v.Line)) + "\n";
    }

    internal static string MergePackageJson(IReadOnlyList<(string Unit, string Json)> files, string slug, string moduleName, List<AssemblyConflict> conflicts)
    {
        var root = JsonNode.Parse(files[0].Json)!.AsObject();
        root["name"] = slug;
        root["description"] = $"{moduleName}: one React app over the assembled units.";
        foreach (var section in new[] { "dependencies", "devDependencies" })
        {
            var merged = new SortedDictionary<string, (string Version, string Unit)>(StringComparer.Ordinal);
            foreach (var (unit, json) in files)
                if (JsonNode.Parse(json)?[section] is JsonObject deps)
                    foreach (var (name, v) in deps)
                    {
                        var ver = v?.ToString() ?? "";
                        if (!merged.TryGetValue(name, out var have)) { merged[name] = (ver, unit); continue; }
                        if (have.Version == ver) continue;
                        var keep = Newer(ver.TrimStart('^', '~'), have.Version.TrimStart('^', '~')) ? (ver, unit) : have;
                        conflicts.Add(new AssemblyConflict("npm", name, $"{have.Unit} pins {have.Version}, {unit} pins {ver}; the application uses {keep.Item1}.", new[] { have.Unit, unit }));
                        merged[name] = keep;
                    }
            if (merged.Count > 0) root[section] = new JsonObject(merged.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)JsonValue.Create(kv.Value.Version))));
        }
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n";
    }

    private static bool Newer(string a, string b) =>
        Version.TryParse(Pad(a), out var va) && Version.TryParse(Pad(b), out var vb) ? va > vb : string.CompareOrdinal(a, b) > 0;

    private static string Pad(string v)
    {
        var core = Regex.Match(v, @"^\d+(\.\d+){0,3}").Value;
        return core.Length == 0 ? "0" : core.Contains('.') ? core : core + ".0";
    }

    private static string MainPy(string moduleName, IReadOnlyList<(string Name, string Title)> mounted)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"\"\"\"{moduleName}: every unit's FastAPI application, mounted at /u/<unit>. Run with: uvicorn main:app\"\"\"");
        sb.AppendLine("from __future__ import annotations").AppendLine();
        sb.AppendLine("from fastapi import FastAPI");
        sb.AppendLine("from fastapi.middleware.cors import CORSMiddleware").AppendLine();
        foreach (var (n, _) in mounted) sb.AppendLine($"from units.{n}.app.main import app as {n}_app");
        sb.AppendLine().AppendLine($"app = FastAPI(title={JsonSerializer.Serialize(moduleName)})");
        sb.AppendLine("app.add_middleware(CORSMiddleware, allow_origins=[\"http://localhost:5173\"], allow_methods=[\"*\"], allow_headers=[\"*\"])");
        sb.AppendLine().AppendLine("UNITS = {");
        foreach (var (n, t) in mounted) sb.AppendLine($"    {JsonSerializer.Serialize(n)}: {JsonSerializer.Serialize(t)},");
        sb.AppendLine("}").AppendLine().AppendLine();
        sb.AppendLine("@app.get(\"/u\")");
        sb.AppendLine("def units() -> dict:");
        sb.AppendLine("    \"\"\"The units this application serves and where.\"\"\"");
        sb.AppendLine("    return {name: f\"/u/{name}\" for name in UNITS}").AppendLine().AppendLine();
        foreach (var (n, _) in mounted) sb.AppendLine($"app.mount(\"/u/{n}\", {n}_app)");
        return sb.ToString();
    }

    private static string AppTsx(string moduleName, IReadOnlyList<(string Name, string Title)> screens)
    {
        var sb = new StringBuilder();
        sb.AppendLine("import { useState, type ComponentType } from 'react';");
        for (var i = 0; i < screens.Count; i++) sb.AppendLine($"import * as Unit{i} from './units/{screens[i].Name}/App';");
        sb.AppendLine();
        sb.AppendLine("type Screen = { key: string; title: string; Component: ComponentType };");
        sb.AppendLine("const pick = (m: unknown): ComponentType => {");
        sb.AppendLine("  const mod = m as { App?: ComponentType; default?: ComponentType };");
        sb.AppendLine("  return mod.App ?? mod.default ?? (() => null);");
        sb.AppendLine("};").AppendLine();
        sb.AppendLine("/** The routines a user starts (nothing else in the project calls them), one screen each. */");
        sb.AppendLine("const SCREENS: Screen[] = [");
        for (var i = 0; i < screens.Count; i++)
            sb.AppendLine($"  {{ key: {JsonSerializer.Serialize(screens[i].Name)}, title: {JsonSerializer.Serialize(screens[i].Title)}, Component: pick(Unit{i}) }},");
        sb.AppendLine("];").AppendLine();
        sb.AppendLine("export function App() {");
        sb.AppendLine("  const [current, setCurrent] = useState(SCREENS[0]?.key ?? '');");
        sb.AppendLine("  const screen = SCREENS.find((s) => s.key === current) ?? SCREENS[0];");
        sb.AppendLine("  if (!screen) return null;");
        sb.AppendLine("  const Current = screen.Component;");
        sb.AppendLine("  return (");
        sb.AppendLine("    <div>");
        sb.AppendLine($"      <header className=\"page\"><strong>{System.Net.WebUtility.HtmlEncode(moduleName)}</strong>");
        sb.AppendLine("        {SCREENS.length > 1 && (");
        sb.AppendLine("          <nav aria-label=\"Screens\">");
        sb.AppendLine("            {SCREENS.map((s) => (");
        sb.AppendLine("              <button key={s.key} type=\"button\" aria-pressed={s.key === screen.key} onClick={() => setCurrent(s.key)}>{s.title}</button>");
        sb.AppendLine("            ))}");
        sb.AppendLine("          </nav>");
        sb.AppendLine("        )}");
        sb.AppendLine("      </header>");
        sb.AppendLine("      <Current />");
        sb.AppendLine("    </div>");
        sb.AppendLine("  );");
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static string Readme(string moduleName, IReadOnlyList<AssembledUnit> units, IReadOnlyList<(string Name, string Title)> screens,
        IReadOnlyList<string> notes, IReadOnlyList<AssemblyConflict> conflicts)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# {moduleName}").AppendLine();
        sb.AppendLine($"One React + Python application assembled from {units.Count} code units.").AppendLine();
        sb.AppendLine("- Back end: `cd backend && pip install -r requirements.txt && uvicorn main:app` — each unit is mounted at `/u/<unit>`; `pytest` runs every unit's tests.");
        sb.AppendLine("- Front end: `cd frontend && npm install && npm run dev` — one screen per entry routine.").AppendLine();
        sb.AppendLine("## Screens (routines nothing else calls)");
        foreach (var (n, t) in screens) sb.AppendLine($"- {t} — `frontend/src/units/{n}/`, API at `/u/{n}`");
        sb.AppendLine().AppendLine("## Units");
        foreach (var u in units) sb.AppendLine($"- {u.UnitName} ({u.SourcePath}) → `backend/{u.Package.Replace('.', '/')}/`");
        if (conflicts.Count > 0)
        {
            sb.AppendLine().AppendLine("## Version disagreements");
            foreach (var c in conflicts) sb.AppendLine($"- {c.Kind} `{c.Name}`: {c.Detail}");
        }
        if (notes.Count > 0)
        {
            sb.AppendLine().AppendLine("## Notes");
            foreach (var n in notes) sb.AppendLine($"- {n}");
        }
        return sb.ToString();
    }
}
