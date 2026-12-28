param([string]$Executable = (Join-Path $PSScriptRoot '..\Linecast.exe'))
$ErrorActionPreference = 'Stop'
$file = (Resolve-Path -LiteralPath $Executable).Path
$assembly = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes($file))
$resource = $assembly.GetManifestResourceStream('DiscordApplication.txt')
if (!$resource) { throw 'No embedded application ID.' }
$reader = [IO.StreamReader]::new($resource)
try { $appId = $reader.ReadToEnd().Trim() } finally { $reader.Dispose() }
$expected = (Get-Content -LiteralPath (Join-Path $PSScriptRoot '..\src\DiscordApplication.txt') -Raw).Trim()
if ($appId -notmatch '\A[1-9][0-9]{16,19}\z' -or $appId -ne $expected) {
    throw 'Unexpected application ID.'
}
Write-Output "Embedded application ID verified: $appId"
# Use the actual compiled IPC client. Never set Desired, so no activity is published.
$type = $assembly.GetType('Linecast.Discord', $true)
$connection = [Activator]::CreateInstance($type, [object[]]@($appId, 'discord-ipc-'))
try {
    $timeout = [Diagnostics.Stopwatch]::StartNew()
    while ($timeout.ElapsedMilliseconds -lt 9000) {
        $status = $connection.Status
        if ($status -ceq 'Discord подключён') {
            Write-Output 'Discord desktop returned READY. No activity requested.'
            return
        }
        Start-Sleep -Milliseconds 150
    }
    throw "No READY response. Last state: $($connection.Status)"
} finally {
    $connection.Stop().GetAwaiter().GetResult() | Out-Null
}
