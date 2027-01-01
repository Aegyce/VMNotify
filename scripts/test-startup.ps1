param([Parameter(Mandatory)][string]$PublishDir)
$ErrorActionPreference = 'Stop'
# Use the same settings path as the installed application, only in a clean test profile.
$directory = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'VMNotify'
New-Item -ItemType Directory -Force $directory | Out-Null
$settings = Join-Path $directory 'settings.json'
foreach ($silent in @($false, $true)) {
    $json = @{ AutoConnect=$false; SilentStartup=$silent; ScheduleEnabled=$false; EnabledApps=@() } | ConvertTo-Json
    $process=$null
    $stream=[IO.File]::Open($settings, [IO.FileMode]::CreateNew)
    try {
        try { $stream.Write([Text.Encoding]::UTF8.GetBytes($json)) } finally { $stream.Dispose() }
        $process=Start-Process "$PublishDir\VMNotify.exe" -PassThru
        $visible=$false
        for ($i=0; $i -lt 80; $i++) {
            Start-Sleep -Milliseconds 100
            $process.Refresh()
            if ($process.HasExited) { throw "Application exited unexpectedly (silent=$silent)" }
            if ($process.MainWindowHandle -ne 0) {
                $visible=$true
                if ($silent) { throw 'Silent startup displayed a main window' }
                break
            }
        }
        if (!$silent -and !$visible) { throw 'Normal startup did not display the main window' }
        Write-Output "PASS: startup SilentStartup=$silent, visible=$visible, process remains running"
    } finally {
        if ($process -and !$process.HasExited) { Stop-Process -Id $process.Id; $process.WaitForExit(3000) | Out-Null }
        if ([IO.File]::ReadAllText($settings) -ceq $json) { Remove-Item -LiteralPath $settings }
    }
}
