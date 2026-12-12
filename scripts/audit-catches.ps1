# 空 catch 体检：统计全仓库「catch 里什么都不写」的处数，默认只报告，不拦构建。
#
#   .\scripts\audit-catches.ps1                   看数量、占比与最多的文件
#   .\scripts\audit-catches.ps1 -Check            报告（CI / build 用）：比基线涨了只发 warning，永远 exit 0
#   .\scripts\audit-catches.ps1 -Check -Strict    真拦：比基线涨了 exit 1（想强制时手动加上）
#   .\scripts\audit-catches.ps1 -Update           把当前数量写成新基线（修掉一批之后用）
#
# 计数规则：只算单行空块（catch { } / catch (Exception) { }）。
# 新写的 catch 建议留一行原因：catch { /* 为什么可以忽略 */ }，写了原因就不进这个统计，
# 也方便后来人判断能不能删。忘了写只是报告里多一处，不会再把打包拦下来。
#
# 基线文件第一行是全仓库总数，后面每行「数量 相对路径」，只用于指出涨在哪个文件。

param(
    [switch]$Check,
    [switch]$Strict,
    [switch]$Update,
    [int]$Top = 12
)

$root = Split-Path -Parent $PSScriptRoot
$baselinePath = Join-Path $PSScriptRoot 'catch-baseline.txt'
$pattern = 'catch\s*(\([^)]*\))?\s*\{\s*\}'
$anyCatch = 'catch\s*(\([^)]*\))?\s*\{'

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

$allCatches = 0
foreach ($file in $files) {
    $found = Select-String -LiteralPath $file.FullName -Pattern $anyCatch -AllMatches -Encoding UTF8
    if ($found) { $allCatches += ($found | ForEach-Object { $_.Matches.Count } | Measure-Object -Sum).Sum }
}
$share = if ($allCatches -gt 0) { '{0:0.0}%' -f ($total * 100.0 / $allCatches) } else { '—' }

# 基线：第一行总数，其余「数量 相对路径」。只有一行数字的老格式也照常读。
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

Write-Host "空 catch：$total 处（全部 catch $allCatches，占 $share；基线 $baseline）"

if ($Update) {
    $out = New-Object System.Collections.Generic.List[string]
    $out.Add("$total")
    foreach ($g in ($groups | Sort-Object File)) { $out.Add(("{0} {1}" -f $g.Count, $g.File)) }
    [System.IO.File]::WriteAllLines($baselinePath, $out, (New-Object System.Text.UTF8Encoding($false)))
    Write-Host "已写入基线：$baselinePath"
    exit 0
}

if ($Check -or $Strict) {
    if ($total -gt $baseline) {
        $grown = @(foreach ($g in $groups) {
            $old = if ($baselineByFile.ContainsKey($g.File)) { $baselineByFile[$g.File] } else { 0 }
            if ($g.Count -gt $old) {
                [pscustomobject]@{ File = $g.File; Delta = $g.Count - $old; Count = $g.Count; Old = $old }
            }
        })
        $detail = ($grown | Sort-Object Delta -Descending | Select-Object -First 12 |
            ForEach-Object { "+{0} {1}（{2} 处，基线 {3}）" -f $_.Delta, $_.File, $_.Count, $_.Old }) -join '；'
        $msg = "空 catch 比基线多了 $($total - $baseline) 处，多出来的没写忽略原因。补齐可写 catch { /* 原因 */ }，只是提示，不影响构建。"
        if ($detail) { $msg += " 新增在：$detail" }

        if ($Strict) {
            Write-Error $msg
            exit 1
        }
        Write-Host "::warning::$msg"
        Write-Host "（-Strict 才会拦构建；默认只是提醒。）"
    } else {
        Write-Host "通过：没有比基线更多。"
    }
    exit 0
}

# 手动查看时给分布
$groups | Sort-Object Count -Descending | Select-Object -First $Top |
    ForEach-Object { Write-Host ("  {0,3}  {1}" -f $_.Count, $_.File) }
exit 0
