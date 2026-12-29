param(
    [string]$Version = "1.0.9"
)

$ErrorActionPreference = "Stop"
$RepoRoot  = Split-Path -Parent $PSScriptRoot
$ProjPath  = Join-Path $RepoRoot "src\FluxBrake\FluxBrake.csproj"
$IssPath   = Join-Path $RepoRoot "installer\FluxBrake.iss"
$DistDir   = Join-Path $RepoRoot "dist"
$StageRoot = Join-Path ([System.IO.Path]::GetTempPath()) "fluxbrake-build-$Version"
$BuildDir  = Join-Path $StageRoot "win-x64"
$PortStage = Join-Path $StageRoot "portable-stage"
$StageDist = Join-Path $StageRoot "dist"

try {
    Write-Host "=== Preparing temp staging directory ==="
    if (Test-Path $StageRoot) { Remove-Item $StageRoot -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $BuildDir, $PortStage, $StageDist | Out-Null

    Write-Host "=== Publishing FluxBrake $Version (win-x64 self-contained) ==="
    dotnet publish $ProjPath -c Release -r win-x64 --self-contained true -p:Version=$Version -p:DebugType=none -p:DebugSymbols=false -o $BuildDir
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)" }

    $dllPath = Join-Path $BuildDir "FluxBrake.dll"
    if (-not (Test-Path $dllPath) -or (Get-Item $dllPath).Length -le 102400) {
        throw "Published FluxBrake.dll missing or unexpectedly small: $dllPath"
    }

    Write-Host "=== Locating Inno Setup Compiler (ISCC.exe) ==="
    $isccCandidates = @(
        "C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
        "C:\Program Files\Inno Setup 6\ISCC.exe",
        "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
    )
    $iscc = $isccCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
    if (-not $iscc) {
        $cmd = Get-Command iscc -ErrorAction SilentlyContinue
        if ($cmd) { $iscc = $cmd.Source }
    }
    if (-not $iscc) { throw "ISCC.exe not found. Please install Inno Setup 6." }

    Write-Host "=== Building Setup Installer ==="
    & $iscc "/DMyAppVersion=$Version" "/DBuildDir=$BuildDir" "/DOutDir=$StageDist" $IssPath
    if ($LASTEXITCODE -ne 0) { throw "ISCC failed ($LASTEXITCODE)" }

    Write-Host "=== Building Portable ZIP ==="
    Copy-Item -Path "$BuildDir\*" -Destination $PortStage -Recurse -Force
    Copy-Item -Path (Join-Path $RepoRoot "README.md"), (Join-Path $RepoRoot "LICENSE") -Destination $PortStage -Force
    [System.IO.File]::WriteAllText((Join-Path $PortStage "portable.mode"), "portable", [System.Text.UTF8Encoding]::new($false))

    $zipPath = Join-Path $StageDist "FluxBrake-$Version-win-x64-Portable.zip"
    Compress-Archive -Path "$PortStage\*" -DestinationPath $zipPath -CompressionLevel Optimal -Force

    Write-Host "=== Generating SHA256SUMS.txt ==="
    $sums = Get-ChildItem $StageDist -File | Sort-Object Name | ForEach-Object {
        $hash = (Get-FileHash -Path $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        "$hash  $($_.Name)"
    }
    [System.IO.File]::WriteAllText((Join-Path $StageDist "SHA256SUMS.txt"), ($sums -join "`n") + "`n", [System.Text.UTF8Encoding]::new($false))

    Write-Host "=== Copying finished artifacts to dist/ ==="
    if (Test-Path $DistDir) { Remove-Item $DistDir -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $DistDir | Out-Null
    Copy-Item -Path "$StageDist\*" -Destination $DistDir -Force

    Write-Host "=== Release artifacts ==="
    Get-ChildItem $DistDir -File | Select-Object Name, Length, @{N='SizeMB';E={[math]::Round($_.Length/1MB,2)}} | Format-Table -AutoSize
    Get-Content (Join-Path $DistDir "SHA256SUMS.txt")
}
finally {
    if (Test-Path $StageRoot) { Remove-Item $StageRoot -Recurse -Force -ErrorAction SilentlyContinue }
}
