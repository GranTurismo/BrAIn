<#
  The Windows attach test for AI apps that are installed as an app package (MSIX), as Claude Desktop is.

    pwsh BrAIn/scripts/windows/packaged-attach-test.ps1 -Exe out\BrAIn.exe

  Windows gives a packaged app, and every program it starts (its MCP servers: `BrAIn.exe mcp`), its own view of
  %LOCALAPPDATA%. A Unix socket that lives there cannot be connected to from inside the package ("An invalid argument was
  supplied"), so up to 1.21.0 such an app never reached the BrAIn that was open: every tool call ended in "BrAIn could not
  be opened" and left one more hidden BrAIn behind.

  It registers a throwaway package (make-test-package.ps1; needs an administrator), runs the AI app's side inside it and
  checks that
    - a BrAIn started the ordinary way is found from inside the package: `status`, and a tool call through `BrAIn mcp`
    - no second BrAIn is started for it
    - with no BrAIn open, a tool call from inside the package starts one that programs outside the package reach too
  Run it on a machine where no BrAIn you care about is open: it quits the running one.

  -Inner / -Out are for the copy of this script that runs inside the package.
#>
param([string]$Exe = "out\BrAIn.exe", [string]$Inner = '', [string]$Out = '')
$ErrorActionPreference = 'Stop'
$Exe = (Resolve-Path $Exe).Path
$utf8 = [System.Text.UTF8Encoding]::new($false)

# Runs `BrAIn <args>` to its end and returns its exit code and what it printed.
function Run-Cli([string[]]$cliArgs, [int]$timeoutSec = 90) {
  $psi = [System.Diagnostics.ProcessStartInfo]::new($Exe)
  foreach ($a in $cliArgs) { $psi.ArgumentList.Add($a) }
  $psi.UseShellExecute = $false
  $psi.RedirectStandardOutput = $true; $psi.RedirectStandardError = $true; $psi.RedirectStandardInput = $true
  $psi.StandardOutputEncoding = $utf8; $psi.StandardErrorEncoding = $utf8
  $p = [System.Diagnostics.Process]::Start($psi)
  $p.StandardInput.Close()
  $out = $p.StandardOutput.ReadToEndAsync(); $err = $p.StandardError.ReadToEndAsync()
  if (-not $p.WaitForExit($timeoutSec * 1000)) { try { $p.Kill() } catch {}; return @{ Code = -1; Text = "timed out" } }
  return @{ Code = $p.ExitCode; Text = ($out.Result + $err.Result) }
}

# An AI app's end of a bridge: the process, its pipes and a request counter.
function Start-Bridge([string[]]$bridgeArgs) {
  $psi = [System.Diagnostics.ProcessStartInfo]::new($Exe)
  foreach ($a in $bridgeArgs) { $psi.ArgumentList.Add($a) }
  $psi.UseShellExecute = $false
  $psi.RedirectStandardInput = $true; $psi.RedirectStandardOutput = $true; $psi.RedirectStandardError = $true
  $psi.StandardInputEncoding = $utf8; $psi.StandardOutputEncoding = $utf8; $psi.StandardErrorEncoding = $utf8
  $p = [System.Diagnostics.Process]::Start($psi)
  return @{ P = $p; Id = 0; Pending = $null; Err = $p.StandardError.ReadToEndAsync() }
}

function Send-Msg($b, $obj) {
  $b.P.StandardInput.Write(($obj | ConvertTo-Json -Compress -Depth 20) + "`n")
  $b.P.StandardInput.Flush()
}

function Request($b, [string]$method, $params, [int]$timeoutSec = 120) {
  $b.Id++
  $id = $b.Id
  Send-Msg $b @{ jsonrpc = '2.0'; id = $id; method = $method; params = $params }
  $deadline = (Get-Date).AddSeconds($timeoutSec)
  while ($true) {
    if ($null -eq $b.Pending) { $b.Pending = $b.P.StandardOutput.ReadLineAsync() }
    $ms = [int][Math]::Max(1, ($deadline - (Get-Date)).TotalMilliseconds)
    if (-not $b.Pending.Wait($ms)) { throw "no answer to $method within $timeoutSec s" }
    $line = $b.Pending.Result
    $b.Pending = $null
    if ($null -eq $line) { throw "the bridge closed its output while waiting for $method" }
    if ($line.Trim().Length -eq 0) { continue }
    $m = $line | ConvertFrom-Json
    $names = $m.PSObject.Properties.Name
    if (($names -contains 'method') -or -not ($names -contains 'id') -or $m.id -ne $id) { continue }
    if ($names -contains 'error') { throw "$method failed: $($m.error.message)" }
    return $m.result
  }
}

function Initialize($b) {
  $r = Request $b 'initialize' @{ protocolVersion = '2025-06-18'; capabilities = @{}; clientInfo = @{ name = 'packaged-attach-test'; version = '1' } } 60
  Send-Msg $b @{ jsonrpc = '2.0'; method = 'notifications/initialized' }
  return $r
}

function Call($b, [string]$tool, $toolArgs = @{}, [int]$timeoutSec = 150) {
  $r = Request $b 'tools/call' @{ name = $tool; arguments = $toolArgs } $timeoutSec
  $text = (@($r.content) | Where-Object { $_.type -eq 'text' } | ForEach-Object { $_.text }) -join "`n"
  $isError = ($r.PSObject.Properties.Name -contains 'isError') -and $r.isError
  return @{ Text = $text; IsError = [bool]$isError }
}

# ---------------------------------------------------------------- inside the package: the AI app's side
if ($Inner) {
  function Say([string]$k, [string]$v) { Add-Content -LiteralPath $Out -Value ("{0}={1}" -f $k, ($v -replace '\r?\n', ' | ')) -Encoding utf8 }
  $b = $null
  try {
    try {
      Add-Type @"
using System; using System.Runtime.InteropServices; using System.Text;
public static class BrainTestPackage {
  [DllImport("kernel32", CharSet=CharSet.Unicode)] static extern int GetCurrentPackageFullName(ref int len, StringBuilder sb);
  public static string Name(){ int len=0; int rc=GetCurrentPackageFullName(ref len,null); if(rc==15700) return "(none)"; var sb=new StringBuilder(len); rc=GetCurrentPackageFullName(ref len,sb); return rc==0?sb.ToString():"(error "+rc+")"; }
}
"@
      Say 'package' ([BrainTestPackage]::Name())
    } catch { Say 'package' "(unknown: $($_.Exception.Message))" }
    $st = Run-Cli @('status') 60
    Say 'status' "$($st.Code)"
    Say 'statusText' $st.Text
    $b = Start-Bridge @('mcp')
    $null = Initialize $b
    if ($Inner -eq 'start') { $r = Call $b 'browser_navigate' @{ url = 'https://example.org/' } 240 }
    else { $r = Call $b 'browser_tabs' @{} 240 }
    Say 'callError' "$($r.IsError)"
    Say 'callText' $r.Text
  }
  catch { Say 'failed' $_.Exception.Message }
  Say 'ready' '1'
  # the AI app stays open (with its bridge) until the other side has looked
  for ($i = 0; $i -lt 240 -and -not (Test-Path -LiteralPath "$Out.release"); $i++) { Start-Sleep -Milliseconds 500 }
  if ($null -ne $b) {
    try { $b.P.StandardInput.Close() } catch {}
    if (-not $b.P.WaitForExit(15000)) { try { $b.P.Kill() } catch {} }
  }
  Say 'done' '1'
  exit 0
}

# ---------------------------------------------------------------- outside: the person's side
$script:fails = 0
function Check([string]$name, [bool]$ok, [string]$detail = '') {
  if ($ok) { Write-Host "PASS  $name" } else { Write-Host "FAIL  $name  $detail"; $script:fails++ }
}
function Browsers { @(Get-Process BrAIn -ErrorAction SilentlyContinue).Count }
function Read-Result([string]$path) {
  $h = @{}
  if (Test-Path -LiteralPath $path) {
    foreach ($l in Get-Content -LiteralPath $path -Encoding utf8) { $i = $l.IndexOf('='); if ($i -gt 0) { $h[$l.Substring(0, $i)] = $l.Substring($i + 1) } }
  }
  return $h
}
function Wait-Key([string]$path, [string]$key, [int]$sec) {
  $until = (Get-Date).AddSeconds($sec)
  while ((Get-Date) -lt $until) {
    $h = Read-Result $path
    if ($h.ContainsKey($key) -or $h.ContainsKey('done')) { return $h }
    Start-Sleep -Milliseconds 500
  }
  return (Read-Result $path)
}
function Wait-Status([int]$want, [int]$sec) {
  $until = (Get-Date).AddSeconds($sec)
  do { $st = Run-Cli @('status') 30; if ($st.Code -eq $want) { return $st }; Start-Sleep 1 } while ((Get-Date) -lt $until)
  return $st
}

# outside %LOCALAPPDATA%, so both sides see the same files
$work = Join-Path $env:USERPROFILE 'brain-pkg-test'
$pwsh = (Get-Process -Id $PID).Path
$name = 'BrainAttachTest'
$family = $null

# Starts the AI app's side inside the package and returns what it reported once its tool call was answered.
function Start-InPackage([string]$mode) {
  $out = Join-Path $work "result-$mode.txt"
  Remove-Item -LiteralPath $out, "$out.release" -ErrorAction SilentlyContinue
  $ps1 = Join-Path $work "invoke-$mode.ps1"
  $line = "Invoke-CommandInDesktopPackage -PackageFamilyName '$family' -AppId App -Command '$pwsh' -Args '-NoProfile -File `"$PSCommandPath`" -Exe `"$Exe`" -Inner $mode -Out `"$out`"' -PreventBreakaway"
  Set-Content -LiteralPath $ps1 -Value $line -Encoding utf8
  & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $ps1 | Out-Host
  return (Wait-Key $out 'ready' 330)
}
# Lets that AI app close (its bridge with it) and waits until it has.
function Stop-InPackage([string]$mode) {
  $out = Join-Path $work "result-$mode.txt"
  Set-Content -LiteralPath "$out.release" -Value 'go'
  $null = Wait-Key $out 'done' 60
}

try {
  $null = Run-Cli @('stop') 40
  Get-Process BrAIn -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
  Start-Sleep 1
  New-Item -ItemType Directory -Force $work | Out-Null
  $made = & powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'make-test-package.ps1') -Root (Join-Path $work 'pkg') -Name $name
  $family = "$($made | Select-Object -Last 1)".Trim()
  Check 'a test app package is registered' ($family -match "^$name`_") "$made"

  # --- the person's BrAIn is open, started the ordinary way; an AI app inside a package uses it
  Start-Process -FilePath $Exe -ArgumentList '--background'
  $st = Wait-Status 0 90
  Check 'BrAIn runs, started outside any app package' ($st.Code -eq 0) "exit $($st.Code): $($st.Text)"
  $null = Run-Cli @('open', 'https://example.com/') 120
  Start-Sleep 2
  $before = Browsers
  $r = Start-InPackage 'attach'
  Check 'the AI app''s side ran inside the app package' ("$($r.package)" -match "^$name`_") "package: $($r.package) $($r.failed)"
  Check 'from inside an app package, status finds the running BrAIn' ($r.status -eq '0') "exit $($r.status): $($r.statusText)"
  Check 'an AI app inside an app package gets the tabs of the BrAIn that is open' (($r.callError -eq 'False') -and ("$($r.callText)" -match 'example\.com')) "error: $($r.callError) | $($r.callText) | $($r.failed)"
  Stop-InPackage 'attach'
  Start-Sleep 2
  Check 'no second BrAIn was started for it' ((Browsers) -eq $before) "BrAIn processes: $before before, $(Browsers) now"

  # --- no BrAIn is open: a tool call from inside the package starts one, and everybody reaches it
  $null = Run-Cli @('stop') 60
  Get-Process BrAIn -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
  Start-Sleep 2
  $r = Start-InPackage 'start'
  Check 'with no BrAIn open, a tool call from inside an app package starts it and works' ($r.callError -eq 'False') "error: $($r.callError) | $($r.callText) | $($r.failed)"
  $st = Run-Cli @('status') 30
  Check 'a BrAIn started from inside an app package answers programs outside it' ($st.Code -eq 0) "exit $($st.Code): $($st.Text)"
  Stop-InPackage 'start'
}
catch {
  Write-Host "FAIL  the test stopped: $($_.Exception.Message)"
  $script:fails++
}
finally {
  foreach ($m in 'attach', 'start') { try { Set-Content -LiteralPath (Join-Path $work "result-$m.txt.release") -Value 'go' -ErrorAction SilentlyContinue } catch {} }
  $null = Run-Cli @('stop') 40
  Start-Sleep 1
  Get-Process BrAIn -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
  try { & powershell.exe -NoProfile -Command "Get-AppxPackage -Name $name | Remove-AppxPackage" | Out-Null } catch {}
}

$log = Join-Path $env:LOCALAPPDATA 'BrAIn\brain.log'
if (Test-Path $log) {
  Write-Host '--- what brain.log says about the bridge and the socket'
  Get-Content $log | Select-String -Pattern 'bridge|brain command|another BrAIn|app package' | Select-Object -Last 40 | ForEach-Object { Write-Host $_.Line }
}
Write-Host ''
if ($script:fails -gt 0) { Write-Host "$($script:fails) check(s) failed"; exit 1 }
Write-Host 'all checks passed'
exit 0
