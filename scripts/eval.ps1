param(
  [string]$Url = "http://127.0.0.1:5183/?theme=night&embed=1",
  [string]$Expression = "1",
  [int]$WaitMs = 12000,
  [int]$Port = 9334
)

$ErrorActionPreference = 'Stop'
$edge = "C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe"
$profile = Join-Path $env:TEMP "edge-eval-profile"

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
  $buffer = New-Object byte[] 262144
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
Send-Cdp '{"id":2,"method":"Runtime.enable"}'
[void](Receive-Cdp 10000)
Start-Sleep -Milliseconds $WaitMs

$payload = @{ id = 3; method = 'Runtime.evaluate'; params = @{ expression = $Expression; returnByValue = $true; awaitPromise = $true } } | ConvertTo-Json -Depth 8 -Compress
Send-Cdp $payload

$end = (Get-Date).AddSeconds(30)
$value = $null
while ((Get-Date) -lt $end) {
  try { $msg = Receive-Cdp 20000 } catch { continue }
  try { $parsed = $msg | ConvertFrom-Json } catch { continue }
  if ($parsed.id -eq 3) { $value = $parsed; break }
}
if (-not $value) { throw "求值没有返回" }
$value.result.result.value | Write-Output
if ($value.result.exceptionDetails) { "EXCEPTION: " + ($value.result.exceptionDetails | ConvertTo-Json -Depth 6 -Compress) }

$client.Dispose()
try { Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue } catch { }
