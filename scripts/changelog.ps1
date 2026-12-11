# 变更说明流水线：累积记录 -> 打包带入更新说明 -> 发版整段封存
#
# 平台划分（版本号与 tag 全平台共享，所以按「平台」切，不按分支切）：
#   changelog/unreleased/windows.md  Windows 专属，只在 main 上写
#   changelog/unreleased/macos.md    macOS 专属，在 feat/macos 上写
#   changelog/unreleased/shared.md   平台中立，两边都可能追加
# 每个文件都用同一套分段：新增 / 优化 / 修复 / 内部。
#
# Usage:
#   .\scripts\changelog.ps1                                   # 查看三个文件的未发布条目
#   .\scripts\changelog.ps1 -Check                            # 有代码改动却没写说明时报错（发版前拦截）
#   .\scripts\changelog.ps1 -Check -AllowMissing               # 同上，但只警告不中断
#   .\scripts\changelog.ps1 -Notes -Platform windows           # 输出纯文本说明（给 update.json 的 notes）
#   .\scripts\changelog.ps1 -Notes -Platform macos -OutFile notes.txt
#   .\scripts\changelog.ps1 -Notes -Platform all -Format md    # 给 GitHub Release 正文（按平台分组）
#   .\scripts\changelog.ps1 -ReleaseNotes -Version 1.0.4      # 实时发版文案落成版本目录的 RELEASE-NOTES.md
#   .\scripts\changelog.ps1 -ReleaseNotes -DryRun             # 只看生成结果，不写文件
#   .\scripts\changelog.ps1 -Seal -Version 1.0.4              # 三个文件整段封存进 released.md，并生成 mac 说明快照
#   .\scripts\changelog.ps1 -Seal -Bump patch -DryRun         # 只看封存结果，不写文件
#   .\scripts\changelog.ps1 -Draft                            # 用上个 tag 以来的 git log 生成待润色草稿
#
# 约定：
#   「新增/优化/修复」对外（更新弹窗 + GitHub Release），「内部」只进 changelog/released.md。
#   -Notes 必须带 -Platform：Windows 用户不该看到 Mac 专属条目，反之亦然。
#   -Seal 一次封存全部平台（一个 tag 就是一个版本），只在整合后的 main 上执行。
#   最终对外文案是 changelog/unreleased/release-notes.md：边改边写，封存时自动写成
#   publish/release/<版本>/RELEASE-NOTES.md（更新弹窗 notes 与 GitHub Release 正文都读它）
#   和 changelog/release-notes/<版本>.md（入库留档，CI 在 tag 上读它），之后清空给下一版。
#   它没写内容时，对外说明仍回落到「新增/优化/修复」明细。
param(
    [switch]$Check,
    [switch]$Notes,
    [switch]$ReleaseNotes,
    [switch]$Seal,
    [switch]$Draft,
    [string]$Version,
    [ValidateSet("none", "patch", "minor", "major")][string]$Bump = "none",
    [string]$Date,
    [string]$OutFile,
    [ValidateSet("text", "md")][string]$Format = "text",
    [ValidateSet("all", "windows", "macos")][string]$Platform = "all",
    [switch]$DryRun,
    [switch]$AllowMissing
)

$ErrorActionPreference = "Stop"

$root = Split-Path -Parent $PSScriptRoot
$archivePath = Join-Path $root "changelog/released.md"
$unreleasedDir = Join-Path $root "changelog/unreleased"
$legacyPath = Join-Path $root "changelog/unreleased.md"
$projectPath = Join-Path $root "MiHomeHub.csproj"
$macNotesDir = Join-Path $root "build/macos"
$liveNotesPath = Join-Path $unreleasedDir "release-notes.md"
# 每版最终文案留一份可提交的副本：publish/ 被 gitignore，CI 在 tag 上只能读仓库里的文件
$archiveNotesDir = Join-Path $root "changelog/release-notes"

# 实时发版文案的预算：最终会进更新弹窗与 Release 正文，超了就开始丢重点。
$LiveNotesMaxItems = 16
$LiveNotesMaxChars = 600

$Sections = @("新增", "优化", "修复", "内部")
$PublicSections = @("新增", "优化", "修复")
$PlatformKeys = @("windows", "macos", "shared")
$PlatformFiles = @{ windows = "windows.md"; macos = "macos.md"; shared = "shared.md" }
$PlatformLabels = @{ windows = "Windows"; macos = "macOS"; shared = "共用" }
$anchor = "<!-- new-release-here -->"

function Read-Text([string]$path) {
    if (-not (Test-Path -LiteralPath $path)) { throw "文件不存在: $path" }
    return [System.IO.File]::ReadAllText($path)
}

function Write-Text([string]$path, [string]$text) {
    $dir = Split-Path -Parent $path
    if ($dir -and -not (Test-Path -LiteralPath $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
    $hasBom = $false
    if (Test-Path -LiteralPath $path) {
        $bytes = [System.IO.File]::ReadAllBytes($path)
        $hasBom = ($bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF)
    }
    $encoding = New-Object System.Text.UTF8Encoding($hasBom)
    [System.IO.File]::WriteAllText($path, $text, $encoding)
}

function Detect-NewLine([string]$text) {
    if ($text.Contains("`r`n")) { return "`r`n" }
    return "`n"
}

function New-EntryTable {
    $t = @{}
    foreach ($s in $Sections) { $t[$s] = New-Object System.Collections.ArrayList }
    return $t
}

function New-PlatformBlocks {
    $b = @{}
    foreach ($k in $PlatformKeys) { $b[$k] = New-EntryTable }
    return $b
}

# 解析：未发布区用 "## 段落"，已封存区用 "### / #### 段落"；取 "- xxx" 条目，跳过 HTML 注释。
function Parse-Entries([string]$text) {
    $entries = New-EntryTable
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
        if ($line -match "^#{1,4}\s+(.+)$") {
            $name = $Matches[1].Trim()
            if ($Sections -contains $name) { $current = $name } else { $current = $null }
            continue
        }
        if ($null -ne $current -and ($line -match "^[*-]\s+(.+)$")) {
            $body = $Matches[1].Trim()
            if ($body) { [void]$entries[$current].Add($body) }
        }
    }
    return $entries
}

function Add-Entries($target, $source) {
    foreach ($s in $Sections) {
        foreach ($item in $source[$s]) { [void]$target[$s].Add($item) }
    }
}

function Get-TotalCount($entries) {
    $n = 0
    foreach ($s in $Sections) { $n += $entries[$s].Count }
    return $n
}

function Get-PublicCount($entries) {
    $n = 0
    foreach ($s in $PublicSections) { $n += $entries[$s].Count }
    return $n
}

function Test-Migrated { return (Test-Path -LiteralPath $unreleasedDir) }

# 读取某个平台文件；未迁移的旧仓库把 changelog/unreleased.md 当作 Windows 侧内容。
function Get-PlatformEntries([string]$key) {
    if (Test-Migrated) {
        $path = Join-Path $unreleasedDir $PlatformFiles[$key]
        if (Test-Path -LiteralPath $path) { return (Parse-Entries (Read-Text $path)) }
        return (New-EntryTable)
    }
    if ($key -eq "windows" -and (Test-Path -LiteralPath $legacyPath)) {
        return (Parse-Entries (Read-Text $legacyPath))
    }
    return (New-EntryTable)
}

function Get-UnreleasedBlocks {
    $blocks = New-PlatformBlocks
    foreach ($k in $PlatformKeys) { $blocks[$k] = Get-PlatformEntries $k }
    return $blocks
}

# 某个平台在更新弹窗里该看到的条目：本平台 + 共用；all 为三份全给。
function Merge-ForPlatform($blocks, [string]$platform) {
    $merged = New-EntryTable
    if ($platform -eq "all") {
        foreach ($k in $PlatformKeys) { Add-Entries $merged $blocks[$k] }
        return $merged
    }
    Add-Entries $merged $blocks[$platform]
    Add-Entries $merged $blocks["shared"]
    return $merged
}

function Read-ProjectVersion([string]$path) {
    $text = Read-Text $path
    $m = [regex]::Match($text, "<Version>([^<]+)</Version>")
    if (-not $m.Success) { throw "Cannot find <Version> in $path" }
    return $m.Groups[1].Value.Trim()
}

function Step-Version([string]$current, [string]$kind) {
    $parts = $current.Split(".")
    if ($parts.Count -ne 3) { throw "Version must be major.minor.patch, got '$current'" }
    $major = [int]$parts[0]; $minor = [int]$parts[1]; $patch = [int]$parts[2]
    switch ($kind) {
        "major" { $major++; $minor = 0; $patch = 0 }
        "minor" { $minor++; $patch = 0 }
        "patch" { $patch++ }
    }
    return "$major.$minor.$patch"
}

function Test-InRepo {
    & git -C $root rev-parse --git-dir *> $null
    return ($LASTEXITCODE -eq 0)
}

function Get-BaseRef {
    # 调用方（release.ps1）可能以 ErrorActionPreference=Stop 运行：git 往 stderr 打的
    # LF/CRLF 之类提示会被当成终止性错误，这里局部降级，只关心 git 的输出与退出码。
    $prevEap = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    try {
        $tag = (& git -C $root describe --tags --abbrev=0 --match "v*" 2>$null)
        if ($LASTEXITCODE -eq 0 -and $tag) { return $tag.Trim() }
        $first = (& git -C $root rev-list --max-parents=0 HEAD 2>$null | Select-Object -First 1)
        if ($LASTEXITCODE -eq 0 -and $first) { return $first.Trim() }
        return $null
    } finally {
        $ErrorActionPreference = $prevEap
    }
}

# 自上个版本 tag 起有改动的源码文件（不含文档、生成产物、变更说明本身）。
function Get-ChangedCodeFiles {
    $base = Get-BaseRef
    if (-not $base) { return @() }
    $raw = @()
    $prevEap = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    try {
        $raw += @(& git -C $root diff --name-only $base -- 2>$null)
        $raw += @(& git -C $root ls-files --others --exclude-standard 2>$null)
    } finally {
        $ErrorActionPreference = $prevEap
    }

    $codeExt = @(".cs", ".axaml", ".ps1", ".cmd", ".csproj", ".iss", ".sln", ".sh")
    $skipDirs = @("publish/", "obj/", "bin/", "artifacts/", "scratch/", "showreel/", "docs/", "changelog/",
        ".mimocode/", ".workbuddy/", ".trae-html-share-packages/", "_icon_debug/", "NVIDIA Corporation/")

    $result = New-Object System.Collections.ArrayList
    foreach ($f in $raw) {
        if (-not $f) { continue }
        $path = $f.Trim().Replace("\", "/")
        $skip = $false
        foreach ($d in $skipDirs) { if ($path.StartsWith($d)) { $skip = $true; break } }
        if ($skip) { continue }
        $ext = [System.IO.Path]::GetExtension($path).ToLowerInvariant()
        if (-not ($codeExt -contains $ext)) { continue }
        if (-not $result.Contains($path)) { [void]$result.Add($path) }
    }
    return @($result)
}

function Format-TextNotes($blocks, [string]$platform) {
    $lines = New-Object System.Collections.ArrayList
    $keys = if ($platform -eq "all") { $PlatformKeys } else { @($platform, "shared") }
    foreach ($s in $PublicSections) {
        foreach ($k in $keys) {
            foreach ($item in $blocks[$k][$s]) {
                $tag = if ($platform -eq "all") { "【$($PlatformLabels[$k])】" } else { "" }
                [void]$lines.Add("【$s】$tag$item")
            }
        }
    }
    return (($lines -join "`n"))
}

function Format-MarkdownNotes($blocks, [string]$platform) {
    $sb = New-Object System.Text.StringBuilder
    $keys = if ($platform -eq "all") { $PlatformKeys } else { @($platform, "shared") }

    if ($platform -eq "all") {
        # GitHub Release 正文：按平台分块，共用只出现一次
        foreach ($k in $PlatformKeys) {
            $hasAny = $false
            foreach ($s in $PublicSections) { if ($blocks[$k][$s].Count -gt 0) { $hasAny = $true } }
            if (-not $hasAny) { continue }
            [void]$sb.Append("### $($PlatformLabels[$k])`n`n")
            foreach ($s in $PublicSections) {
                if ($blocks[$k][$s].Count -eq 0) { continue }
                [void]$sb.Append("#### $s`n`n")
                foreach ($item in $blocks[$k][$s]) { [void]$sb.Append("- $item`n") }
                [void]$sb.Append("`n")
            }
        }
    } else {
        $merged = New-EntryTable
        foreach ($k in $keys) { Add-Entries $merged $blocks[$k] }
        foreach ($s in $PublicSections) {
            if ($merged[$s].Count -eq 0) { continue }
            [void]$sb.Append("### $s`n`n")
            foreach ($item in $merged[$s]) { [void]$sb.Append("- $item`n") }
            [void]$sb.Append("`n")
        }
    }
    return $sb.ToString().TrimEnd()
}

# 从 changelog/released.md 取某个已封存版本，按平台分块还原。
# 兼容旧格式：`### 新增`（没有平台标题）的版本视为全平台共用。
function Read-ArchivedBlocks([string]$version) {
    $blocks = New-PlatformBlocks
    $text = Read-Text $archivePath
    $pattern = "(?m)^##\s+\[$([regex]::Escape($version))\][\s\S]*?(?=^##\s+\[|\z)"
    $m = [regex]::Match($text, $pattern)
    if (-not $m.Success) { return $null }

    $curPlatform = "shared"
    $curSection = $null
    foreach ($raw in ($m.Value -split "`r?`n")) {
        $line = $raw.Trim()
        if ($line -match "^##\s+\[") { continue }
        if ($line -match "^###\s+(.+)$") {
            $h = $Matches[1].Trim()
            if ($Sections -contains $h) {
                # 旧格式：平台标题缺失，按共用处理，两个平台都能读到
                $curPlatform = "shared"; $curSection = $h
            } elseif ($h -match "^(Windows|windows)") {
                $curPlatform = "windows"; $curSection = $null
            } elseif ($h -match "^(macOS|Mac|macos)") {
                $curPlatform = "macos"; $curSection = $null
            } elseif ($h -match "^(共用|共享|通用)") {
                $curPlatform = "shared"; $curSection = $null
            } else {
                $curSection = $null
            }
            continue
        }
        if ($line -match "^####\s+(.+)$") {
            $h = $Matches[1].Trim()
            $curSection = if ($Sections -contains $h) { $h } else { $null }
            continue
        }
        if ($null -ne $curSection -and ($line -match "^[*-]\s+(.+)$")) {
            [void]$blocks[$curPlatform][$curSection].Add($Matches[1].Trim())
        }
    }
    return $blocks
}

function Get-BlocksFor([string]$version) {
    $blocks = Get-UnreleasedBlocks
    $total = 0
    foreach ($k in $PlatformKeys) { $total += (Get-TotalCount $blocks[$k]) }
    if ($total -gt 0) { return $blocks }
    if ($version) {
        $archived = Read-ArchivedBlocks $version
        if ($archived) { return $archived }
    }
    return $blocks
}

# ---- 实时发版文案：changelog/unreleased/release-notes.md ----
# 结构：一行 "# 主题"（只列功能名）+ 新增 / 优化 / 修复 三段，每条一句话；「内部」不写这里。
function Get-LiveNotes {
    if (-not (Test-Path -LiteralPath $liveNotesPath)) { return $null }
    $text = Read-Text $liveNotesPath
    $title = $null
    $inComment = $false
    foreach ($raw in ($text -split "`r?`n")) {
        $t = $raw.Trim()
        if ($inComment) { if ($t.Contains("-->")) { $inComment = $false }; continue }
        if ($t.StartsWith("<!--")) { if (-not $t.Contains("-->")) { $inComment = $true }; continue }
        if ($t -match "^#\s+(.+)$") { $title = $Matches[1].Trim(); break }
    }
    return [pscustomobject]@{ Title = $title; Entries = (Parse-Entries $text) }
}

function Get-LiveNotesStats($notes) {
    $chars = 0
    foreach ($s in $PublicSections) {
        foreach ($item in $notes.Entries[$s]) { $chars += $item.Length }
    }
    return [pscustomobject]@{ Count = (Get-PublicCount $notes.Entries); Chars = $chars }
}

function Test-LiveNotesBudget($notes) {
    $stats = Get-LiveNotesStats $notes
    if ($stats.Count -gt $LiveNotesMaxItems -or $stats.Chars -gt $LiveNotesMaxChars) {
        Write-Warning ("[changelog] 发版文案 $($stats.Count) 条 / $($stats.Chars) 字，超过 $LiveNotesMaxItems 条 / $LiveNotesMaxChars 字：" +
            "更新弹窗要折叠好几次。按主题再合两条，细节留在 changelog/unreleased/ 明细里。")
    }
    return $stats
}

function Format-LiveNotesMarkdown($notes, [string]$version) {
    $head = if ($notes.Title) { "# MiHomeHub $version：$($notes.Title)" } else { "# MiHomeHub $version" }
    $sb = New-Object System.Text.StringBuilder
    [void]$sb.Append($head + "`n`n")
    foreach ($s in $PublicSections) {
        if ($notes.Entries[$s].Count -eq 0) { continue }
        [void]$sb.Append("## $s`n`n")
        foreach ($item in $notes.Entries[$s]) { [void]$sb.Append("- $item`n") }
        [void]$sb.Append("`n")
    }
    return ($sb.ToString().TrimEnd() + "`n")
}

function Get-VersionNotesPath([string]$version) {
    return (Join-Path $root "publish\release\$version\RELEASE-NOTES.md")
}

# 写两处：版本目录给本地打包 / 发布直接读，changelog/release-notes 给 CI 与仓库留档。
function Write-ReleaseNotesCopy($notes, [string]$version) {
    $md = Format-LiveNotesMarkdown $notes $version
    $targets = @((Get-VersionNotesPath $version), (Join-Path $archiveNotesDir "$version.md"))
    foreach ($p in $targets) { Write-Text $p $md }
    return $targets
}

# ---- 模式：查看状态（默认） ----
if (-not ($Check -or $Notes -or $ReleaseNotes -or $Seal -or $Draft)) {
    $blocks = Get-UnreleasedBlocks
    $total = 0
    $pub = 0
    foreach ($k in $PlatformKeys) {
        $n = Get-TotalCount $blocks[$k]
        $total += $n
        $pub += Get-PublicCount $blocks[$k]
        Write-Host ("[{0}] {1} 条" -f $PlatformLabels[$k], $n)
        foreach ($s in $Sections) {
            if ($blocks[$k][$s].Count -eq 0) { continue }
            Write-Host "  [$s]"
            foreach ($item in $blocks[$k][$s]) { Write-Host "    - $item" }
        }
    }
    Write-Host ""
    Write-Host "当前版本:   $(Read-ProjectVersion $projectPath)"
    Write-Host "未发布条目: $total 条（对外 $pub 条 / 内部 $($total - $pub) 条）"
    if ($total -eq 0) {
        Write-Host "提示: 还没有未发布条目，改完代码请追加到 changelog/unreleased/ 对应文件（windows / macos / shared）。"
    }
    $liveNotes = Get-LiveNotes
    if ($liveNotes -and (Get-PublicCount $liveNotes.Entries) -gt 0) {
        $liveStats = Get-LiveNotesStats $liveNotes
        Write-Host "发版文案:   $($liveStats.Count) 条 / $($liveStats.Chars) 字（changelog/unreleased/release-notes.md）"
    } else {
        Write-Host "发版文案:   还没写（changelog/unreleased/release-notes.md，发版时给更新弹窗和 Release 用）"
    }
    return
}

# ---- 模式：草稿 ----
if ($Draft) {
    $base = Get-BaseRef
    if (-not $base) { throw "找不到基线（既无 v* tag 也无提交历史）" }
    $log = @(& git -C $root log "$base..HEAD" --no-merges --pretty="- %s" 2>$null)
    $files = Get-ChangedCodeFiles
    Write-Output "<!-- git 草稿：请改写成用户视角后粘进 changelog/unreleased/ 对应文件 -->"
    Write-Output ""
    if ($log.Count -eq 0) { Write-Output "（$base 之后没有新提交）" } else { Write-Output ($log -join "`n") }
    if ($files.Count -gt 0) {
        Write-Output ""
        Write-Output "改动文件（供归纳）："
        foreach ($f in $files) { Write-Output "- $f" }
    }
    return
}

# ---- 模式：检查 ----
if ($Check) {
    $blocks = Get-UnreleasedBlocks
    $total = 0
    foreach ($k in $PlatformKeys) { $total += (Get-TotalCount $blocks[$k]) }
    $files = @()
    if (Test-InRepo) { $files = Get-ChangedCodeFiles }

    if ($files.Count -gt 0 -and $total -eq 0) {
        $base = Get-BaseRef
        $msg = "自 $base 以来有 $($files.Count) 个源码文件改动，但 changelog/unreleased/ 里没有任何条目。"
        $msg += "`n请在对应文件补写说明（windows / macos / shared，纯内部改动写进「内部」），或加 -AllowMissing 跳过。`n改动文件:"
        foreach ($f in ($files | Select-Object -First 12)) { $msg += "`n  $f" }
        if ($files.Count -gt 12) { $msg += "`n  ...（其余 $($files.Count - 12) 个省略）" }
        if ($AllowMissing) { Write-Warning $msg } else { throw $msg }
    } elseif ($files.Count -gt 0 -and
        ((Get-PublicCount $blocks["windows"]) -eq 0) -and
        ((Get-PublicCount $blocks["macos"]) -eq 0) -and
        ((Get-PublicCount $blocks["shared"]) -eq 0)) {
        Write-Warning ("有 $($files.Count) 个源码文件改动，但对外条目为 0（只有「内部」条目）。" +
            "如果这次改动用户看得见，请在「新增/优化/修复」补一条。")
    }

    $pub = (Get-PublicCount $blocks["windows"]) + (Get-PublicCount $blocks["macos"]) + (Get-PublicCount $blocks["shared"])
    $liveNotes = Get-LiveNotes
    $hasLiveNotes = $liveNotes -and (Get-PublicCount $liveNotes.Entries) -gt 0
    $liveStats = $null
    if ($files.Count -gt 0 -and $pub -gt 0 -and -not $hasLiveNotes) {
        Write-Warning ("未发布区有 $pub 条对外明细，但 changelog/unreleased/release-notes.md 还没有发版文案：" +
            "更新弹窗和 GitHub Release 会退回整段明细，发版前记得按用户视角收一遍。")
    } elseif ($hasLiveNotes) {
        $liveStats = Test-LiveNotesBudget $liveNotes
    }
    $livePart = if ($liveStats) { "，发版文案 $($liveStats.Count) 条 / $($liveStats.Chars) 字" } else { "" }
    Write-Host "[changelog] OK: 未发布 $total 条（对外 $pub 条$livePart）"
    return
}

# ---- 模式：实时发版文案落成版本目录的 RELEASE-NOTES.md ----
# 打包读这份写 update.json 的 notes，发布时也拿它当 GitHub Release 正文。
if ($ReleaseNotes) {
    $liveNotes = Get-LiveNotes
    if (-not $liveNotes -or (Get-PublicCount $liveNotes.Entries) -eq 0) {
        Write-Host "[changelog] changelog/unreleased/release-notes.md 还没有内容，本次沿用 changelog 明细生成更新说明。"
        return
    }
    if (-not $Version -and -not $DryRun) {
        throw "写版本目录的 RELEASE-NOTES.md 必须带 -Version（例如 -Version 1.1.4）；只看预览可用 -DryRun。"
    }
    $version = if ($Version) { $Version.Trim().TrimStart([char[]]"vV") } else { Read-ProjectVersion $projectPath }
    $liveStats = Test-LiveNotesBudget $liveNotes
    if ($DryRun -and -not $Version) {
        Write-Host "[changelog] 未指定 -Version，按 csproj 当前版本 $version 预览。"
    }
    if ($DryRun) {
        Write-Host "==== 将写入 publish/release/$version/RELEASE-NOTES.md 与 changelog/release-notes/$version.md（$($liveStats.Count) 条 / $($liveStats.Chars) 字） ===="
        Write-Output (Format-LiveNotesMarkdown $liveNotes $version)
        return
    }
    $targets = Write-ReleaseNotesCopy $liveNotes $version
    Write-Host "[changelog] 发版文案已写入 $($targets -join '、')（$($liveStats.Count) 条 / $($liveStats.Chars) 字）"
    return
}

# ---- 模式：输出更新说明 ----
if ($Notes) {
    $blocks = Get-BlocksFor $Version
    $merged = Merge-ForPlatform $blocks $Platform
    if ((Get-PublicCount $merged) -eq 0) {
        Write-Warning "[changelog] 没有 $Platform 侧的对外条目（「新增/优化/修复」全为空），更新说明将为空。"
        # 给了 -OutFile 就写一个空文件：调用方（CI）按路径取正文，文件缺失会让发布步骤直接失败
        if ($OutFile) { Write-Text $OutFile "" }
        return
    }
    $body = if ($Format -eq "md") { Format-MarkdownNotes $blocks $Platform } else { Format-TextNotes $blocks $Platform }
    if ($Format -ne "md" -and $body.Length -gt 600) {
        Write-Warning "[changelog] 更新说明 $($body.Length) 字，弹窗折叠预览为 180 字，建议精简到 3~5 条。"
    }

    if ($OutFile) {
        Write-Text $OutFile ($body + "`n")
        Write-Host "已写入: $OutFile"
    } else {
        Write-Output $body
    }
    return
}

# ---- 模式：封存 ----
if ($Seal) {
    $blocks = Get-UnreleasedBlocks
    $total = 0
    foreach ($k in $PlatformKeys) { $total += (Get-TotalCount $blocks[$k]) }
    if ($total -eq 0) { throw "changelog/unreleased/ 没有条目，无可封存。" }

    $currentVersion = Read-ProjectVersion $projectPath
    if ($Version) {
        if ($Bump -ne "none") { throw "Use either -Version or -Bump, not both." }
        $targetVersion = $Version.Trim().TrimStart([char[]]"vV")
        if (-not [regex]::IsMatch($targetVersion, "^\d+\.\d+\.\d+$")) {
            throw "Invalid -Version '$Version' (expected major.minor.patch)"
        }
    } elseif ($Bump -ne "none") {
        $targetVersion = Step-Version $currentVersion $Bump
    } else {
        $targetVersion = $currentVersion
    }

    $day = if ($Date) { $Date } else { (Get-Date).ToString("yyyy-MM-dd") }
    $text = Read-Text $archivePath
    $nl = Detect-NewLine $text

    # 实时发版文案：有内容就落成本版本的 RELEASE-NOTES.md（update.json 的 notes 与 Release 正文都读它）
    $liveNotes = Get-LiveNotes
    $liveNotesStats = $null
    $liveNotesTarget = $null
    if ($liveNotes -and (Get-PublicCount $liveNotes.Entries) -gt 0) {
        $liveNotesStats = Test-LiveNotesBudget $liveNotes
        $liveNotesTarget = Get-VersionNotesPath $targetVersion
    } else {
        $liveNotes = $null
    }

    # 一个版本块里按平台分组：### Windows / ### macOS / ### 共用，各自带 #### 分段
    $sb = New-Object System.Text.StringBuilder
    [void]$sb.Append("## [$targetVersion] - $day$nl$nl")
    foreach ($k in $PlatformKeys) {
        $hasAny = $false
        foreach ($s in $Sections) { if ($blocks[$k][$s].Count -gt 0) { $hasAny = $true } }
        if (-not $hasAny) { continue }
        [void]$sb.Append("### $($PlatformLabels[$k])$nl$nl")
        foreach ($s in $Sections) {
            if ($blocks[$k][$s].Count -eq 0) { continue }
            [void]$sb.Append("#### $s$nl$nl")
            foreach ($item in $blocks[$k][$s]) { [void]$sb.Append("- $item$nl") }
            [void]$sb.Append($nl)
        }
    }
    $block = $sb.ToString().TrimEnd() + $nl

    if ($text.Contains($anchor)) {
        $idx = $text.IndexOf($anchor) + $anchor.Length
        $updated = $text.Substring(0, $idx) + $nl + $nl + $block + $text.Substring($idx)
    } elseif ($text -match "(?m)^##\s+\[") {
        $idx = $text.IndexOf("## [")
        $updated = $text.Substring(0, $idx) + $block + $text.Substring($idx)
    } else {
        $updated = $text.TrimEnd() + $nl + $nl + $block
    }

    # 清空未发布区：删掉 "- " 条目行，保留顶部说明与四个分段标题（注释内的示例行不动）
    function Reset-File([string]$path, [switch]$DropTitle) {
        if (-not (Test-Path -LiteralPath $path)) { return $null }
        $template = Read-Text $path
        $resetLines = New-Object System.Collections.ArrayList
        $inComment = $false
        foreach ($raw in ($template -split "`r?`n")) {
            $t = $raw.Trim()
            if ($inComment) {
                [void]$resetLines.Add($raw)
                if ($t.Contains("-->")) { $inComment = $false }
                continue
            }
            if ($t.StartsWith("<!--")) {
                [void]$resetLines.Add($raw)
                if (-not $t.Contains("-->")) { $inComment = $true }
                continue
            }
            if ($t -match "^[*-]\s+") { continue }
            # 发版文案的「# 主题」属于这一版，下一版重新写
            if ($DropTitle -and $t -match "^#\s+") { continue }
            # 删掉标题 / 条目后别留下连着几行的空行
            if (-not $t -and $resetLines.Count -gt 0 -and -not ([string]$resetLines[$resetLines.Count - 1]).Trim()) { continue }
            [void]$resetLines.Add($raw)
        }
        return ((($resetLines -join $nl).TrimEnd()) + $nl)
    }

    $resetPaths = New-Object System.Collections.ArrayList
    if (Test-Migrated) {
        foreach ($k in $PlatformKeys) { [void]$resetPaths.Add((Join-Path $unreleasedDir $PlatformFiles[$k])) }
    } elseif (Test-Path -LiteralPath $legacyPath) {
        [void]$resetPaths.Add($legacyPath)
    }

    # macOS 的更新清单在打包时读这份快照：本机没装 pwsh 也能用，CI 与本地一致
    $macNotesPath = Join-Path $macNotesDir "notes-$targetVersion.txt"
    $macMerged = Merge-ForPlatform $blocks "macos"
    $macNotes = if ((Get-PublicCount $macMerged) -gt 0) { (Format-TextNotes $blocks "macos") + $nl } else { $null }

    if ($DryRun) {
        Write-Host "==== 将写入 changelog/released.md ===="
        Write-Output $block
        if ($macNotes) {
            Write-Host "==== 将写入 $macNotesPath（macOS 更新说明快照） ===="
            Write-Output $macNotes
        }
        if ($liveNotes) {
            Write-Host "==== 将写入 $liveNotesTarget 与 changelog/release-notes/$targetVersion.md（发版文案，$($liveNotesStats.Count) 条 / $($liveNotesStats.Chars) 字） ===="
            Write-Output (Format-LiveNotesMarkdown $liveNotes $targetVersion)
        }
        Write-Host "==== 版本 $targetVersion（csproj 当前 $currentVersion），共 $total 条 ===="
        return
    }

    Write-Text $archivePath $updated
    foreach ($p in $resetPaths) {
        $reset = Reset-File $p
        if ($reset) { Write-Text $p $reset }
    }
    if ($macNotes) { Write-Text $macNotesPath $macNotes }
    if ($liveNotes) {
        [void](Write-ReleaseNotesCopy $liveNotes $targetVersion)
        $liveReset = Reset-File $liveNotesPath -DropTitle
        if ($liveReset) { Write-Text $liveNotesPath $liveReset }
    }

    Write-Host ("[changelog] 已封存 $targetVersion 到 changelog/released.md（共用 $(Get-TotalCount $blocks['shared']) 条 / " +
        "Windows $(Get-TotalCount $blocks['windows']) 条 / macOS $(Get-TotalCount $blocks['macos']) 条），未发布区已清空。")
    if ($macNotes) { Write-Host "[changelog] macOS 更新说明快照: $macNotesPath" }
    if ($liveNotes) { Write-Host "[changelog] 发版文案: $liveNotesTarget + changelog/release-notes/$targetVersion.md（实时稿已重置为下一版空白稿）" }
    return
}
