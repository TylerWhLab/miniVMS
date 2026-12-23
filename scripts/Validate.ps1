param(
    [string]$Pg = 'C:\Program Files\PostgreSQL\18\bin',
    [string]$Ffmpeg = 'C:\VideoMonitor\ffmpeg-9.1-essentials_build\bin\ffmpeg.exe',
    [switch]$BuildOnly,
    [switch]$SkipBuild,
    [switch]$Dedicated,
    [ValidateSet('All','Deletion','Other')][string]$SuiteSet = 'All',
    [string]$TempRoot,
    [switch]$SourceCopy
)
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.Encoding]::UTF8
$repo = Split-Path $PSScriptRoot -Parent
if ($SkipBuild -and ($BuildOnly -or $SourceCopy)) { throw 'Cannot skip builds here' }
if (!$BuildOnly -and !$Dedicated) { throw 'Run tests in a dedicated account or VM with -Dedicated' }
$projects = 'SafetyTests','Tests','WatchdogTests','ShutdownTests','CameraManagementTests','DiagnosticsTests'
$projectNames = @{Tests='AutomaticRetentionTests'}
$run = Join-Path $repo ('validation-output\' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $run | Out-Null
Write-Output ('Run ' + (Split-Path $run -Leaf))
$source = $repo
if ($SourceCopy) {
    $source = Join-Path $run 'src'
    # Copy only build inputs present in the Git index or visible as untracked candidates.
    $files = git -C $repo ls-files --cached --others --exclude-standard
    if ($LASTEXITCODE) { throw 'Candidate list failed' }
    foreach ($relative in $files) {
        if ($relative -notmatch '^(?:(?:Services|Models|Tests|WatchdogTests|SafetyTests|ShutdownTests|CameraManagementTests|DiagnosticsTests|scripts)/)?[^/]+\.(cs|xaml|csproj|ps1)$') { continue }
        $target = Join-Path $source $relative
        [IO.Directory]::CreateDirectory((Split-Path $target -Parent)) | Out-Null
        Copy-Item -LiteralPath (Join-Path $repo $relative) -Destination $target
    }
}
$dotnet = (Get-Command dotnet.exe).Source
$sdk = & $dotnet --version
if ($LASTEXITCODE -or [int]($sdk.Split('.')[0]) -lt 10 -or !(& $dotnet --list-runtimes | Select-String '^Microsoft.WindowsDesktop.App 10\.')) { throw 'SDK 10+ and Desktop Runtime 10 required' }
Write-Output "SDK $sdk"
$results = [Collections.Generic.List[object]]::new()
function Invoke-ValidationStep([string]$Name, [string]$Exe, [string[]]$Arguments, [int]$Expected = 0) {
    $start = [datetimeoffset]::Now
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $ErrorActionPreference = 'Continue'
    $lines = @(& $Exe @Arguments 2>&1 | ForEach-Object { "$_" })
    $code = $LASTEXITCODE
    $ErrorActionPreference = 'Stop'
    $clock.Stop()
    $passes = @($lines | Where-Object { $_ -match '(^|\s)PASS\s' })
    $ok = $code -eq 0 -and $passes.Count -eq $Expected
    if ($Name -in 'Camera','Safety','Shutdown','Isolated') {
        $ok = $ok -and ($lines -contains 'Verified SHOW data_directory') -and ($lines -contains 'Verified owned server stopped')
    }
    # Do not persist native output, credentials, absolute paths or exception messages.
    $safe = foreach ($line in $lines) {
        if ($line -match '(?:CS|NU|MSB)\d{4}') { $Matches[0]; continue }
        if ($line -match '(rtsp[s]?\s*:|@|pwd|token\s*=|password|[A-Za-z]:[\\/]|\\\\|://)') { continue }
        if ($line -match '(^|\s)(PASS|FAIL|Verified)\s|^\s*(\uACBD\uACE0|\uC624\uB958|[0-9]+ Warning|[0-9]+ Error)') { $line }
        elseif ($line -match '(?:\w+Exception|(?:CS|NU|MSB)\d{4})') { $Matches[0] }
    }
    $safe | Set-Content -LiteralPath "$run\$Name.log" -Encoding UTF8
    $row = [pscustomobject]@{Name=$Name; Start=$start.ToString('o'); Milliseconds=$clock.ElapsedMilliseconds; Exit=$code; Assertions=$passes.Count; Expected=$Expected; Success=$ok}
    $results.Add($row)
    $results | Export-Csv -LiteralPath "$run\summary.csv" -Encoding UTF8 -NoTypeInformation
    Write-Output "$Name exit=$code count=$($passes.Count)/$Expected ok=$ok ms=$($clock.ElapsedMilliseconds)"
    if (!$ok -and !$Expected) { throw "Build failed $Name" }
}
Push-Location $source
try {
    if (!$SkipBuild) {
        foreach ($config in 'Debug','Release') {
            Invoke-ValidationStep "App-$config" $dotnet @('build','VideoMonitor.csproj','-c',$config,'-p:NuGetAudit=false','-v:q')
        }
        foreach ($project in $projects) {
            $name = if ($projectNames[$project]) { $projectNames[$project] } else { $project }
            Invoke-ValidationStep "Build-$name" $dotnet @('build',"$project/$name.csproj",'-p:NuGetAudit=false','-v:q')
        }
    }
    if (!$BuildOnly) {
        foreach ($tool in @($Ffmpeg,(Join-Path (Split-Path $Ffmpeg) 'ffprobe.exe')) + @('initdb','pg_ctl','postgres','psql' | ForEach-Object { Join-Path $Pg "$_.exe" })) {
            if (!(Test-Path -LiteralPath $tool -PathType Leaf)) { throw 'FFmpeg/ffprobe/PostgreSQL missing' }
        }
        if ($TempRoot) {
            $temp = Get-Item -LiteralPath $TempRoot
            if (!$temp.PSIsContainer -or ($temp.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Plain NTFS folder required' }
            $env:TEMP = $env:TMP = $temp.FullName
        }
        $env:VIDEOMONITOR_DB = ''
        $env:VIDEOMONITOR_RECORDINGS = Join-Path $run 'files'
        $env:VIDEOMONITOR_FFMPEG = (Resolve-Path -LiteralPath $Ffmpeg).Path
        $env:FFREPORT = ''
        $expected = @{Safety=59; Isolated=83; Camera=70; Shutdown=57}
        foreach ($suite in 'Safety','Isolated','Shutdown','Camera') {
            if (($SuiteSet -eq 'Deletion' -and $suite -eq 'Camera') -or ($SuiteSet -eq 'Other' -and $suite -ne 'Camera')) { continue }
            Invoke-ValidationStep $suite "$PSHOME\powershell.exe" @('-NoProfile','-ExecutionPolicy','Bypass','-File',"$source\CameraManagementTests\Run.ps1",'-Pg',$Pg,'-Suite',$suite) $expected[$suite]
        }
        if ($SuiteSet -ne 'Deletion') {
            $auto = 'Tests/bin/Debug/net10.0-windows/AutomaticRetentionTests.dll'
            Invoke-ValidationStep Playback $dotnet @($auto,'--playback-guards') 66
            Invoke-ValidationStep Stability $dotnet @($auto,'--stability') 31
            Invoke-ValidationStep Watchdog $dotnet @('WatchdogTests/bin/Debug/net10.0-windows/WatchdogTests.dll') 68
            Invoke-ValidationStep Diagnostics $dotnet @('DiagnosticsTests/bin/Debug/net10.0-windows/DiagnosticsTests.dll') 22
        }
    }
} finally { Pop-Location }
if ($results.Success -contains $false) { exit 1 }
exit 0
