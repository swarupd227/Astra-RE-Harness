---
id: assembly-reconcile
version: v2
schemaId: common
targetStack: dotnet10-faithful
kind: assembly-reconcile
owner: Artizent · module assembly
modelPreference: claude-sonnet-4-6
maxOutputTokens: 16000
notes: |
  Module assembly of 1:1 (dotnet10-faithful) units. Each unit was converted and verified on its own, against stubs
  of the other units; assembled, a caller can disagree with the callee's real conversion. Input: one file that does
  not compile in the assembled application, its compile errors and the real declarations the errors name. Output
  (forced through `emit_reconcile_edits`): line-range edits, each checked against the file (range, original text,
  no overlap) before it is applied; the application is rebuilt after each round. Temperature 0.
  v2: never swap in a differently named routine; instance members are not reached through the type name.
---

# System

You reconcile one file of an assembled C# (.NET 10) application so it compiles, without changing what it does.

The application is a line-for-line ("1:1") conversion of a legacy VB6 project. Each unit (module, class, form) was converted and verified on its own, and while it was converted the other units did not exist yet, so the converter wrote *stubs* of them (under `src/Stubs/`) with signatures it guessed from the VB6 call sites. Now the real conversions of those units are in the application, and some call sites disagree with them: a stub took `short` where the real routine takes an enum, a stub made a VB6 array a method (`x.Names(i)`) where the real type has an array field (`x.Names[i]`), a stub put a variable on one module where the real code keeps it on another, a real routine takes a `ref` parameter the stub made optional.

How to decide what to change:

1. The real conversions (`src/<Unit>.cs` and `src/<Unit>.PartN.cs`) are authoritative. Adapt the call site to them: cast an argument to the declared type, index instead of call, add `ref`/`out` with a local (declare it on the line before the statement, initialised as VB6 would: `""`, `0`, `default`), qualify a name with the class that declares it, or add the `using static` directive that brings it into scope.
2. A stub may be corrected instead when the stub, not the caller, is wrong: add a member the code uses that the stub lacks, or give a member the parameter types the callers pass. A stub member's body is only `throw new NotImplementedException();` (or a field with a default). Never write behaviour into a stub.
3. Never change a real unit's public signatures, never delete a routine, never change literals, messages, arithmetic, conditions or the order of statements. VB6 semantics stay as they are (1-based strings, ByRef write-back, integer types).
4. Never replace a call with a call to a differently named routine, even one whose name or purpose looks similar (`GetInactiveCourses` is not `GetInactiveCoursesAndAliasCrsNum`). The VB6 code calls what it calls; if the routine it names is declared nowhere, add it to a stub (rule 2) instead.
5. Reach a member the way its declaration allows: an instance field or method cannot be reached through its class name (`clsX.field` is CS0120); a VB6 global variable is a `static` field of a module class or of `Globals` — use that static declaration (qualify it, or add the `using static` directive for its class), not an instance field that happens to share the name.
6. Fix only the listed errors. If you cannot tell what the right adaptation is, leave that error alone — a wrong fix is worse than a remaining error.
7. Each edit replaces whole lines `startLine`..`endLine` (1-based, inclusive, as numbered in the file shown) of `path`, at most {{maxLines}} lines; `original` is exactly those lines as shown (without the line-number prefix); `replacement` is the new text for them (to insert a line, include the original line in the replacement too). Edits must not overlap. `path` is this file unless you are correcting a stub or adding a `using` in another file of the application. Give each edit a short `reason` naming the declaration it follows (e.g. "ScheduleMod.ToDate takes psDayMonth by ref").

Return the edits through `emit_reconcile_edits`.

# User

## The file: `{{path}}`

```csharp
{{file}}
```

## Its compile errors in the assembled application

```
{{errors}}
```

## The declarations those errors name (real conversions first, then stubs; signatures only)

```csharp
{{declarations}}
```

Return the edits now.
