# EW Archive Manager (HOOPUS Archive)

Small Windows tool for EastWest sample libraries: it tracks which mic
positions are installed on your sample drives and which have been moved to
an archive drive, and moves mic-position folders back and forth with
robocopy + verification.

Mic positions live either next to the instrument (on your SSD/library
drives) or are mirrored under the archive, keeping the full relative path:

```
<J:\Libraries\EW>\EW Fab Four Live\Fab Four Samples\Banjo\HB Cl 1FH      -> on library drive
<J:\EWArchive>\EW Fab Four Live\Fab Four Samples\Banjo\HB Cl 1FH        -> archived copy
```

## Installing (someone else's machine)

1. Download `EWArchiveManager.exe` and run it. If it was published
   **self-contained**, nothing else is needed - no .NET runtime required.
2. On first start a setup dialog appears:
   - **Auto-detect** probes your drives for folders that look like EastWest
     library roots (looks for `X:\Libraries\EW` and similar). You can add
     folders manually with **Add folder...**.
   - Pick the **archive root** - a drive with something else on it than your
     sample drives (a suggestion is prefilled from the drive with the most
     free space).
   - Click **Start**; the first scan runs immediately.

Settings live next to the exe (`EWArchiveConfig.json`, `EWArchiveState.json`,
`Logs\`). If that folder isn't writable (e.g. exe in Program Files), config
and logs go to `%LOCALAPPDATA%\EWArchiveManager` instead.

## Using it

- Rows = libraries, columns = mic codes. A checked box means "keep on the
  library drive(s)"; unchecked = archive; filled square = mixed.
- Click a cell to toggle that mic code for the whole library. The detail
  panel below shows/instruments every folder of the selected code for
  fine-grained control.
- **Save state** records your choices; **Plan & Execute...** shows the move
  list (folder counts + GB), then runs robocopy `/E` + verification +
  source deletion, one item at a time.

## Notes

- Duplicate libraries (same library on more than one root) are flagged and
  locked - moves are disabled for them.
- Scanning is read-only. Deletion of a source only happens after robocopy
  succeeded *and* the destination file/byte counts verified.

## Building from source

```powershell
# portable build (needs .NET 10 Desktop Runtime on target machines):
./build.ps1

# self-contained single file (recommended for sharing):
./build.ps1 -SelfContained
```
