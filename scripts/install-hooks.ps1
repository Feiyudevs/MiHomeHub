# 启用仓库内的 Git 钩子（.githooks）。新克隆后跑一次即可，之后每次提交都会先过空 catch 守门。
$root = Split-Path -Parent $PSScriptRoot
git -C $root config core.hooksPath .githooks
if ($LASTEXITCODE -ne 0) { throw "设置 core.hooksPath 失败" }
Write-Host "已启用 .githooks（$root）"
