param(
    [string]$Executable = (Join-Path $PSScriptRoot '..\Linecast.exe'),
    [Parameter(Mandatory = $true)][string]$ApplicationId
)
$ErrorActionPreference = 'Stop'
if ($ApplicationId -notmatch '\A[1-9][0-9]{16,19}\z') {
    throw 'Pass your numeric Discord Application ID with -ApplicationId.'
}
$file = (Resolve-Path -LiteralPath $Executable).Path
$assembly = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes($file))
# Never set Desired. This check publishes no activity.
$type = $assembly.GetType('Linecast.Discord', $true)
$connection = [Activator]::CreateInstance($type, [object[]]@($ApplicationId, 'discord-ipc-'))
try {
    $timeout = [Diagnostics.Stopwatch]::StartNew()
    while ($timeout.ElapsedMilliseconds -lt 9000) {
        if ($connection.Status -ceq 'Discord подключён') {
            Write-Output 'Discord desktop returned READY. No activity requested.'
            return
        }
        Start-Sleep -Milliseconds 150
    }
    throw "No READY response. Last state: $($connection.Status)"
} finally {
    $connection.Stop().GetAwaiter().GetResult() | Out-Null
}
