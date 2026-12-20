<#
    Packages Leaf Mail as a signed MSIX for x64.

    Outputs artifacts\LeafMail-x64.msix: the Native AOT Release build of scripts/Build-Release.ps1 with
    scripts/AppxManifest.xml, signed with a code signing certificate from your personal certificate store. The
    manifest's Publisher comes from that certificate, and the Version from the time of the build (year.MMdd.HHmm.0), so
    each build installs over the last. Install it with Add-AppxPackage, or open it in Explorer.

    Depends on everything Build-Release.ps1 needs, plus MakeAppx and SignTool from the Windows SDK
    (https://developer.microsoft.com/windows/downloads/windows-sdk/).
#>

param(
    # The thumbprint of the signing certificate in Cert:\CurrentUser\My. Windows must trust it (Trusted People).
    [string]$Thumbprint = '731870AC454C0A65DBFBF7C72B6A28CA10FB346B'
)

$ErrorActionPreference = 'Stop'
$root    = Resolve-Path (Join-Path $PSScriptRoot '..')
$layout  = Join-Path $root 'artifacts\msix-x64'
$package = Join-Path $root 'artifacts\LeafMail-x64.msix'

# Signing Certificate
$cert = Get-Item "Cert:\CurrentUser\My\$Thumbprint" -ErrorAction SilentlyContinue
if (-not $cert -or -not $cert.HasPrivateKey) {
    throw "No certificate with a private key has the thumbprint $Thumbprint in Cert:\CurrentUser\My."
}

# Windows SDK Tools: the newest x64 MakeAppx, with the SignTool beside it
$kit = Get-ChildItem 'C:\Program Files (x86)\Windows Kits\10\bin\*\x64\makeappx.exe' | Sort-Object { [version]$_.Directory.Parent.Name } | Select-Object -Last 1
if (-not $kit) {
    throw 'MakeAppx not found. Install the Windows SDK.'
}
$makeappx = $kit.FullName
$signtool = Join-Path $kit.DirectoryName 'signtool.exe'

# Release Build
$publish = & (Join-Path $PSScriptRoot 'Build-Release.ps1') | Select-Object -Last 1

# Package Layout: the Release files and the manifest, with the Publisher and the Version filled in
New-Item -ItemType Directory -Force -Path $layout | Out-Null
Get-ChildItem $layout -Force | Remove-Item -Recurse -Force
Copy-Item (Join-Path $publish '*') $layout -Recurse
$now      = Get-Date
$version  = '{0}.{1}.{2}.0' -f $now.Year, [int]$now.ToString('MMdd'), [int]$now.ToString('HHmm')
$manifest = (Get-Content (Join-Path $PSScriptRoot 'AppxManifest.xml') -Raw).Replace('$PUBLISHER$', [Security.SecurityElement]::Escape($cert.Subject)).Replace('$VERSION$', $version)
Set-Content (Join-Path $layout 'AppxManifest.xml') $manifest -Encoding utf8NoBOM

# Pack And Sign
& $makeappx pack /d $layout /p $package /o | Out-Host
if ($LASTEXITCODE -ne 0) {
    throw "MakeAppx failed ($LASTEXITCODE)."
}
& $signtool sign /fd SHA256 /sha1 $Thumbprint /s My $package | Out-Host
if ($LASTEXITCODE -ne 0) {
    throw "SignTool failed ($LASTEXITCODE)."
}

Write-Host ('Leaf Mail {0}: {1:N2} MB' -f $version, ((Get-Item $package).Length / 1MB))
Write-Output $package
