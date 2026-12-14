param(
  [string]$Url = "http://127.0.0.1:5183/?theme=night&embed=1",
  [string]$Out = "I:\AICode\MiHomeWin-floorplan-3d\_night_now.png",
  [int]$WaitMs = 7000,
  [int]$Port = 9333,
  [string]$Eval = ""
)

$ErrorActionPreference = 'Stop'
$edge = "C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe"
$profile = Join-Path $env:TEMP ("edge-shot-" + [guid]::NewGuid().ToString('N').Substring(0, 8))

# 关掉可能残留的截图实例（只清掉本脚本起的那些 profile）
Get-CimInstance Win32_Process -Filter "Name='msedge.exe'" -ErrorAction SilentlyContinue |
  Where-Object { $_.CommandLine -like '*edge-shot-*' } |
  ForEach-Object { try { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue } catch { } }
Start-Sleep -Milliseconds 400

$proc = Start-Process -FilePath $edge -PassThru -ArgumentList @(
  "--remote-debugging-port=$Port",
  "--user-data-dir=$profile",
  "--no-first-run",
  "--no-default-browser-check",
  "--disable-extensions",
  "--window-size=1200,820",
  "about:blank"
)

$deadline = (Get-Date).AddSeconds(25)
$version = $null
while ((Get-Date) -lt $deadline) {
  try { $version = Invoke-RestMethod -Uri "http://127.0.0.1:$Port/json/version" -TimeoutSec 2; break } catch { Start-Sleep -Milliseconds 400 }
}
if (-not $version) { throw "CDP 端口未就绪" }

# 新开一个页面
$encoded = [uri]::EscapeDataString($Url)
$target = Invoke-RestMethod -Uri "http://127.0.0.1:$Port/json/new?$encoded" -Method Put -TimeoutSec 10
$ws = $target.webSocketDebuggerUrl
if (-not $ws) { throw "没有拿到页面 WebSocket 地址" }

$client = [System.Net.WebSockets.ClientWebSocket]::new()
$client.ConnectAsync([uri]$ws, [Threading.CancellationToken]::None).Wait()

function Send-Cdp([string]$json) {
  $bytes = [Text.Encoding]::UTF8.GetBytes($json)
  $seg = [ArraySegment[byte]]::new($bytes)
  $client.SendAsync($seg, [System.Net.WebSockets.WebSocketMessageType]::Text, $true, [Threading.CancellationToken]::None).Wait()
}

function Receive-Cdp([int]$timeoutMs = 30000) {
  $buffer = New-Object byte[] 65536
  $seg = [ArraySegment[byte]]::new($buffer)
  $sb = New-Object System.Text.StringBuilder
  $cts = [Threading.CancellationTokenSource]::new($timeoutMs)
  do {
    $res = $client.ReceiveAsync($seg, $cts.Token).Result
    [void]$sb.Append([Text.Encoding]::UTF8.GetString($buffer, 0, $res.Count))
  } while (-not $res.EndOfMessage)
  return $sb.ToString()
}

Send-Cdp '{"id":1,"method":"Page.enable"}'
[void](Receive-Cdp 10000)
Send-Cdp ("{`"id`":2,`"method`":`"Emulation.setDeviceMetricsOverride`",`"params`":{`"width`":1200,`"height`":820,`"deviceScaleFactor`":1,`"mobile`":false}}")
[void](Receive-Cdp 10000)
Send-Cdp '{"id":3,"method":"Runtime.enable"}'
[void](Receive-Cdp 10000)
Send-Cdp '{"id":4,"method":"Page.reload","params":{"ignoreCache":true}}'

Start-Sleep -Milliseconds $WaitMs

# 可选：截图前在页面里执行一段脚本（例如把某盏灯打开）
if ($Eval -ne "") {
  $payload = @{ id = 9; method = 'Runtime.evaluate'; params = @{ expression = $Eval; returnByValue = $true; awaitPromise = $true } } | ConvertTo-Json -Depth 8 -Compress
  Send-Cdp $payload
  $evalEnd = (Get-Date).AddSeconds(20)
  while ((Get-Date) -lt $evalEnd) {
    try { $msg = Receive-Cdp 10000 } catch { continue }
    try { $parsed = $msg | ConvertFrom-Json } catch { continue }
    if ($parsed.id -eq 9) { break }
  }
  Start-Sleep -Milliseconds 1800
}

# 等画布真的出图：读一次 canvas 尺寸
Send-Cdp '{"id":5,"method":"Runtime.evaluate","params":{"expression":"(()=>{const c=document.getElementById(\"stage\");const l=document.getElementById(\"loading\");return JSON.stringify({w:c?c.width:0,h:c?c.height:0,loading:l?l.className:\"\"})})()","returnByValue":true}}'
$info = Receive-Cdp 15000
Write-Output "INFO: $info"

Send-Cdp '{"id":6,"method":"Page.captureScreenshot","params":{"format":"png","captureBeyondViewport":false}}'
$shot = $null
$end = (Get-Date).AddSeconds(40)
while ((Get-Date) -lt $end) {
  try { $msg = Receive-Cdp 30000 } catch { continue }
  try { $parsed = $msg | ConvertFrom-Json } catch { continue }
  if ($parsed.id -eq 6 -and $parsed.result.data) { $shot = $parsed; break }
}
if (-not $shot) { throw "截图没有返回" }
[IO.File]::WriteAllBytes($Out, [Convert]::FromBase64String($shot.result.data))
"SAVED: $Out  ($([math]::Round((Get-Item $Out).Length/1024)) KB)"

$client.Dispose()
try { Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue } catch { }
