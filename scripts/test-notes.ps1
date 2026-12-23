# 测试包更新说明：只服务测试包，不影响正式更新文档。
#
# 做法：每次打测试包时，把 changelog/unreleased 里当前对外条目（新增 / 优化 / 修复）
# 存成 test-snapshot.json；下一次打包时和上一个测试包的快照做差集，把新增/改动条目写成
# publish\release\<label>\TEST-NOTES.md。文档优先用精简版 release-notes.md（与正式更新弹窗
# 同一份文案），release-notes.md 为空时才回落到 changelog/unreleased 明细。
# 只读 changelog/unreleased，不修改任何主更新文档
# （release-notes.md / released.md / update.json / RELEASE-NOTES.md 都不动）。
#
# Usage:
#   .\scripts\test-notes.ps1 -ReleaseDir publish\release\1.1.8-beta.4 -Label 1.1.8-beta.4
#   .\scripts\test-notes.ps1 -ReleaseDir publish\release\1.1.8-beta.4 -Label 1.1.8-beta.4 -Platform macos
# 由 package-setup.ps1 在测试通道打包完成后自动调用。
param(
    [Parameter(Mandatory = $true)][string]$ReleaseDir,
    [Parameter(Mandatory = $true)][string]$Label,
    [ValidateSet("windows", "macos")][string]$Platform = "windows",
    [string]$ReleaseRoot = ""
)

$ErrorActionPreference = "Stop"

$root = Split-Path -Parent $PSScriptRoot
if (-not $ReleaseRoot) { $ReleaseRoot = Join-Path $root "publish\release" }
if (-not [System.IO.Path]::IsPathRooted($ReleaseDir)) {
    $ReleaseDir = Join-Path (Get-Location).Path $ReleaseDir
}
if (-not (Test-Path -LiteralPath $ReleaseDir)) {
    New-Item -ItemType Directory -Path $ReleaseDir -Force | Out-Null
}

$PublicSections = @("新增", "优化", "修复")
$files = if ($Platform -eq "macos") { @("macos", "shared") } else { @("windows", "shared") }
$snapshotName = "test-snapshot.json"
$utf8 = New-Object System.Text.UTF8Encoding($false)

function Read-SectionEntries([string]$path) {
    $theme = ""
    $result = @()
    if (-not (Test-Path -LiteralPath $path)) { return [pscustomobject]@{ Theme = $theme; Entries = $result } }
    $text = [System.IO.File]::ReadAllText($path)
    $current = $null
    $inComment = $false
    foreach ($raw in ($text -split "`r?`n")) {
        $line = $raw.Trim()
        if ($inComment) {
            if ($line.Contains("-->")) { $inComment = $false }
            continue
        }
        if ($line.StartsWith("<!--")) {
            if (-not $line.Contains("-->")) { $inComment = $true }
            continue
        }
        if ($line -match "^#\s+(.+)$") {
            if (-not $theme) { $theme = $Matches[1].Trim() }
            $current = $null
            continue
        }
        if ($line -match "^#{2,4}\s+(.+)$") {
            $name = $Matches[1].Trim()
            $current = if ($PublicSections -contains $name) { $name } else { $null }
            continue
        }
        if ($null -ne $current -and ($line -match "^[*-]\s+(.+)$")) {
            $body = $Matches[1].Trim()
            if ($body) { $result += [pscustomobject]@{ Section = $current; Text = $body } }
        }
    }
    return [pscustomobject]@{ Theme = $theme; Entries = $result }
}

function Get-HeadCommit {
    $prevEap = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    try {
        $hash = (& git -C $root rev-parse HEAD 2>$null)
        if ($LASTEXITCODE -eq 0 -and $hash) { return $hash.Trim() }
        return $null
    } finally {
        $ErrorActionPreference = $prevEap
    }
}

function Get-CommitsSince([string]$baseCommit, [string]$headCommit) {
    if (-not $baseCommit) { return @() }
    $prevEap = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    try {
        $lines = @(& git -C $root log "$baseCommit..$headCommit" --no-merges --pretty="- %s" 2>$null)
        if ($LASTEXITCODE -ne 0) { return @() }
        return @($lines | Where-Object { $_ -and $_.Trim() } | ForEach-Object { $_.Trim() })
    } finally {
        $ErrorActionPreference = $prevEap
    }
}

# ---- 当前未发布区的对外明细（按 新增/优化/修复 × windows/shared 顺序） ----
$byFile = @{}
foreach ($f in $files) {
    $byFile[$f] = @((Read-SectionEntries (Join-Path $root "changelog\unreleased\$f.md")).Entries)
}
$current = New-Object System.Collections.ArrayList
foreach ($sec in $PublicSections) {
    foreach ($f in $files) {
        foreach ($e in $byFile[$f]) {
            if ($e.Section -eq $sec) {
                [void]$current.Add([pscustomobject]@{ Platform = $f; Section = $sec; Text = $e.Text })
            }
        }
    }
}

# ---- 当前发版文案（release-notes.md，精简版，与正式更新弹窗同一份） ----
$live = Read-SectionEntries (Join-Path $root "changelog\unreleased\release-notes.md")

# ---- 找上一个测试包留下的快照（取最新的一份；当前目录里已有的快照视为 CI 下载下来的上一份） ----
$currentSnap = Join-Path $ReleaseDir $snapshotName
$candidates = New-Object System.Collections.ArrayList
if (Test-Path -LiteralPath $ReleaseRoot) {
    foreach ($d in @(Get-ChildItem -LiteralPath $ReleaseRoot -Directory -ErrorAction SilentlyContinue)) {
        if ($d.Name -notmatch '^\d+\.\d+\.\d+-(alpha|beta|rc)\.\d+$') { continue }
        $snap = Join-Path $d.FullName $snapshotName
        if (-not (Test-Path -LiteralPath $snap)) { continue }
        [void]$candidates.Add([pscustomobject]@{
            Path = [System.IO.Path]::GetFullPath($snap)
            Time = (Get-Item -LiteralPath $snap).LastWriteTimeUtc
        })
    }
}
if (Test-Path -LiteralPath $currentSnap) {
    $curFull = [System.IO.Path]::GetFullPath($currentSnap)
    $already = @($candidates | Where-Object { $_.Path -ieq $curFull }).Count -gt 0
    if (-not $already) {
        [void]$candidates.Add([pscustomobject]@{ Path = $curFull; Time = (Get-Item -LiteralPath $currentSnap).LastWriteTimeUtc })
    }
}

$prevObj = $null
$prevPath = $null
$prevLabel = $null
if ($candidates.Count -gt 0) {
    $picked = @($candidates | Sort-Object Time -Descending)[0]
    $prevPath = $picked.Path
    try {
        $prevObj = [System.IO.File]::ReadAllText($prevPath) | ConvertFrom-Json
        $prevLabel = if ($prevObj.label) { [string]$prevObj.label } else { Split-Path -Leaf (Split-Path -Parent $prevPath) }
    } catch {
        Write-Warning "上一个测试包快照读取失败，按首次生成处理: $prevPath"
        $prevObj = $null
        $prevLabel = $null
    }
}

$prevKeys = @{}
if ($prevObj) {
    foreach ($pe in @($prevObj.entries)) {
        if ($null -eq $pe) { continue }
        $sec = [string]$pe.section
        $txt = [string]$pe.text
        if ($txt) { $prevKeys[$sec + [string][char]1 + $txt] = $true }
    }
}

$added = New-Object System.Collections.ArrayList
foreach ($e in $current) {
    $key = $e.Section + [string][char]1 + $e.Text
    if ($prevKeys.ContainsKey($key)) { continue }
    [void]$added.Add($e)
}

# 精简版文案的差集：只统计新增/改写的句子
$prevLiveKeys = @{}
$hasPrevLive = $false
if ($prevObj -and ($prevObj.PSObject.Properties.Name -contains "releaseNotes") -and $prevObj.releaseNotes) {
    $hasPrevLive = $true
    foreach ($le in @($prevObj.releaseNotes.entries)) {
        if ($null -eq $le) { continue }
        $sec = [string]$le.section
        $txt = [string]$le.text
        if ($txt) { $prevLiveKeys[$sec + [string][char]1 + $txt] = $true }
    }
}

$liveAdded = New-Object System.Collections.ArrayList
foreach ($le in @($live.Entries)) {
    $key = $le.Section + [string][char]1 + $le.Text
    if ($hasPrevLive -and $prevLiveKeys.ContainsKey($key)) { continue }
    [void]$liveAdded.Add($le)
}

# ---- 生成 TEST-NOTES.md：优先精简版发版文案，没写时才回落明细 ----
$useLive = @($live.Entries).Count -gt 0
$shown = if ($useLive) { @($liveAdded) } else { @($added) }
$hasPrev = if ($useLive) { $hasPrevLive } else { $null -ne $prevObj }

$sb = New-Object System.Text.StringBuilder
[void]$sb.Append("# MiHomeHub 测试包更新：$Label`n`n")
if ($hasPrev) {
    [void]$sb.Append("对比上一个测试包：$prevLabel`n`n")
}
if ($useLive -and $live.Theme) {
    [void]$sb.Append("**$($live.Theme)**`n`n")
}
if ($shown.Count -gt 0) {
    foreach ($sec in $PublicSections) {
        $items = @($shown | Where-Object { $_.Section -eq $sec })
        if ($items.Count -eq 0) { continue }
        [void]$sb.Append("## $sec`n`n")
        foreach ($it in $items) { [void]$sb.Append("- $($it.Text)`n") }
        [void]$sb.Append("`n")
    }
} else {
    [void]$sb.Append("与上一个测试包相比，更新说明没有新增条目。`n`n")
    if ($prevObj) {
        $headCommit = Get-HeadCommit
        $prevCommit = if ($prevObj.commit) { [string]$prevObj.commit } else { $null }
        $commitLines = @()
        if ($headCommit -and $prevCommit -and $headCommit -ne $prevCommit) {
            $commitLines = @(Get-CommitsSince $prevCommit $headCommit)
        }
        if ($commitLines.Count -gt 0) {
            [void]$sb.Append("自上个测试包以来的提交：`n`n")
            foreach ($line in $commitLines) { [void]$sb.Append("$line`n") }
            [void]$sb.Append("`n")
        }
    }
}

[void]$sb.Append("（仅测试包可见，正式更新说明以发布版为准。）`n")
$outPath = Join-Path $ReleaseDir "TEST-NOTES.md"
[System.IO.File]::WriteAllText($outPath, $sb.ToString(), $utf8)

# ---- 写本次测试包快照，留给下一个测试包做对比 ----
$headCommit = Get-HeadCommit
$entryList = New-Object System.Collections.ArrayList
foreach ($e in $current) {
    [void]$entryList.Add([ordered]@{
        platform = $e.Platform
        section  = $e.Section
        text     = $e.Text
    })
}
$liveList = New-Object System.Collections.ArrayList
foreach ($le in @($live.Entries)) {
    [void]$liveList.Add([ordered]@{
        section = $le.Section
        text    = $le.Text
    })
}
$snapObj = [ordered]@{
    label        = $Label
    platform     = $Platform
    generatedAt  = (Get-Date).ToString("yyyy-MM-ddTHH:mm:ss")
    commit       = $headCommit
    entries      = @($entryList)
    releaseNotes = [ordered]@{
        theme   = $live.Theme
        entries = @($liveList)
    }
}
$snapJson = ($snapObj | ConvertTo-Json -Depth 6) + "`n"
[System.IO.File]::WriteAllText($currentSnap, $snapJson, $utf8)

# 只保留当前这一份 TEST-NOTES.md 与快照：清掉其它测试包目录里的旧文件，不保存上一个版本的文档
if (Test-Path -LiteralPath $ReleaseRoot) {
    $curFullDir = [System.IO.Path]::GetFullPath($ReleaseDir).TrimEnd('\') + '\'
    foreach ($d in @(Get-ChildItem -LiteralPath $ReleaseRoot -Directory -ErrorAction SilentlyContinue)) {
        if ($d.Name -notmatch '^\d+\.\d+\.\d+-(alpha|beta|rc)\.\d+$') { continue }
        $dFull = [System.IO.Path]::GetFullPath($d.FullName).TrimEnd('\') + '\'
        if ($dFull -ieq $curFullDir) { continue }
        foreach ($name in @("TEST-NOTES.md", $snapshotName)) {
            $old = Join-Path $d.FullName $name
            if (Test-Path -LiteralPath $old) {
                Remove-Item -LiteralPath $old -Force -ErrorAction SilentlyContinue
            }
        }
    }
}

if ($useLive) {
    if ($hasPrevLive) {
        Write-Host "Test notes: $outPath（对比 $prevLabel，精简文案新增 $($liveAdded.Count) 条）"
    } else {
        Write-Host "Test notes: $outPath（首次生成快照，精简文案共 $($live.Entries.Count) 条）"
    }
} elseif ($prevObj) {
    Write-Host "Test notes: $outPath（对比 $prevLabel，明细新增 $($added.Count) 条）"
} else {
    Write-Host "Test notes: $outPath（首次生成快照，明细共 $($added.Count) 条）"
}