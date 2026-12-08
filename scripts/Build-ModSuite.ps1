param(
    [string]$GamePath = "C:\Program Files (x86)\Steam\steamapps\common\Outlanders",
    [ValidateSet("Release", "Debug")]
    [string]$Configuration = "Release"
)

$ErrorActionPreference = "Stop"
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot "..")).Path
$game = (Resolve-Path -LiteralPath $GamePath).Path
if (!(Test-Path -LiteralPath (Join-Path $game "Outlanders.exe") -PathType Leaf)) {
    throw "Outlanders.exe was not found in '$game'. Pass the Steam install folder with -GamePath."
}

$loader = Join-Path $game "MelonLoader\net6"
$loaderAssembly = Join-Path $loader "MelonLoader.dll"
if (!(Test-Path -LiteralPath $loaderAssembly -PathType Leaf)) {
    throw "Install MelonLoader v0.7.3 in '$game' before building."
}
$loaderVersion = [Reflection.AssemblyName]::GetAssemblyName($loaderAssembly).Version.ToString(3)
if ($loaderVersion -ne "0.7.3") {
    throw "The suite requires MelonLoader v0.7.3. Found v$loaderVersion in '$game'."
}
if (!(Test-Path -LiteralPath (Join-Path $game "MelonLoader\Il2CppAssemblies\Assembly-CSharp.dll") -PathType Leaf)) {
    throw "Start Outlanders through Steam once with MelonLoader to generate the game assemblies, then run this script again."
}

& (Join-Path $PSScriptRoot "Build-Package.ps1") -Configuration $Configuration -MelonLoaderPath $loader

dotnet build (Join-Path $root "OutlandersSpeedUp\OutlandersSpeedUp.csproj") -c $Configuration "-p:OutlandersPath=$game"
if ($LASTEXITCODE -ne 0) { throw "Speed Up build failed." }

dotnet build (Join-Path $root "OutlandersPerformance\OutlandersPerformance.csproj") -c $Configuration "-p:GamePath=$game"
if ($LASTEXITCODE -ne 0) { throw "Performance build failed." }

$artifacts = Join-Path $root "artifacts"
$multiplayer = Join-Path $artifacts "OutlandersMultiplayer\Mods"
$build = Join-Path $root ".msbuild-bin"
$files = [ordered]@{
    "README.md" = Join-Path $root "README.md"
    "Mods/OutlandersSpeedUp.dll" = Join-Path $build "OutlandersSpeedUp\$Configuration\net6.0\OutlandersSpeedUp.dll"
    "Mods/OutlandersMultiplayer.Mod.dll" = Join-Path $multiplayer "OutlandersMultiplayer.Mod.dll"
    "Mods/OutlandersMultiplayer.Core.dll" = Join-Path $multiplayer "OutlandersMultiplayer.Core.dll"
    "Mods/LiteNetLib.dll" = Join-Path $multiplayer "LiteNetLib.dll"
    "Mods/OutlandersPerformance.dll" = Join-Path $build "OutlandersPerformance\$Configuration\net6.0\OutlandersPerformance.dll"
}

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zipPath = Join-Path $artifacts "Outlanders-Mods.zip"
$tempZip = Join-Path $artifacts "Outlanders-Mods.$([Guid]::NewGuid().ToString('N')).tmp"
try {
    $archive = [IO.Compression.ZipFile]::Open($tempZip, [IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($entry in $files.GetEnumerator()) {
            [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $entry.Value, $entry.Key) | Out-Null
        }
    }
    finally {
        $archive.Dispose()
    }
    Move-Item -LiteralPath $tempZip -Destination $zipPath -Force
}
finally {
    if (Test-Path -LiteralPath $tempZip -PathType Leaf) { Remove-Item -LiteralPath $tempZip }
}

Write-Host "Combined mod package written to $zipPath"
