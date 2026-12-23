# One-click release: sync version -> publish single-file exe -> build installer -> collect artifacts
#
# Usage:
#   .\scripts\release.ps1                     # package current version from csproj (built-in installer)
#   .\scripts\release.ps1 -Bump patch         # 1.0.0 -> 1.0.1, then package
#   .\scripts\release.ps1 -Bump minor
#   .\scripts\release.ps1 -Version 1.2.0
#   .\scripts\release.ps1 -Inno               # legacy: build the Inno Setup installer instead
#   .\scripts\release.ps1 -SkipInstaller      # publish only, no installer
#   .\scripts\release.ps1 -Channel test -TestNo 2       # 测试包：安装包名 1.1.3-beta.2（同版本可出多个）
#   .\scripts\release.ps1 -Channel test                 # 不传 -TestNo 时自动取同阶段下一个序号（beta.1 → beta.2）
#   .\scripts\release.ps1 -Channel test -Stage alpha    # 自己验证用 alpha；给小部分用户的测试包用默认 beta
#   .\scripts\release.ps1 -PublicBuild         # 纯开源包：安装包不带 MiHomeHub.settings.local.json（无后台/无统计）
#   .\scripts\release.ps1 -AllowMissingChangelog  # 有代码改动但没写变更说明时不拦截（默认会报错）
#   .\scripts\release.ps1 -NoChangelogSeal        # 打包后不封存变更说明到 changelog/released.md
#
# Output: 正式包 publish\release\<version>\；测试包 publish\release\<version>-<stage>.<n>\（只含单个 Setup）
param(
    [string]$Version,
    [ValidateSet("none", "patch", "minor", "major")][string]$Bump = "none",
    [string]$Rid = "win-x64",
    [switch]$Inno,
    [switch]$SkipInstaller,
    [switch]$PublicBuild,
    [string]$Notes = "",
    [ValidateSet("stable", "test")][string]$Channel = "stable",
    [ValidateSet("alpha", "beta", "rc")][string]$Stage = "beta",
    [int]$TestNo = 0,
    [int]$ExpiresDays = 0,
    [switch]$AllowMissingChangelog,
    [switch]$NoChangelogSeal
)

$ErrorActionPreference = "Stop"

$root = Split-Path -Parent $PSScriptRoot
$proj = Join-Path $root "MiHomeHub.csproj"
$iss = Join-Path $root "installer\MiHomeHub.iss"
$publishScript = Join-Path $PSScriptRoot "publish-sc.ps1"
$setupScript = Join-Path $PSScriptRoot "package-setup.ps1"
$setupProj = Join-Path $root "installer\MiHomeHub.Setup\MiHomeHub.Setup.csproj"
$publishDir = Join-Path $root "publish\sc-$Rid"
$exeName = "MiHomeHub.exe"

function Read-FileText([string]$path) {
    return [System.IO.File]::ReadAllText($path)
}

function Write-FileText([string]$path, [string]$text) {
    $bytes = [System.IO.File]::ReadAllBytes($path)
    $hasBom = ($bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF)
    $encoding = New-Object System.Text.UTF8Encoding($hasBom)
    [System.IO.File]::WriteAllText($path, $text, $encoding)
}

# 版本目录里的 RELEASE-NOTES.md 是给用户看的发布日志（Markdown）：取正文行当 update.json 的 notes，
# 标题行与 HTML 注释丢掉、列表符号去掉，换行原样保留。
function Convert-NotesMarkdown([string]$text) {
    $lines = New-Object System.Collections.ArrayList
    $inComment = $false
    foreach ($raw in ($text -split "`r?`n")) {
        $t = $raw.Trim()
        if ($inComment) { if ($t.Contains("-->")) { $inComment = $false }; continue }
        if ($t.StartsWith("<!--")) { if (-not $t.Contains("-->")) { $inComment = $true }; continue }
        if (-not $t) { continue }
        if ($t -match "^#+\s") { continue }
        if ($t -match "^[*-]\s+(.+)$") { $t = $Matches[1].Trim() }
        elseif ($t -match "^\d+\.\s+(.+)$") { $t = $Matches[1].Trim() }
        if ($t) { [void]$lines.Add($t) }
    }
    return ($lines -join "`n")
}

function Get-Sha256([string]$path) {    $sha = [System.Security.Cryptography.SHA256]::Create()
    $stream = [System.IO.File]::OpenRead($path)
    try {
        $bytes = $sha.ComputeHash($stream)
    } finally {
        $stream.Dispose()
        $sha.Dispose()
    }
    return ([System.BitConverter]::ToString($bytes) -replace "-", "").ToLowerInvariant()
}

function Read-ProjectVersion([string]$path) {
    $text = Read-FileText $path
    $m = [regex]::Match($text, '<Version>([^<]+)</Version>')
    if (-not $m.Success) { throw "Cannot find <Version> in $path" }
    return $m.Groups[1].Value.Trim()
}

function Step-Version([string]$current, [string]$kind) {
    $parts = $current.Split('.')
    if ($parts.Count -ne 3) { throw "Version must be major.minor.patch, got '$current'" }
    $major = [int]$parts[0]
    $minor = [int]$parts[1]
    $patch = [int]$parts[2]
    switch ($kind) {
        "major" { $major++; $minor = 0; $patch = 0 }
        "minor" { $minor++; $patch = 0 }
        "patch" { $patch++ }
    }
    return "$major.$minor.$patch"
}

function Test-VersionFormat([string]$value) {
    return [regex]::IsMatch($value, '^\d+\.\d+\.\d+$')
}

function Update-ProjectVersion([string]$path, [string]$version) {
    $text = Read-FileText $path
    $assembly = "$version.0"
    $updated = $text
    $updated = [regex]::Replace($updated, '<Version>[^<]*</Version>', "<Version>$version</Version>")
    $updated = [regex]::Replace($updated, '<AssemblyVersion>[^<]*</AssemblyVersion>', "<AssemblyVersion>$assembly</AssemblyVersion>")
    $updated = [regex]::Replace($updated, '<FileVersion>[^<]*</FileVersion>', "<FileVersion>$assembly</FileVersion>")
    $updated = [regex]::Replace($updated, '<InformationalVersion>[^<]*</InformationalVersion>', "<InformationalVersion>$version</InformationalVersion>")
    if ($updated -ne $text) {
        Write-FileText $path $updated
        Write-Host "csproj version -> $version"
    }
}

function Update-SetupProjectVersion([string]$path, [string]$version) {
    if (-not (Test-Path -LiteralPath $path)) { return }
    $text = Read-FileText $path
    $assembly = "$version.0"
    $updated = [regex]::Replace($text, '<Version>[^<]*</Version>', "<Version>$version</Version>")
    $updated = [regex]::Replace($updated, '<FileVersion>[^<]*</FileVersion>', "<FileVersion>$assembly</FileVersion>")
    if ($updated -ne $text) {
        Write-FileText $path $updated
        Write-Host "setup csproj version -> $version"
    }
}

function Update-InstallerVersion([string]$path, [string]$version) {
    $text = Read-FileText $path
    $pattern = '(?m)^(\s*#define\s+MyAppVersion\s+")[^"]*(")'
    $updated = [regex]::Replace($text, $pattern, {
        param($m)
        return $m.Groups[1].Value + $version + $m.Groups[2].Value
    })
    if ($updated -ne $text) {
        Write-FileText $path $updated
        Write-Host "iss version -> $version"
    }
}

function Resolve-Iscc {
    $cmd = Get-Command iscc -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }

    $candidates = @()
    if ($env:ProgramFiles) { $candidates += (Join-Path $env:ProgramFiles "Inno Setup 6\ISCC.exe") }
    if (${env:ProgramFiles(x86)}) { $candidates += (Join-Path ${env:ProgramFiles(x86)} "Inno Setup 6\ISCC.exe") }
    if ($env:LOCALAPPDATA) { $candidates += (Join-Path $env:LOCALAPPDATA "Programs\Inno Setup 6\ISCC.exe") }
    foreach ($candidate in $candidates) {
        if (Test-Path -LiteralPath $candidate) { return $candidate }
    }
    return $null
}

function Stop-PublishInstance([string]$exePath) {
    $target = [System.IO.Path]::GetFullPath($exePath)
    $publishRoot = [System.IO.Path]::GetFullPath((Join-Path (Split-Path -Parent (Split-Path -Parent $exePath)) ""))
    # 同时杀 sc-win-x64 与 release\<ver>\ 下的 MiHomeHub.exe：后者可能是硬链接残留实例，会锁住归档文件
    $running = @()
    foreach ($proc in (Get-CimInstance Win32_Process -ErrorAction SilentlyContinue)) {
        if (-not $proc.ExecutablePath) { continue }
        $full = [System.IO.Path]::GetFullPath($proc.ExecutablePath)
        $isTarget = ($full -ieq $target)
        $isProjectExe = (($proc.Name -ieq "MiHomeHub.exe") -and $full.StartsWith($publishRoot, [StringComparison]::OrdinalIgnoreCase))
        if ($isTarget -or $isProjectExe) { $running += $proc }
    }
    if ($running.Count -eq 0) { return }

    $ids = ($running | ForEach-Object { $_.ProcessId }) -join ", "
    Write-Host "Stopping running instance(s): $ids (tray resident; force stop)"
    foreach ($proc in $running) { Stop-Process -Id $proc.ProcessId -Force -ErrorAction Stop }
    Start-Sleep -Milliseconds 500

    $stillRunning = @(Get-CimInstance Win32_Process -ErrorAction SilentlyContinue | Where-Object {
        $_.ExecutablePath -and ([System.IO.Path]::GetFullPath($_.ExecutablePath) -ieq $target)
    })
    if ($stillRunning.Count -gt 0) { throw "Failed to stop running instance(s): $exePath" }
}

# ---- resolve version ----
$currentVersion = Read-ProjectVersion $proj
if ($Version) {
    if ($Bump -ne "none") { throw "Use either -Version or -Bump, not both." }
    $targetVersion = $Version.Trim().TrimStart([char[]]"vV")
    if (-not (Test-VersionFormat $targetVersion)) { throw "Invalid -Version '$Version' (expected major.minor.patch)" }
} elseif ($Bump -ne "none") {
    $targetVersion = Step-Version $currentVersion $Bump
} else {
    $targetVersion = $currentVersion
}

$isTest = $Channel -eq "test"
# 测试包的版本号按 SemVer 预发布直接带阶段与序号（1.1.3-beta.2）：
# alpha < beta < rc < 正式；默认 beta（给小部分用户），自己验证用 -Stage alpha。
# 目录、安装包名、关于页、安装器显示同一串，正式包仍写 1.1.3，彼此不覆盖。
# 不传 -TestNo 时自动取「同版本 + 同阶段」的下一个序号，换阶段从 .1 重新数。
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
$releaseLabel = if ($isTest) { "$targetVersion-$Stage.$buildTestNo" } else { $targetVersion }
Write-Host "Release version: $targetVersion (was $currentVersion) [$(if ($isTest) { "测试包 $Stage.$buildTestNo" } else { '正式包' })]"

# ---- 版本目录（提前建好）：正式目录里手写 RELEASE-NOTES.md，打包时读到就用作对外文案 ----
$versionDir = Join-Path $root "publish\release\$targetVersion"
$releaseDir = Join-Path $root "publish\release\$releaseLabel"
if (-not (Test-Path -LiteralPath $releaseDir)) {
    New-Item -ItemType Directory -Path $releaseDir -Force | Out-Null
}
$releaseNotesPath = Join-Path $versionDir "RELEASE-NOTES.md"

# ---- changelog: 先拦截漏写说明，再把实时发版文案落成版本目录的 RELEASE-NOTES.md ----
# 测试包是单发给测试用户的，不带对外说明，也不参与 changelog 检查/封存。
$changeScript = Join-Path $PSScriptRoot "changelog.ps1"
$hasChangelog = (Test-Path -LiteralPath $changeScript) -and -not $isTest
if (-not $isTest) {
    if ($hasChangelog) {
        & $changeScript -Check -AllowMissing:$AllowMissingChangelog
        # changelog/unreleased/release-notes.md 有内容就先生成，打包读它写 update.json 的 notes
        & $changeScript -ReleaseNotes -Version $targetVersion
    }
    if (-not $Notes -and (Test-Path -LiteralPath $releaseNotesPath)) {
        $Notes = Convert-NotesMarkdown (Read-FileText $releaseNotesPath)
        if ($Notes) { Write-Host "Release notes: 取自 $releaseNotesPath（$($Notes.Length) 字）" }
    }
    if (-not $Notes -and $hasChangelog) {
        $Notes = (@(& $changeScript -Notes -Version $targetVersion) -join "`n")
    }
    if ($Notes) { Write-Host "Update notes: $($Notes.Length) chars" }
} else {
    $Notes = ""
    Write-Host "Test build: 跳过 changelog 检查与正式对外说明，只出单个安装包 + TEST-NOTES.md 更新差异"
}

Update-ProjectVersion $proj $targetVersion
Update-SetupProjectVersion $setupProj $targetVersion
Update-InstallerVersion $iss $targetVersion

# ---- publish single-file exe ----
$exePath = Join-Path $publishDir $exeName
Stop-PublishInstance $exePath

& $publishScript -Rid $Rid -Configuration Release -BuildChannel $Channel -BuildStage $Stage -BuildTestNo $buildTestNo
if ($LASTEXITCODE -ne 0) { throw "publish-sc.ps1 failed with exit code $LASTEXITCODE" }
if (-not (Test-Path -LiteralPath $exePath)) { throw "published exe not found: $exePath" }

$staleExes = @(Get-ChildItem -LiteralPath $publishDir -Filter *.exe -File | Where-Object { $_.Name -ne $exeName })
if ($staleExes.Count -gt 0) {
    Write-Warning ("Extra exe files in publish dir will be bundled into the installer: " +
        (($staleExes | ForEach-Object { $_.Name }) -join ", "))
}

# ---- build installer ----
$setupPath = $null
if (-not $SkipInstaller) {
    if ($Inno) {
        $iscc = Resolve-Iscc
        if (-not $iscc) {
            throw ("Inno Setup compiler (ISCC.exe) not found. Install it with: " +
                "winget install --id JRSoftware.InnoSetup -e   (or rerun with -SkipInstaller)")
        }

        Write-Host "ISCC: $iscc"
        & $iscc $iss
        if ($LASTEXITCODE -ne 0) { throw "ISCC failed with exit code $LASTEXITCODE" }
    } else {
        # Default: built-in installer (self-contained shell + embedded payload, no admin required)
        & $setupScript -Rid $Rid -Version $targetVersion -SkipMainPublish -Notes $Notes -Channel $Channel -Stage $Stage -TestNo $buildTestNo -ExpiresDays $ExpiresDays -PublicBuild:$PublicBuild
        if ($LASTEXITCODE -ne 0) { throw "package-setup.ps1 failed with exit code $LASTEXITCODE" }
    }

    $setups = @(Get-ChildItem -LiteralPath $releaseDir -Filter "MiHomeHub-Setup-$releaseLabel-*.exe" -File -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTime -Descending)
    if ($setups.Count -eq 0) { throw "installer not found in $releaseDir" }
    $setupPath = $setups[0].FullName
} else {
    # -SkipInstaller: drop stale Setup so the version dir matches SHA256SUMS
    Get-ChildItem -LiteralPath $releaseDir -Filter "MiHomeHub-Setup-*.exe" -File -ErrorAction SilentlyContinue |
        Remove-Item -Force
}

# ---- SHA256SUMS: 只列发布资产（安装包）；版本目录里不再放 MiHomeHub.exe ----
$artifacts = @()
if ($setupPath) { $artifacts += $setupPath }

$hashLines = @()
foreach ($file in $artifacts) {
    $hash = Get-Sha256 $file
    $hashLines += ("{0}  {1}" -f $hash, (Split-Path -Leaf $file))
}
$sumsName = if ($Rid -eq "win-arm64") { "SHA256SUMS-arm64.txt" } else { "SHA256SUMS.txt" }
$sumsPath = Join-Path $releaseDir $sumsName
if ($isTest) {
    # 测试包只交付单个安装包：SHA 已在打包时打到控制台，不写校验文件。
    if (Test-Path -LiteralPath $sumsPath) { Remove-Item -LiteralPath $sumsPath -Force }
} elseif ($hashLines.Count -gt 0) {
    [System.IO.File]::WriteAllLines($sumsPath, [string[]]$hashLines,
        (New-Object System.Text.UTF8Encoding($false)))
} elseif (Test-Path -LiteralPath $sumsPath) {
    Remove-Item -LiteralPath $sumsPath -Force
}

# ---- changelog: 打包成功后，把未发布条目整段封存进 changelog/released.md 并清空未发布区 ----
if ($hasChangelog -and -not $SkipInstaller -and -not $NoChangelogSeal) {
    try {
        & $changeScript -Seal -Version $targetVersion
    } catch {
        Write-Warning "changelog/released.md 未封存（不影响本次产物）: $_"
    }
}

# ---- summary ----
Write-Host ""
Write-Host "Release $releaseLabel -> $releaseDir"
foreach ($file in $artifacts) {
    $mb = [math]::Round((Get-Item -LiteralPath $file).Length / 1MB, 2)
    Write-Host ("  {0}  ({1} MB)" -f (Split-Path -Leaf $file), $mb)
}
if (Test-Path -LiteralPath $sumsPath) { Write-Host "  $sumsName" }
if ($isTest) {
    $testNotesPath = Join-Path $releaseDir "TEST-NOTES.md"
    if (Test-Path -LiteralPath $testNotesPath) {
        Write-Host "  TEST-NOTES.md  （测试包更新差异，对比上一个测试包）"
    }
}
if (-not $SkipInstaller) {
    Write-Host ""
    if ($Channel -eq "stable") {
        Write-Host "Next: upload the Setup to your distribution channel, then release/gray it."
    } else {
        Write-Host "Channel: test -> 用 .\scripts\release-github.ps1 -Channel test 发到滚动 tag test（pre-release，正式通道看不到）"
    }
}
