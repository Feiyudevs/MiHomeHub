# One-click Release build: compile -> publish single-file exe -> launch
# Usage: .\scripts\build.ps1          (compile + publish + launch)
#        .\scripts\build.ps1 -NoRun   (compile only)
param(
    [switch]$NoRun
)

$ErrorActionPreference = "Stop"

$root = Split-Path -Parent $PSScriptRoot
$proj = Join-Path $root "MiHomeHub.csproj"
$dll = Join-Path $root "bin\Release\net10.0\win-x64\MiHomeHub.dll"
$publishScript = Join-Path $PSScriptRoot "publish-sc.ps1"
$publishDir = Join-Path $root "publish\sc-win-x64"
$exePath = Join-Path $publishDir "MiHomeHub.exe"

# Fix NuGet restore: path1 cannot be null
if (-not $env:ProgramFiles) { $env:ProgramFiles = "C:\Program Files" }
if (-not $env:ProgramW6432) { $env:ProgramW6432 = "C:\Program Files" }
if (-not ${env:ProgramFiles(x86)}) { ${env:ProgramFiles(x86)} = "C:\Program Files (x86)" }

# 空 catch 守门先跑一遍：CI 拿它当打包前置门，本地也走同一条，别等推上去才红。
# 新增的 catch 在里面写一行 /* 原因 */ 就不算空块，不要靠 -Update 抬基线。
$prevEap = $ErrorActionPreference
$ErrorActionPreference = "Continue"
& (Join-Path $PSScriptRoot "audit-catches.ps1") -Check
$catchCheck = $LASTEXITCODE
$ErrorActionPreference = $prevEap
if ($catchCheck -ne 0) { throw "空 catch 检查未通过（见上）：给新增的 catch 补一行原因后重试" }

dotnet build $proj -c Release --nologo
if ($LASTEXITCODE -ne 0) { throw "build failed with exit code $LASTEXITCODE" }
if (-not (Test-Path -LiteralPath $dll)) { throw "build output not found: $dll" }
Write-Host "OK -> $dll"

if ($NoRun) {
    Write-Host "Skipped publish/launch (-NoRun)."
    return
}

# publish-sc.ps1 overwrites MiHomeHub.exe, so a running tray instance locks it.
# 杀本仓库 publish\ 下全部实例（含 release\1.0.0 等旧拷贝），避免点到旧界面。
$publishRoot = [System.IO.Path]::GetFullPath((Join-Path $root "publish"))
$running = @(Get-CimInstance Win32_Process -ErrorAction SilentlyContinue | Where-Object {
    $_.Name -ieq "MiHomeHub.exe" -and $_.ExecutablePath
})
$toStop = @()
foreach ($proc in $running) {
    $path = [System.IO.Path]::GetFullPath($proc.ExecutablePath)
    if ($path.StartsWith($publishRoot, [System.StringComparison]::OrdinalIgnoreCase)) {
        $toStop += $proc
    }
}
if ($toStop.Count -gt 0) {
    $ids = ($toStop | ForEach-Object { $_.ProcessId }) -join ", "
    Write-Host "Stopping running instance(s): $ids"
    foreach ($proc in $toStop) { Stop-Process -Id $proc.ProcessId -Force -ErrorAction SilentlyContinue }
    Start-Sleep -Milliseconds 500
}

& $publishScript
if ($LASTEXITCODE -ne 0) { throw "publish-sc.ps1 failed with exit code $LASTEXITCODE" }
if (-not (Test-Path -LiteralPath $exePath)) { throw "published exe not found: $exePath" }

# 托盘常驻应用：交给 explorer 启动，进程归属桌面 shell，避免被当前命令会话回收。
# 但开发时用来注入私有后台/测试通道的 MIHOMEHUB_* 变量只在当前会话里，explorer 看不到；
# 所以带这些变量时直接用 Start-Process -Environment 把变量带进新进程。
$passEnv = @(
    'MIHOMEHUB_API_BASE', 'MIHOMEHUB_APP_ID', 'MIHOMEHUB_TELEMETRY',
    'MIHOMEHUB_UPDATE_CHANNEL', 'MIHOMEHUB_UPDATE_SOURCE'
)
$passEnv = $passEnv | Where-Object { -not [string]::IsNullOrWhiteSpace([Environment]::GetEnvironmentVariable($_, 'Process')) }
$passEnv = @($passEnv)

if ($passEnv.Count -gt 0) {
    $envMap = @{}
    foreach ($name in $passEnv) { $envMap[$name] = [Environment]::GetEnvironmentVariable($name, 'Process') }
    Start-Process -FilePath $exePath -Environment $envMap
    Write-Host ("Launched -> {0} (env: {1})" -f $exePath, ($passEnv -join ', '))
} else {
    Start-Process explorer.exe -ArgumentList ('"{0}"' -f $exePath)
    Write-Host "Launched -> $exePath"
}
