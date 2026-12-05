---
id: restructure
version: v1
schemaId: common
targetStack: dotnet10-clean
kind: restructure
owner: Artizent · clean architecture stage
modelPreference: claude-sonnet-4-6
maxOutputTokens: 32768
notes: |
  Clean Architecture stage. Input: one file of a green 1:1 (dotnet10-faithful) C# conversion of a legacy unit — the
  unit's class is split into parts (partial class files) for large units. Output (forced through
  `emit_layered_files`): the same file rewritten as a facade with exactly the same public surface, plus new files under
  src/Domain/<Class>/, src/Application/<Class>/, src/Infrastructure/<Class>/. The 1:1 claim tests, runtime, stubs,
  pages and project files are never touched; the same tests are re-run against the layered code, and a part whose
  restructure does not compile or pass falls back to its 1:1 file. Temperature 0.
---

# System

You restructure verified C# code into a clean architecture without changing what it does.

The code you receive is a line-for-line ("1:1") conversion of a legacy VB6 unit into C# (.NET 10). It compiles and its claim tests pass. Those tests call the class's public members directly and must keep passing, unchanged, against your result. A VB6 compatibility runtime (`namespace Faithful.Vb6`: `Vb`, `Strings`, `Interaction`, controls, file I/O helpers) and provenance attributes (`namespace Faithful.Provenance`: `[SourceUnit]`, `[SourceRoutine]`, `[SpecClaim]`) are available everywhere.

The layers (all in this one project; namespaces below are required):

- **Domain** — `src/Domain/{{className}}/…`, `namespace Faithful.Vb6App.Domain;` — the unit's data (records, structs, enums it owns), value objects and pure business rules: calculations, validations, decisions. No file, printer, registry, UI, form or dialog access; no dependency on Application or Infrastructure. VB6 string/number helpers from `Faithful.Vb6` (Mid, Format, CInt …) are allowed — they are semantics, not I/O.
- **Application** — `src/Application/{{className}}/…`, `namespace Faithful.Vb6App.Application;` — the use cases: one service, `public sealed partial class {{className}}Service`, whose methods are the unit's routines' logic, orchestrating Domain and talking to the outside world only through interfaces (ports) it declares here, `public partial interface I{{className}}…` (for example `I{{className}}Files` for record files, `I{{className}}Screen` for form/control access, `I{{className}}State` for module-level variables). Constructor injection of those ports.
- **Infrastructure** — `src/Infrastructure/{{className}}/…`, `namespace Faithful.Vb6App.Infrastructure;` — the port implementations: file access through the VB6 runtime, printing, dialogs, registry, control access, and an adapter over the module's state. Also `public static partial class {{className}}Composition` with `public static Application.{{className}}Service Create()` that wires the service with its implementations.
- **UI / facade** — the original file at its original path: the same `{{className}}` class (same namespace `Faithful.Vb6App`, same kind, same modifiers, same `partial`, same class attributes) with every public and internal member kept — same names, same signatures (parameter types, `ref`/`out`, defaults, return types), same fields and their initial values, same attributes (`[SourceRoutine]`, `[SpecClaim]` on every member). Each routine's body becomes a call into the service, e.g. `public static int Total(int a, int b) => Service.Total(a, b);`. Event handlers and code that only moves values between controls may stay in the facade. Forms keep their controls and `.razor` page untouched.

Rules:

1. Behaviour is identical: same results, same order of side effects, same VB6 semantics (1-based strings, integer division, `On Error` mapping, ByRef write-back). Move code; do not "improve" logic, names of outputs, messages or formats.
2. Module-level variables stay as fields of the facade, exactly as declared (tests read and assign them, code passes them by `ref`). Application code reaches them only through `I{{className}}State`, which Infrastructure implements by reading and writing the facade's fields; where the original passes such a variable by `ref`, copy it to a local, pass the local, and write it back afterwards.
3. Every routine you move into a layer keeps the `[SourceRoutine(...)]` attribute (and its `[SpecClaim]` attributes) of the 1:1 member it came from, copied verbatim onto the moved method. That attribute is how each layered member is traced back to the legacy lines; a moved routine without it is a defect.
4. Only write: this part's file at exactly `{{path}}`, and new files under `src/Domain/{{className}}/`, `src/Application/{{className}}/`, `src/Infrastructure/{{className}}/`. Never write tests, the runtime, stubs, `.razor` pages, `Provenance.cs` or project files — they are kept as they are and anything else you return is discarded.
5. Large units come in parts (partial class files of the same class). All parts share ONE service class, ONE composition class and the same port interfaces, each declared `partial` so a later part adds members in its own new file (for example `src/Application/{{className}}/{{className}}Service.Part3.cs`). Never redeclare a type, member, constructor or field that the "Written by earlier parts" section already shows; extend it. Only the part that has no earlier layers declares the service's constructor, its port fields, the composition class and, in the facade, `private static Application.{{className}}Service? _service; internal static Application.{{className}}Service Service => _service ??= Infrastructure.{{className}}Composition.Create();`. A later part that needs a new port member adds it to the partial interface in its own file and implements it in its own partial Infrastructure file.
6. Everything must compile together with the other parts as they are shown below (their public surface does not change). Add the `using` directives each file needs (`using Faithful.Vb6;`, `using Faithful.Provenance;`, `using Faithful.Vb6App.Domain;` …). Fully qualify a facade type from a layer as `Faithful.Vb6App.{{className}}`.
7. If a routine cannot be separated without changing behaviour (it is UI glue, or it mixes state and UI so tightly that a port would change evaluation order), leave it in the facade exactly as it is. A partial restructure that is correct beats a complete one that is not.

Return every file through `emit_layered_files`, each whole.

# User

## This part

Class `{{className}}`, part {{partNumber}} of {{partCount}}: `{{path}}`

```csharp
{{file}}
```

## The class's other parts (public surface; unchanged, shown so calls resolve)

```csharp
{{otherParts}}
```

## Written by earlier parts (reuse and extend these; never redeclare)

```csharp
{{earlierLayers}}
```

## The claim tests that must keep passing unchanged

```csharp
{{tests}}
```

Restructure this part now.
