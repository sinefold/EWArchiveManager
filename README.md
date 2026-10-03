# EW Archive Manager

Moves EastWest virtual-instrument mic-position sample folders between the
daily-use library drives (`F:\Libraries\EW`, `G:\Libraries\EW`) and an archive
drive (`E:\EWArchive`), so you can free SSD space without re-downloading.

Primary front-end: a compiled .NET 10 WinForms application
(`EWArchiveManager.exe`). A legacy PowerShell 7 CLI
(`EWArchiveManager.ps1`) with older logic is kept for history only.

## Quick start (GUI)

Double-click `EWArchiveManager.exe`.

1. It scans the main roots **and** the archive mirror automatically.
2. Grid: one row per library, one column per mic code (Close, Main, Mid,
   Surround, Vintage, Vintage Close, Vintage Mid, Stage, HiFi, Ribbon,
   Offstage).
3. Checkboxes always show **where files are right now** — ticked = that mic
   code (all its folders in the library) is on the SSD, unticked = archived,
   filled square = mixed, dash = the code does not exist in that library.
4. Click a checkbox to change where that code should live for that library
   (the plan applies to all of that code's folders in the library). Use the
   per-instrument detail panel at the bottom for folder-level control.
5. `all keep` / `all arch` buttons handle a whole library in one click.
6. **Stats columns**: SSD and Archive each show mic count + total GB
   (computed in the background).
7. **Plan && Execute...** lists every pending move with file counts, sizes and
   an archive-drive space check; confirm with **Execute all (GO)**.
8. **Settings...** edits paths, archive root and excluded libraries.
9. **Save state** records your tick changes in `EWArchiveState.json`
   (fresh ticks are always seeded from disk on startup).

## Moving folder layout

Archives mirror the full relative structure:

```
F:\Libraries\EW\EW Hollywood Brass Diamond\Hollywood Brass Samples
                                              \Solo Tuba Samples\HB Sr Tu
-> E:\EWArchive\EW Hollywood Brass Diamond\Hollywood Brass Samples
                                           \Solo Tuba Samples\HB Sr Tu
```

## How moves work

- Robocopy `/E` copies into the mirror location — interrupted runs resume and
  identical files are skipped.
- After copying, the destination file count and byte total are verified
  (1 MB tolerance).
- Only then is the source deleted and now-empty parent folders pruned.
- Failed verification leaves the source untouched; each execute writes
  `Logs\execute_<timestamp>.log`.
- Duplicate installs (same library on two main roots) are flagged and
  move-locked until resolved.

## Configuration — `EWArchiveConfig.json`

```json
{
  "mainRoots":    ["F:\\Libraries\EW", "G:\\Libraries\\EW"],
  "archiveRoot":  "E:\\EWArchive",
  "excludedLibs": ["EW Forbidden Planet", "EW Hollywood Orchestrator"]
}
```

Editable in text or via the GUI **Settings...** dialog. Deleted keys are
re-created with defaults on next run. There are no mic-retain policy settings:
the app starts from disk truth and you decide what moves.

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

Requirements: .NET 10 SDK (GUI), Windows. The published exe targets the
installed .NET Desktop runtime.
