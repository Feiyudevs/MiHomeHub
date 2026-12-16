param(
  [string]$Url = "http://127.0.0.1:5183/?theme=night&camera=3d",
  [int]$WaitMs = 20000,
  [int]$Port = 9444
)

$ErrorActionPreference = 'Stop'
$edge = "C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe"
$profile = Join-Path $env:TEMP "edge-console-profile"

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

$client = [System.Net.WebSockets.ClientWebSocket]::new()
$client.ConnectAsync([uri]$ws, [Threading.CancellationToken]::None).Wait()

function Send-Cdp([string]$json) {
  $bytes = [Text.Encoding]::UTF8.GetBytes($json)
  $seg = [ArraySegment[byte]]::new($bytes)
  $client.SendAsync($seg, [System.Net.WebSockets.WebSocketMessageType]::Text, $true, [Threading.CancellationToken]::None).Wait()
}

function Receive-Cdp([int]$timeoutMs = 5000) {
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

Send-Cdp '{"id":1,"method":"Runtime.enable"}'
[void](Receive-Cdp 10000)
Send-Cdp '{"id":2,"method":"Log.enable"}'
[void](Receive-Cdp 10000)

$end = (Get-Date).AddMilliseconds($WaitMs)
while ((Get-Date) -lt $end) {
  try { $msg = Receive-Cdp 3000 } catch { continue }
  try { $p = $msg | ConvertFrom-Json } catch { continue }
  if ($p.method -eq 'Runtime.exceptionThrown') {
    "EXCEPTION: " + ($p.params.exceptionDetails.exception.description ?? $p.params.exceptionDetails.text)
  } elseif ($p.method -eq 'Runtime.consoleAPICalled' -and $p.params.type -in @('error', 'warning')) {
    "CONSOLE[$($p.params.type)]: " + (($p.params.args | ForEach-Object { $_.value ?? $_.description }) -join ' ')
  } elseif ($p.method -eq 'Log.entryAdded') {
    "LOG[$($p.params.entry.level)]: " + $p.params.entry.text
  }
}

$client.Dispose()
try { Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue } catch { }
