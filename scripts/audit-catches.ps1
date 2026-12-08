# 空 catch 守门：全仓库「catch 里什么都不写」的数量只许降不许升。
#
#   .\scripts\audit-catches.ps1            查看当前数量与最多的文件
#   .\scripts\audit-catches.ps1 -Check     超过基线就报错（CI / 提交前用）
#   .\scripts\audit-catches.ps1 -Update    把当前数量写成新基线（修掉一批之后用）
#
# 只统计单行空块（catch { } / catch (Exception) { }），多行空块请顺手写成一行再算。

param(
    [switch]$Check,
    [switch]$Update,
    [int]$Top = 12
)

$root = Split-Path -Parent $PSScriptRoot
$baselinePath = Join-Path $PSScriptRoot 'catch-baseline.txt'
$pattern = 'catch\s*(\([^)]*\))?\s*\{\s*\}'

$files = Get-ChildItem -LiteralPath $root -Recurse -File -Filter *.cs |
    Where-Object { $_.FullName -notmatch '\\(obj|bin|publish|tests)\\' }

$groups = foreach ($file in $files) {
    $found = Select-String -LiteralPath $file.FullName -Pattern $pattern -AllMatches -Encoding UTF8
    if (-not $found) { continue }
    [pscustomobject]@{
        File  = $file.FullName.Replace("$root\", '')
        Count = ($found | ForEach-Object { $_.Matches.Count } | Measure-Object -Sum).Sum
    }
}

$total = ($groups | Measure-Object -Property Count -Sum).Sum
if (-not $total) { $total = 0 }

$baseline = 0
if (Test-Path -LiteralPath $baselinePath) {
    $baseline = [int]((Get-Content -LiteralPath $baselinePath -Raw).Trim())
}

Write-Host "空 catch 数量：$total（基线 $baseline）"
$groups | Sort-Object Count -Descending | Select-Object -First $Top |
    ForEach-Object { Write-Host ("  {0,3}  {1}" -f $_.Count, $_.File) }

if ($Update) {
    [System.IO.File]::WriteAllText($baselinePath, "$total`r`n", (New-Object System.Text.UTF8Encoding($false)))
    Write-Host "已写入基线：$baselinePath"
    exit 0
}

if ($Check -and $total -gt $baseline) {
    Write-Error "空 catch 比基线多了 $($total - $baseline) 处。请给新增的 catch 补一行原因，或补日志后跑 -Update 更新基线。"
    exit 1
}

if ($Check) { Write-Host "通过：没有新增空 catch。" }
exit 0
