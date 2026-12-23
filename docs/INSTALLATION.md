# 전용 Windows 환경에서 실행하기

이 절차는 재현 안내다. 실제 clean clone·빈 NuGet 캐시와 Release 앱·MediaMTX 통합은 **NOT_RUN**이다. 앱은 시작할 때 DDL과 복구 작업을 수행한다. 폐기 가능한 전용 Windows 계정 또는 VM, 격리된 새 PostgreSQL과 새 고정 NTFS 폴더를 사용한다. 운영 연결값·설정·녹화본을 복사하지 않는다.

## 1. 준비

|항목|저장소와 과거 시험에서 확인한 범위|
|---|---|
|Windows와 .NET|WPF WinExe, net10.0-windows, SDK 10 이상 중 해당 대상 지원 버전과 Windows Desktop Runtime 10. 기존 기록은 SDK 11.0.101, Runtime 10.0.16, Windows PowerShell 5.1|
|NuGet|LibVLCSharp.WPF 및 LibVLCSharp.WinForms 3.10.2, VideoLAN.LibVLC.Windows 3.0.24, Npgsql 11.0.0. restore 가능한 원본 필요|
|PostgreSQL|기존 시험 18.7. 실행기에는 initdb, postgres, pg_ctl, psql 필요|
|영상 도구|기존 FFmpeg 9.1. ffmpeg.exe와 ffprobe.exe를 같은 폴더에 배치한다. 합성 송출에는 lavfi와 libx264 필요|
|MediaMTX|시험 송출용 선택 도구. 로컬 배포 폴더 표기 v1.22.1 Windows amd64와 설정 키 확인. 실행 버전과 호환성은 미검증|

## 2. 코드 준비

공개 권한을 확인한 저장소 URL을 대입한다. ZIP은 문서 자료이므로 빌드에는 별도 소스가 필요하다.

```powershell
git clone <REPOSITORY_URL> VideoMonitor
Set-Location VideoMonitor
git rev-parse --short HEAD
dotnet --list-sdks
dotnet --list-runtimes
dotnet restore VideoMonitor.csproj
dotnet build VideoMonitor.csproj -c Release --no-restore
```

기준 코드는 `e87a081`이다. Visual Studio에서는 .NET 데스크톱 개발 구성과 해당 SDK를 준비하고 `VideoMonitor.csproj`를 연다. 환경변수를 상속하도록 같은 셸에서 실행하거나 IDE 실행 환경을 별도로 지정한다.

## 3. 격리 DB와 앱 설정

1. 전용 PostgreSQL 인스턴스를 루프백과 미사용 포트에만 연다. 관리자 psql에서 `SHOW data_directory`와 접속 대상을 확인한다. 앱의 DB 환경변수는 아래 단계 전까지 비워 둔다.
2. 아래의 꺾쇠 이름은 전용 식별자로 바꾼다. 새 역할에 슈퍼유저 권한은 필요 없다. psql 암호 프롬프트에서만 일회용 값을 입력한다.

```sql
CREATE ROLE <APP_ROLE> LOGIN;
\password <APP_ROLE>
CREATE DATABASE <TEST_DB> OWNER <APP_ROLE>;
```

3. 위 역할로 새 DB에 접속해 `SELECT current_database(), current_user, current_schema()`로 확인한다. 빈 스키마에서 테이블·인덱스 생성 및 소유 테이블 ALTER가 가능해야 한다. 조직에서 public 스키마 쓰기를 제한했다면 전용 소유 스키마와 검색 경로를 관리자가 지정한다. 별도 시드 SQL은 필요 없다.
4. 아래 예시는 연결값 전체를 숨김 입력으로 받아 현재 셸에만 전달한다. Npgsql 형식으로 해당 호스트·포트·DB·역할·비밀번호를 지정한다. 연결 문자열 원문은 문서, 명령 이력, 화면에 남기지 않는다. 프로세스 환경 자체는 비밀 저장소가 아니므로 전용 세션만 사용한다.

```powershell
$env:VIDEOMONITOR_FFMPEG = '<ABSOLUTE_PATH_TO_FFMPEG_EXE>'
$env:VIDEOMONITOR_RECORDINGS = '<NEW_ABSOLUTE_NTFS_DIRECTORY>'
$probe = Join-Path (Split-Path $env:VIDEOMONITOR_FFMPEG) 'ffprobe.exe'
if (!(Test-Path $probe) -or !(Test-Path $env:VIDEOMONITOR_FFMPEG)) { throw '영상 도구 확인 필요' }
New-Item -Type Directory -Path $env:VIDEOMONITOR_RECORDINGS -ErrorAction Stop | Out-Null
$secret = Read-Host '전용 DB 접속값' -AsSecureString
$env:VIDEOMONITOR_DB = [Net.NetworkCredential]::new('', $secret).Password
try {
    dotnet run --project VideoMonitor.csproj -c Release --no-build
} finally {
    Remove-Item Env:VIDEOMONITOR_DB
    $secret.Dispose()
}
```

`MainWindow.InitializeMainAsync`는 DB 설정 누락 시 DB CONFIG ERROR를 표시한다. `DatabaseService.InitializeAsync`가 [5개 테이블](DATABASE.md)을 준비한다. 새 DB의 빈 카메라 목록은 정상이다. 저장소 관리에서 지정 폴더와 자동 삭제 OFF를 먼저 확인한다. 녹화 경로는 %와 재분석 지점을 피하고 드라이브부터 상위 폴더의 보호 핸들 접근 및 쓰기 권한을 확인한다. 사용자 설정은 LocalApplicationData 아래 VideoMonitor에 저장된다.

## 4. 합성 RTSP 준비

전용 폴더에 아래 예시를 `test.yml`로 **새로** 저장한다. 기존 설정을 교체하지 않는다. 별도 전용 셸에서 `.\mediamtx.exe .\test.yml`을 실행한다. 루프백 이외 접근을 막고 사용 중인 포트·다른 리스너가 있으면 진행하지 않는다.

```yaml
rtsp: true
rtspAddress: 127.0.0.1:58554
rtspTransports: [tcp]
rtspEncryption: "no"
rtmp: false
hls: false
webrtc: false
srt: false
moq: false
api: false
metrics: false
pprof: false
playback: false
paths:
  d1: {}
  d2: {}
  d3: {}
  d4: {}
  d5: {}
```

`Get-NetTCPConnection -State Listen -LocalPort 58554`와 소유 프로세스를 대조한다. DB 환경을 물려받지 않은 별도 송출 셸에서 FFmpeg 경로를 지정한다. 각 셸의 $i를 1~5로 바꿔 다른 색과 경로를 사용한다. 아래 값은 입력 계획이다.

```powershell
$i = 1
$ff = '<ABSOLUTE_PATH_TO_FFMPEG_EXE>'
& $ff -re -f lavfi -i "testsrc2=size=1280x720:rate=15" -vf "hue=h=$($i*60)" -an -c:v libx264 -b:v 2M -g 15 -f rtsp -rtsp_transport tcp "rtsp://127.0.0.1:58554/d$i"
```

카메라 관리에서 예를 들어 `rtsp://127.0.0.1:58554/d1`을 등록한다. [사용 안내](USER_GUIDE.md)의 순서로 연결한다. 종료는 앱의 녹화 정지와 안전 종료 확인 후 각 송출 셸에서 q, 시험 서버에서 정상 종료 순으로 진행한다. 직접 준비한 시험 인스턴스만 종료한다.

## 5. 검증과 실패 대응

- DDL 오류는 DB 소유자·검색 경로·권한, VLC ERROR는 네이티브 패키지 복원과 빌드 출력을 점검한다. 입력 오류는 TCP 경로와 발행 여부, 녹화 실패는 두 실행 파일과 저장 폴더를 확인한다.
- [자동 검증 명령과 실패 기록](TEST_REPORT.md) 및 [전용 임시 경로 절차](REQUIREMENTS_FIX_D_RECHECK.md)를 참고한다. `scripts/Validate.ps1 -Dedicated`는 환경 준비를 확인하는 표시다. 계정·서버·파일을 격리해 주지 않는다. 삭제·DB 실패 주입·인증 전환은 전용 계정 또는 VM과 폐기 가능한 격리 DB·파일에서만 시행한다. 실디스크 고갈이나 운영 서버 중단을 유도하지 않는다.
