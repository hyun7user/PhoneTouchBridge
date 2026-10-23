param(
    [switch]$SkipAndroid,
    # Folder with jdk17 and android-sdk (BlueStack Touch\tools style). Otherwise JAVA_HOME and
    # ANDROID_HOME from the environment are used.
    [string]$ToolsRoot
)

$ErrorActionPreference = 'Stop'
$distDir = Join-Path $PSScriptRoot 'dist'
$compiler = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
New-Item -ItemType Directory -Force -Path $distDir | Out-Null

if (-not (Test-Path -LiteralPath $compiler)) { throw "C# compiler not found: $compiler (.NET Framework 4.x is required)" }
$sources = @(Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'windows') -Filter '*.cs' | ForEach-Object { $_.FullName })
& $compiler /nologo /optimize+ /platform:x64 /target:exe `
    /out:"$distDir\PhoneTouchBridge.exe" `
    /reference:System.dll /reference:System.Core.dll `
    /reference:System.Drawing.dll /reference:System.Windows.Forms.dll `
    $sources
if ($LASTEXITCODE -ne 0) { throw "C# compilation failed with exit code $LASTEXITCODE" }
& "$distDir\PhoneTouchBridge.exe" --selftest
if ($LASTEXITCODE -ne 0) { throw 'Bridge self-test failed.' }
Write-Host "Built $distDir\PhoneTouchBridge.exe"

if ($SkipAndroid) { return }

if ($ToolsRoot) {
    $ToolsRoot = (Resolve-Path -LiteralPath $ToolsRoot).Path
    $env:JAVA_HOME = Join-Path $ToolsRoot 'jdk17'
    $env:ANDROID_HOME = Join-Path $ToolsRoot 'android-sdk'
}
if (-not $env:JAVA_HOME -or -not (Test-Path -LiteralPath (Join-Path $env:JAVA_HOME 'bin\java.exe'))) {
    throw 'JDK 17 not found. Set JAVA_HOME or pass -ToolsRoot.'
}
if (-not $env:ANDROID_HOME -or -not (Test-Path -LiteralPath $env:ANDROID_HOME)) {
    throw 'Android SDK not found. Set ANDROID_HOME or pass -ToolsRoot.'
}
$env:ANDROID_SDK_ROOT = $env:ANDROID_HOME

$androidRoot = Join-Path $PSScriptRoot 'android'
& (Join-Path $androidRoot 'gradlew.bat') --no-daemon --console=plain -p $androidRoot clean assembleDebug
if ($LASTEXITCODE -ne 0) { throw "Android build failed with exit code $LASTEXITCODE" }
Copy-Item -LiteralPath (Join-Path $androidRoot 'app\build\outputs\apk\debug\app-debug.apk') `
    -Destination (Join-Path $distDir 'PhoneTouchSurface.apk') -Force
Write-Host "Built $distDir\PhoneTouchSurface.apk"
