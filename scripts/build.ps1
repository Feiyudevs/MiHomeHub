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

# 户型 3D 网页是独立前端工程，dist 不入库；构建主程序前先确保产物在，
# 否则 csproj 会因为没有 web3d\dist\index.html 而跳过内嵌，软件里的 3D 页会打不开。
$webDir = Join-Path $root "web3d"
$webDist = Join-Path $webDir "dist\index.html"
if (-not (Test-Path -LiteralPath $webDist)) {
    if (-not (Test-Path -LiteralPath (Join-Path $webDir "node_modules"))) {
        throw "缺少 web3d\dist 且 web3d\node_modules 不存在：先在 web3d 目录执行 npm install 和 npm run build。"
    }
    Write-Host "web3d\dist 不存在，先构建户型 3D 网页..."
    Push-Location $webDir
    try {
        npm run build
        if ($LASTEXITCODE -ne 0) { throw "web3d build failed with exit code $LASTEXITCODE" }
    }
    finally {
        Pop-Location
    }
}
# 空 catch 体检：只报告不拦（加 -Strict 才拦），代码风格不该把本地构建和远程打包卡住。
& (Join-Path $PSScriptRoot "audit-catches.ps1") -Check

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
