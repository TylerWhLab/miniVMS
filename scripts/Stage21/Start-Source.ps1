param(
    [Parameter(Mandatory)][ValidateSet('1','2','3','4')][string]$Channel,
    [ValidateNotNullOrEmpty()][string]$FfmpegPath
)
$ErrorActionPreference = 'Stop'
if (!$FfmpegPath) {
    $tool = Get-Command ffmpeg.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($tool) { $FfmpegPath = $tool.Source } else { $FfmpegPath = 'C:\VideoMonitor\ffmpeg-9.1-essentials_build\bin\ffmpeg.exe' }
}
if (!(Test-Path -LiteralPath $FfmpegPath -PathType Leaf)) { throw 'ffmpeg.exe가 없습니다. -FfmpegPath로 지정하세요.' }
$font = Join-Path $env:WINDIR 'Fonts\arial.ttf'
if (!(Test-Path -LiteralPath $font -PathType Leaf)) { throw 'Windows Arial 글꼴이 필요합니다.' }
$font = $font.Replace('\','/').Replace(':','\:')
$pattern = @('testsrc2','smptebars','rgbtestsrc','gradients')[[int]$Channel - 1]
$label = "CAM-0$Channel"
$url = "rtsp://127.0.0.1:58554/d$Channel"
$x = if ($Channel -in '1','3') { '32' } else { 'w-tw-32' }
$y = if ($Channel -in '1','2') { '32' } else { 'h-th-100' }
$style = "drawtext=fontfile='$font':fontcolor=white:box=1:boxcolor=black"
$filter = $style + ":text='$label  %{n}':fontsize=64:x=" + $x + ":y=$y," +
          $style + ":text='>>>':fontsize=48:x='mod(n*12,w-tw)':y=h-th-24"
$arguments = @(
    '-hide_banner','-loglevel','warning','-re','-f','lavfi','-i',"$pattern=size=1280x720:rate=15"
    '-vf',('"{0}"' -f $filter),'-an','-c:v','libx264','-preset','veryfast','-tune','zerolatency'
    '-pix_fmt','yuv420p','-g','15','-sc_threshold','0','-f','rtsp','-rtsp_transport','tcp',$url
)

# Windows PowerShell 5.1의 ProcessStartInfo는 ArgumentList를 지원하지 않는다.
$info = [Diagnostics.ProcessStartInfo]::new((Get-Item -LiteralPath $FfmpegPath).FullName, ($arguments -join ' '))
$info.UseShellExecute = $false
$info.EnvironmentVariables.Remove('VIDEOMONITOR_DB')
$source = [Diagnostics.Process]::Start($info)
try {
    Write-Host "$label $pattern $url FFmpeg PID=$($source.Id) start=$($source.StartTime.ToString('o'))"
    Write-Host "PID 확인은 Get-Process -Id $($source.Id) 로 합니다. 이 송출만 중지하려면 q를 누르세요."
    while (!$source.WaitForExit(250)) {}
    $code = $source.ExitCode
    Write-Host "$label end=$(Get-Date -Format o) exit=$code"
} finally {
    if (!$source.HasExited) { $source.Kill(); $source.WaitForExit() }
    $source.Dispose()
}
exit $code
