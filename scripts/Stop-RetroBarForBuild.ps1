param(
    [Parameter(Mandatory = $true)]
    [string]$TargetExe,

    [Parameter(Mandatory = $true)]
    [string]$MarkerFile
)

$ErrorActionPreference = 'SilentlyContinue'

$normalizedTarget = [System.IO.Path]::GetFullPath($TargetExe)
$processName = [System.IO.Path]::GetFileNameWithoutExtension($normalizedTarget)
$stoppedAny = $false

$processes = Get-Process -Name $processName -ErrorAction SilentlyContinue
foreach ($proc in $processes) {
    $procPath = $null
    try {
        $procPath = $proc.MainModule.FileName
    }
    catch {
        continue
    }

    if ([string]::IsNullOrEmpty($procPath)) {
        continue
    }

    if ([System.IO.Path]::GetFullPath($procPath).Equals($normalizedTarget, [System.StringComparison]::OrdinalIgnoreCase)) {
        Write-Host "Stopping running $processName locking build output: $normalizedTarget (PID $($proc.Id))"
        try {
            $null = $proc.CloseMainWindow()
            if (-not $proc.WaitForExit(300)) {
                Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue
                $null = $proc.WaitForExit(5000)
            }
            $stoppedAny = $true
        }
        catch {
            Write-Warning "Failed to stop $processName (PID $($proc.Id)): $_"
        }
    }
}

if ($stoppedAny) {
    $markerDir = Split-Path -Path $MarkerFile -Parent
    if (-not [string]::IsNullOrEmpty($markerDir) -and -not (Test-Path -Path $markerDir)) {
        New-Item -ItemType Directory -Path $markerDir -Force | Out-Null
    }
    Set-Content -Path $MarkerFile -Value $normalizedTarget -Encoding UTF8
}

exit 0
