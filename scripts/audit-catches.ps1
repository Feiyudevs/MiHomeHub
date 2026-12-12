# 空 catch 守门：全仓库「catch 里什么都不写」的数量只许降不许升。
#
#   .\scripts\audit-catches.ps1            查看当前数量与最多的文件
#   .\scripts\audit-catches.ps1 -Check     超过基线就报错（CI / pre-commit / build.ps1 用）
#   .\scripts\audit-catches.ps1 -Update    把当前数量写成新基线（修掉一批之后用）
#
# 只统计单行空块（catch { } / catch (Exception) { }），多行空块请顺手写成一行再算。
# 新写的 catch 请在里面留一行原因：catch { /* 为什么可以忽略 */ }，写了原因就不算空块，
# 也会成为后来人的维护线索，不要靠 -Update 抬基线过关。
#
# 基线文件第一行是全仓库总数（判定只认这一行），后面每行「数量 相对路径」，
# 只用于 -Check 失败时指出涨在哪个文件，方便直接跳到那几行补原因。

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

$groups = @(foreach ($file in $files) {
    $found = Select-String -LiteralPath $file.FullName -Pattern $pattern -AllMatches -Encoding UTF8
    if (-not $found) { continue }
    [pscustomobject]@{
        File  = $file.FullName.Replace("$root\", '')
        Count = ($found | ForEach-Object { $_.Matches.Count } | Measure-Object -Sum).Sum
    }
})

$total = ($groups | Measure-Object -Property Count -Sum).Sum
if (-not $total) { $total = 0 }

# 基线：第一行总数，其余「数量 相对路径」。只有一行数字的老格式也照常读（只是报错时列不出文件）。
$baseline = 0
$baselineByFile = @{}
if (Test-Path -LiteralPath $baselinePath) {
    $lines = @(Get-Content -LiteralPath $baselinePath | Where-Object { $_.Trim() })
    if ($lines.Count -gt 0) { $baseline = [int]$lines[0].Trim() }
    foreach ($line in ($lines | Select-Object -Skip 1)) {
        $parts = $line.Trim() -split '\s+', 2
        if ($parts.Count -eq 2) { $baselineByFile[$parts[1]] = [int]$parts[0] }
    }
}

Write-Host "空 catch 数量：$total（基线 $baseline）"
$groups | Sort-Object Count -Descending | Select-Object -First $Top |
    ForEach-Object { Write-Host ("  {0,3}  {1}" -f $_.Count, $_.File) }

if ($Update) {
    $out = New-Object System.Collections.Generic.List[string]
    $out.Add("$total")
    foreach ($g in ($groups | Sort-Object File)) { $out.Add(("{0} {1}" -f $g.Count, $g.File)) }
    [System.IO.File]::WriteAllLines($baselinePath, $out, (New-Object System.Text.UTF8Encoding($false)))
    Write-Host "已写入基线：$baselinePath"
    exit 0
}

if ($Check -and $total -gt $baseline) {
    # 总数是门；下面按文件列出涨在哪几处，直接跳过去补原因，不用自己全仓库找。
    $grown = @(foreach ($g in $groups) {
        $old = if ($baselineByFile.ContainsKey($g.File)) { $baselineByFile[$g.File] } else { 0 }
        if ($g.Count -gt $old) {
            [pscustomobject]@{ File = $g.File; Delta = $g.Count - $old; Count = $g.Count; Old = $old }
        }
    })
    if ($grown.Count -gt 0) {
        Write-Host "新增在（给这些 catch 补一行 /* 原因 */ 即可）："
        foreach ($g in ($grown | Sort-Object Delta -Descending)) {
            Write-Host ("  +{0}  {1}（{2} 处，基线 {3}）" -f $g.Delta, $g.File, $g.Count, $g.Old)
        }
    } else {
        Write-Host "各文件数量都没超，都是新文件或基线里没有的文件（见上面列表）。"
    }
    Write-Error "空 catch 比基线多了 $($total - $baseline) 处。请给新增的 catch 补一行原因，或补日志后跑 -Update 更新基线。"
    exit 1
}

if ($Check) { Write-Host "通过：没有新增空 catch。" }
exit 0
