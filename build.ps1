param(
    # Reuse dist\PhoneTouchSurface.apk instead of building the phone app.
    [switch]$SkipAndroid,
    # Folder with jdk17 and android-sdk. Otherwise JAVA_HOME and ANDROID_HOME are used.
    [string]$ToolsRoot
)

$ErrorActionPreference = 'Stop'
$distDir = Join-Path $PSScriptRoot 'dist'
$apk = Join-Path $distDir 'PhoneTouchSurface.apk'
$exe = Join-Path $distDir 'PhoneTouchBridge.exe'
$icon = Join-Path $PSScriptRoot 'windows\app.ico'
$compiler = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
New-Item -ItemType Directory -Force -Path $distDir | Out-Null

if (-not $SkipAndroid) {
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
    Copy-Item -LiteralPath (Join-Path $androidRoot 'app\build\outputs\apk\debug\app-debug.apk') -Destination $apk -Force
    Write-Host "Built $apk"
}
if (-not (Test-Path -LiteralPath $apk)) { throw "Phone app missing: $apk. Build without -SkipAndroid first." }

# The phone app is embedded in the exe so a single file is enough to share.
if (-not (Test-Path -LiteralPath $compiler)) { throw "C# compiler not found: $compiler (.NET Framework 4.x is required)" }
$sources = @(Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'windows') -Filter '*.cs' | ForEach-Object { $_.FullName })
& $compiler /nologo /optimize+ /platform:x64 /target:winexe `
    /out:"$exe" /win32icon:"$icon" "/resource:$apk,PhoneTouchSurface.apk" `
    /reference:System.dll /reference:System.Core.dll `
    /reference:System.Drawing.dll /reference:System.Windows.Forms.dll `
    /reference:System.IO.Compression.dll /reference:System.IO.Compression.FileSystem.dll `
    $sources
if ($LASTEXITCODE -ne 0) { throw "C# compilation failed with exit code $LASTEXITCODE" }

# The exe has no console, so read the self-test result through redirected output.
$testOut = Join-Path ([IO.Path]::GetTempPath()) "ptb-selftest-$PID.txt"
$test = Start-Process -FilePath $exe -ArgumentList '--selftest' -Wait -PassThru -NoNewWindow `
    -RedirectStandardOutput $testOut -RedirectStandardError "$testOut.err"
Get-Content -LiteralPath $testOut, "$testOut.err" -ErrorAction SilentlyContinue | Write-Host
Remove-Item -LiteralPath $testOut, "$testOut.err" -ErrorAction SilentlyContinue
if ($test.ExitCode -ne 0) { throw 'Bridge self-test failed.' }
Write-Host "Built $exe (phone app embedded)"
