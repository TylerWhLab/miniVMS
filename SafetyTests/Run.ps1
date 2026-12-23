param([string]$Pg = 'C:\Program Files\PostgreSQL\18\bin', [int]$Port = 57986, [switch]$ShutdownTests)
$ErrorActionPreference = 'Stop'
$root = Join-Path ([IO.Path]::GetTempPath()) ('VM-FixA-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $root | Out-Null
New-Item -ItemType Directory -Path "$root\target" | Out-Null
New-Item -ItemType Junction -Path "$root\link" -Target "$root\target" | Out-Null
$pw = Join-Path $root 'test.pw'
[IO.File]::WriteAllText($pw, [guid]::NewGuid().ToString('N'))
$data = Join-Path $root 'pg'
& "$Pg\initdb.exe" -D $data -U vm_fixa --auth=scram-sha-256 --pwfile=$pw --encoding=UTF8 --locale=C
if ($LASTEXITCODE) { exit $LASTEXITCODE }
& "$Pg\pg_ctl.exe" -D $data -l "$root\test.log" -o "-h 127.0.0.1 -p $Port" -w start
if ($LASTEXITCODE) { exit $LASTEXITCODE }
try {
    if ($ShutdownTests) {
        dotnet "$PSScriptRoot\..\ShutdownTests\bin\Debug\net10.0-windows\ShutdownTests.dll" $root $Port
    } else {
        dotnet "$PSScriptRoot\bin\Debug\net10.0-windows\SafetyTests.dll" $root $Port
    }
    $code = $LASTEXITCODE
} finally {
    & "$Pg\pg_ctl.exe" -D $data -m fast -w stop
    if ($LASTEXITCODE) { throw 'pg_ctl stop failed' }
}
exit $code
