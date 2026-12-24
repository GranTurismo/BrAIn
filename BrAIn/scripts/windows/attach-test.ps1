<#
  The Windows attach test: AI apps and the person share ONE BrAIn.

    pwsh BrAIn/scripts/windows/attach-test.ps1 -Exe out\BrAIn.exe

  It talks to BrAIn the way an AI app does (MCP over the bridge's stdin/stdout) and checks that
    - `BrAIn mcp` answers the handshake and the tool list while no BrAIn is running, and starts none for it
    - the first tool call starts BrAIn (in the tray) and works
    - a second AI app, started the pre-1.21 way (the program itself, no `mcp`), lands in the SAME browser: it sees the
      first one's tab and the cookie set there
    - starting BrAIn again with an address opens it in the running one and exits
    - after BrAIn quits, the same bridge finds (starts) it again on the next tool call
    - on a trusted site (trusted-sites.txt) a risky click is not held up; on any other site it waits for the person
  Run it on a machine where no BrAIn you care about is open: it quits the running one.
#>
param([string]$Exe = "out\BrAIn.exe")
$ErrorActionPreference = 'Stop'
$Exe = (Resolve-Path $Exe).Path
$script:fails = 0
$utf8 = [System.Text.UTF8Encoding]::new($false)

function Check([string]$name, [bool]$ok, [string]$detail = '') {
  if ($ok) { Write-Host "PASS  $name" } else { Write-Host "FAIL  $name  $detail"; $script:fails++ }
}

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
  $r = Request $b 'initialize' @{ protocolVersion = '2025-06-18'; capabilities = @{}; clientInfo = @{ name = 'attach-test'; version = '1' } } 60
  Send-Msg $b @{ jsonrpc = '2.0'; method = 'notifications/initialized' }
  return $r
}

# One tool call; returns its text and whether the tool said it failed.
function Call($b, [string]$tool, $toolArgs = @{}, [int]$timeoutSec = 150) {
  $r = Request $b 'tools/call' @{ name = $tool; arguments = $toolArgs } $timeoutSec
  $text = (@($r.content) | Where-Object { $_.type -eq 'text' } | ForEach-Object { $_.text }) -join "`n"
  $images = @(@($r.content) | Where-Object { $_.type -eq 'image' }).Count
  $isError = ($r.PSObject.Properties.Name -contains 'isError') -and $r.isError
  return @{ Text = $text; IsError = [bool]$isError; Images = $images }
}

function Browsers { @(Get-Process BrAIn -ErrorAction SilentlyContinue).Count }

$b1 = $null; $b2 = $null
try {
  # --- nothing is running
  $null = Run-Cli @('stop') 40
  Get-Process BrAIn -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
  Start-Sleep 1
  $st = Run-Cli @('status') 30
  Check 'status says BrAIn is not running' ($st.Code -eq 3) "exit $($st.Code): $($st.Text)"
  # the person's list of sites where the AI is not asked first: one good line, one that is too broad to be accepted
  $store = Join-Path $env:LOCALAPPDATA 'BrAIn'
  New-Item -ItemType Directory -Force $store | Out-Null
  Set-Content -Path (Join-Path $store 'trusted-sites.txt') -Value "# attach test`n*.example.com`n*`n" -Encoding utf8
  # a button every site would want asked about, and a way to tell that it was pressed
  $riskyButton = @'
document.body.innerHTML = '<button id="risky" onclick="document.title=\'pressed\'">Delete account</button>'; 'made'
'@

  # --- an AI app opens its session: no browser starts for that
  $b1 = Start-Bridge @('mcp')
  $init = Initialize $b1
  Check 'the bridge answers the handshake by itself' ($null -ne $init.serverInfo) ($init | ConvertTo-Json -Compress -Depth 5)
  Check 'the handshake tells the AI it is in the user''s own browser' ("$($init.instructions)" -match 'browser_new_tab') "$($init.instructions)"
  $tools = Request $b1 'tools/list' @{} 60
  Check 'the bridge lists the tools by itself' (@($tools.tools).Count -gt 30) "tools: $(@($tools.tools).Count)"
  Start-Sleep 2
  Check 'no browser was started for the handshake' ((Browsers) -eq 1) "BrAIn processes: $(Browsers)"

  # --- the first tool call starts BrAIn, in the tray, and works
  $nav = Call $b1 'browser_navigate' @{ url = 'https://example.com/' } 240
  Check 'the first tool call starts BrAIn and navigates' (-not $nav.IsError) $nav.Text
  $st = Run-Cli @('status') 30
  Check 'status says BrAIn is running' (($st.Code -eq 0) -and ($st.Text -match 'is running')) "exit $($st.Code): $($st.Text)"
  $ck = Call $b1 'browser_evaluate' @{ script = "document.cookie = 'attachtest=yes; max-age=3600; path=/'; document.cookie" }
  Check 'a cookie is set in the first app''s tab' ((-not $ck.IsError) -and ($ck.Text -match 'attachtest=yes')) $ck.Text
  # --- a trusted site: the risky click goes through without a question
  $mk = Call $b1 'browser_evaluate' @{ script = $riskyButton }
  $press = Call $b1 'browser_click' @{ element = 'css:#risky' } 40
  $title = Call $b1 'browser_evaluate' @{ script = 'document.title' }
  Check 'on a trusted site a risky click is not held up' ((-not $press.IsError) -and ($title.Text -match 'pressed')) "made: $($mk.Text) | click: $($press.Text) | title: $($title.Text)"
  $null = Call $b1 'browser_navigate' @{ url = 'https://example.com/' } 120
  $shot = Call $b1 'browser_screenshot' @{} 90
  Check 'a screenshot comes back' ((-not $shot.IsError) -and ($shot.Images -ge 1)) $shot.Text

  # --- a second AI app, started the old way (no `mcp`): the same browser, the same tabs, the same sign-ins
  $b2 = Start-Bridge @()
  $null = Initialize $b2
  $tabs = Call $b2 'browser_tabs'
  Check 'the second app sees the first app''s tab' ((-not $tabs.IsError) -and ($tabs.Text -match 'example\.com')) $tabs.Text
  $nt = Call $b2 'browser_new_tab' @{ url = 'https://example.com/' }
  Check 'the second app opens a tab of its own' (-not $nt.IsError) $nt.Text
  $ck2 = Call $b2 'browser_evaluate' @{ script = 'document.cookie' }
  Check 'the new tab has the cookie from the other tab (one shared profile)' ((-not $ck2.IsError) -and ($ck2.Text -match 'attachtest=yes')) $ck2.Text
  Check 'one browser and two bridges, no second browser' ((Browsers) -eq 3) "BrAIn processes: $(Browsers)"

  # --- starting BrAIn again hands over to the running one
  # (through the shell, as a double click or a shortcut starts it: with this script's own pipes on its stdin it would be
  # taken for an AI app and become a bridge)
  $psi = [System.Diagnostics.ProcessStartInfo]::new($Exe, 'https://example.org/')
  $psi.UseShellExecute = $true
  $again = [System.Diagnostics.Process]::Start($psi)
  $ended = $again.WaitForExit(45000)
  Check 'a second start ends by itself' ($ended -and ($again.ExitCode -eq 0)) "ended: $ended"
  if (-not $ended) { try { $again.Kill() } catch {} }
  Start-Sleep 3
  $tabs = Call $b1 'browser_tabs'
  Check 'its address opened as a tab in the running BrAIn' ($tabs.Text -match 'example\.org') $tabs.Text

  # --- closing the window sends BrAIn to the tray; it keeps running and keeps working there
  $hide = Run-Cli @('hide') 30
  Check 'the window goes to the tray' ($hide.Code -eq 0) "exit $($hide.Code): $($hide.Text)"
  Start-Sleep 1
  $st = Run-Cli @('status') 30
  Check 'BrAIn runs on with its window in the tray' ($st.Code -eq 0) "exit $($st.Code): $($st.Text)"
  $ev = Call $b1 'browser_evaluate' @{ script = '6 * 7' } 60
  Check 'a page still answers while the window is in the tray' ((-not $ev.IsError) -and ($ev.Text -match '42')) $ev.Text
  try {
    $hshot = Call $b2 'browser_screenshot' @{} 45
    Check 'a screenshot works while the window is in the tray' ((-not $hshot.IsError) -and ($hshot.Images -ge 1)) $hshot.Text
  } catch { Check 'a screenshot works while the window is in the tray' $false $_.Exception.Message }
  # closing every tab does not end BrAIn either: a fresh tab takes the last one's place
  $ids = [regex]::Matches((Call $b1 'browser_tabs').Text, '(?m)^[* ] ([0-9a-f]{8})') | ForEach-Object { $_.Groups[1].Value }
  foreach ($id in $ids) { $null = Call $b1 'browser_close_tab' @{ id = $id } 60 }
  Start-Sleep 1
  $st = Run-Cli @('status') 30
  $left = (Call $b1 'browser_tabs').Text
  Check 'closing the last tab keeps BrAIn running with one fresh tab' (($st.Code -eq 0) -and ([regex]::Matches($left, '(?m)^[* ] [0-9a-f]{8}').Count -eq 1)) "exit $($st.Code); $left"
  $show = Run-Cli @('show') 30
  Check 'the window comes back from the tray' ($show.Code -eq 0) "exit $($show.Code): $($show.Text)"

  # --- any other site: the same click waits for the person (nobody answers here, so it is still waiting when BrAIn quits below)
  $other = Call $b1 'browser_new_tab' @{ url = 'https://example.org/' } 120
  $otherId = [regex]::Match($other.Text, 'tab ([0-9a-f]{8})').Groups[1].Value
  $mk = Call $b1 'browser_evaluate' @{ script = $riskyButton; tab = $otherId }
  $b2.Id++
  Send-Msg $b2 @{ jsonrpc = '2.0'; id = $b2.Id; method = 'tools/call'; params = @{ name = 'browser_click'; arguments = @{ element = 'css:#risky'; tab = $otherId } } }
  Start-Sleep 5
  $held = Call $b1 'browser_click' @{ element = 'css:#risky'; tab = $otherId } 40
  Check 'on a site that is not trusted the risky click waits for the person' ($held.IsError -and ($held.Text -match 'asking the user to approve')) "made: $($mk.Text) | second click: $($held.Text)"

  # --- BrAIn quits (tray Quit, an update): the app's session lives on and finds it again
  $stop = Run-Cli @('stop') 60
  Check 'stop ends BrAIn' ($stop.Code -eq 0) "exit $($stop.Code): $($stop.Text)"
  Start-Sleep 2
  Check 'the bridges outlive the browser' ((-not $b1.P.HasExited) -and (-not $b2.P.HasExited)) "b1 exited: $($b1.P.HasExited), b2 exited: $($b2.P.HasExited)"
  $tools = Request $b1 'tools/list' @{} 60
  Check 'the bridge still lists the tools' (@($tools.tools).Count -gt 30) "tools: $(@($tools.tools).Count)"
  $back = Call $b1 'browser_navigate' @{ url = 'https://example.com/' } 240
  Check 'the next tool call starts BrAIn again' (-not $back.IsError) $back.Text
  $ck3 = Call $b1 'browser_evaluate' @{ script = 'document.cookie' }
  Check 'the cookie survived the restart (the saved profile, not a temporary one)' ((-not $ck3.IsError) -and ($ck3.Text -match 'attachtest=yes')) $ck3.Text
}
catch {
  Write-Host "FAIL  the test stopped: $($_.Exception.Message)"
  $script:fails++
}
finally {
  foreach ($b in @($b1, $b2)) {
    if ($null -eq $b) { continue }
    try { $b.P.StandardInput.Close() } catch {}
    if (-not $b.P.WaitForExit(15000)) { Write-Host "note: a bridge did not end after its app went away"; try { $b.P.Kill() } catch {} }
  }
  $null = Run-Cli @('stop') 40
  Start-Sleep 1
  Get-Process BrAIn -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
}

$log = Join-Path $env:LOCALAPPDATA 'BrAIn\brain.log'
if (Test-Path $log) {
  $text = Get-Content $log -Raw
  Check 'full control is off unless the person turns it on' (-not ($text -match 'full control ON')) ''
  Check 'the trusted sites list was read, and the line that is too broad refused' ($text -match 'trusted sites: \*\.example\.com; not accepted: \*') ''
  Check 'it started in the tray' ($text -match 'started in the tray') ''
  Check 'an AI app at work never brought the window up by itself' (-not ($text -match 'an AI app is using it')) ''
  Check 'the log shows the window going to the tray and coming back' (($text -match 'tray: window hidden') -and ($text -match 'tray: window shown\r?\n')) ''
}
Write-Host ''
if ($script:fails -gt 0) { Write-Host "$($script:fails) check(s) failed"; exit 1 }
Write-Host 'all checks passed'
exit 0
