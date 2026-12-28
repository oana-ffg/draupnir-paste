param(
    [Parameter(Mandatory)][ValidatePattern('^\d+\.\d+\.\d+(-[a-zA-Z0-9.-]+)?$')][string]$Version,
    [ValidatePattern('^[0-9a-fA-F]{40}$')][string]$IdentityCertificateThumbprint
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$tools = Join-Path $PSScriptRoot 'bin/tools'
$output = Join-Path $PSScriptRoot 'bin/publish'
$releases = Join-Path $PSScriptRoot 'bin/releases'
$icon = Join-Path $PSScriptRoot '../assets/AppIcon.ico'
$manifest = Join-Path $PSScriptRoot 'app.manifest'
$identity = Join-Path $PSScriptRoot 'obj/identity'
foreach ($file in 'draupnir.exe','draupnir_paste_core.dll','draupnir_windows.dll') {
    if (!(Test-Path "$PSScriptRoot/../target/release/$file")) { throw "Run cargo build --release --workspace before packaging. Missing $file." }
}
if (Test-Path $output) {
    # Never package stale binaries or a previous build's signing identity.
    Move-Item $output "$output-$(New-Guid)"
}
if ($IdentityCertificateThumbprint) {
    $cert = Get-Item "Cert:\CurrentUser\My\$IdentityCertificateThumbprint"
    $publisher = [Security.SecurityElement]::Escape($cert.Subject)
    New-Item -ItemType Directory -Force $identity | Out-Null
    # Keep the identity version stable. Velopack updates files in the same external location.
    @"
<?xml version="1.0" encoding="utf-8"?>
<Package IgnorableNamespaces="uap uap10 rescap"
 xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10"
 xmlns:uap="http://schemas.microsoft.com/appx/manifest/uap/windows10"
 xmlns:uap10="http://schemas.microsoft.com/appx/manifest/uap/windows10/10"
 xmlns:rescap="http://schemas.microsoft.com/appx/manifest/foundation/windows10/restrictedcapabilities">
  <Identity Name="Draupnir.Paste" Publisher="$publisher" Version="1.0.0.0" ProcessorArchitecture="neutral"/>
  <Properties>
    <DisplayName>Draupnir Paste</DisplayName><PublisherDisplayName>Draupnir contributors</PublisherDisplayName>
    <Logo>AppIcon.png</Logo><uap10:AllowExternalContent>true</uap10:AllowExternalContent>
  </Properties>
  <Resources><Resource Language="en-us"/></Resources>
  <Dependencies><TargetDeviceFamily Name="Windows.Desktop" MinVersion="10.0.19041.0" MaxVersionTested="10.0.26100.0"/></Dependencies>
  <Capabilities><rescap:Capability Name="runFullTrust"/><rescap:Capability Name="unvirtualizedResources"/></Capabilities>
  <Applications>
    <Application Id="DraupnirPaste" Executable="Draupnir.Paste.exe" uap10:TrustLevel="mediumIL" uap10:RuntimeBehavior="win32App">
      <uap:VisualElements AppListEntry="none" DisplayName="Draupnir Paste" Description="Draupnir Paste"
        BackgroundColor="transparent" Square150x150Logo="AppIcon.png" Square44x44Logo="AppIcon.png"/>
    </Application>
  </Applications>
</Package>
"@ | Set-Content "$identity/AppxManifest.xml" -Encoding UTF8
    $app = [xml](Get-Content $manifest -Raw)
    $node = $app.CreateElement('msix','urn:schemas-microsoft-com:msix.v1')
    $node.SetAttribute('publisher',$cert.Subject)
    $node.SetAttribute('packageName','Draupnir.Paste')
    $node.SetAttribute('applicationId','DraupnirPaste')
    $app.DocumentElement.AppendChild($node) | Out-Null
    $manifest = Join-Path $PSScriptRoot 'obj/signed.manifest'
    $app.Save($manifest)
}
dotnet publish "$PSScriptRoot/Draupnir.Paste.csproj" -c Release -r win-x64 --self-contained false -p:PublishReadyToRun=true "-p:Version=$Version" "-p:ApplicationManifest=$manifest" -o $output
if ($LASTEXITCODE) { throw 'Windows publish failed' }
foreach ($file in 'Draupnir.Paste.exe','draupnir.exe','draupnir_paste_core.dll','draupnir_windows.dll') {
    if (!(Test-Path "$output/$file")) { throw "Missing $file from publish directory" }
}
if ($IdentityCertificateThumbprint) {
    Copy-Item "$PSScriptRoot/../assets/AppIcon.png" $output
    $msix = Join-Path $output 'Draupnir.Identity.msix'
    MakeAppx.exe pack /o /d $identity /nv /p $msix
    if ($LASTEXITCODE) { throw 'Identity package build failed' }
    SignTool.exe sign /fd SHA256 /sha1 $IdentityCertificateThumbprint $msix
    if ($LASTEXITCODE) { throw 'Identity package signing failed' }
}
dotnet tool install vpk --version 1.2.161 --tool-path $tools
if ($LASTEXITCODE) { throw 'Velopack installation failed' }
& "$tools/vpk.exe" pack --packId Draupnir.Paste --packTitle 'Draupnir Paste' --packAuthors 'Draupnir contributors' `
    --packVersion $Version --packDir $output --mainExe Draupnir.Paste.exe --outputDir $releases --icon $icon `
    --runtime win-x64 --framework 'net10.0-x64-desktop,vcredist143-x64'
if ($LASTEXITCODE) { throw 'Velopack packaging failed' }
