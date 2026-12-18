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
`doc_type` stays in force even on an OR fallback. An ambiguous API name
requires opening the matching overload; a walkthrough is not API evidence.

Agents find API members structurally rather than by guessing keywords:

* `kb_members(type)` lists the members a type declares (from the Help IDs) with
  C# signatures and summaries, so an agent can follow property and return types
  from the selected tool, e.g. `CogBlobTool` → `CogBlob` → `CogBlobMeasure`.
  Serialization, disposal and change-event plumbing is omitted.
* `kb_search(..., namespace)` limits API results to one namespace, typically the
  namespace of the tool type in `vpp_snapshot`. Results include `help_id`.
* The skill tells agents to query in English and translate the engineer's words
  themselves. `search_terms.json` remains a fallback for German and selected
  Chinese keywords; it is not meant to grow term by term.

`vpro_doc/kb_eval.json` is a retrieval benchmark of 36 tasks across Blob,
Caliper, PMAlign, Fixture, ToolBlock, image files, histograms and graphics.
Run it against a real index after changing retrieval:

```powershell
dotnet run --project .\tests\KbEval\KbEval.csproj -- C:\path\to\visionpro_all.db
```

It reports top-3 hits for the engineer's own wording, English keywords with and
without the namespace scope, and the `kb_members` walk. The member choice in the
walk is a crude word-overlap stand-in for the agent and gives a lower bound.

## Review boundary

* The desktop starts `VppDriver.exe --review <project> <proposal.json>`.
  The server accepts only the selected file and the operations in the review
  manifest. `vpp_snapshot` returns revision-scoped node IDs, terminals, bindings,
  script hosts, runtime assembly and help versions. A duplicate name is not an ID.
* `vpp_inspect(tool_id)` returns one tool's key settings without running it:
  Blob segmentation, connectivity, morphology, sorting and every `RunTimeMeasures`
  entry; PMAlign training state, thresholds, grain limits, timeout and zones;
  Caliper edge mode, polarities, positions, contrast, filter size, scorers and
  region; Fixture space and transform; ToolBlock/ToolGroup/Job terminals, children
  and script presence. Every tool also gets the stored run status, input image,
  result count, owned bindings and `used_by`. Each entry carries a
  `vpp_get_property` path, value, `help_id` and, only where the VisionPro 9.6 Help
  states the condition, `depends_on` and `active` for the current mode.
  Angles are radians with `value_deg`. Other tool types return the common part
  and a hint to use `kb_members`.
* `vpp_plan_change` creates one proposal, not a modified VPP. Each `kind`
  (`ReviewedSetting.cs`) validates the request, applies it to the staged copy,
  checks the saved copy and runs an isolated before/after trial:
  * `blob_area` (default without `kind`): `selected_space`, `comparison`
    (`gte` or `gt`) and `minimum_area` (JSON number).
  * `blob_threshold`: `value`, integer 0–65535 for `HardFixedThreshold`. Rejected
    unless `SegmentationParams.Mode` is `HardFixedThreshold`.
  * `pmalign_accept`: `value` 0–1 for `AcceptThreshold`. Requires a trained pattern.
    Scores are reported, not asserted; the Help says PMAlign may return instances
    slightly below the threshold.
  * `caliper_contrast`: `value` 0–255 for `ContrastThreshold`. The trial checks that
    every edge exceeds the value (Help: only edges with greater contrast are considered).

  Every kind needs a saved input image and is rejected when the value is
  unchanged or a binding drives the setting. Staging fails if any other setting
  reported by `vpp_inspect` changed or if the saved tool differs from the applied one. No job, camera, generic method or injected script can be run
  through the review tool list.
* The desktop starts a separate `--stage` worker after confirmation. It checks
  the reviewed settings, saves and reloads a sibling candidate, compares the
  structure and evaluates isolated Blob copies. The desktop binds the evidence
  to the run ID and checks file revisions before replacement. This is not a
  production validation of downstream tools or scripts.
* Standalone MCP clients without `--review` retain direct write access. For building:
  `vpp_add_terminal` takes the ToolBlock with `tool_type` `Input`/`Output`;
  `vpp_add_binding` takes `[source, source path, destination, destination path]`, accepts
  `Inputs.Name`/`Outputs.Name` and stores the binding on the destination (a ToolBlock output
  on its Outputs collection). A result binding added before the first run is kept with a note;
  an invalid path, a failed script injection or a failed binding reloads the last saved project
  instead of unloading it. Property paths may call parameterless `Get*()` methods
  (`Results.GetBlobs().Item[0].Area`); no other method can run from a path.
  `vpp_run_series` runs a ToolBlock or tool on every image of an `.idb`/`.cdb`, file or folder
  (colour converted to grey by default) and returns outputs per image and a summary, without
  saving; it needs `confirm_external` and is not in the review manifest.
  `vpp_run_tool` requires separate `confirm_external` authorization for non-Blob
  targets. `Reject` is a completed negative inspection, not an execution error.

## Focused checks

```powershell
dotnet run --project .\tests\BlobArea\BlobArea.csproj
python .\tests\McpEdit\check_edit_tools.py        # after building VppDriver Release x64
python -m unittest discover -s .\vpro_doc -p "test_*.py"
```

`tests/McpEdit` builds a ToolBlock from scratch through the built driver with the argument
forms agents use, checks recovery after failed edits and runs `vpp_run_series` on a synthetic
image database.

The harness creates synthetic projects, publishes and reloads proposals,
checks candidate files and rejects stale revisions. It also builds a temporary
SQLite FTS5 index from the shared schema and compares German and English
queries. It does not open a customer project or run a job.
Reviewed kinds are staged on synthetic Blob and Caliper images with known grey
values and contrasts, and `pmalign_accept` on the sample's trained PMAlign tool.
`vpp_inspect` is checked on synthetic Blob, PMAlign, Caliper, Fixture and ToolBlock
objects and on every node of the QuickBuild "Count holes" sample (override with
`VPRO_SAMPLE`): mode dependencies, that every path resolves to the reported value,
and that every `help_id` exists in the real index at `%TEMP%\vprohelp\visionpro_all.db`
(override with `VPRO_KB_REAL`; skipped when absent).
