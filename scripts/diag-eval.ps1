param(
  [string]$Url = "http://127.0.0.1:5183/?theme=night&embed=1&debug=1",
  [string]$Expr = "JSON.stringify(Object.keys(window.__viewer||{}))",
  [int]$Port = 9344
)
$ErrorActionPreference = 'Stop'
$edge = "C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe"
$profile = Join-Path $env:TEMP ("edge-diag-" + [guid]::NewGuid().ToString('N').Substring(0, 8))
Get-CimInstance Win32_Process -Filter "Name='msedge.exe'" -ErrorAction SilentlyContinue |
  Where-Object { $_.CommandLine -like '*edge-diag-*' } |
  ForEach-Object { try { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue } catch { } }
Start-Sleep -Milliseconds 400
$proc = Start-Process -FilePath $edge -PassThru -ArgumentList @(
  "--remote-debugging-port=$Port","--user-data-dir=$profile","--no-first-run",
  "--no-default-browser-check","--disable-extensions","--window-size=1200,820","about:blank")
$deadline = (Get-Date).AddSeconds(25)
$version = $null
while ((Get-Date) -lt $deadline) {
  try { $version = Invoke-RestMethod -Uri "http://127.0.0.1:$Port/json/version" -TimeoutSec 2; break } catch { Start-Sleep -Milliseconds 400 }
}
if (-not $version) { throw "cdp not ready" }
$encoded = [uri]::EscapeDataString($Url)
$target = Invoke-RestMethod -Uri "http://127.0.0.1:$Port/json/new?$encoded" -Method Put -TimeoutSec 10
$ws = $target.webSocketDebuggerUrl
$client = [System.Net.WebSockets.ClientWebSocket]::new()
$client.ConnectAsync([uri]$ws, [Threading.CancellationToken]::None).Wait()
function Send-Cdp([string]$json) {
  $bytes = [Text.Encoding]::UTF8.GetBytes($json)
  $seg = [ArraySegment[byte]]::new($bytes)
  $client.SendAsync($seg, [System.Net.WebSockets.WebSocketMessageType]::Text, $true, [Threading.CancellationToken]::None).Wait()
}
function Receive-Cdp([int]$timeoutMs = 15000) {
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
Send-Cdp '{"id":1,"method":"Page.enable"}'; [void](Receive-Cdp)
Send-Cdp '{"id":2,"method":"Runtime.enable"}'; [void](Receive-Cdp)
Send-Cdp '{"id":3,"method":"Page.reload","params":{"ignoreCache":true}}'
Start-Sleep -Milliseconds 8000
$payload = @{ id = 9; method = 'Runtime.evaluate'; params = @{ expression = $Expr; returnByValue = $true; awaitPromise = $true } } | ConvertTo-Json -Depth 8 -Compress
Send-Cdp $payload
$evalEnd = (Get-Date).AddSeconds(20)
$result = $null
while ((Get-Date) -lt $evalEnd) {
  try { $msg = Receive-Cdp 10000 } catch { continue }
  try { $parsed = $msg | ConvertFrom-Json } catch { continue }
  if ($parsed.id -eq 9) { $result = $parsed; break }
}
$result | ConvertTo-Json -Depth 10
$client.Dispose()
try { Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue } catch { }
