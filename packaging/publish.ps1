# SPDX-License-Identifier: GPL-3.0-only
#Requires -Version 7.0
param (
    [Parameter(Mandatory)]
    [ValidateSet('win-x64', 'linux-x64')]
    [string] $Runtime,
    [ValidatePattern('^\d+\.\d+$')]
    [string] $BuildNumber = '0.0'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$project = Join-Path $root 'src/DoodleMail.Desktop'
$output = Join-Path $root "artifacts/$Runtime"
if (Test-Path $output) {
    throw "Move or remove $output before publishing to avoid packaging stale files."
}

$properties = @('-p:Configuration=Release', "-p:RuntimeIdentifier=$Runtime", '-p:PublishProfile=NativeAot')
dotnet publish $project @properties --self-contained true --version-suffix "nightly.$BuildNumber" -o $output
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

if (Test-Path "$output/DoodleMail.Desktop.dll") {
    throw 'Expected a Native AOT executable, not a managed desktop assembly.'
}
Get-ChildItem $output -File | Where-Object Extension -In '.pdb', '.dbg' | Remove-Item

# Native AOT consumes the managed build but does not publish its dependency manifest.
$deps = dotnet msbuild $project @properties -nologo -getProperty:ProjectDepsFilePath
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
$manifest = Get-Content -LiteralPath $deps -Raw | ConvertFrom-Json -AsHashtable
$app = $manifest.libraries.Keys | Where-Object { $_ -like 'DoodleMail.Desktop/*' }
Set-Content "$output/VERSION" ($app.Split('/')[1]) -NoNewline

$licenses = New-Item -ItemType Directory "$output/licenses"
Copy-Item "$root/LICENSE" "$licenses/DoodleMail.txt"
Copy-Item "$root/submodules/MailKit/LICENSE" "$licenses/MailKit.txt"
Copy-Item "$root/submodules/MailKit/submodules/MimeKit/LICENSE" "$licenses/MimeKit.txt"

# Include the runtime and dependency notices from the exact packages shipped.
$assets = Get-Content "$project/obj/project.assets.json" -Raw | ConvertFrom-Json -AsHashtable
foreach ($entry in $manifest.libraries.GetEnumerator()) {
    if ($entry.Value.type -notin 'package', 'runtimepack') { continue }
    $package = ($entry.Key -replace '^runtimepack\.', '').ToLowerInvariant()
    $path = $assets.packageFolders.Keys | ForEach-Object { Join-Path $_ $package } |
        Where-Object { Test-Path $_ } | Select-Object -First 1
    if (!$path) { throw "Cannot find $package in the NuGet package folders." }
    $name = $package.Split('/')[0]
    Get-ChildItem $path -File | Where-Object { $_.Name -match '^(licen[cs]e|notice|third-party-notices)' } |
        ForEach-Object { Copy-Item $_.FullName "$licenses/$name-$($_.Name)" }
}
