param(
    [ValidateSet('1','2','3','4')][string]$OfflineChannel,
    [ValidateNotNullOrEmpty()][string]$FfprobePath
)
$ErrorActionPreference = 'Stop'
if (!$FfprobePath) {
    $tool = Get-Command ffprobe.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($tool) { $FfprobePath = $tool.Source } else { $FfprobePath = 'C:\VideoMonitor\ffmpeg-9.1-essentials_build\bin\ffprobe.exe' }
}
if (!(Test-Path -LiteralPath $FfprobePath -PathType Leaf)) { throw 'ffprobe.exe가 없습니다. -FfprobePath로 지정하세요.' }
$exe = (Get-Item -LiteralPath $FfprobePath).FullName
$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$directory = Join-Path $root 'validation-output\stage21'
[IO.Directory]::CreateDirectory($directory) | Out-Null
$file = Join-Path $directory ("{0:yyyyMMdd-HHmmss-fff}-{1}.csv" -f (Get-Date),[guid]::NewGuid().ToString('N'))

function Test-VideoPath([int]$Number) {
    $url = "rtsp://127.0.0.1:58554/d$Number"
    $expectOffline = $OfflineChannel -eq "$Number"
    $row = [pscustomobject]@{
        Path="d$Number"; Codec='-'; Size='-'; Fps='-'; Packets=0
        Expected=if ($expectOffline) { 'OFFLINE' } else { 'LIVE' }
        Result='TOOL_ERROR'; Pass=$false; Start=(Get-Date -Format o)
        ProbePID=$null; ExitCode=$null; ElapsedMs=$null
    }
    $arguments = @(
        '-v','error','-rtsp_transport','tcp','-analyzeduration','1000000'
        '-select_streams','v:0','-read_intervals','%+#8','-count_packets'
        '-show_entries','stream=codec_name,width,height,avg_frame_rate,nb_read_packets','-of','json',$url
    )
    $info = [Diagnostics.ProcessStartInfo]::new($exe, ($arguments -join ' '))
    $info.UseShellExecute = $false
    $info.EnvironmentVariables.Remove('VIDEOMONITOR_DB')
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $probe = $null
    $timer = [Diagnostics.Stopwatch]::StartNew()
    try {
        $probe = [Diagnostics.Process]::Start($info)
        $row.ProbePID = $probe.Id
        # 양쪽 파이프를 동시에 비워 stderr가 가득 차도 대기하지 않게 한다.
        $outputTask = $probe.StandardOutput.ReadToEndAsync()
        $errorTask = $probe.StandardError.ReadToEndAsync()
        if (!$probe.WaitForExit(10000)) {
            $row.Result = 'TIMEOUT'
            return $row
        }
        $row.ExitCode = $probe.ExitCode
        $stdout = $outputTask.GetAwaiter().GetResult()
        $stderr = $errorTask.GetAwaiter().GetResult().Trim()
        try { $data = ConvertFrom-Json -InputObject $stdout -ErrorAction Stop }
        catch { $row.Result = 'INVALID_JSON'; return $row }

        # 전용 서버에서 게시자가 없을 때 확인한 응답만 인정한다.
        $notFound = '^\[rtsp @ [0-9a-f]+\] method DESCRIBE failed: 404 \(Not Found\)\r?\n' +
                    [regex]::Escape($url) + ': Server returned 404 Not Found$'
        if ($row.ExitCode -eq 1 -and $stdout -match '^\s*\{\s*\}\s*$' -and $stderr -match $notFound) {
            $row.Result = 'RTSP_404'
            $row.Pass = $expectOffline
        } elseif ($row.ExitCode -ne 0 -or $stderr) {
            $row.Result = 'PROBE_ERROR'
        } elseif ($data.streams.Count -ne 1) {
            $row.Result = 'NO_VIDEO'
        } else {
            $video = $data.streams[0]
            $row.Codec = $video.codec_name
            $row.Size = "$($video.width)x$($video.height)"
            $row.Fps = $video.avg_frame_rate
            $row.Packets = [int]$video.nb_read_packets
            if ($row.Packets -lt 8) { $row.Result = 'SHORT_READ' }
            elseif ($row.Codec -ne 'h264' -or $row.Size -ne '1280x720' -or $row.Fps -ne '15/1') {
                $row.Result = 'WRONG_FORMAT'
            } else {
                $row.Result = 'LIVE'
                $row.Pass = !$expectOffline
            }
        }
    } catch {
        $row.Result = 'TOOL_ERROR'
    } finally {
        if ($probe) {
            if (!$probe.HasExited) { $probe.Kill(); $probe.WaitForExit() }
            $probe.Dispose()
        }
        $row.ElapsedMs = $timer.ElapsedMilliseconds
    }
    return $row
}

$rows = 1..4 | ForEach-Object { Test-VideoPath $_ }
$rows | Export-Csv -LiteralPath $file -NoTypeInformation -Encoding UTF8 -NoClobber
$rows | Format-Table Path,Codec,Size,Fps,Packets,Expected,Result,Pass -AutoSize
Write-Host "결과 파일 $file"
if ($rows.Pass -contains $false) { exit 1 }
exit 0
