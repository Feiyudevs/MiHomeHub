# Build the self-contained MiHomeHub installer (embedded payload, no Inno Setup).
#
# Usage:
#   .\scripts\package-setup.ps1                       # use current csproj version, publish main app too
#   .\scripts\package-setup.ps1 -SkipMainPublish      # main exe already published by release.ps1
#   .\scripts\package-setup.ps1 -Version 1.0.1
#   .\scripts\package-setup.ps1 -Channel test -ExpiresDays 7   # 测试通道清单（不覆盖仓库根 update.json）
#   .\scripts\package-setup.ps1 -Channel test -Stage beta      # 测试包版本号 1.1.3-beta.1（默认阶段；alpha 给自己）
#   .\scripts\package-setup.ps1 -PublicBuild          # 纯开源包：清空后台地址与 app_id，也不带本机覆盖
#
# Output: publish\release\<version>\MiHomeHub-Setup-<version>-win-x64.exe
#         测试通道同时生成 TEST-NOTES.md（对比上一个测试包的更新差异）与 test-snapshot.json
param(
    [string]$Rid = "win-x64",
    [string]$Version,
    [switch]$SkipMainPublish,
    [switch]$PublicBuild,
    [string]$Notes = "",
    [ValidateSet("stable", "test")][string]$Channel = "stable",
    [ValidateSet("alpha", "beta", "rc")][string]$Stage = "beta",
    [int]$TestNo = 0,
    [int]$ExpiresDays = 0
)

$ErrorActionPreference = "Stop"

$root = Split-Path -Parent $PSScriptRoot
$proj = Join-Path $root "MiHomeHub.csproj"
$shellProj = Join-Path $root "installer\MiHomeHub.Setup\MiHomeHub.Setup.csproj"
$publishScript = Join-Path $PSScriptRoot "publish-sc.ps1"
$publishDir = Join-Path $root "publish\sc-$Rid"
$exeName = "MiHomeHub.exe"

function Read-FileText([string]$path) {
    return [System.IO.File]::ReadAllText($path)
}

function Get-Sha256([string]$path) {
    $sha = [System.Security.Cryptography.SHA256]::Create()
    $stream = [System.IO.File]::OpenRead($path)
    try { $bytes = $sha.ComputeHash($stream) }
    finally { $stream.Dispose(); $sha.Dispose() }
    return ([System.BitConverter]::ToString($bytes) -replace "-", "").ToLowerInvariant()
}

function Read-ProjectVersion([string]$path) {
    $text = Read-FileText $path
    $m = [regex]::Match($text, '<Version>([^<]+)</Version>')
    if (-not $m.Success) { throw "Cannot find <Version> in $path" }
    return $m.Groups[1].Value.Trim()
}

function Remove-DirWithRetry([string]$path) {
    if (-not (Test-Path -LiteralPath $path)) { return }
    for ($i = 0; $i -lt 10; $i++) {
        try {
            Remove-Item -LiteralPath $path -Recurse -Force -ErrorAction Stop
            return
        } catch {
            Start-Sleep -Milliseconds 400
        }
    }
    Write-Warning "Could not remove temp dir: $path"
}

# ---- resolve version ----
$targetVersion = if ($Version) { $Version.Trim().TrimStart([char[]]"vV") } else { Read-ProjectVersion $proj }
if (-not [regex]::IsMatch($targetVersion, '^\d+\.\d+\.\d+$')) {
    throw "Invalid version '$targetVersion' (expected major.minor.patch)"
}

# 测试包序号：显式 -TestNo 优先，否则取「同版本 + 同阶段」下一个空号（1.1.3-alpha.2）。
$isTest = $Channel -eq "test"
$buildTestNo = 0
if ($isTest) {
    if ($TestNo -gt 0) {
        $buildTestNo = $TestNo
    } else {
        $releaseRoot = Join-Path $root "publish\release"
        $pattern = "^{0}-{1}\.(\d+)$" -f [regex]::Escape($targetVersion), [regex]::Escape($Stage)
        $used = @(Get-ChildItem -LiteralPath $releaseRoot -Directory -ErrorAction SilentlyContinue |
            Where-Object { $_.Name -match $pattern } |
            ForEach-Object { [int]$Matches[1] })
        $buildTestNo = if ($used.Count -gt 0) { ($used | Measure-Object -Maximum).Maximum + 1 } else { 1 }
    }
}

# ---- update notes: 本地版本目录 → 仓库留档 → 实时发版文案 → changelog 明细 ----
# publish/ 不入库：CI 打包时版本目录是空的，得读 changelog/release-notes 里封存的那份。
function Convert-NotesFile([string]$path) {
    $lines = New-Object System.Collections.ArrayList
    $inComment = $false
    foreach ($raw in [System.IO.File]::ReadAllLines($path)) {
        $t = $raw.Trim()
        if ($inComment) { if ($t.Contains("-->")) { $inComment = $false }; continue }
        if ($t.StartsWith("<!--")) { if (-not $t.Contains("-->")) { $inComment = $true }; continue }
        if (-not $t) { continue }
        if ($t -match "^#+\s") { continue }
        if ($t -match "^>\s*(.+)$") { $t = $Matches[1].Trim() }
        if ($t -match "^[*-]\s+(.+)$") { $t = $Matches[1].Trim() }
        elseif ($t -match "^\d+\.\s+(.+)$") { $t = $Matches[1].Trim() }
        if ($t) { [void]$lines.Add($t) }
    }
    return ($lines -join "`n")
}

$versionNotesFile = Join-Path $root "publish\release\$targetVersion\RELEASE-NOTES.md"
$archivedNotesFile = Join-Path $root "changelog\release-notes\$targetVersion.md"
# 弹窗精简版单独成文件：存在时 update.json 的 notes 优先用它，GitHub Release 仍用 <版本>.md
$popupNotesFile = Join-Path $root "changelog\release-notes\$targetVersion-popup.md"
if (-not $Notes -and $Channel -ne "test") {
    $notesCandidate = $null
    if (Test-Path -LiteralPath $popupNotesFile) { $notesCandidate = $popupNotesFile }
    elseif (Test-Path -LiteralPath $versionNotesFile) { $notesCandidate = $versionNotesFile }
    elseif (Test-Path -LiteralPath $archivedNotesFile) { $notesCandidate = $archivedNotesFile }
    if (-not $notesCandidate) {
        # 两个都没有：让 changelog.ps1 用实时稿生成一份（没写内容时不会产出文件）
        $changeScript = Join-Path $PSScriptRoot "changelog.ps1"
        if (Test-Path -LiteralPath $changeScript) {
            try { & $changeScript -ReleaseNotes -Version $targetVersion | Out-Null }
            catch { Write-Warning "changelog.ps1 -ReleaseNotes 失败，更新说明回落明细: $_" }
            if (Test-Path -LiteralPath $versionNotesFile) { $notesCandidate = $versionNotesFile }
        }
    }
    if ($notesCandidate) {
        $Notes = Convert-NotesFile $notesCandidate
        if ($Notes) { Write-Host "Update notes: 取自 $notesCandidate（$($Notes.Length) 字）" }
    }
}

# ---- update notes: 没有成品文案时从 changelog 读取（已封存的按版本取，未封存取未发布区） ----
# 这个清单是 Windows 的 update.json，只取 Windows + 共用条目，Mac 专属变化不进来。
if (-not $Notes) {
    $changeScript = Join-Path $PSScriptRoot "changelog.ps1"
    if (Test-Path -LiteralPath $changeScript) {
        $Notes = (@(& $changeScript -Notes -Version $targetVersion -Platform windows) -join "`n")
    }
}

if (-not $SkipMainPublish) {
    & $publishScript -Rid $Rid -Configuration Release -BuildChannel $Channel -BuildStage $Stage -BuildTestNo $buildTestNo
    if ($LASTEXITCODE -ne 0) { throw "publish-sc.ps1 failed with exit code $LASTEXITCODE" }
}

$exePath = Join-Path $publishDir $exeName
if (-not (Test-Path -LiteralPath $exePath)) { throw "published exe not found: $exePath" }

# ---- unique staging dirs: a previous run's leftover must never race this run ----
$runId = (Get-Date -Format "yyyyMMdd-HHmmss") + "-" + ([guid]::NewGuid().ToString("N").Substring(0, 6))
$stageRoot = Join-Path $root "publish\.setup"
$payloadDir = Join-Path $stageRoot "payload-$runId"
$zipPath = Join-Path $stageRoot "payload-$runId.zip"
$shellOut = Join-Path $stageRoot "shell-$runId"
New-Item -ItemType Directory -Path $payloadDir -Force | Out-Null

# ---- payload: main exe + license/notice files; never bundle stale builds ----
Copy-Item -LiteralPath $exePath -Destination (Join-Path $payloadDir $exeName) -Force

$payloadDocs = @("LICENSE", "NOTICE", "THIRD-PARTY-NOTICES.md")
foreach ($name in $payloadDocs) {
    $src = Join-Path $root $name
    if (-not (Test-Path -LiteralPath $src)) { throw "payload file missing: $src" }
    Copy-Item -LiteralPath $src -Destination (Join-Path $payloadDir $name) -Force
}

# Any extra runtime file in the publish dir (e.g. native dll) is included, except junk/build leftovers.
# 后台地址/app_id 写在随包的 MiHomeHub.settings.json 里（官方包默认带着），更新检查与匿名统计都靠它；
# MiHomeHub.settings.local.json 只是本机覆盖，有就一起带上。纯开源包用 -PublicBuild 清空后台、不带本机覆盖。
Get-ChildItem -LiteralPath $publishDir -File | Where-Object {
    $_.Name -ne $exeName -and
    $_.Name -notin $payloadDocs -and
    ($_.Name -ne "MiHomeHub.settings.local.json" -or -not $PublicBuild) -and
    $_.Name -notlike "*.old*" -and $_.Name -notlike "*.pre-old" -and
    $_.Name -notlike "MiHomeHub-Setup-*" -and
    $_.Extension -in @(".dll", ".json", ".dat", ".bin")
} | ForEach-Object {
    Copy-Item -LiteralPath $_.FullName -Destination (Join-Path $payloadDir $_.Name) -Force
}

# -PublicBuild：基础配置里的后台地址也要清空，否则"纯开源包"照样带着私有后台
if ($PublicBuild) {
    @'
{
  "endpoint": "",
  "appId": 0
}
'@ | Set-Content -LiteralPath (Join-Path $payloadDir "MiHomeHub.settings.json") -Encoding utf8NoBOM
}

$payloadBytes = (Get-ChildItem -LiteralPath $payloadDir -File | Measure-Object -Property Length -Sum).Sum
Write-Host ("Payload: {0} files, {1:N2} MB" -f (Get-ChildItem -LiteralPath $payloadDir -File).Count, ($payloadBytes / 1MB))

Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory(
    $payloadDir,
    $zipPath,
    [System.IO.Compression.CompressionLevel]::Optimal,
    $false
)

# ---- build shell with payload embedded (single file, trimmed) ----
if (-not $env:ProgramFiles) { $env:ProgramFiles = "C:\Program Files" }
if (-not $env:ProgramW6432) { $env:ProgramW6432 = "C:\Program Files" }
if (-not ${env:ProgramFiles(x86)}) { ${env:ProgramFiles(x86)} = "C:\Program Files (x86)" }

$shellVersion = "$targetVersion.0"
# 测试包的产品版本直接写 1.1.3-alpha.N（安装器文件属性与关于页同一串）；文件版本保持纯数字。
$setupLabel = if ($isTest) { "$targetVersion-$Stage.$buildTestNo" } else { $targetVersion }
& dotnet publish $shellProj -c Release -r $Rid -o $shellOut --nologo `
    -p:PayloadPath=$zipPath -p:Version=$setupLabel -p:FileVersion=$shellVersion
if ($LASTEXITCODE -ne 0) { throw "MiHomeHub.Setup publish failed with exit code $LASTEXITCODE" }

$shellExe = Join-Path $shellOut "MiHomeHub-Setup.exe"
if (-not (Test-Path -LiteralPath $shellExe)) { throw "installer shell not found: $shellExe" }

# 测试包：文件名与目录都带「阶段.序号」，和正式包并存不覆盖（1.1.3-alpha.2）。
$releaseDir = Join-Path $root "publish\release\$setupLabel"
New-Item -ItemType Directory -Path $releaseDir -Force | Out-Null
$setupName = "MiHomeHub-Setup-$setupLabel-$Rid.exe"
$setupPath = Join-Path $releaseDir $setupName
Copy-Item -LiteralPath $shellExe -Destination $setupPath -Force

$sizeMb = [math]::Round((Get-Item -LiteralPath $setupPath).Length / 1MB, 2)
$hash = Get-Sha256 $setupPath
Write-Host ""
Write-Host "Installer: $setupPath ($sizeMb MB)"
Write-Host "SHA256:    $hash"

if ($isTest) {
    # 测试包只交付单个安装包：不出更新清单，避免和正式 update.json 混在一起。
    # 另出一份 TEST-NOTES.md：本次测试包与上一个测试包的更新差异（独立文件，不碰正式更新文档）。
    $testNotesScript = Join-Path $PSScriptRoot "test-notes.ps1"
    if (Test-Path -LiteralPath $testNotesScript) {
        & $testNotesScript -ReleaseDir $releaseDir -Label $setupLabel
        if ($LASTEXITCODE -ne 0) { throw "test-notes.ps1 failed with exit code $LASTEXITCODE" }
    }
    Write-Host "Manifest:  测试包不生成 update.json（单安装包交付）"
    Remove-DirWithRetry $payloadDir
    Remove-DirWithRetry $shellOut
    Remove-DirWithRetry (Join-Path $stageRoot "obj-$runId")
    try { Remove-Item -LiteralPath $zipPath -Force -ErrorAction SilentlyContinue } catch { }
    $setupPath
    return
}

# ---- update manifest: consumed by the in-app updater ----
# 清单文件名按架构分：win-x64 沿用仓库根的 update.json（兼容已发布的旧版与 jsDelivr 镜像），
# win-arm64 用 update-arm64.json，App 侧按进程架构选择清单。
$manifestName = if ($Rid -eq "win-arm64") { "update-arm64.json" } else { "update.json" }
$manifest = [ordered]@{
    version   = $targetVersion
    setup     = $setupName
    sha256    = $hash
    notes     = $Notes
    mandatory = $false
    channel   = $Channel
    mirrors   = @()
}
if ($ExpiresDays -gt 0) {
    $manifest["expiresAt"] = [DateTimeOffset]::UtcNow.AddDays($ExpiresDays).ToString("o")
}
$json = ($manifest | ConvertTo-Json -Depth 4) + "`n"
$utf8 = New-Object System.Text.UTF8Encoding($false)
[System.IO.File]::WriteAllText((Join-Path $releaseDir $manifestName), $json, $utf8)

if ($Channel -eq "stable" -and $manifestName -eq "update.json") {
    # 仓库根再放一份：给 jsDelivr 镜像兜底（GitHub 主站不通时 App 会读它），提交后即生效。
    # 只有正式通道的 x64 清单写这里——测试清单、arm64 清单都不能污染镜像。
    [System.IO.File]::WriteAllText((Join-Path $root "update.json"), $json, $utf8)
    Write-Host "Manifest:  $(Join-Path $releaseDir $manifestName) (stable + repo mirror)"
} else {
    Write-Host "Manifest:  $(Join-Path $releaseDir $manifestName) (channel=$Channel, repo mirror untouched)"
}

# ---- cleanup staging (best effort; never fail the build for a locked temp dir) ----
Remove-DirWithRetry $payloadDir
Remove-DirWithRetry $shellOut
Remove-DirWithRetry (Join-Path $stageRoot "obj-$runId")
try { Remove-Item -LiteralPath $zipPath -Force -ErrorAction SilentlyContinue } catch { }

$setupPath
