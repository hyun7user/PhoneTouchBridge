param(
    # Use Wi-Fi ADB instead of USB. The first wireless start still needs USB once.
    [switch]$Wireless,
    [string]$Serial,
    [switch]$SkipInstall,
    [int]$LocalPort = 27184
)

$ErrorActionPreference = 'Stop'
$remotePort = 27183
$bridge = Join-Path $PSScriptRoot 'dist\PhoneTouchBridge.exe'
$apk = Join-Path $PSScriptRoot 'dist\PhoneTouchSurface.apk'
$savedDevice = Join-Path $PSScriptRoot '.wireless-phone.txt'
$platformToolsUrl = 'https://dl.google.com/android/repository/platform-tools-latest-windows.zip'
$phone = $null
$forwardCreated = $false

function Invoke-Adb {
    param([string[]]$Arguments)
    # Windows PowerShell treats native stderr as errors; rely on the exit code instead.
    $ErrorActionPreference = 'Continue'
    $result = @(& $script:adb @Arguments 2>&1 | ForEach-Object { "$_" })
    if ($LASTEXITCODE -ne 0) { throw ($result -join "`n") }
    return $result
}

function Find-Adb {
    $local = Join-Path $PSScriptRoot 'platform-tools\adb.exe'
    if (Test-Path -LiteralPath $local) { return $local }
    $command = Get-Command adb.exe -ErrorAction SilentlyContinue
    if ($command) { return $command.Source }

    Write-Host 'adb (Android platform-tools) was not found on this PC.'
    Write-Host "It can be downloaded from Google: $platformToolsUrl"
    if ((Read-Host 'Download it into this folder now? (y/N)') -notmatch '^(y|yes)$') {
        throw 'adb is required. Install Android platform-tools or add adb.exe to PATH, then run again.'
    }
    $zip = Join-Path ([IO.Path]::GetTempPath()) "platform-tools-$PID.zip"
    try {
        Invoke-WebRequest -Uri $platformToolsUrl -OutFile $zip -UseBasicParsing
        Expand-Archive -LiteralPath $zip -DestinationPath $PSScriptRoot -Force
    } finally {
        Remove-Item -LiteralPath $zip -Force -ErrorAction SilentlyContinue
    }
    if (-not (Test-Path -LiteralPath $local)) { throw 'platform-tools download did not contain adb.exe.' }
    return $local
}

function Get-UsbDevices {
    @(Invoke-Adb @('devices') | Select-Object -Skip 1 | Where-Object {
        $_ -match "\tdevice$" -and $_ -notmatch '^emulator-' -and ($_ -split "\t")[0] -notmatch ':|_adb-tls-'
    } | ForEach-Object { ($_ -split "\t")[0] })
}

function Connect-WirelessPhone {
    $usbDevices = @(Get-UsbDevices)
    if ($Serial -and $Serial -notmatch ':') {
        if ($usbDevices -notcontains $Serial) { throw "USB device $Serial is not connected or authorized." }
        $usbDevices = @($Serial)
    }
    if ($Serial -match ':') { $target = $Serial }
    elseif ($usbDevices.Count -gt 0) {
        if ($usbDevices.Count -ne 1) { throw "Connect exactly one USB phone. Found: $($usbDevices -join ', ')" }
        $usb = $usbDevices[0]
        $address = Invoke-Adb @('-s', $usb, 'shell', 'ip -f inet addr show wlan0')
        if (($address -join ' ') -notmatch '\binet\s+(\d+\.\d+\.\d+\.\d+)/') {
            throw 'The phone has no Wi-Fi IPv4 address. Connect the phone and PC to the same Wi-Fi.'
        }
        $target = "$($Matches[1]):5557"
        Write-Host "Enabling wireless ADB at $target ..."
        Invoke-Adb @('-s', $usb, 'tcpip', '5557') | Out-Host
        Start-Sleep -Seconds 3
        Set-Content -LiteralPath $savedDevice -Value $target -Encoding ASCII
    } else {
        if (-not (Test-Path -LiteralPath $savedDevice)) { throw 'First wireless start requires one USB-connected and authorized phone.' }
        $target = (Get-Content -LiteralPath $savedDevice -Raw).Trim()
        if (-not $target) { throw 'Saved wireless phone address is empty. Connect the phone by USB once.' }
    }
    Write-Host "Connecting to $target ..."
    try { Invoke-Adb @('connect', $target) | Out-Host }
    catch { throw 'Wireless phone is not reachable. Connect it by USB once to renew wireless ADB.' }
    if ((Invoke-Adb @('-s', $target, 'get-state')) -notcontains 'device') {
        throw 'Wireless phone is not online. Connect it by USB once to renew wireless ADB.'
    }
    return $target
}

# Landscape width / height of the phone screen, or 0 when unknown.
function Get-PhoneAspect([string]$device) {
    try {
        $text = (Invoke-Adb @('-s', $device, 'shell', 'wm size')) -join "`n"
        $match = [regex]::Match($text, 'Override size:\s*(\d+)x(\d+)')
        if (-not $match.Success) { $match = [regex]::Match($text, 'Physical size:\s*(\d+)x(\d+)') }
        if (-not $match.Success) { return 0 }
        $a = [double]$match.Groups[1].Value
        $b = [double]$match.Groups[2].Value
        if ($a -le 0 -or $b -le 0) { return 0 }
        return [Math]::Max($a, $b) / [Math]::Min($a, $b)
    } catch { return 0 }
}

try {
    foreach ($required in @($bridge, $apk)) {
        if (-not (Test-Path -LiteralPath $required)) { throw "Required file missing: $required (run build.ps1 or use a release zip)" }
    }
    if (Get-Process -Name 'PhoneTouchBridge', 'S20TouchBridge' -ErrorAction SilentlyContinue) {
        throw 'Another touch bridge is already running. Close it first.'
    }
    $script:adb = Find-Adb

    if ($Wireless) {
        $phone = Connect-WirelessPhone
    } elseif ($Serial) {
        $phone = $Serial
    } else {
        $usbDevices = @(Get-UsbDevices)
        if ($usbDevices.Count -ne 1) {
            throw "Connect and authorize exactly one phone by USB (USB debugging on), or pass -Serial. Found: $($usbDevices -join ', ')"
        }
        $phone = $usbDevices[0]
    }
    Write-Host "Phone: $phone"

    if (-not $SkipInstall) {
        Write-Host 'Installing/updating the phone touch app...'
        Invoke-Adb @('-s', $phone, 'install', '-r', $apk) | Out-Host
    }
    Invoke-Adb @('-s', $phone, 'shell', 'am start -n dev.s20touch.surface/.MainActivity') | Out-Host
    try { Invoke-Adb @('-s', $phone, 'forward', '--remove', "tcp:$LocalPort") | Out-Null } catch {}
    Invoke-Adb @('-s', $phone, 'forward', "tcp:$LocalPort", "tcp:$remotePort") | Out-Null
    $forwardCreated = $true

    $aspect = Get-PhoneAspect $phone
    $arguments = @('--port', "$LocalPort")
    if ($aspect -gt 0) { $arguments += @('--phone-aspect', $aspect.ToString('0.####', [Globalization.CultureInfo]::InvariantCulture)) }
    Write-Host 'Settings window opened. Choose the emulator window there. Close it to stop.'
    & $bridge @arguments
    if ($LASTEXITCODE -ne 0) { throw "Touch bridge exited with code $LASTEXITCODE." }
} catch {
    Write-Host "ERROR: $_" -ForegroundColor Red
} finally {
    if ($forwardCreated -and $phone) { try { Invoke-Adb @('-s', $phone, 'forward', '--remove', "tcp:$LocalPort") | Out-Null } catch {} }
}
