param(
    [string]$GameRoot = 'C:\Program Files (x86)\Steam\steamapps\common\RimWorld',
    [switch]$Restore
)
$ErrorActionPreference = 'Stop'
$source = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$game = (Resolve-Path -LiteralPath $GameRoot).Path
$target = Join-Path $game 'Mods\Deterrence'
$idFile = 'About\PublishedFileId.txt'
$shipped = 'About','Assemblies','Defs','Textures','Examples','README.md','CHANGELOG.md','Deterrence-Guide.html'

if (Get-Process -Name RimWorldWin64 -ErrorAction SilentlyContinue) { throw 'Close RimWorld and run this again.' }
$installed = Get-Item -LiteralPath $target -Force -ErrorAction SilentlyContinue
$linked = $installed -and ($installed.Attributes -band [IO.FileAttributes]::ReparsePoint)

# Keep the Workshop ID that an upload wrote into the release copy
function Save-WorkshopId {
    $uploaded = Join-Path $target $idFile
    $kept = Join-Path $source $idFile
    if ((Test-Path -LiteralPath $uploaded) -and !(Test-Path -LiteralPath $kept)) {
        Copy-Item -LiteralPath $uploaded -Destination $kept
        Write-Output "Saved the Workshop ID to $kept. Commit it."
    }
}

# Link the checkout again
if ($Restore) {
    if (!$installed -or $linked) { throw "No release copy at $target" }
    Save-WorkshopId
    & (Join-Path $PSScriptRoot 'Link-DevelopmentMod.ps1') -GameRoot $game
    return
}

foreach ($name in $shipped) {
    if (!(Test-Path -LiteralPath (Join-Path $source $name))) { throw "Missing $name" }
}

# Remove a development link, or move an earlier Deterrence copy to ModBackups
if ($linked) { [IO.Directory]::Delete($target) }
elseif ($installed) {
    $metadata = [xml][IO.File]::ReadAllText((Join-Path $target 'About\About.xml'))
    if ($metadata.ModMetaData.packageId -notin 'dog.deterrence','pavel.deterrence') { throw "Unexpected mod at $target" }
    Save-WorkshopId
    $backup = Join-Path $game ('ModBackups\Deterrence\release-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
    New-Item -ItemType Directory -Path $backup | Out-Null
    Move-Item -LiteralPath $target -Destination $backup
    Write-Output "Previous copy saved in $backup"
}

# Copy the shipped files without build symbols
New-Item -ItemType Directory -Path $target | Out-Null
foreach ($name in $shipped) {
    Copy-Item -LiteralPath (Join-Path $source $name) -Destination $target -Recurse
}
Get-ChildItem -LiteralPath $target -Recurse -Filter *.pdb | Remove-Item

Write-Output "Release copy ready at $target."
