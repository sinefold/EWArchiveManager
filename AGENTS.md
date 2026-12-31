# AGENTS.md

Guidance for AI coding agents working in this repository.

## Project overview

Tooling that manages EastWest sample mic-position folders: microphones that
are not needed day-to-day are moved from the sample library drives
(`F:\Libraries\EW`, `G:\Libraries\EW`) to an archive drive (`E:\EWArchive`).
Mics live either next to the instrument ("on SSD") or are mirrored under
`E:\EWArchive\<Library>\<samples folder>\...` (full relative path preserved).

| Path | What |
|---|---|
| `EWArchiveGui\Program.cs` | Primary: .NET 10 WinForms app, published as `EWArchiveManager.exe` |
| `EWArchiveManager.ps1` | Legacy: PowerShell 7 console pipeline (older, policy-era logic; not the source of truth) |

The WinForms app reads its files from its own directory:

- `EWArchiveConfig.json` — user-editable: `mainRoots`, `archiveRoot`,
  `excludedLibs`. Editable via the GUI **Settings...** dialog (paths,
  archive root with browse, excluded libraries). No mic retain policy
  exists anymore: ticks always reflect where files are on disk, and the
  user changes them explicitly.
- `EWArchiveState.json` — record of deliberate tick changes made during a
  session. Ticks are NOT seeded from it on startup (disk truth wins).
- `Logs\execute_*.log` — one file per executed plan, plus
  `Logs\last_scan_summary.txt` for debuggability.

## Domain rules

- Mic codes: `Cl` Close, `Ma` Main, `Md` Mid, `Sr` Surround, `Vt` Vintage,
  `vCl` Vintage Close, `vMd` Vintage Mid, `Stg` Stage, `Hf` HiFi, `Rb` Ribbon,
  `Off` Offstage.
- Mic folders match when any whitespace- or underscore-separated token of the
  folder name equals a mic code, case-sensitively (`HB Cl 1FH`, `2Tb_Cl`,
  `Cl BST` are all valid).
- Instruments are directories holding >= 3 children with *distinct* mic codes;
  do not descend into their mic folders (technique subfolders like
  `3Bn_Cl_StacLng` reuse prefixes).
- Scanning walks BOTH main roots and the archive mirror
  (`E:\EWArchive\<Library>\...`), merging by `Lib|instrumentRel|micFolder`.
  The archive pass uses a relaxed detector (>= 1 mic child), because archive
  trees usually contain a single leftover mic folder per instrument.
  All mirror paths must include the samples-folder segment
  (`E:\EWArchive\<Lib>\<samples leaf>\<rel>\<mic folder>`).
- A plan item's From/To are derived from the union of what exists and the
  mirror formula; never pass an empty target to robocopy (verify non-empty).
- Duplicate libraries (installed on more than one main root) are flagged only;
  all moves are disabled for them.
- A move is robocopy `/E` (never `/MOVE`), then verify destination file-count
  and byte total against the pre-move expectation (1 MB tolerance), and only
  then delete the source and prune now-empty parent directories. On verify
  failure the source must remain untouched.
- Stats columns (SSD / Archive: mic count + GB) are computed on a background
  thread (`KickStats`) and repaint via `BeginInvoke`.

## GUI structure (WinForms)

- `MainForm` — grid: libraries in rows, one three-state checkbox column per
  mic code (painted directly from live data via `CheckBoxRenderer` through
  `GridLibs_CellPainting`; absent mic codes render as a grey dash). Detail
  panel lists per-instrument rows of the selected library + code with tick
  checkboxes. Buttons: Scan, Save state, Plan & Execute..., Settings.
- `PlanForm` — move list with counts/GB plus E: space check; Execute all (GO).
- `ExecutorForm` — sequential robocopy execution with live log, confirmation
  gated by the GO click in `PlanForm`.
- `SettingsForm` — config editor (paths + exclusions only, since the policy
  layer was removed); writes `EWArchiveConfig.json` on OK.

## Build / run

```powershell
dotnet build -c Release ./EWArchiveGui
dotnet publish -c Release -r win-x64 --self-contained false `
  -p:PublishSingleFile=true -o ./EWArchiveGui/bin/publish ./EWArchiveGui
Copy-Item ./EWArchiveGui/bin/publish/EWArchiveManager.exe ./EWArchiveManager.exe
```

Git: repo connected to https://github.com/sinefold/EWArchiveManager
(`.gitignore` excludes `Logs/`, `EWArchiveState.json`, exe/bin/obj/pdb).

## Verification

- After changes to `EWArchiveGui\Program.cs`: `dotnet build -c Release
  ./EWArchiveGui` must succeed with 0 errors, then publish + copy the exe to
  the repo root and relaunch the app for the user to verify.
- For scan/plan changes, validate WITHOUT moving data by reflecting over the
  engine in a scratch console harness (Temp folder), running `Engine.Scan`,
  `Engine.BuildPlan` with synthetic `DesiredMain` values, and checking From/To
  paths exist or are deterministically derivable. Never confirm execution
  (GO) in a scripted session; execution requires a deliberate click.

## Safety rules (hard)

- The scanner must never rename, move, or delete anything. `Engine.Scan`
  is read-only.
- Deleting is allowed only after robocopy succeeds AND verification passes
  for the same plan item.
- Never modify `E:\EWArchive` structure outside the mirror layout implied by
  the matching library; user data could be unguarded there.
- Do not commit unless explicitly asked (the repo is on GitHub; pushes are
  fine after commits).

## Style

- C#: file-scoped namespace, explicit types where clearer, no comments unless
  explaining a non-obvious domain decision. Beware overload subtleties with
  `TextRenderer`/`CheckBoxRenderer` argument orders, and duplicate-name
  collisions (`System.Drawing.ContentAlignment` vs `...VisualStyles...`).
