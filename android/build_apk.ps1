param(
    [string]$Version = "1.0.6"
)

$ErrorActionPreference = "Stop"
$Root = Split-Path -Parent $MyInvocation.MyCommand.Path
$RepoRoot = Split-Path -Parent $Root
$SdkDir = "$env:LOCALAPPDATA\Android\Sdk"
$BuildTools = "$SdkDir\build-tools\34.0.0"
$AndroidJar = "$SdkDir\platforms\android-34\android.jar"
$ToolsDir = "$env:LOCALAPPDATA\FluxBrakeBuildTools"

$jdkBin = Get-ChildItem "$ToolsDir\jdk17", "C:\Program Files\Microsoft\jdk-17*", "C:\Program Files\Eclipse Adoptium\jdk-17*" -Filter "javac.exe" -Recurse -ErrorAction SilentlyContinue | Select-Object -First 1 -ExpandProperty DirectoryName
if (-not $jdkBin) { throw "JDK 17 javac.exe not found" }
if (-not (Test-Path "$BuildTools\aapt2.exe")) { throw "Android build-tools 34.0.0 missing at $BuildTools" }
if (-not (Test-Path $AndroidJar)) { throw "android.jar missing at $AndroidJar" }

$env:JAVA_HOME = Split-Path $jdkBin -Parent
$env:PATH = "$jdkBin;$BuildTools;$env:PATH"

$Stage = Join-Path ([System.IO.Path]::GetTempPath()) "fluxbrake-apk-$Version"
if (Test-Path $Stage) { Remove-Item $Stage -Recurse -Force }
New-Item -ItemType Directory -Force -Path "$Stage\res_gen", "$Stage\java_gen", "$Stage\classes", "$Stage\dex", "$Stage\res_icons" | Out-Null

Write-Host "=== Generating launcher mipmap icons ==="
$LogoPath = Join-Path $RepoRoot "assets\logo.png"
python -c @"
from PIL import Image
from pathlib import Path
logo = Image.open(r'$LogoPath').convert('RGBA')
for density, sz in [('mdpi',48),('hdpi',72),('xhdpi',96),('xxhdpi',144),('xxxhdpi',192)]:
    d = Path(r'$Stage\res_icons') / f'mipmap-{density}'
    d.mkdir(parents=True, exist_ok=True)
    logo.resize((sz, sz), Image.Resampling.LANCZOS).save(d / 'ic_launcher.png')
"@

$ResDir = "$Stage\res_merged"
Copy-Item -Path "$Root\app\src\main\res" -Destination $ResDir -Recurse -Force
Copy-Item -Path "$Stage\res_icons\*" -Destination $ResDir -Recurse -Force

Write-Host "=== aapt2 compile ==="
$CompiledZip = "$Stage\compiled.zip"
& "$BuildTools\aapt2.exe" compile --dir $ResDir -o $CompiledZip
if ($LASTEXITCODE -ne 0) { throw "aapt2 compile failed" }

Write-Host "=== aapt2 link ==="
$BaseApk = "$Stage\base.apk"
& "$BuildTools\aapt2.exe" link -o $BaseApk -I $AndroidJar --manifest "$Root\app\src\main\AndroidManifest.xml" --java "$Stage\java_gen" --auto-add-overlay $CompiledZip
if ($LASTEXITCODE -ne 0) { throw "aapt2 link failed" }

Write-Host "=== javac ==="
$JavaFiles = @(Get-ChildItem "$Root\app\src\main\java", "$Stage\java_gen" -Recurse -Filter "*.java" | Select-Object -ExpandProperty FullName)
& "$jdkBin\javac.exe" -encoding UTF-8 --release 11 -cp $AndroidJar -d "$Stage\classes" @JavaFiles
if ($LASTEXITCODE -ne 0) { throw "javac failed" }

Write-Host "=== d8 ==="
$ClassFiles = @(Get-ChildItem "$Stage\classes" -Recurse -Filter "*.class" | Select-Object -ExpandProperty FullName)
& "$BuildTools\d8.bat" --lib $AndroidJar --min-api 26 --output "$Stage\dex" @ClassFiles
if ($LASTEXITCODE -ne 0) { throw "d8 failed" }

Write-Host "=== Inject classes.dex ==="
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = [System.IO.Compression.ZipFile]::Open($BaseApk, [System.IO.Compression.ZipArchiveMode]::Update)
[System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, "$Stage\dex\classes.dex", "classes.dex") | Out-Null
$zip.Dispose()

Write-Host "=== zipalign ==="
$AlignedApk = "$Stage\aligned.apk"
& "$BuildTools\zipalign.exe" -f -p 4 $BaseApk $AlignedApk
if ($LASTEXITCODE -ne 0) { throw "zipalign failed" }

Write-Host "=== Signing APK ==="
New-Item -ItemType Directory -Force -Path $ToolsDir | Out-Null
$Keystore = "$ToolsDir\fluxbrake-release.jks"
if (-not (Test-Path $Keystore)) {
    & "$jdkBin\keytool.exe" -genkeypair -v -keystore $Keystore -alias fluxbrake -keyalg RSA -keysize 2048 -validity 10000 -storepass fluxbrake -keypass fluxbrake -dname "CN=FluxBrake,O=FluxBrake Contributors,C=CN" | Out-Null
}
$DistDir = Join-Path $RepoRoot "dist"
New-Item -ItemType Directory -Force -Path $DistDir | Out-Null
$FinalApk = Join-Path $DistDir "FluxBrake-$Version-android.apk"
& "$BuildTools\apksigner.bat" sign --v4-signing-enabled false --ks $Keystore --ks-key-alias fluxbrake --ks-pass pass:fluxbrake --key-pass pass:fluxbrake --out $FinalApk $AlignedApk
if ($LASTEXITCODE -ne 0) { throw "apksigner sign failed" }

Write-Host "=== Verify APK ==="
& "$BuildTools\apksigner.bat" verify --verbose $FinalApk
if ($LASTEXITCODE -ne 0) { throw "apksigner verify failed" }
& "$BuildTools\aapt2.exe" dump badging $FinalApk | Select-Object -First 8
Get-Item $FinalApk | Select-Object Name, Length
Remove-Item $Stage -Recurse -Force -ErrorAction SilentlyContinue
