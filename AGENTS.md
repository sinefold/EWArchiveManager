# AGENTS.md

Guidance for AI coding agents working in this repository.

## Project overview

Tooling that manages EastWest sample mic-position folders: microphones that
are not needed day-to-day are moved from the sample library drives
(`F:\Libraries\EW`, `G:\Libraries\EW`) to an archive drive (`E:\EWArchive`).
"Retained" mics live with the instrument; "archived" mics are mirrored under
`E:\<archiveRoot>\<Library>\...` (full relative path preserved).

There are two implementations of the same logic:

| Path | What |
|---|---|
| `EWArchiveGui\Program.cs` | Primary: .NET 10 WinForms app, published as `EWArchiveManager.exe` |
| `EWArchiveManager.ps1` | Secondary: PowerShell 7 CLI (grid/tree console UI, same engine logic) |

Both use the same JSON files, which live in the repo root, next to the exe:

- `EWArchiveConfig.json` — user-editable: main roots, archive root, excluded
  libraries, retain defaults (`defaultRetain`, `libraryRetain`, `groupRetain`).
- `EWArchiveState.json` — persisted tick state (`Desired`: mic key -> `main` | `archive`, `Version: 2`).
- `Logs\execute_*.log` — one file per executed plan.

## Domain rules

- Mic codes: `Cl` Close, `Ma` Main, `Md` Mid, `Sr` Surround, `Vt` Vintage,
  `vCl` Vintage Close, `vMd` Vintage Mid, `Stg` Stage, `Hf` HiFi, `Rb` Ribbon,
  `Off` Offstage.
- Mic folders match when any whitespace- or underscore-separated token of the
  folder name equals a mic code, case-sensitively (`HB Cl 1FH`, `2Tb_Cl`,
  `Cl BST` are all valid).
- Instruments are directories holding >= 3 children with *distinct* mic codes.
  Do not descend into an instrument's mic folders (technique subfolders like
  `3Bn_Cl_StacLng` reuse prefixes).
- Retention defaults differ per library: Choirs retains only `Ma`;
  Stormdrum retains `Cl` + `Hf`; everything else retains `Cl` + `Ma`.
- Duplicate libraries (installed on more than one main root) are flagged only;
  moves are disabled for them.
- A move is robocopy `/E` (not `/MOVE`), then verify destination file-count
  and byte total against the pre-move expectation (1 MB tolerance), and only
  then delete the source and prune now-empty parent directories. If a verify
  fails the source must remain untouched.

## Key map (GUI)

`Space` toggle mic; on a cell toggles all mics of that code in that library.
`i` opens per-instrument detail for the selected cell. `K`/`Z` all
keep/archive at row scope. `Enter` in the PowerShell version saves + plans.

## Build / run

```powershell
dotnet build -c Release ./EWArchiveGui
dotnet publish -c Release -r win-x64 --self-contained false `
  -p:PublishSingleFile=true -o ./EWArchiveGui/bin/publish ./EWArchiveGui
Copy-Item ./EWArchiveGui/bin/publish/EWArchiveManager.exe ./EWArchiveManager.exe
```

The exe reads its config/state/logs from its own directory.

PowerShell CLI:

```powershell
pwsh -NoProfile -File ./EWArchiveManager.ps1 -List
pwsh -NoProfile -File ./EWArchiveManager.ps1 -WhatIf
pwsh -NoProfile -File ./EWArchiveManager.ps1 -Execute
```

## Verification

- After any change to `EWArchiveGui\Program.cs` or the .ps1: `dotnet build -c
  Release ./EWArchiveGui` must succeed with 0 errors.
- For scan/plan logic changes, validate without touching data:
  `pwsh -NoProfile -File ./EWArchiveManager.ps1 -WhatIf` must parse and print
  a plan (or "No moves pending"). Never pass `-Execute` or answer `GO` in a
  scripted session; execution requires a deliberate interactive confirmation.

## Safety rules (hard)

- The scanner must never rename, move, or delete anything. `New-EwState`
  / `Engine.Scan` are read-only.
- Deleting is allowed only after robocopy succeeds AND verification passes
  in the same plan item.
- Never modify `E:\EWArchive` structure outside the mirror layout implied by
  the matching library; user data could be unguarded there.
- Do not commit; the repo has no git store here.

## Style

- C#: file-scoped namespace, explicit types where clearer, 2-space or 4-space
  indentation consistent with existing code; no comments unless explaining a
  non-obvious domain decision.
- PowerShell: functions first, main block at the bottom; `Set-StrictMode
  -Version Latest` in effect — remember generic-dictionary `foreach`
  enumeration and empty-collection member enumeration throw under it; use
  `.GetEnumerator()` and `@(... | ForEach-Object ...)`.
