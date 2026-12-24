<#
  Registers a throwaway Windows app package (MSIX, from loose files) for packaged-attach-test.ps1 and prints its family name.
  Programs started "in" it run the way an AI app installed as an app package runs its MCP servers: with the package's identity
  and its view of %LOCALAPPDATA%. Run by Windows PowerShell (the Appx cmdlets live there), as an administrator: registering
  loose files needs developer mode, which this switches on.
#>
param([Parameter(Mandatory = $true)][string]$Root, [string]$Name = 'BrainAttachTest')
$ErrorActionPreference = 'Stop'
reg add "HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\AppModelUnlock" /t REG_DWORD /f /v AllowDevelopmentWithoutDevLicense /d 1 | Out-Null
reg add "HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\AppModelUnlock" /t REG_DWORD /f /v AllowAllTrustedApps /d 1 | Out-Null
New-Item -ItemType Directory -Force $Root | Out-Null
Add-Type -AssemblyName System.Drawing
$bmp = New-Object System.Drawing.Bitmap 150, 150
$bmp.Save("$Root\logo.png", [System.Drawing.Imaging.ImageFormat]::Png)
$bmp.Dispose()
# the package needs a program of its own; nothing ever starts it (the test starts its own commands inside the package)
Copy-Item "$env:SystemRoot\System32\cmd.exe" "$Root\host.exe" -Force
@"
<?xml version="1.0" encoding="utf-8"?>
<Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10"
  xmlns:uap="http://schemas.microsoft.com/appx/manifest/uap/windows10"
  xmlns:rescap="http://schemas.microsoft.com/appx/manifest/foundation/windows10/restrictedcapabilities"
  IgnorableNamespaces="uap rescap">
  <Identity Name="$Name" Publisher="CN=BrAInTest" Version="1.0.0.0" ProcessorArchitecture="x64"/>
  <Properties>
    <DisplayName>$Name</DisplayName>
    <PublisherDisplayName>BrAIn test</PublisherDisplayName>
    <Logo>logo.png</Logo>
  </Properties>
  <Dependencies>
    <TargetDeviceFamily Name="Windows.Desktop" MinVersion="10.0.17763.0" MaxVersionTested="10.0.26100.0"/>
  </Dependencies>
  <Resources><Resource Language="en-us"/></Resources>
  <Applications>
    <Application Id="App" Executable="host.exe" EntryPoint="Windows.FullTrustApplication">
      <uap:VisualElements DisplayName="$Name" Description="$Name" BackgroundColor="transparent" Square150x150Logo="logo.png" Square44x44Logo="logo.png"/>
    </Application>
  </Applications>
  <Capabilities><rescap:Capability Name="runFullTrust"/></Capabilities>
</Package>
"@ | Set-Content -Encoding UTF8 "$Root\AppxManifest.xml"
Get-AppxPackage -Name $Name | Remove-AppxPackage -ErrorAction SilentlyContinue
Add-AppxPackage -Register "$Root\AppxManifest.xml"
(Get-AppxPackage -Name $Name).PackageFamilyName
