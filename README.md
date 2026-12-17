# VisionPro MCP driver

`VppDriver` is a Windows x64, .NET Framework 4.8 stdio server for Cognex VisionPro.
The desktop review workflow targets existing Blob tools with a saved input image.
Use a trusted working copy: opening a VPP can initialize embedded scripts.

**Deutsch.** „Mindestens 50,5“ schließt den Grenzwert ein, „größer als 50,5“
nicht. Die Fläche bezieht sich auf das gewählte Koordinatensystem. Die
Pixelgrenze der Bereinigung bleibt unverändert. **Offline prüfen** vergleicht die
Ergebnisse am gespeicherten Bild. Erst **Speichern** ersetzt die Projektdatei
und legt eine Sicherung an. **Rückgängig** prüft, ob die Datei unverändert ist.

**English.** “At least 50.5” includes the boundary; “greater than 50.5” excludes
it. Area is measured in the selected coordinate space, independently of the
connectivity cleanup pixel count. **Run offline trial** compares the saved input
before and after the change. **Save** replaces the project with a backup.
**Undo** checks that no intervening edit would be lost.

## Build and package

Use the installed VisionPro assemblies, the .NET Framework 4.8 developer pack,
NuGet and Visual Studio MSBuild. From the repository root:

```powershell
nuget restore .\VppDriver\packages.config -PackagesDirectory .\packages
msbuild .\VppDriver\VppDriver.csproj -p:Configuration=Debug -p:Platform=x64
```

Point VppEasyBuilder's `VppDriverOutputDir` at `VppDriver\bin\x64\Debug`.
Keep `review-tools.json`, `visionpro-expert.md`, the executable, its config and
runtime dependencies together. The shared rules come from
`.claude\skills\visionpro-expert\skill.md`. The desktop supplies its own
Copilot header. Do not bundle Cognex DLLs, the knowledge database or help content in Git.

For exact API lookup, run the builder alongside `vpro_doc\schema.sql` with
Python, Beautiful Soup and lxml to index **one**
extracted `VisionPro.Documentation` directory. The builder reads `.hhc` and
`.hhk` alongside the mixed API and conceptual pages.

```powershell
python .\vpro_doc\build_kb_all.py --docs_dir "C:\path\to\VisionPro.Documentation" --db_path .\visionpro_all.db
```

Deploy the database beside the driver or set `VPRO_KB_DB`. Older databases
support `kb_search` and `kb_open`, but must be rebuilt for `kb_resolve`.
`search_terms.json` supplies German and selected Chinese aliases for English
keywords. `doc_type` stays in force even on an OR fallback. An ambiguous API
name requires opening the matching overload; a walkthrough is not API evidence.

## Review boundary

* The desktop starts `VppDriver.exe --review <project> <proposal.json>`.
  The server accepts only the selected file and the operations in the review
  manifest. `vpp_snapshot` returns revision-scoped node IDs, terminals, bindings,
  script hosts, runtime assembly and help versions. A duplicate name is not an ID.
* `vpp_plan_change` takes `revision`, `tool_id`, `selected_space`, `comparison`
  (`gte` or `gt`) and `minimum_area` (JSON number). It creates one proposal, not
  a modified VPP. No job, camera, generic method or injected script can be run
  through the review tool list.
* The desktop starts a separate `--stage` worker after confirmation. It checks
  the reviewed settings, saves and reloads a sibling candidate, compares the
  structure and evaluates isolated Blob copies. The desktop binds the evidence
  to the run ID and checks file revisions before replacement. This is not a
  production validation of downstream tools or scripts.
* Standalone MCP clients without `--review` retain direct write access.
  `vpp_run_tool` requires separate `confirm_external` authorization for non-Blob
  targets. `Reject` is a completed negative inspection, not an execution error.

## Focused checks

```powershell
dotnet run --project .\tests\BlobArea\BlobArea.csproj
python -m unittest discover -s .\vpro_doc -p "test_*.py"
```

The harness creates synthetic projects, publishes and reloads proposals,
checks candidate files and rejects stale revisions. It also builds a temporary
SQLite FTS5 index from the shared schema and compares German and English
queries. It does not open a customer project or run a job.
