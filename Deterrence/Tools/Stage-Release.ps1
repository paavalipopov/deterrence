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

# Keep the Workshop ID from the upload, then link the checkout again
if ($Restore) {
    if (!$installed -or $linked) { throw "No release copy at $target" }
    $uploaded = Join-Path $target $idFile
    $kept = Join-Path $source $idFile
    if ((Test-Path -LiteralPath $uploaded) -and !(Test-Path -LiteralPath $kept)) {
        Copy-Item -LiteralPath $uploaded -Destination $kept
        Write-Output "Saved the Workshop ID to $kept. Commit it."
    }

    & (Join-Path $PSScriptRoot 'Link-DevelopmentMod.ps1') -GameRoot $game
    return
}

# Replace only the development link, never an installed copy
if (!$linked -or $installed.Target -notcontains $source) { throw "Expected the development link at $target. Run with -Restore first if a release copy is there." }
foreach ($name in $shipped) {
    if (!(Test-Path -LiteralPath (Join-Path $source $name))) { throw "Missing $name" }
}
[IO.Directory]::Delete($target)

# Copy the shipped files without build symbols
New-Item -ItemType Directory -Path $target | Out-Null
foreach ($name in $shipped) {
    Copy-Item -LiteralPath (Join-Path $source $name) -Destination $target -Recurse
}
Get-ChildItem -LiteralPath $target -Recurse -Filter *.pdb | Remove-Item

Write-Output "Release copy ready at $target. Upload it in game, then run this with -Restore."
