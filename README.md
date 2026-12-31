# EW Archive Manager (HOOPUS Archive)

**v2.0.0** · Windows · [MIT License](LICENSE)

A small Windows utility for EastWest sample libraries. It tracks which mic
positions are installed on your sample drives and which have been moved to an
archive drive, and moves mic-position folders back and forth with
`robocopy` + verification.

![EW Archive Manager main window](docs/images/screenshot-main.webp)

## What it does

EastWest sample libraries contain several mic positions per instrument. You
often only use one or two, but every position sits on your sample drive taking
space. EW Archive Manager moves the mic positions you don't need to an archive
drive, and brings them back when you do. The archive keeps the full folder
structure, so there's exactly one copy of each mic folder at any time.

Mic positions live either next to the instrument (on your SSD/library drives)
or are mirrored under the archive, keeping the full relative path:

```
<F:\Libraries\EW>\EW Hollywood Brass Diamond\...\HB Cl 1FH   -> on library drive
<J:\EWArchive>\EW Hollywood Brass Diamond\...\HB Cl 1FH     -> archived copy
```

## Setup (first run)

1. Run `EWArchiveManager.exe`. If you got the self-contained build, no .NET
   runtime or other install is needed - just run it.
2. A setup dialog appears:
   - **Main library roots** - the folders that directly contain your EastWest
     libraries (e.g. `F:\Libraries\EW`, where each library folder sits with
     its Samples folder). Click **Auto-detect** to probe your drives, or
     **Add folder...** manually.
   - **Archive root** - where archived mic folders should live; any folder
     not inside a library root, ideally on a different drive (a suggestion is
     prefilled from your drive with the most free space).
3. Click **Start** and the first scan runs.

## Using it

Each row is a library; each column is a mic code:

| Code | Mic position | Code | Mic position |
|---|---|---|---|
| `Cl` | Close | `vCl` | Vintage Close |
| `Ma` | Main | `vMd` | Vintage Mid |
| `Md` | Mid | `Stg` | Stage |
| `Sr` | Surround | `Hf` | HiFi |
| `Vt` | Vintage | `Rb` | Ribbon |
| `Off` | Offstage | | |

- **Tick a box** (click directly on the checkbox square) = keep that mic
  position on the library drives for the whole library. **Untick** = it lives
  in the archive.
- A **grey dash** means that library has no folders for that code.
- Red **`[DUPLICATE]`** rows are libraries installed on more than one root -
  moves are locked for those until you split them.
- A **filled square** means *mixed*: some instruments keep the mic, others
  archive it.
- The **detail panel** below shows every folder of the selected mic code, so
  you can keep, say, Close on some instruments only.
- When you're done, click **Plan & Execute...**: you get a move list with
  folder counts and sizes plus a space check on the archive drive. Clicking
  **GO** runs it - each move is `robocopy /E` + verification (file count and
  bytes), and the source is only deleted after verification passes, with a
  log per session in `Logs\`.
- Tick changes are saved automatically; **Settings** re-roots any of the paths
  or excludes libraries you don't want the tool to manage.

## Notes

- **Scanning is read-only** - it never changes anything on disk. Moves only
  happen via **Plan & Execute**, one folder at a time.
- On verification failure the source is left untouched.
- Everything is portable: config, state, and logs are stored next to the exe
  (`EWArchiveConfig.json`, `EWArchiveState.json`, `Logs\`). If that folder
  isn't writable (e.g. exe under Program Files), they go to
  `%LOCALAPPDATA%\EWArchiveManager` instead.

## Installing (someone else's machine)

1. Download `EWArchiveManager.exe` from a release/dist zip and run it. If it
   was published **self-contained**, nothing else is needed - no .NET runtime
   required.
2. Follow the first-run setup above.

## Building from source

```powershell
# portable build (needs .NET 10 Desktop Runtime on target machines):
./build.ps1

# self-contained single file (recommended for sharing):
./build.ps1 -SelfContained
```

The script publishes `EWArchiveManager.exe` to the repo root and packages it
with `README.md`, `LICENSE` and `THIRD_PARTY_NOTICES.md` as
`dist\EWArchiveManager-v<version>.zip`.

## Community

Announced and discussed on VI-CONTROL:
[EastWest Archive Manager (Free)](https://vi-control.net/community/threads/eastwest-archive-manager-free.175607/)

## License and attribution

Released under the [MIT License](LICENSE).

EW Archive Manager is an unofficial, independently developed tool and is not
affiliated with, sponsored by, or endorsed by EastWest Sounds. EastWest and
HOOPUS are trademarks of their respective owners; no EastWest sample content
is included or redistributed. Self-contained builds bundle the .NET runtime
(MIT, Copyright (c) .NET Foundation and Contributors); see
[THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) for details.
