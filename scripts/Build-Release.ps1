<#
    Publishes Leaf Mail as a Native AOT Release build for x64.

    Outputs artifacts\LeafMail-x64\ with LeafMail.exe, mail_core.dll (the Rust core, built with cargo --release),
    resources.pri (the compiled XAML), Microsoft.WindowsAppRuntime.Bootstrap.dll,
    Microsoft.Windows.ApplicationModel.Background.UniversalBGTask.dll, Assets\AppIcon.ico and README.md (the
    app opens it for the Google sign-in help), and artifacts\symbols\LeafMail.pdb for crash dumps. Copy the
    LeafMail-x64 folder anywhere and run LeafMail.exe. Fails if the publish has any trimming (IL2xxx) or AOT (IL3xxx)
    warning, because those can break the app at run time, or if one of these files is missing.

    Depends on Visual Studio 2026 (MSBuild and the Native AOT C++ tools, found with vswhere when not in the default
    folder: https://github.com/microsoft/vswhere), the .NET 10 SDK (https://dotnet.microsoft.com/download) and Rust
    stable with cargo (https://rustup.rs/).
#>

$ErrorActionPreference = 'Stop'
$root    = Resolve-Path (Join-Path $PSScriptRoot '..')
$project = Join-Path $root 'src\Mail.App\Mail.App.csproj'
$publish = Join-Path $root 'artifacts\LeafMail-x64'
$log     = Join-Path $root 'artifacts\publish-x64.log'

# Find MSBuild (vswhere also has to be on PATH for the Native AOT linker)
$vswhereFolder = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer'
$env:PATH      = "$vswhereFolder;$env:PATH"
$msbuild       = 'C:\Program Files\Microsoft Visual Studio\18\Community\MSBuild\Current\Bin\amd64\MSBuild.exe'
if (-not (Test-Path $msbuild)) {
    $msbuild = & (Join-Path $vswhereFolder 'vswhere.exe') -latest -prerelease -find 'MSBuild\**\Bin\amd64\MSBuild.exe' | Select-Object -First 1
}
if (-not $msbuild) {
    throw 'MSBuild not found. Install Visual Studio 2026 with the .NET desktop and C++ workloads.'
}

# Clean Output Folder: empty it, not delete it, because an open Explorer window or shell keeps the folder itself
New-Item -ItemType Directory -Force -Path $publish | Out-Null
Get-ChildItem $publish -Force | Remove-Item -Recurse -Force

# Publish The App: Native AOT, Release (the test hooks are compiled out)
& $msbuild $project -restore -t:Publish `
    -p:Configuration=Release `
    -p:Platform=x64 `
    -p:PublishDir="$publish\\" `
    -nologo -v:minimal 2>&1 | Tee-Object -FilePath $log
if ($LASTEXITCODE -ne 0) {
    throw "Publishing failed ($LASTEXITCODE). See $log."
}

# Symbols: LeafMail.pdb goes to artifacts\symbols, apart from the files that ship
$symbols = Join-Path $root 'artifacts\symbols'
New-Item -ItemType Directory -Force -Path $symbols | Out-Null
Move-Item (Join-Path $publish '*.pdb') $symbols -Force

# Trimming And AOT Warnings
$warnings = Select-String -Path $log -Pattern 'warning IL[23]\d{3}' | Select-Object -ExpandProperty Line -Unique
if ($warnings) {
    $warnings | Write-Host -ForegroundColor Red
    throw "Publishing had $(@($warnings).Count) trimming or AOT warning(s). See $log."
}

# Required Files
foreach ($file in 'LeafMail.exe', 'mail_core.dll', 'resources.pri', 'Microsoft.WindowsAppRuntime.Bootstrap.dll', 'Microsoft.Windows.ApplicationModel.Background.UniversalBGTask.dll', 'Assets\AppIcon.ico', 'README.md') {
    if (-not (Test-Path (Join-Path $publish $file))) {
        throw "$file is missing from $publish."
    }
}

# No WebView2 (Mail.App.csproj leaves its files out)
if (Get-ChildItem $publish -Filter '*WebView2*') {
    throw "WebView2 files are in $publish."
}

# Output Folder And Sizes
$files = Get-ChildItem $publish -Recurse -File
$files | Sort-Object Length -Descending | Format-Table @{ n = 'File'; e = { $_.FullName.Substring($publish.Length + 1) } }, @{ n = 'Size (MB)'; e = { '{0:N2}' -f ($_.Length / 1MB) }; a = 'right' } -AutoSize | Out-Host
Write-Host ('Total: {0:N2} MB in {1} files' -f (($files | Measure-Object Length -Sum).Sum / 1MB), $files.Count)
Write-Output $publish
