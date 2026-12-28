<#
.SYNOPSIS
    Asks the installed (running) CloudOrc agent whether CloudOrc still accepts this computer.
.DESCRIPTION
    Used by CloudOrcTallySetup.exe before it updates a PC. Reads the agent's local status pipe (the same one the status
    icon uses, so it works with every installed version). Changes nothing and never prints a secret.
    Exit codes: 0 = connected, offline or connecting (keep the connection); 10 = CloudOrc no longer accepts this
    computer, or it is not activated (a token is needed); 1 = the agent did not answer (unknown).
#>
$ErrorActionPreference = 'Stop'
$pipe = $null
try {
    $pipe = New-Object System.IO.Pipes.NamedPipeClientStream('.', 'CloudOrc.Agent.Status', [System.IO.Pipes.PipeDirection]::InOut, [System.IO.Pipes.PipeOptions]::Asynchronous)
    $pipe.Connect(2000)
    $request = [System.Text.Encoding]::UTF8.GetBytes('{"action":"status"}' + "`n")
    if (-not $pipe.WriteAsync($request, 0, $request.Length).Wait(3000)) { exit 1 }
    $reader = New-Object System.IO.StreamReader($pipe, [System.Text.Encoding]::UTF8)
    $read = $reader.ReadLineAsync()
    if (-not $read.Wait(5000) -or -not $read.Result) { exit 1 }
    $status = $read.Result | ConvertFrom-Json
    Write-Output "state=$($status.state) canReconnect=$($status.canReconnect) version=$($status.agentVersion)"
    if ($status.state -eq 'NOT_ACTIVATED' -or ($status.state -eq 'PROBLEM' -and $status.canReconnect)) { exit 10 }
    if (-not $status.state) { exit 1 }
    exit 0
}
catch {
    Write-Output "The agent did not answer: $($_.Exception.Message)"
    exit 1
}
finally {
    if ($pipe) { $pipe.Dispose() }
}
