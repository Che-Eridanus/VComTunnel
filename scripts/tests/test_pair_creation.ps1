[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$cli = (Resolve-Path "$PSScriptRoot\..\..\src\VComTunnel.Cli\bin\Release\net8.0\VComTunnel.Cli.exe").Path

# Only the private test pipe sees these requests. No setupc process or real mapping is needed.
function Test-PairCreation {
  param([string]$Entry, [string]$Plan, [string]$Expected, [int]$Status = 200)
  $id = "test-$([guid]::NewGuid().ToString('N'))"
  $path = "/api/com0com/mappings/$id/create"
  $arguments = if ($Entry -eq 'pair') { @('pair','create',$id) } else {
    @('control-request','--method','POST','--path',$path)
  }
  $oldPipe = $env:VCOMTUNNEL_CONTROL_PIPE
  $env:VCOMTUNNEL_CONTROL_PIPE = "VComTunnel.Control.$id"
  $output = Join-Path ([IO.Path]::GetTempPath()) "$id.json"
  $pipe = $null
  $process = $null
  try {
    $pipe = [IO.Pipes.NamedPipeServerStream]::new(
      $env:VCOMTUNNEL_CONTROL_PIPE, 'InOut', 1, 'Byte', 'Asynchronous')
    $connected = $pipe.WaitForConnectionAsync()
    $process = Start-Process -FilePath $cli -ArgumentList $arguments -PassThru -WindowStyle Hidden -RedirectStandardOutput $output
    if (!$connected.Wait(10000)) { throw "$Entry did not contact the private pipe" }
    $reader = [IO.StreamReader]::new($pipe)
    $requests = @("$path-plan")
    if ($Expected -eq 'created') { $requests += $path }
    foreach ($request in $requests) {
      $line = $reader.ReadLineAsync()
      if (!$line.Wait(5000) -or $line.Result -cne "POST $request HTTP/1.1") {
        throw "Expected POST $request"
      }
      do {
        $header = $reader.ReadLineAsync()
        if (!$header.Wait(5000) -or $null -eq $header.Result) { throw 'Truncated request headers' }
      } while ($header.Result.Length -gt 0)
      $body = if ($request -eq $path) { '{"ok":true,"result":"created"}' } else { $Plan }
      $text = "HTTP/1.1 $Status Test`r`nContent-Type: application/json`r`nContent-Length: $($body.Length)`r`n`r`n$body"
      $bytes = [Text.Encoding]::ASCII.GetBytes($text)
      $pipe.Write($bytes, 0, $bytes.Length)
      $pipe.Flush()
    }
    # An extra /create would wait for another response and fail this check.
    if (!$process.WaitForExit(5000)) { throw "$Entry did not stop after $($requests.Length) requests" }
    $process.WaitForExit()
    $result = Get-Content -LiteralPath $output -Raw
    $code = if ($Expected -eq 'created') { 0 } else { 2 }
    if ($process.ExitCode -ne $code -or $result -notmatch $Expected) {
      throw "$Entry expected $Expected with exit $code, got $($process.ExitCode) and $result"
    }
    Write-Host "PASS $Entry $Expected ($($requests.Length) requests)"
  } finally {
    if ($null -ne $pipe) { $pipe.Dispose() }
    if ($null -ne $process -and !$process.HasExited) { $process.Kill(); $process.WaitForExit() }
    $env:VCOMTUNNEL_CONTROL_PIPE = $oldPipe
    if (Test-Path -LiteralPath $output) { Remove-Item -LiteralPath $output }
  }
}

foreach ($entry in 'pair','control-request') {
  Test-PairCreation $entry '{"arguments":"install PortName=COM31 PortName=CNCB31"}' 'Update VComTunnel'
  Test-PairCreation $entry '{"arguments":"--no-update install PortName=COM31 PortName=CNCB31"}' 'created'
  Test-PairCreation $entry '{"error":"Missing mapping"}' 'Missing mapping' 404
  Test-PairCreation $entry '{' 'Invalid com0com creation plan'
}
