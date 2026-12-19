# Runs harness scenarios with a deadline and prints their log, also when the deadline kills them.
param([string[]]$Scenarios, [int]$TimeoutSeconds, [string]$Log)

$exe = Get-ChildItem (Join-Path $PSScriptRoot 'bin/Release') -Recurse -Filter CommunityToolkit.Maui.DeviceTests.exe | Select-Object -First 1
$process = Start-Process -FilePath $exe.FullName -ArgumentList $Scenarios -NoNewWindow -PassThru -RedirectStandardOutput $Log -RedirectStandardError "$Log.err"
if (-not $process.WaitForExit($TimeoutSeconds * 1000)) {
    Write-Output "::error::The harness did not finish within $TimeoutSeconds s; its process tree is stopped."
    taskkill /PID $process.Id /T /F | Out-Null
    $process.WaitForExit()
    Get-Content $Log, "$Log.err" -ErrorAction SilentlyContinue
    exit 1
}

Get-Content $Log, "$Log.err" -ErrorAction SilentlyContinue
exit $process.ExitCode
