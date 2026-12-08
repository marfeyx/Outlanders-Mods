param(
    [string]$GamePath = "C:\Program Files (x86)\Steam\steamapps\common\Outlanders",
    [string]$Configuration = "Release"
)

$ErrorActionPreference = "Stop"
$root = Resolve-Path (Join-Path $PSScriptRoot "..")
$loaderVersion = "0.7.3"
$melonSource = Join-Path $root "tools\MelonLoader.x64.v$loaderVersion"
$installedMelonLoader = Join-Path $GamePath "MelonLoader\net6"

function Get-RequiredLoaderFiles([string]$InstallRoot) {
    @(
        "version.dll"
        "MelonLoader\net6\MelonLoader.dll"
        "MelonLoader\net6\MelonLoader.NativeHost.dll"
        "MelonLoader\net6\MelonLoader.runtimeconfig.json"
        "MelonLoader\net6\MelonLoader.deps.json"
        "MelonLoader\net6\MelonLoader.NativeHost.deps.json"
        "MelonLoader\net6\0Harmony.dll"
        "MelonLoader\Dependencies\Il2CppAssemblyGenerator\Il2CppAssemblyGenerator.dll"
        "MelonLoader\Dependencies\Il2CppAssemblyGenerator\Il2CppAssemblyGenerator.deps.json"
        "MelonLoader\Dependencies\SupportModules\Il2Cpp.dll"
        "MelonLoader\Dependencies\SupportModules\Il2Cpp.deps.json"
    )

    # The loader manifests name the managed runtime files installed alongside it.
    foreach ($manifestName in @("MelonLoader.deps.json", "MelonLoader.NativeHost.deps.json")) {
        $manifestPath = Join-Path $InstallRoot "MelonLoader\net6\$manifestName"
        if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) { continue }
        $manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
        $target = $manifest.targets.PSObject.Properties[$manifest.runtimeTarget.name]
        if ($null -eq $target) { throw "Could not read the MelonLoader runtime target from '$manifestPath'." }
        foreach ($library in $target.Value.PSObject.Properties) {
            $runtime = $library.Value.PSObject.Properties["runtime"]
            if ($null -eq $runtime) { continue }
            foreach ($entry in $runtime.Value.PSObject.Properties) {
                "MelonLoader\net6\$([IO.Path]::GetFileName($entry.Name))"
            }
        }
    }
}

if (-not (Test-Path -LiteralPath (Join-Path $GamePath "Outlanders.exe") -PathType Leaf)) {
    throw "Outlanders.exe was not found in '$GamePath'."
}

if (Get-Process Outlanders -ErrorAction SilentlyContinue) {
    throw "Close Outlanders before updating its multiplayer mod."
}

$loaderAssembly = Join-Path $installedMelonLoader "MelonLoader.dll"
if (Test-Path -LiteralPath $loaderAssembly -PathType Leaf) {
    try {
        $foundLoader = [Reflection.AssemblyName]::GetAssemblyName((Resolve-Path -LiteralPath $loaderAssembly).Path)
    }
    catch {
        throw "Could not read the MelonLoader version from '$loaderAssembly'. Repair MelonLoader v$loaderVersion before installing the mod."
    }
    if ($foundLoader.Name -ne "MelonLoader" -or $foundLoader.Version.ToString(3) -ne $loaderVersion) {
        throw "Found $($foundLoader.Name) v$($foundLoader.Version) at '$loaderAssembly'. Outlanders Multiplayer requires MelonLoader v$loaderVersion."
    }
}

$requiredLoaderFiles = Get-RequiredLoaderFiles -InstallRoot $GamePath
$missingLoaderFiles = @($requiredLoaderFiles | Sort-Object -Unique | Where-Object {
    -not (Test-Path -LiteralPath (Join-Path $GamePath $_) -PathType Leaf)
})
$buildOptions = @{ Configuration = $Configuration }
if ($missingLoaderFiles.Count -eq 0) {
    $buildOptions.MelonLoaderPath = (Resolve-Path -LiteralPath $installedMelonLoader).Path
}
& (Join-Path $PSScriptRoot "Build-Package.ps1") @buildOptions

if ($missingLoaderFiles.Count -ne 0) {
    $payloadRoot = (Resolve-Path -LiteralPath $melonSource).Path
    $pinnedLoaderFiles = @(Get-RequiredLoaderFiles -InstallRoot $payloadRoot)
    foreach ($relativePath in ($requiredLoaderFiles + $pinnedLoaderFiles | Sort-Object -Unique)) {
        if (-not (Test-Path -LiteralPath (Join-Path $payloadRoot $relativePath) -PathType Leaf)) {
            throw "The pinned MelonLoader v$loaderVersion package is missing '$relativePath'."
        }
    }

    if ((Test-Path -LiteralPath (Join-Path $GamePath "version.dll")) -or
        (Test-Path -LiteralPath (Join-Path $GamePath "MelonLoader"))) {
        $payloadFiles = @($pinnedLoaderFiles | Sort-Object -Unique | ForEach-Object {
            Get-Item -LiteralPath (Join-Path $payloadRoot $_)
        })
    }
    else {
        $payloadFiles = @(Get-Item -LiteralPath (Join-Path $payloadRoot "version.dll"))
        $payloadFiles += @(Get-ChildItem -LiteralPath (Join-Path $payloadRoot "MelonLoader") -Recurse -File)
    }

    $additions = foreach ($file in $payloadFiles) {
        $relativePath = $file.FullName.Substring($payloadRoot.Length + 1)
        $destination = Join-Path $GamePath $relativePath
        if (Test-Path -LiteralPath $destination) {
            if (!(Test-Path -LiteralPath $destination -PathType Leaf) -or
                (Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash -ne (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash) {
                throw "The existing loader file '$destination' differs from MelonLoader v$loaderVersion. Repair the existing loader before installing the mod."
            }
            continue
        }
        [PSCustomObject]@{ Source = $file.FullName; Destination = [IO.Path]::GetFullPath($destination) }
    }

    foreach ($file in $additions) {
        [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($file.Destination)) | Out-Null
        [IO.File]::Copy($file.Source, $file.Destination, $false)
    }
}

$modsPath = Join-Path $GamePath "Mods"
New-Item -ItemType Directory -Force -Path $modsPath | Out-Null

$packageMods = Join-Path $root "artifacts\OutlandersMultiplayer\Mods"
Copy-Item -LiteralPath (Join-Path $packageMods "OutlandersMultiplayer.Mod.dll") -Destination (Join-Path $modsPath "OutlandersMultiplayer.Mod.dll") -Force
Copy-Item -LiteralPath (Join-Path $packageMods "OutlandersMultiplayer.Core.dll") -Destination (Join-Path $modsPath "OutlandersMultiplayer.Core.dll") -Force
Copy-Item -LiteralPath (Join-Path $packageMods "LiteNetLib.dll") -Destination (Join-Path $modsPath "LiteNetLib.dll") -Force

Write-Host "Installed Outlanders Multiplayer Mod to $modsPath"
