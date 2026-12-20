<#
    Renders the window and exe icon (src/Mail.App/Assets/AppIcon.ico) and the MSIX package logos from assets-src/Mail.svg (see
    scripts/make-icons.cjs).

    Ported from Messages' scripts/Make-Icons.ps1. Uses resvg (https://github.com/yisibl/resvg-js), installed by npm
    into a temp folder; needs Node.js, no admin.
#>

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$tool = Join-Path ([IO.Path]::GetTempPath()) 'mail-make-icons'

# Renderer (npm, outside the repo)
New-Item -ItemType Directory -Force $tool | Out-Null
$resvg     = '2.6.2'
$installed = Join-Path $tool 'node_modules/@resvg/resvg-js/package.json'
if (-not (Test-Path $installed) -or (Get-Content $installed -Raw | ConvertFrom-Json).version -ne $resvg) {
    npm install --prefix $tool --no-save --silent --ignore-scripts "@resvg/resvg-js@$resvg" | Out-Host
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

# Render (from the tool folder, where the renderer resolves)
Push-Location $tool
try {
    node (Join-Path $PSScriptRoot 'make-icons.cjs') (Join-Path $root 'assets-src') (Join-Path $root 'src/Mail.App/Assets')
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}
finally {
    Pop-Location
}

Write-Host 'Icons written to src/Mail.App/Assets'
