param(
    [ValidateSet('Camera','Safety','Shutdown','Isolated')]
    [string]$Suite = 'Camera',
    [string]$Pg = 'C:\Program Files\PostgreSQL\18\bin'
)
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.Encoding]::UTF8
$repo = Split-Path $PSScriptRoot -Parent
$port = @{Camera=57989; Safety=57986; Shutdown=57987; Isolated=57984}[$Suite]
$user = if ($Suite -eq 'Isolated') { 'vm_sandbox' } else { 'vm_fixa' }
if ([IO.DriveInfo]::new([IO.Path]::GetPathRoot([IO.Path]::GetTempPath())).DriveFormat -ne 'NTFS') { throw 'Temporary NTFS required' }
$listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, $port)
$listener.ExclusiveAddressUse = $true
try { $listener.Start() } finally { $listener.Stop() }
$base = Join-Path ([IO.Path]::GetTempPath()) ('VM-FixA-' + [guid]::NewGuid().ToString('N'))
$root = if ($Suite -eq 'Isolated') { Join-Path $base 'obj\SafeDeletionTests' } else { $base }
New-Item -ItemType Directory -Path $root | Out-Null
if ($Suite -eq 'Safety') {
    New-Item -ItemType Directory -Path "$root\target" | Out-Null
    New-Item -ItemType Junction -Path "$root\link" -Target "$root\target" | Out-Null
}
$pw = Join-Path $root 'test.pw'
$data = Join-Path $root 'pg'
[IO.File]::WriteAllText($pw, [guid]::NewGuid().ToString('N'))
$init = Start-Process "$Pg\initdb.exe" -WindowStyle Hidden -PassThru -Wait -RedirectStandardOutput "$root\init.log" -RedirectStandardError "$root\init.err" -ArgumentList @(
    '-D',('"{0}"' -f $data),'-U',$user,'--auth=scram-sha-256',('--pwfile="{0}"' -f $pw),'--encoding=UTF8','--locale=C')
if ($init.ExitCode) { throw 'initdb failed' }
# Keep the process handle and match postmaster.pid before connecting and stopping.
$server = Start-Process "$Pg\postgres.exe" -WindowStyle Hidden -PassThru -RedirectStandardError "$root\test.log" -ArgumentList @(
    '-D',('"{0}"' -f $data),'-h','127.0.0.1','-p',$port)
function Test-OwnedServer {
    !$server.HasExited -and (Test-Path -LiteralPath "$data\postmaster.pid") -and
        (Get-Content -LiteralPath "$data\postmaster.pid" -First 1) -eq $server.Id
}
try {
    $deadline = [datetime]::UtcNow.AddSeconds(45)
    do {
        if ($server.HasExited -or [datetime]::UtcNow -gt $deadline) { throw 'PostgreSQL start failed' }
        Start-Sleep -Milliseconds 100
    } until ((Test-OwnedServer) -and ((Get-Content -LiteralPath "$data\postmaster.pid" -Tail 1) -match '^ready'))
    $env:PGPASSWORD = [IO.File]::ReadAllText($pw)
    $env:PGCLIENTENCODING = 'UTF8'
    $options = @('-X','-w','-h','127.0.0.1','-p',$port,'-U',$user,'-d','postgres','-At','-v','ON_ERROR_STOP=1')
    $actual = & "$Pg\psql.exe" @options -c 'SHOW data_directory'
    if ($LASTEXITCODE -or [IO.Path]::GetFullPath($actual) -ne $data) { throw 'Unexpected cluster' }
    Write-Output 'Verified SHOW data_directory'
    Remove-Item Env:PGPASSWORD
    $env:VIDEOMONITOR_DB = ''
    $env:VIDEOMONITOR_RECORDINGS = Join-Path $root 'files'
    $env:FFREPORT = ''
    Push-Location $base
    try {
        switch ($Suite) {
            Camera   { dotnet "$repo\CameraManagementTests\bin\Debug\net10.0-windows\CameraManagementTests.dll" $root $port }
            Safety   { dotnet "$repo\SafetyTests\bin\Debug\net10.0-windows\SafetyTests.dll" $root $port }
            Shutdown { dotnet "$repo\ShutdownTests\bin\Debug\net10.0-windows\ShutdownTests.dll" $root $port }
            Isolated { dotnet "$repo\Tests\bin\Debug\net10.0-windows\AutomaticRetentionTests.dll" --isolated-db }
        }
        $code = $LASTEXITCODE
    } finally { Pop-Location }
} finally {
    if (Test-OwnedServer) {
        & "$Pg\pg_ctl.exe" -D $data -m fast -w stop
        if ($LASTEXITCODE -or !$server.WaitForExit(10000)) { throw 'pg_ctl stop failed' }
        Write-Output 'Verified owned server stopped'
    } else { throw 'Cannot verify owned server' }
}
exit $code
