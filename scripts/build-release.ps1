param(
    [string]$Version = "1.0.0"
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot
$ProjPath = Join-Path $RepoRoot "src\FluxBrake\FluxBrake.csproj"
$BuildDir = Join-Path $RepoRoot "build\win-x64"
$DistDir  = Join-Path $RepoRoot "dist"
$IssPath  = Join-Path $RepoRoot "installer\FluxBrake.iss"
$PortStage = Join-Path $RepoRoot "build\portable-stage"

Write-Host "=== Cleaning build/dist ==="
foreach ($d in @($BuildDir, $PortStage, $DistDir)) {
    if (Test-Path $d) { Remove-Item $d -Recurse -Force }
}
New-Item -ItemType Directory -Force -Path $BuildDir, $DistDir | Out-Null

Write-Host "=== Publishing FluxBrake $Version (win-x64 self-contained) ==="
dotnet publish $ProjPath -c Release -r win-x64 --self-contained true -p:Version=$Version -p:DebugType=none -p:DebugSymbols=false -o $BuildDir
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)" }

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
& $iscc "/DMyAppVersion=$Version" $IssPath
if ($LASTEXITCODE -ne 0) { throw "ISCC failed ($LASTEXITCODE)" }

Write-Host "=== Building Portable ZIP ==="
New-Item -ItemType Directory -Force -Path $PortStage | Out-Null
Copy-Item -Path "$BuildDir\*" -Destination $PortStage -Recurse -Force
Copy-Item -Path (Join-Path $RepoRoot "README.md"), (Join-Path $RepoRoot "LICENSE") -Destination $PortStage -Force
[System.IO.File]::WriteAllText((Join-Path $PortStage "portable.mode"), "portable", [System.Text.UTF8Encoding]::new($false))

$zipPath = Join-Path $DistDir "FluxBrake-$Version-win-x64-Portable.zip"
Compress-Archive -Path "$PortStage\*" -DestinationPath $zipPath -CompressionLevel Optimal -Force
Remove-Item -Path $PortStage -Recurse -Force

Write-Host "=== Generating SHA256SUMS.txt ==="
$sums = Get-ChildItem $DistDir -File | Sort-Object Name | ForEach-Object {
    $hash = (Get-FileHash -Path $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    "$hash  $($_.Name)"
}
[System.IO.File]::WriteAllText((Join-Path $DistDir "SHA256SUMS.txt"), ($sums -join "`n") + "`n", [System.Text.UTF8Encoding]::new($false))

Write-Host "=== Release artifacts ==="
Get-ChildItem $DistDir -File | Select-Object Name, @{N='SizeMB';E={[math]::Round($_.Length/1MB,2)}} | Format-Table -AutoSize
