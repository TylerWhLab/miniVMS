param(
    [ValidateSet('Camera','Safety','Shutdown','Isolated')]
    [string]$Suite = 'Camera',
    [string]$Pg = 'C:\Program Files\PostgreSQL\18\bin'
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$port = @{Camera=57989; Safety=57986; Shutdown=57987; Isolated=57984}[$Suite]
$user = if ($Suite -eq 'Isolated') { 'vm_sandbox' } else { 'vm_fixa' }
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
& "$Pg\initdb.exe" -D $data -U $user --auth=scram-sha-256 --pwfile=$pw --encoding=UTF8 --locale=C
if ($LASTEXITCODE) { exit $LASTEXITCODE }
& "$Pg\pg_ctl.exe" -D $data -l "$root\test.log" -o "-h 127.0.0.1 -p $port" -w start
if ($LASTEXITCODE) { exit $LASTEXITCODE }
try {
    $env:PGPASSWORD = [IO.File]::ReadAllText($pw)
    $env:PGCLIENTENCODING = 'UTF8'
    $options = @('-X','-w','-h','127.0.0.1','-p',$port,'-U',$user,'-d','postgres','-At','-v','ON_ERROR_STOP=1')
    $actual = & "$Pg\psql.exe" @options -c 'SHOW data_directory'
    if ($LASTEXITCODE -or [IO.Path]::GetFullPath($actual) -ne $data) { throw 'Unexpected cluster' }
    if ($Suite -ne 'Camera') {
        & "$Pg\psql.exe" @options -f "$PSScriptRoot\LegacyFixture.sql"
        if ($LASTEXITCODE) { throw 'Fixture failed' }
    }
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
    & "$Pg\pg_ctl.exe" -D $data -m fast -w stop
    if ($LASTEXITCODE) { throw 'pg_ctl stop failed' }
}
exit $code
