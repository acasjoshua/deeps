param(
    [Parameter(Mandatory = $true)]
    [string]$Configuration
)

$ErrorActionPreference = "Stop"
$root = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$helperDll = Join-Path $root "Deeps.Hotkeys\bin\$Configuration\net8.0-windows\Deeps.Hotkeys.dll"

if (!(Test-Path -LiteralPath $helperDll)) {
    throw "The DEEPS hotkey helper was not built: $helperDll"
}

function Test-HotkeyHelper {
    $client = New-Object System.Net.Sockets.TcpClient
    try {
        $client.Connect("127.0.0.1", 17321)
        return $true
    }
    catch {
        return $false
    }
    finally {
        $client.Dispose()
    }
}

if (Test-HotkeyHelper) {
    Write-Output "DEEPS hotkey helper is already running."
    exit 0
}

$parentProcessId = 0
try {
    $processes = Get-CimInstance Win32_Process
    $processesById = @{}
    foreach ($process in $processes) {
        $processesById[[int]$process.ProcessId] = $process
    }

    $candidateDotnetId = 0
    $currentId = $PID
    for ($depth = 0; $depth -lt 12; $depth++) {
        if (!$processesById.ContainsKey($currentId)) { break }
        $current = $processesById[$currentId]
        $currentId = [int]$current.ParentProcessId
        if (!$processesById.ContainsKey($currentId)) { break }

        $parent = $processesById[$currentId]
        if ($parent.Name -ieq "dotnet.exe" -and $parent.CommandLine -notlike "*Deeps.Hotkeys.dll*") {
            $candidateDotnetId = $currentId
            if ($parent.CommandLine -match "(?i)\brun\b") {
                $parentProcessId = $currentId
                break
            }
        }
    }

    if ($parentProcessId -eq 0) {
        $parentProcessId = $candidateDotnetId
    }
}
catch {
    Write-Verbose "Could not identify the dotnet run process; the MSBuild cleanup target will stop the helper."
}

$dotnet = (Get-Command dotnet -ErrorAction Stop).Source
$arguments = "`"$helperDll`" --parent-process-id $parentProcessId"
$helper = Start-Process -FilePath $dotnet -ArgumentList $arguments -WorkingDirectory $root -WindowStyle Hidden -PassThru
Write-Output "Started DEEPS hotkey helper (PID $($helper.Id), parent PID $parentProcessId)."

for ($attempt = 0; $attempt -lt 25; $attempt++) {
    if (Test-HotkeyHelper) {
        Write-Output "DEEPS hotkey helper is ready."
        exit 0
    }

    $running = Get-Process -Id $helper.Id -ErrorAction SilentlyContinue
    if (!$running) {
        throw "The DEEPS hotkey helper exited during startup. Run 'dotnet run --project Deeps.Hotkeys' to inspect the error."
    }

        Start-Sleep -Milliseconds 200
}

throw "The DEEPS hotkey helper did not open port 17321. Run 'dotnet run --project Deeps.Hotkeys' to inspect the error."
