# EW Archive Manager

Moves EastWest virtual-instrument mic-position sample folders between the
daily-use library drives (`F:\Libraries\EW`, `G:\Libraries\EW`) and an archive
drive (`E:\EWArchive`), so you keep Close/Main mics installed and archive the
rest without re-downloading.

Two front-ends share one config, one state file, and one disk-space/
verification-safe move engine:

| | File | Notes |
|---|---|---|
| GUI  | `EWArchiveManager.exe` (built from `EWArchiveGui/`) | WinForms grid: libraries in rows, mic codes in columns |
| CLI  | `EWArchiveManager.ps1` | PowerShell 7 console grid/tree, same policies and engine |

## Quick start (GUI)

```
EWArchiveManager.exe
```

1. It scans both main roots automatically on launch.
2. Header row shows the mic-code columns: **Cl Ma Md Sr Vt vCl vMd Stg Hf Rb Off**.
3. For each library row, tick/untick each code column:
   - `[x]` check = that mic lives on the main drive(s)
   - `[ ]` = lives in the archive (`E:\EWArchive`)
   - filled square = mixed (some instruments keep it, others archived)
   - blank = the library has no folders with that mic code
4. Selected cell loads the per-instrument breakdown at the bottom, where
   single folders can be toggled independently.
5. **Plan && Execute...** shows every pending move with file counts, sizes and
   an E: space check. Confirm with **Execute all (GO)** or Cancel.

CLI (PowerShell 7):

```
pwsh -File ./EWArchiveManager.ps1            # tree GUI, then plan + confirm
pwsh -File ./EWArchiveManager.ps1 -List      # summary + pending plan
pwsh -File ./EWArchiveManager.ps1 -Scan      # full text report
pwsh -File ./EWArchiveManager.ps1 -WhatIf    # plan only, nothing moves
pwsh -File ./EWArchiveManager.ps1 -Execute   # plan, no interactive prompt
```

## Configuration — `EWArchiveConfig.json`

```json
{
  "mainRoots":     ["F:\\Libraries\\EW", "G:\\Libraries\\EW"],
  "archiveRoot":   "E:\\EWArchive",
  "excludedLibs":  ["EW Forbidden Planet", "EW Hollywood Orchestrator"],
  "defaultRetain": ["Cl", "Ma"],
  "libraryRetain": {
    "EW Hollywood Choirs Diamond": ["Ma"],
    "EW Stormdrum 3": ["Cl", "Hf"]
  },
  "groupRetain": {
    "EW Hollywood Strings Diamond\\Ensemble": ["Cl", "Ma", "Md"]
  }
}
```

- `libraryRetain` overrides `defaultRetain` for a whole library.
- `groupRetain` overrides per instrument group, keyed
  `"Library name\relative instrument path"`.
- Any mic code not in the active retain set is an archive candidate by default
  (your tick choices still override it).
- A fresh file with the above contents is written on first run.

## Transit state — `EWArchiveState.json`

Stores your tick selections (`Desired` map: `"Lib|instrument|folder"` ->
`main` | `archive`), so the plan survives restarts. Both front-ends read and
write the same file; delete it to fall back to the configure-file defaults.

## How moves work

- Robocopy `/E` copies into the mirror location
  (`E:\EWArchive\<Library>\<...same relative path...>\`) — interrupted runs
  resume and identical files are skipped.
- After copying, the file count and byte total are verified (1 MB tolerance).
- Only then is the source deleted and now-empty parent folders pruned.
- Failed verification leaves the source untouched; each execute writes
  `Logs\execute_<timestamp>.log`.
- Instrument folders keep their non-mic content; only mic-position folders
  move.
- Libraries installed on more than one main drive are flagged `DUPLICATE` and
  blocked from moves until you clear the extra copy.

## Mic codes

| Code | Meaning | Code | Meaning |
|---|---|---|---|
| Cl   | Close      | vCl | Vintage Close |
| Ma   | Main       | vMd | Vintage Mid   |
| Md   | Mid        | Stg | Stage         |
| Sr   | Surround   | Hf  | HiFi          |
| Vt   | Vintage    | Rb  | Ribbon        |
| Off  | Offstage   |     |               |

A folder counts as a mic folder when any whitespace- or underscore-separated
token matches one of these codes exactly (`HB Cl 1FH`, `2Tb_Cl`, `Cl BST`).

## Building

```powershell
dotnet build -c Release ./EWArchiveGui
dotnet publish -c Release -r win-x64 --self-contained false `
  -p:PublishSingleFile=true -o ./EWArchiveGui/bin/publish ./EWArchiveGui
Copy-Item ./EWArchiveGui/bin/publish/EWArchiveManager.exe ./EWArchiveManager.exe
```

Requirements: .NET 10 SDK (GUI), PowerShell 7 (CLI), Windows.
