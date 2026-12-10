param(
    [Parameter(Mandatory = $true)][string]$Unity,
    [string]$Road = "-",
    [string]$Approach = $env:AIT_DISTRICT_START_APPROACH,
    [switch]$Verify
)

$ErrorActionPreference = "Stop"
$project = Join-Path (Split-Path -Parent $PSScriptRoot) "VR-Motor-Street-Riding"
$clone = Join-Path $project "Library/DistrictBuild"
$reports = Join-Path $project "Personal/DistrictAuthoring"
$cloneReports = Join-Path $clone "Personal/DistrictAuthoring"
$result = Join-Path $reports "build-result.txt"
$cloneResult = Join-Path $cloneReports "build-result.txt"
$output = "Assets/MotorSimulatorAssets/DistrictRideGenerated"
$rideScene = "Assets/Scenes/DistrictRide.unity"
$log = Join-Path $reports "unity-build.log"
New-Item -ItemType Directory -Path $reports, $cloneReports -Force | Out-Null
$lock = $null

function Copy-ProjectDirectory([string]$Source, [string]$Destination, [switch]$MirrorInputs) {
    $mode = "/E"
    if ($MirrorInputs) {
        $cache = Get-Item -LiteralPath $clone
        $target = [IO.Path]::GetFullPath($Destination)
        if ([IO.Path]::GetDirectoryName($target) -ne $cache.FullName -or
            ($cache.Parent.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
            ($cache.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
            ((Test-Path -LiteralPath $target) -and ((Get-Item -LiteralPath $target).Attributes -band [IO.FileAttributes]::ReparsePoint))) {
            throw "Cannot synchronize inputs outside the district build cache."
        }
        $mode = "/MIR"
    }
    & robocopy.exe $Source $Destination $mode /XJ /R:1 /W:1 /NFL /NDL /NJH /NJS /NP | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "Could not stage $Source (robocopy $LASTEXITCODE)." }
}

try {
    $lock = [IO.File]::Open((Join-Path $reports "build.lock"), "OpenOrCreate", "ReadWrite", "None")
    if (!$Verify -and !(Test-Path -LiteralPath (Join-Path $project "Assets/Scenes/DistrictAuthoring.unity"))) {
        throw "Save the district in the editor before generating a test ride."
    }
    foreach ($directory in "Assets", "Packages", "ProjectSettings") {
        Copy-ProjectDirectory (Join-Path $project $directory) (Join-Path $clone $directory) -MirrorInputs
    }
    $editor = Join-Path $clone "Assets/Editor"
    New-Item -ItemType Directory -Path $editor -Force | Out-Null
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot "UnityValidation/DistrictRideBake.cs") -Destination $editor -Force
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot "UnityValidation/DistrictTrafficBake.cs") -Destination $editor -Force
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot "UnityValidation/DistrictTrafficLamps.cs") -Destination $editor -Force
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot "UnityValidation/DistrictNavigationBake.cs") -Destination $editor -Force
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot "UnityValidation/DistrictScooterVariants.cs") -Destination $editor -Force
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot "UnityValidation/DistrictPlacedObstacle.cs") -Destination $editor -Force
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot "UnityValidation/DistrictWalkBake.cs") -Destination $editor -Force
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot "UnityValidation/DistrictPedestrianLooks.cs") -Destination $editor -Force
    $method = "DistrictRideBake.Build"
    if ($Verify) {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot "UnityValidation/DistrictAuthoringCheck.cs") -Destination $editor -Force
        $method = "DistrictAuthoringCheck.Prepare"
    }
    if (Test-Path -LiteralPath $cloneResult) { Remove-Item -LiteralPath $cloneResult }
    $env:AIT_DISTRICT_START_ROAD = $Road
    $env:AIT_DISTRICT_START_APPROACH = $Approach
    $arguments = "-batchmode -nographics -quit -projectPath `"$clone`" -executeMethod $method -logFile `"$log`""
    $worker = Start-Process -FilePath $Unity -ArgumentList $arguments -WindowStyle Hidden -PassThru
    # Unity's helper processes can outlive the editor. Only the build process needs to exit.
    $worker.WaitForExit()
    if ($worker.ExitCode -ne 0 -or !(Test-Path -LiteralPath $cloneResult)) {
        if (Test-Path -LiteralPath $cloneResult) { throw (Get-Content -Encoding UTF8 -Raw -LiteralPath $cloneResult) }
        throw "Unity build failed. See Personal/DistrictAuthoring/unity-build.log."
    }
    if ((Get-Content -Encoding UTF8 -LiteralPath $cloneResult -TotalCount 1) -ne "PASS") {
        throw (Get-Content -Encoding UTF8 -Raw -LiteralPath $cloneResult)
    }
    if (!$Verify) {
        Copy-ProjectDirectory (Join-Path $clone $output) (Join-Path $project $output)
        Copy-Item -LiteralPath (Join-Path $clone "$output.meta") -Destination (Join-Path $project "$output.meta") -Force
        foreach ($file in $rideScene, "$rideScene.meta") {
            Copy-Item -LiteralPath (Join-Path $clone $file) -Destination (Join-Path $project $file) -Force
        }
    }
    Copy-Item -LiteralPath $cloneResult -Destination $result -Force
    exit 0
}
catch {
    [IO.File]::WriteAllText($result, $_.Exception.Message)
    exit 1
}
finally {
    if ($lock) { $lock.Dispose() }
}
