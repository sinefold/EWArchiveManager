#Requires -Version 7.0
<#
.SYNOPSIS
  Manages EW sample mic positions: moves mic folders between the main sample
  drives (e.g. F:\Libraries\EW, G:\Libraries\EW) and the archive drive
  (E:\EWArchive).

.DESCRIPTION
  Interactive console GUI:
    - per library, lists every instrument group and its mic positions
    - ticked   [x]  = mic lives on the main drive(s)
    - unticked [ ]  = mic lives in the archive (E:\EWArchive)
    - tick/untick with arrows + Space; whole-group and whole-library helpers
    - Tab cycles libraries; Enter saves and shows the move plan
  Moves are robocopy-based (copy -> verify -> delete source) and resumable.

  Config   : EWArchiveConfig.json  (paths + per-group retain defaults)
  State    : EWArchiveState.json   (desired mic locations)
  Logs     : .\Logs\execute_*.log

.MIC CODES
  Cl Close | Ma Main | Md Mid | Sr Surround | Vt Vintage | vCl Vintage Close |
  vMd Vintage Mid | Stg Stage | Hf HiFi | Rb Ribbon | Off Offstage

.EXAMPLE
  .\EWArchiveManager.ps1             GUI, then plan + execute prompt
  .\EWArchiveManager.ps1 -Library Strings   GUI on one library
  .\EWArchiveManager.ps1 -Execute    Apply saved desired-state, no GUI prompt
  .\EWArchiveManager.ps1 -List       Text summary + pending plan
  .\EWArchiveManager.ps1 -Scan       Full text report (refresh)
#>
[CmdletBinding()]
param(
    [switch]$Scan,
    [switch]$List,
    [switch]$Execute,
    [switch]$WhatIf,
    [string]$Library,
    [string]$ConfigPath = (Join-Path $PSScriptRoot 'EWArchiveConfig.json'),
    [string]$StatePath  = (Join-Path $PSScriptRoot 'EWArchiveState.json'),
    [string]$LogDir     = (Join-Path $PSScriptRoot 'Logs')
)

$script:ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# --- Defaults (used when config file is created fresh) -----------------------
$script:DefaultConfig = @{
    mainRoots     = @('F:\Libraries\EW', 'G:\Libraries\EW')
    archiveRoot   = 'E:\EWArchive'
    excludedLibs  = @('EW Forbidden Planet', 'EW Hollywood Orchestrator')
    defaultRetain = @('Cl', 'Ma')
    libraryRetain = @{
        'EW Hollywood Choirs Diamond' = @('Ma')
        'EW Stormdrum 3'              = @('Cl', 'Hf')
    }
    groupRetain   = @{}
}
$script:MicCodes   = @('Cl','Ma','Md','Sr','Vt','vCl','vMd','Stg','Hf','Rb','Off')
$script:MicCodeSet = [System.Collections.Generic.HashSet[string]]::new([string[]]$script:MicCodes)

# --- Config ------------------------------------------------------------------
function Get-Config {
    if (Test-Path -LiteralPath $ConfigPath) {
        try {
            $cfg = Get-Content -LiteralPath $ConfigPath -Raw | ConvertFrom-Json
            foreach ($k in @('mainRoots','archiveRoot','excludedLibs','defaultRetain','libraryRetain','groupRetain')) {
                if (-not ($cfg.PSObject.Properties.Name -contains $k)) { throw "missing key '$k'" }
            }
            if (@($cfg.mainRoots).Count -lt 1) { throw 'mainRoots is empty' }
            return $cfg
        } catch {
            Write-Warning "Bad config ($ConfigPath): $($_.Exception.Message) - using built-in defaults"
        }
    }
    $script:DefaultConfig | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $ConfigPath -Encoding UTF8
    Write-Host "Created config: $ConfigPath (edit it to change paths/policies)" -ForegroundColor Yellow
    return (Get-Content -LiteralPath $ConfigPath -Raw | ConvertFrom-Json)
}

function Get-GroupRetainSet($cfg, [string]$LibName, [string]$InstrumentRel) {
    # most specific first: exact group -> library -> global default
    $gKey = if ($InstrumentRel) { "$LibName\$InstrumentRel" } else { "$LibName|" }
    foreach ($prop in $cfg.groupRetain.PSObject.Properties) {
        if ($prop.Name -eq $gKey) { return @($prop.Value) }
    }
    if ($cfg.libraryRetain.PSObject.Properties.Name -contains $LibName) {
        return @($cfg.libraryRetain.$LibName)
    }
    return @($cfg.defaultRetain)
}

# --- Mic parsing -------------------------------------------------------------
# A folder is a mic folder when any whitespace/underscore token equals a known
# mic code (case-sensitive). Covers "HB Cl 1FH", "MC Cl", "HS Ma V1", "Cl BST",
# "2Tb_Cl", "3Bn_Off", "HSC vMd".
function Get-MicCode([string]$FolderName) {
    foreach ($tok in ($FolderName -split '[\s_]')) {
        if ($tok -and $script:MicCodeSet.Contains($tok)) { return $tok }
    }
    return $null
}

# --- FS helpers --------------------------------------------------------------
function Get-SampleStats([string]$Path) {
    $count = 0; $bytes = [double]0
    foreach ($f in [System.IO.Directory]::EnumerateFiles($Path, '*', [System.IO.SearchOption]::AllDirectories)) {
        try { $bytes += ([System.IO.FileInfo]::new($f)).Length; $count++ } catch { }
    }
    [pscustomobject]@{ Count = $count; Bytes = $bytes }
}

function Get-PathMap([string]$Path) {
    $map = @{}
    if (Test-Path -LiteralPath $Path) {
        foreach ($f in [System.IO.Directory]::EnumerateFiles($Path, '*', [System.IO.SearchOption]::AllDirectories)) {
            try {
                $fi = [System.IO.FileInfo]::new($f)
                $rel = $f.Substring($Path.Length).TrimStart('\')
                $map[$rel] = $fi.Length
            } catch { }
        }
    }
    return $map
}

# Expected destination content of a move: union of both sides (source wins on
# same rel-path). Used for split-resolve verification.
function Get-UnionCountBytes($SrcMap, $DstMap) {
    $count = 0; $bytes = [double]0
    foreach ($k in $SrcMap.Keys) { $count++; $bytes += $SrcMap[$k] }
    foreach ($k in $DstMap.Keys) { if (-not $SrcMap.ContainsKey($k)) { $count++; $bytes += $DstMap[$k] } }
    [pscustomobject]@{ Count = $count; Bytes = $bytes }
}

function Get-SamplesRoot([string]$LibDir) {
    [System.IO.Directory]::EnumerateDirectories($LibDir) |
        Where-Object { (Split-Path $_ -Leaf) -match '(?i)samples' } |
        Sort-Object | Select-Object -First 1
}

# --- Scan --------------------------------------------------------------------
function New-EwState($cfg) {
    $libs = [ordered]@{}
    foreach ($root in @($cfg.mainRoots)) {
        if (-not (Test-Path -LiteralPath $root)) { Write-Warning "Main root not found: $root"; continue }
        foreach ($libDir in [System.IO.Directory]::EnumerateDirectories($root)) {
            $libName = Split-Path $libDir -Leaf
            if (@($cfg.excludedLibs) -contains $libName) { continue }
            $samplesRoot = Get-SamplesRoot $libDir
            if (-not $samplesRoot) { continue }

            $drv = $libDir.Substring(0,2)
            if (-not $libs.Contains($libName)) {
                $libs[$libName] = [pscustomobject]@{
                    Name        = $libName
                    Locations   = [ordered]@{}
                    SamplesRoot = $samplesRoot
                    MicGroups   = @()
                    Duplicate   = $false
                }
            }
            $lib = $libs[$libName]
            $lib.Locations[$drv] = $true
            if ($lib.Locations.Count -gt 1) {
                $lib.Duplicate = $true
                continue                      # duplicates: flag only, no moves
            }

            Write-Progress -Activity 'Scanning' -Status $libName -Id 1
            # Breadth-first walk; a directory qualifies as an instrument when it
            # holds >=3 children with distinct mic codes. Do not descend below
            # it, so technique subfolders (e.g. "3Bn_Cl_StacLng") are not
            # mistaken for another mic layer.
            $queue = [System.Collections.Generic.Queue[string]]::new()
            $queue.Enqueue($samplesRoot)
            $instruments = [System.Collections.Generic.List[object]]::new()
            while ($queue.Count) {
                $dir       = $queue.Dequeue()
                $kids      = [System.Collections.Generic.List[object]]::new()
                $childDirs = [System.Collections.Generic.List[string]]::new()
                foreach ($sub in [System.IO.Directory]::EnumerateDirectories($dir)) {
                    $code = Get-MicCode (Split-Path $sub -Leaf)
                    if ($code) { $kids.Add([pscustomobject]@{ Path = $sub; Code = $code; Name = (Split-Path $sub -Leaf) }) }
                    else       { $childDirs.Add($sub) }
                }
                $distinct = @($kids | ForEach-Object { $_.Code } | Sort-Object -Unique).Count
                if ($distinct -ge 3) {
                    $instrumentRel = $dir.Substring($samplesRoot.Length).TrimStart('\')
                    $instruments.Add([pscustomobject]@{ InstrumentDir = $dir; InstrumentRel = $instrumentRel; Mics = $kids })
                    continue   # do not descend into mic folders
                }
                foreach ($sub in $childDirs) { $queue.Enqueue($sub) }
            }

            $groups = foreach ($inst in $instruments) {
                foreach ($mf in $inst.Mics) {
                    $archivePath = [System.IO.Path]::Combine($cfg.archiveRoot, $libName, (Split-Path $samplesRoot -Leaf), $inst.InstrumentRel, $mf.Name)
                    [pscustomobject]@{
                        Lib         = $libName
                        Instrument  = $inst.InstrumentRel
                        Name        = $mf.Name
                        Code        = $mf.Code
                        MainPath    = $mf.Path
                        ArchivePath = $archivePath
                        Desired     = $null          # filled by Initialize-Desired
                        Duplicate   = $lib.Duplicate
                    }
                }
            }
            $lib.MicGroups = @($groups)
        }
    }
    Write-Progress -Activity 'Scanning' -Id 1 -Completed
    [pscustomobject]@{ Version = 2; Generated = (Get-Date -Format 'o'); ConfigLibs = $null; Desired = @{}; Libraries = [System.Collections.ArrayList]@( foreach ($v in $libs.Values) { $v } ) }
}

# --- State persistence -------------------------------------------------------
function Save-EwState($State, [string]$Path) {
    $State.Generated = (Get-Date -Format 'o')
    $obj = [ordered]@{ Version = 2; Generated = $State.Generated; Desired = [ordered]@{} }
    foreach ($k in $State.Desired.Keys) { $obj.Desired[$k] = $State.Desired[$k] }
    $obj | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $Path -Encoding UTF8
}

# --- Desired-state init ------------------------------------------------------
$script:LibIndex = $null   # map LibName -> lib object, for plan lookups
function Initialize-Desired($State, $cfg) {
    $script:LibIndex = @{}
    foreach ($lib in $State.Libraries) { $script:LibIndex[$lib.Name] = $lib }
    foreach ($lib in $State.Libraries) {
        foreach ($g in $lib.MicGroups) {
            $key = "$($g.Lib)|$($g.Instrument)|$($g.Name)"
            if ($State.Desired.ContainsKey($key)) {
                $g.Desired = $State.Desired[$key]
            } else {
                $retainSet = Get-GroupRetainSet $cfg $g.Lib $g.Instrument
                $g.Desired = if ($retainSet -contains $g.Code) { 'main' } else { 'archive' }
            }
        }
    }
}

# --- Status helpers ----------------------------------------------------------
function Get-MicStatus($g) {
    $m = Test-Path -LiteralPath $g.MainPath
    $a = Test-Path -LiteralPath $g.ArchivePath
    if ($m -and $a) { 'split' } elseif ($m) { 'main' } elseif ($a) { 'archive' } else { 'missing' }
}
function Get-LocChar($st) { switch ($st) { 'main' {'F'} 'archive' {'A'} 'split' {'S'} default {'?'} } }
function Fmt-Bytes($b) { if ($null -eq $b) { '         -' } else { '{0,9:N2} GB' -f ($b/1GB) } }
function Trim-InstrName([string]$s, [int]$w = 44) {
    if (-not $s) { $s = '(samples root)' }
    if ($s.Length -le $w) { $s.PadRight($w) } else { $s.Substring(0, $w-1) + '>' }
}

function Get-LibCodeGroups($lib) {
    # map: mic code -> array of its groups in this library
    $map = @{}
    foreach ($g in $lib.MicGroups) {
        if (-not $map.ContainsKey($g.Code)) { $map[$g.Code] = [System.Collections.Generic.List[object]]::new() }
        $map[$g.Code].Add($g)
    }
    return $map
}
function Get-PendingChar($g) {
    $st = Get-MicStatus $g
    if ($st -eq 'missing') { return '?' }
    if (($g.Desired -eq 'main'   -and $st -in @('archive','split')) -or
        ($g.Desired -eq 'archive' -and $st -in @('main','split'))) { return '*' }
    return ''
}
function Toggle-MicList($State, $Groups, $tgt) {
    foreach ($g in $Groups) {
        $g.Desired = $tgt
        $State.Desired[('{0}|{1}|{2}' -f $g.Lib, $g.Instrument, $g.Name)] = $tgt
    }
}

function Show-Gui($State, $cfg) {
    $li = 0; $ci = 0
    if ($Library) {
        $names = @($State.Libraries | ForEach-Object { $_.Name })
        $match = 0..($names.Count-1) | Where-Object { $names[$_] -like "*$Library*" } | Select-Object -First 1
        if ($null -eq $match) { Write-Host "Library '$Library' not found."; return 'quit' }
        $li = $match
    }

    $saved = @{}
    foreach ($k in @($State.Desired.Keys)) { $saved[$k] = $State.Desired[$k] }
    $script:GridRow = $li; $script:GridCol = $ci

    while ($true) {
        $res = Show-Gui-Grid $State $cfg
        if ($res -eq 'quit') { $State.Desired = $saved; Save-EwState $State $StatePath; return 'quit' }
        if ($res -eq 'done') { return 'done' }
    }
}

function Show-Gui-Grid($State, $cfg) {
    $libs = @($State.Libraries | Sort-Object Name)
    $libsView = @($libs | Where-Object { -not $_.Duplicate })
    $dups     = @($libs | Where-Object { $_.Duplicate })
    $cols = $script:MicCodes

    while ($true) {
        $li = [Math]::Min($script:GridRow, $libsView.Count-1)
        $ci = [Math]::Max(0, [Math]::Min($script:GridCol, $cols.Count-1))

        # ---- compute grid -----------------------------------------------------
        # per lib: codeNet Map; row aggregates; pending count
        $grid = @{}   # idx -> LibCodeGroups
        $rowStats = @()
        foreach ($lib in $libsView) {
            $map = Get-LibCodeGroups $lib
            $grid[$lib.Name] = $map
            $keep=0; $arch=0; $pend=0
            foreach ($g in $lib.MicGroups) {
                if ($g.Desired -eq 'main') { $keep++ } else { $arch++ }
                if ((Get-PendingChar $g) -ne '') { $pend++ }
            }
            $rowStats += [pscustomobject]@{ Lib=$lib; Keep=$keep; Arch=$arch; Pend=$pend }
        }

        # ---- render -----------------------------------------------------------
        [Console]::Clear()
        $pendTotal = 0
        foreach ($s in $rowStats) { $pendTotal += $s.Pend }
        Write-Host ('== EW Archive Manager  (grid)   libraries: {0}   pending moves: {1}' -f $libsView.Count, $pendTotal) -ForegroundColor White
        if ($WhatIf) { Write-Host '   [WhatIf mode - nothing will be moved]' -ForegroundColor Yellow }
        Write-Host '   Arrows = move       Space = toggle cell (all mics of that code in the library)'
        Write-Host '   i = per-instrument detail for this cell          K / Z = row: all keep / all archive'
        Write-Host '   Enter = save + execute plan      Esc = quit (revert ticks)'
        Write-Host ''
        Write-Host ('   {0,-38} {1}   keep/arch   pending' -f 'Library', ($cols | ForEach-Object { $_.PadRight(5) }) -join '') -ForegroundColor White
        Write-Host ''
        $pageSize = 20
        try { $pageSize = [Math]::Max(8, $Host.UI.RawUI.WindowSize.Height - 14) } catch { }
        $top = [Math]::Max(0, [Math]::Min($li - ($pageSize/2), $libsView.Count - $pageSize))
        for ($ri = $top; $ri -lt $top + $pageSize; $ri++) {
            if ($ri -ge $libsView.Count) { break }
            $lib = $libsView[$ri]; $st = $rowStats[$ri]
            $sel = if ($ri -eq $li) { '>' } else { ' ' }
            $cellTexts = foreach ($c in $cols) {
                if (-not $grid[$lib.Name].ContainsKey($c)) { '    .' }
                else {
                    $mics = $grid[$lib.Name][$c]
                    $wanted = 0
                    foreach ($m in $mics) { if ($m.Desired -eq 'main') { $wanted++ } }
                    if     ($wanted -eq $mics.Count) { ' [x]' }
                    elseif ($wanted -eq 0)           { ' [ ]' }
                    else                             { ' [~]' }
                }
            }
            $color = [ConsoleColor]::Gray
            if ($ri -eq $li) { $color = [ConsoleColor]::Cyan }
            Write-Host ('  {0} {1,-38} {2}   {3,9}/{4,-9} {5}' -f $sel, $lib.Name, ($cellTexts -join ''), $st.Keep, $st.Arch, $st.Pend) -ForegroundColor $color
        }
        foreach ($lib in $dups) {
            Write-Host ('    {0,-38}  [DUPLICATE install - flagged only, no moves]' -f $lib.Name) -ForegroundColor Red
        }
        Write-Host ''
        Write-Host ('   cursor: [{0}] x [{1}]   (cell = all mics of that mic code in that library)' -f $libsView[$li].Name, $cols[$ci]) -ForegroundColor DarkGray

        # ---- input --------------------------------------------------------------
        $k = [Console]::ReadKey($true)
        if ($k.Key -in @('UpArrow','DownArrow')) { # vertical nav
            $script:GridRow = [Math]::Max(0, [Math]::Min($libsView.Count-1, $(if ($k.Key -eq 'UpArrow') { $li-1 } else { $li+1 })))
            continue
        }
        if ($k.Key -in @('LeftArrow','RightArrow')) {
            $script:GridCol = if ($k.Key -eq 'LeftArrow') { [Math]::Max(0, $ci-1) } else { [Math]::Min($cols.Count-1, $ci+1) }
            continue
        }
        switch ($k.Key) {
            'PageUp'   { $script:GridRow = [Math]::Max(0, $li - $pageSize) }
            'PageDown' { $script:GridRow = [Math]::Min($libsView.Count-1, $li + $pageSize) }
            'Home'     { $script:GridRow = 0 }
            'End'      { $script:GridRow = $libsView.Count-1 }
            'Enter'    { return 'done' }
            'Escape'   { return 'quit' }
            'Tab'      {
                $newLi = if ($k.Modifiers -band [ConsoleModifiers]::Shift) { ($li - 1 + $libsView.Count) % $libsView.Count } else { ($li + 1) % $libsView.Count }
                $script:GridRow = $newLi
            }
            default {
                switch ($k.KeyChar) {
                    'i' {
                        # detail: per-instrument toggle for this cell
                        $code = $cols[$ci]
                        if ($grid[$libsView[$li].Name].ContainsKey($code)) {
                            Show-Gui-CellDetail $State $libsView[$li] $code
                        } else {
                            Write-Host " No instruments with mic code '$code' in this library." -ForegroundColor Yellow
                            Start-Sleep -Milliseconds 800
                        }
                    }
                    'k' { Toggle-MicList $State @($libsView[$li].MicGroups) 'main' }
                    'z' { Toggle-MicList $State @($libsView[$li].MicGroups) 'archive' }
                    'K' { Toggle-MicList $State @($libsView[$li].MicGroups) 'main' }
                    'Z' { Toggle-MicList $State @($libsView[$li].MicGroups) 'archive' }
                    ' ' { # Space via KeyChar too (some terminals)
                        $mics = @($grid[$libsView[$li].Name][$cols[$ci]])
                        if ($mics.Count -gt 0) {
                            $anyArch = @($mics | Where-Object { $_.Desired -eq 'archive' })
                            Toggle-MicList $State $mics $(if ($anyArch.Count -gt 0) { 'main' } else { 'archive' })
                        }
                    }
                }
            }
        }
        if ($k.Key -eq 'Spacebar') {
            $mics = @($grid[$libsView[$li].Name][$cols[$ci]])
            if ($mics.Count -gt 0) {
                $anyArch = @($mics | Where-Object { $_.Desired -eq 'archive' })
                Toggle-MicList $State $mics $(if ($anyArch.Count -gt 0) { 'main' } else { 'archive' })
            }
        }
    }
}

function Show-Gui-CellDetail($State, $Lib, $code) {
    $mg = Get-LibCodeGroups $Lib
    $mics = @($mg[$code])
    $cur = 0
    while ($true) {
        [Console]::Clear()
        Write-Host ('== {0}   mic: {1}   (i)nstruments: {2}' -f $Lib.Name, $code, $mics.Count) -ForegroundColor White
        Write-Host '   Up/Down = move   Space = toggle   K/Z = all keep/archive   Esc = back'
        Write-Host ''
        $pageSize = 20
        try { $pageSize = [Math]::Max(8, $Host.UI.RawUI.WindowSize.Height - 8) } catch { }
        $top = [Math]::Max(0, [Math]::Min($cur - ($pageSize/2), $mics.Count - $pageSize))
        for ($ri = $top; $ri -lt $top + $pageSize; $ri++) {
            if ($ri -ge $mics.Count) { break }
            $g = $mics[$ri]
            $tick = if ($g.Desired -eq 'main') { '[x]' } else { '[ ]' }
            $pend = Get-PendingChar $g
            $txt  = ('  {0} {1}  {2,-44} ({3})   [{4}]' -f $(if ($ri -eq $cur) { '>' } else { ' ' }), $tick, $g.Instrument, $g.Name, $pend)
            Write-Host $txt -ForegroundColor $(if ($ri -eq $cur) { [ConsoleColor]::Cyan } else { [ConsoleColor]::Gray })
        }
        $k = [Console]::ReadKey($true)
        if ($k.Key -eq 'UpArrow'   -and $cur -gt 0)            { $cur--; continue }
        if ($k.Key -eq 'DownArrow' -and $cur -lt $mics.Count-1){ $cur++; continue }
        if ($k.Key -eq 'PageUp')   { $cur = [Math]::Max(0, $cur - $pageSize); continue }
        if ($k.Key -eq 'PageDown') { $cur = [Math]::Min($mics.Count-1, $cur + $pageSize); continue }
        if ($k.Key -in @('Escape','Tab','Enter')) { return }
        switch ($k.Key) {
            'Spacebar' {
                $g = $mics[$cur]
                $g.Desired = if ($g.Desired -eq 'main') { 'archive' } else { 'main' }
                $State.Desired[('{0}|{1}|{2}' -f $g.Lib, $g.Instrument, $g.Name)] = $g.Desired
            }
            default {
                switch ($k.KeyChar) {
                    ' ' {
                        $g = $mics[$cur]
                        $g.Desired = if ($g.Desired -eq 'main') { 'archive' } else { 'main' }
                        $State.Desired[('{0}|{1}|{2}' -f $g.Lib, $g.Instrument, $g.Name)] = $g.Desired
                    }
                    'k' { Toggle-MicList $State $mics 'main' }
                    'K' { Toggle-MicList $State $mics 'main' }
                    'z' { Toggle-MicList $State $mics 'archive' }
                    'Z' { Toggle-MicList $State $mics 'archive' }
                }
            }
        }
    }
}
# --- Plan --------------------------------------------------------------------
function Get-EwPlan($State) {
    $moves = [System.Collections.ArrayList]::new()
    $missing = [System.Collections.ArrayList]::new()
    foreach ($lib in $State.Libraries) {
        if ($lib.Duplicate) { continue }
        foreach ($g in $lib.MicGroups) {
            $st = Get-MicStatus $g
            if ($st -eq 'missing') { [void]$missing.Add($g); continue }
            $dirNeed = if ($g.Desired -eq 'main') { 'restore' } else { 'archive' }
            $needMove = ($g.Desired -eq 'main'    -and $st -in 'archive','split') -or
                        ($g.Desired -eq 'archive' -and $st -in 'main','split')
            if (-not $needMove) { continue }
            $from = if ($dirNeed -eq 'archive') { $g.MainPath } else { $g.ArchivePath }
            $to   = if ($dirNeed -eq 'archive') { $g.ArchivePath } else { $g.MainPath }
            $sm = Get-PathMap $from; $dm = Get-PathMap $to
            $u = Get-UnionCountBytes $sm $dm
            [void]$moves.Add([pscustomobject]@{
                Dir='to-'+$dirNeed; Lib=$lib.Name; Instrument=$g.Instrument; Mic=$g.Name
                From=$from; To=$to; Files=$u.Count; Bytes=$u.Bytes; Group=$g
            })
        }
    }
    [pscustomobject]@{ Moves=$moves; Missing=$missing }
}

function Show-EwPlan($Plan) {
    if ($Plan.Missing.Count) {
        Write-Host ''
        Write-Host 'MISSING (# not found on any drive - check manually):' -ForegroundColor Red
        foreach ($g in $Plan.Missing) { Write-Host "   [$($g.Lib)]  $($g.Instrument)  $($g.Name)" -ForegroundColor Red }
    }
    if ($Plan.Moves.Count -eq 0) { Write-Host ''; Write-Host 'No moves pending - libraries already match the selected state.'; return }

    Write-Host ''
    Write-Host '================ PLANNED MOVES ================'
    $sumTo = [double]0; $sumBack = [double]0
    foreach ($m in $Plan.Moves) {
        $arrow = if ($m.Dir -eq 'to-archive') { 'F/G   -> ARCH' } else { 'ARCH  -> F/G  ' }
        $label = if ($m.Instrument) { "$($m.Instrument)\$($m.Mic)" } else { "(root)\$($m.Mic)" }
        Write-Host ("  {0}  {1,-46} {2,6} files  {3}" -f $arrow, $label.PadRight(46), $m.Files, (Fmt-Bytes $m.Bytes))
        if ($m.Dir -eq 'to-archive') { $sumTo += $m.Bytes } else { $sumBack += $m.Bytes }
    }
    Write-Host ''
    if ($sumTo) {
        $freeE = (Get-PSDrive -Name $ArchiveRoot.Substring(0,1)).Free
        Write-Host ("  To archive : {0}   E: free {1} {2}" -f (Fmt-Bytes $sumTo), (Fmt-Bytes $freeE), $(if ($freeE -gt $sumTo*1.02) {'[OK]'} else {'[NOT ENOUGH SPACE]'}))
    }
    if ($sumBack) { Write-Host ("  To main    : {0}" -f (Fmt-Bytes $sumBack)) }
}

# --- Execution ---------------------------------------------------------------
function Invoke-EwMove($m, [string]$Log) {
    Write-Host ''
    Write-Host (">> $($m.Dir): $($m.Lib) / $($m.Instrument) / $($m.Mic)   ($($m.Files) files, $(Fmt-Bytes $m.Bytes))")

    if ($WhatIf) { Write-Host '   [WhatIf] skipped'; return $true }

    robocopy $m.From $m.To /E /COPY:DAT /DCOPY:DAT /R:2 /W:5 /NFL /NDL /NJH /NJS /NP >> $Log
    if ($LASTEXITCODE -ge 8) {
        Write-Host "   robocopy FAILED (exit $LASTEXITCODE); source untouched."
        return $false
    }

    # Verify: destination content == expected (file count + bytes; 1MB tolerance)
    $destMap = Get-PathMap $m.To
    $expCount = $m.Files; $expBytes = $m.Bytes
    $okBytes = $true; $okCount = ($destMap.Count -eq $expCount)
    $dsum = [double]0; foreach ($v in $destMap.Values) { $dsum += $v }
    if ([Math]::Abs($dsum - $expBytes) -gt 1MB) { $okBytes = $false }
    if (-not ($okCount -and $okBytes)) {
        Write-Host "   VERIFY FAILED (got $($destMap.Count) files / $([math]::Round($dsum/1GB,2)) GB; expected $expCount / $([math]::Round($expBytes/1GB,2)) GB); source untouched."
        return $false
    }

    # Everything verified: drop the source copy
    Remove-Item -LiteralPath $m.From -Recurse -Force

    # Prune now-empty parent dirs on the source side, up to (not incl.) its root
    $lib = $script:LibIndex[$m.Lib]
    $pruneRoot = if ($m.From.StartsWith($lib.SamplesRoot, [System.StringComparison]::OrdinalIgnoreCase)) { $lib.SamplesRoot }
                 else { [System.IO.Path]::Combine($ArchiveRoot, $m.Lib) }
    $p = Split-Path $m.From -Parent
    while ($p -and $p.Length -gt $pruneRoot.Length) {
        $entries = @(Get-ChildItem -LiteralPath $p -Force)
        if ($entries.Count -gt 0) { break }
        Remove-Item -LiteralPath $p -Force
        $p = Split-Path $p -Parent
    }
    Write-Host '   verified; source removed.'
    return $true
}

function Start-EwExecute($State, $Plan) {
    if ($Plan.Moves.Count -eq 0) { Write-Host 'Nothing to execute.'; return $true }
    if (-not $WhatIf) {
        $ans = Read-Host "Execute these $($Plan.Moves.Count) moves? Type GO to proceed"
        if ($ans -cne 'GO') { Write-Host 'Cancelled.'; return $false }
    }
    if (-not (Test-Path -LiteralPath $LogDir)) { New-Item -ItemType Directory -Path $LogDir -Force | Out-Null }
    $stamp = Get-Date -Format 'yyyyMMdd_HHmmss'
    $log   = Join-Path $LogDir "execute_$stamp.log"
    "EWArchiveManager execution $stamp" | Set-Content -LiteralPath $log -Encoding UTF8

    $need = ($Plan.Moves | Where-Object Dir -eq 'to-archive' | ForEach-Object { $_.Bytes } | Measure-Object -Sum).Sum
    if ($need) {
        $freeE = (Get-PSDrive -Name $ArchiveRoot.Substring(0,1)).Free
        if ($freeE -lt $need * 1.02) { Write-Host "ABORT: not enough space on E:"; return $false }
    }

    $ok=0; $fail=0
    foreach ($m in $Plan.Moves) { if (Invoke-EwMove $m $log) { $ok++ } else { $fail++ } }
    Write-Host ''
    Write-Host "Execute summary: $ok ok, $fail failed.  Log: $log"
    Save-EwState $State $StatePath
    return ($fail -eq 0)
}

# --- Non-interactive fallback ------------------------------------------------
function Start-NonInteractive($State, $cfg) {
    foreach ($lib in $State.Libraries) {
        $tag = if ($lib.Duplicate) { '  [DUPLICATE]' } else { '' }
        $stCount = $lib.MicGroups.Count
        Write-Host ("{0}  [{1}]{2}  mic groups: {3}" -f $lib.Name, ($lib.Locations.Keys -join ','), $tag, $stCount)
    }
    $plan = Get-EwPlan $State
    Show-EwPlan $plan
    if ($plan.Moves.Count -gt 0) {
        if ($Execute) { Start-EwExecute $State $plan }
        else {
            $ans = Read-Host 'Execute now? Type GO to proceed, anything else to skip'
            if ($ans -ceq 'GO') { Start-EwExecute $State $plan } else { Write-Host 'Skipped execution.' }
        }
    }
    Save-EwState $State $StatePath
}

function Show-TextReport($Lib) {
    Write-Host ''
    Write-Host "* $($Lib.Name)  [$(($Lib.Locations.Keys -join ','))]$( if ($Lib.Duplicate) { ' [DUPLICATE - flagged only]' } else { '' } )"
    if (-not $Lib.MicGroups.Count) { Write-Host '    (no mic-position folders found)'; return }
    foreach ($inst in ($Lib.MicGroups | Group-Object Instrument)) {
        Write-Host ("   - {0}" -f $(if ($inst.Name) { $inst.Name } else { '(samples root)' }))
        $retainSet = Get-GroupRetainSet $script:cfg $Lib.Name $inst.Name
        foreach ($g in ($inst.Group | Sort-Object { $i = $script:MicCodes.IndexOf($_.Code); if ($i -lt 0) {99} else {$i} })) {
            $st  = Get-MicStatus $g
            $pol = if ($retainSet -contains $g.Code) { 'keep' } else { 'arc ' }
            $tick = if ($g.Desired -eq 'main') { '[x]' } else { '[ ]' }
            Write-Host ("      {0} {1,-4} now:{2,-8} policy:{3}" -f $tick, $g.Code, $st, $pol)
        }
    }
}

# --- Main --------------------------------------------------------------------
Write-Host '=== EW Archive Manager ==='
$cfg = Get-Config
$script:cfg = $cfg
$ArchiveRoot = $cfg.archiveRoot
if (-not (Test-Path -LiteralPath $ArchiveRoot)) { New-Item -ItemType Directory -Path $ArchiveRoot -Force | Out-Null }
if (-not (Test-Path -LiteralPath $LogDir))      { New-Item -ItemType Directory -Path $LogDir -Force | Out-Null }

$state = New-EwState $cfg
if (Test-Path -LiteralPath $StatePath) {
    try {
        $old = Get-Content -LiteralPath $StatePath -Raw | ConvertFrom-Json
        if ($old.Version -eq 2) {
            foreach ($p in $old.Desired.PSObject.Properties) { $state.Desired[$p.Name] = $p.Value }
        }
    } catch { Write-Warning "State file unreadable - starting fresh." }
}
Initialize-Desired $state $cfg

if ($Scan) { foreach ($lib in $state.Libraries) { Show-TextReport $lib }; Save-EwState $state $StatePath; return }
if ($List) { Start-NonInteractive $state $cfg; return }

# Interactive GUI
$interactive = [Environment]::UserInteractive -and -not [Console]::IsInputRedirected
if (-not $interactive) { Write-Host '(non-interactive session - running CLI mode)'; Start-NonInteractive $state $cfg; return }

    $result = Show-Gui $state $cfg
    Save-EwState $state $StatePath
    if ($result -eq 'quit' -or $result -eq 'done') {
        $plan = Get-EwPlan $state
        Show-EwPlan $plan
        if ($plan.Moves.Count -gt 0 -and -not $WhatIf) { Start-EwExecute $state $plan }
    elseif ($WhatIf) { Write-Host '[WhatIf] nothing executed.' }
    Save-EwState $state $StatePath
}
