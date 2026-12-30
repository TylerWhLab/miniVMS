param([ValidateNotNullOrEmpty()][string]$MediaMtxPath)
$ErrorActionPreference = 'Stop'

if (Get-ChildItem Env:MTX_*) {
    throw 'MTX_ 환경변수가 설정을 덮어쓸 수 있습니다. 변수가 없는 전용 셸에서 실행하세요.'
}
if ([Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners().Port -contains 58554) {
    throw 'TCP 58554가 이미 사용 중입니다. 기존 서버를 중지하거나 재사용하지 마세요.'
}
$config = Join-Path $PSScriptRoot 'mediamtx.yml'
if (!(Test-Path -LiteralPath $config -PathType Leaf)) { throw '전용 mediamtx.yml이 없습니다.' }
if (!$MediaMtxPath) {
    $tool = Get-Command mediamtx.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($tool) { $MediaMtxPath = $tool.Source } else { $MediaMtxPath = 'C:\VideoMonitor\mediamtx_v1.22.1_windows_amd64\mediamtx.exe' }
}
if (!(Test-Path -LiteralPath $MediaMtxPath -PathType Leaf)) { throw 'mediamtx.exe가 없습니다. -MediaMtxPath로 지정하세요.' }

$info = [Diagnostics.ProcessStartInfo]::new((Get-Item -LiteralPath $MediaMtxPath).FullName, ('"{0}"' -f $config))
$info.UseShellExecute = $false
$info.EnvironmentVariables.Remove('VIDEOMONITOR_DB')
$server = [Diagnostics.Process]::Start($info)
try {
    Write-Host "MediaMTX PID=$($server.Id) start=$($server.StartTime.ToString('o'))"
    Write-Host '별도 창에서 Get-NetTCPConnection -State Listen -LocalPort 58554 로 127.0.0.1과 OwningProcess를 대조하세요.'
    while (!$server.WaitForExit(250)) {}
    $code = $server.ExitCode
} finally {
    # Ctrl+C는 같은 콘솔의 MediaMTX에도 전달된다.
    if (!$server.WaitForExit(5000)) { $server.Kill(); $server.WaitForExit() }
    $server.Dispose()
}
exit $code
