param(
    [Parameter(Mandatory = $true)]
    [string]$TargetExe,

    [Parameter(Mandatory = $true)]
    [string]$MarkerFile
)

$ErrorActionPreference = 'SilentlyContinue'

if (-not (Test-Path -Path $MarkerFile)) {
    exit 0
}

Remove-Item -Path $MarkerFile -Force -ErrorAction SilentlyContinue

$normalizedTarget = [System.IO.Path]::GetFullPath($TargetExe)
if (-not (Test-Path -Path $normalizedTarget)) {
    exit 0
}

Write-Host "Restarting built RetroBar: $normalizedTarget"

# Delegate launch through explorer.exe and wait for the stub to finish handing
# off to the desktop shell so RetroBar.exe spawns outside MSBuild/VS build job
# objects and survives after the build exits.
$launcher = Start-Process -FilePath "explorer.exe" -ArgumentList "`"$normalizedTarget`"" -PassThru
if ($null -ne $launcher) {
    $null = $launcher.WaitForExit(3000)
}

exit 0
