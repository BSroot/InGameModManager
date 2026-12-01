# Builds the Thunderstore upload zip: dist\InGameModManager-<version>.zip
#
#   powershell -ExecutionPolicy Bypass -File package.ps1
#
# Layout (r2modman / Thunderstore Mod Manager install these into BepInEx/plugins and BepInEx/patchers):
#   manifest.json, icon.png, README.md, CHANGELOG.md
#   plugins/InGameModManager.dll
#   patchers/InGameModManager.Patcher.dll
param([string]$Configuration = 'Release')
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem, System.Drawing

$root = $PSScriptRoot
$pkg = Join-Path $root 'Package'
$manifest = Get-Content (Join-Path $pkg 'manifest.json') -Raw | ConvertFrom-Json

# ---- checks Thunderstore's upload form would otherwise reject (or that would ship a mismatched build)
$problems = @()
if ($manifest.name -notmatch '^[A-Za-z0-9_]+$') { $problems += "manifest name '$($manifest.name)' may only use letters, digits and _" }
if ($manifest.version_number -notmatch '^\d+\.\d+\.\d+$') { $problems += "version_number '$($manifest.version_number)' must be Major.Minor.Patch" }
if ($manifest.description.Length -gt 250) { $problems += "description is $($manifest.description.Length) characters (max 250)" }
if ($null -eq $manifest.website_url) { $problems += 'website_url is missing (use "" for none)' }
foreach ($d in $manifest.dependencies) { if ($d -notmatch '^[A-Za-z0-9_]+-[A-Za-z0-9_]+-\d+\.\d+\.\d+$') { $problems += "dependency '$d' must be Owner-Name-1.2.3" } }
$pluginVersion = [regex]::Match((Get-Content (Join-Path $root 'Plugin.cs') -Raw), 'Version\s*=\s*"([^"]+)"').Groups[1].Value
if ($pluginVersion -ne $manifest.version_number) { $problems += "Plugin.cs Version ($pluginVersion) differs from manifest ($($manifest.version_number))" }
$icon = [System.Drawing.Image]::FromFile((Join-Path $root 'icon.png'))
try { if ($icon.Width -ne 256 -or $icon.Height -ne 256) { $problems += "icon.png is $($icon.Width)x$($icon.Height) (must be 256x256)" } } finally { $icon.Dispose() }
if ($problems) { $problems | ForEach-Object { Write-Host "ERROR: $_" -ForegroundColor Red }; exit 1 }

# ---- build without copying into the dev profile
dotnet build (Join-Path $root 'InGameModBrowser.csproj') -c $Configuration -nologo -p:DeployToProfile=false -p:NexusTestingKey=false | Out-Host
if ($LASTEXITCODE -ne 0) { throw 'Build failed' }
$pluginDll = Join-Path $root "bin\$Configuration\netstandard2.1\InGameModManager.dll"
$patcherDll = Join-Path $root "Patcher\bin\$Configuration\netstandard2.1\InGameModManager.Patcher.dll"

# ---- zip with forward-slash entry names (Compress-Archive on Windows PowerShell writes backslashes)
$dist = Join-Path $root 'dist'
New-Item -ItemType Directory -Force $dist | Out-Null
$zipPath = Join-Path $dist "$($manifest.name)-$($manifest.version_number).zip"
if (Test-Path $zipPath) { Remove-Item $zipPath }

$entries = [ordered]@{
    'manifest.json'                         = Join-Path $pkg 'manifest.json'
    'icon.png'                              = Join-Path $root 'icon.png'
    'README.md'                             = Join-Path $pkg 'README.md'
    'CHANGELOG.md'                          = Join-Path $pkg 'CHANGELOG.md'
    'plugins/InGameModManager.dll'          = $pluginDll
    'patchers/InGameModManager.Patcher.dll' = $patcherDll
}
$zip = [System.IO.Compression.ZipFile]::Open($zipPath, 'Create')
try {
    foreach ($e in $entries.GetEnumerator()) {
        if (-not (Test-Path $e.Value)) { throw "Missing $($e.Value)" }
        [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $e.Value, $e.Key, 'Optimal') | Out-Null
    }
}
finally { $zip.Dispose() }

Write-Host "Created $zipPath ($([math]::Round((Get-Item $zipPath).Length / 1KB, 1)) KB)" -ForegroundColor Green
