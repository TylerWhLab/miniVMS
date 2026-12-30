# 21단계 · 독립 RTSP 송출 4개와 단일 채널 중단 시험

## 21단계 결과 보완 · 2026-12-31

합성 영상 d2의 자동 시험과 거리 영상 CAM-04의 WPF 관찰은 서로 다른 기록이다. [시험 보고서](TEST_REPORT.md)와 [화면 색인](SCREENSHOT_INDEX.md)에서 근거를 확인할 수 있다. 앱에서 CAM-04의 자동 복구가 확인됐다. 아래 CAM-02 시험표는 합성 경로 재현을 위한 양식으로 유지한다. CAM-04의 42초를 CAM-02 재송출 기준 실측란에 기입하지 않는다.

**측정 대상**은 한 PC에서 CAM-02 송출만 끝냈을 때 나머지 세 경로의 수신과 관제 화면이 어떻게 변하는지다. 네 FFmpeg가 CPU와 MediaMTX 한 대를 공유한다. 실물 카메라 4대나 서버 장애 격리의 증거로 쓰지 않는다. [시험 보고서](TEST_REPORT.md)에 자동 실측과 수동 판정을 분리했다.

## 1. 시험 입력과 앱 ID

| 시험 ID | lavfi 패턴 · 표시 위치 | 게시 및 관제 주소 | 실제 앱 ID / 슬롯 |
|---|---|---|---|
| CAM-01 | testsrc2 · 좌상단 | `rtsp://127.0.0.1:58554/d1` | 기록 대기 |
| CAM-02 | smptebars · 우상단 | `rtsp://127.0.0.1:58554/d2` | 기록 대기 |
| CAM-03 | rgbtestsrc · 좌하단 | `rtsp://127.0.0.1:58554/d3` | 기록 대기 |
| CAM-04 | gradients · 우하단 | `rtsp://127.0.0.1:58554/d4` | 기록 대기 |

[슬롯 배정](../MainWindow.Slots.cs)의 `AssignSlotAsync`는 같은 ID의 중복 배치를 막는다. 연결 시 슬롯에 [CameraStreamSession](../Services/CameraStreamSession.cs)을 만들고 등록 여부, CameraId와 RTSP 주소를 대조한다. 이 검사는 서로 다른 주소에서 같은 영상이 들어오는 경우를 가리지 못한다. 그래서 경로별로 다른 lavfi 입력과 별도 프로세스를 사용한다.

각 송출은 실시간 속도(`-re`), 1280×720, 15 fps, 무음, libx264, yuv420p, GOP 15, veryfast, zerolatency, RTSP/TCP로 설정한다. CAM 번호 옆 숫자는 해당 송출의 상대 프레임 번호다. 재시작하면 0부터 다시 세므로 시각 동기화나 복구 시간 계산에 쓰지 않는다. 정적인 바에서도 아래쪽 `>>>` 표시는 이동한다.

## 2. 전용 셸과 서버

1. [설치 문서 §1~3](INSTALLATION.md)에 따라 별도 Windows 시험 계정 또는 VM에서 새 시험 DB와 전용 설정, 빈 NTFS 폴더를 준비한다. 앱은 시작 시 DB 초기화·복구를 수행한다. 운영 DB, 기존 카메라 편집·삭제, 기존 서버 재사용·종료는 금지한다. 설치 문서 §4의 d5 포함 예시와 이 시험은 같은 포트를 쓰므로 함께 실행하지 않는다.
2. 서버 1개, 송출 4개, 검사 1개에 **각각 별도 Windows PowerShell 5.1 콘솔**을 연다. DB 접속값을 설정한 앱 셸에서 파생하지 않는다. 매 창에서 아래 명령으로 시작한다. 복제 위치가 다르면 경로를 바꾼다.

```powershell
Set-Location "$env:USERPROFILE\source\repos\VideoMonitorPortfolio\VideoMonitor"
if (Test-Path Env:VIDEOMONITOR_DB) { throw 'DB 자격 증명이 없는 시험 셸을 사용하세요.' }
if (Get-ChildItem Env:MTX_*) { throw 'MTX_ 환경변수가 없는 시험 셸을 사용하세요.' }
```

스크립트 실행이 제한된 환경에서 로컬 파일을 검토하고 실행이 허용된 경우, 각 명령 앞에 `powershell.exe -NoProfile -ExecutionPolicy Bypass -File`을 붙인다. 예를 들어 `powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\Stage21\Start-Server.ps1`로 실행한다. 시스템 설정은 바꾸지 않는다.

실행 파일은 명시한 경로, PATH, 아래 설치 예시 순으로 찾는다. 직접 지정하려면 해당 창에서 경로를 정의하고 각 명령 끝에 서버는 `-MediaMtxPath $media`, 송출은 `-FfmpegPath (Join-Path $bin 'ffmpeg.exe')`, 검사는 `-FfprobePath (Join-Path $bin 'ffprobe.exe')`를 붙인다. 명시한 파일이 없으면 중단한다.

```powershell
$bin = 'C:\VideoMonitor\ffmpeg-9.1-essentials_build\bin'
$media = 'C:\VideoMonitor\mediamtx_v1.22.1_windows_amd64\mediamtx.exe'
```

서버 창에서 실행한다. [전용 설정](../scripts/Stage21/mediamtx.yml)은 d1~d4만 허용하며 기존 게시자를 교체하지 않는다. 다른 프로토콜, 관리 API, 메트릭, 프로파일링, 재생 및 녹화를 껐다.

```powershell
.\scripts\Stage21\Start-Server.ps1
```

검사 창에서 **서버가 출력한 PID**를 입력한다. 리스너 하나의 주소가 127.0.0.1이고 포트가 58554인지 확인한다. 소유 PID·프로세스명·시작 시각이 전용 서버와 일치하고 다른 리스너가 없을 때만 진행한다. 조회 실패 시 아래 대체 명령으로 대조한다. 판별할 수 없으면 중단한다.

```powershell
$serverId = [int](Read-Host 'MediaMTX PID')
Get-Process -Id $serverId | Select-Object Id,ProcessName,StartTime
Get-NetTCPConnection -State Listen -LocalPort 58554
Get-NetTCPConnection -State Listen -OwningProcess $serverId
# CIM 권한이 없을 때의 대체 확인
netstat.exe -ano | Select-String ":58554\s|\s$serverId\s*$"
```

## 3. 네 송출 시작과 기준 관찰

아래 네 줄을 **한 줄씩 서로 다른 창**에서 실행한다. 콘솔을 열어 두고 각 창의 FFmpeg PID 및 시작 시각을 기록한다. PowerShell의 `$PID`는 셸 번호다.

```powershell
.\scripts\Stage21\Start-Source.ps1 -Channel 1
.\scripts\Stage21\Start-Source.ps1 -Channel 2
.\scripts\Stage21\Start-Source.ps1 -Channel 3
.\scripts\Stage21\Start-Source.ps1 -Channel 4
```

서버에서 네 경로 게시를 확인한 뒤 검사 창에서 실행한다.

```powershell
$sourceIds = 1..4 | ForEach-Object { [int](Read-Host "CAM-0$_ FFmpeg PID") }
Get-Process -Id $sourceIds | Select-Object Id,ProcessName,StartTime
.\scripts\Stage21\Test-Streams.ps1
$LASTEXITCODE
```

검사기는 d1~d4를 순차 조회한다. 경로당 최대 10초 동안 ffprobe의 첫 영상 스트림에서 패킷 8개와 형식을 확인한다. 표의 `Fps`는 보고된 평균 프레임률이다. `LIVE` 네 건과 종료 코드 0을 확인한다. 실행별 CSV는 `validation-output/stage21/<시각>-<GUID>.csv`에 남는다. ProbePID는 검사 프로세스 번호다. 수신 표본만으로 화면 내용, 구간 전체의 연속성, 앱 복구를 판정하지 않는다.

별도 앱 창에서 [설치 문서 §3](INSTALLATION.md)의 시험 전용 환경변수와 숨김 입력 절차로 Release 앱을 실행한다. DB CONNECTED와 전용 저장 위치, **자동 삭제 OFF, 녹화 OFF**를 확인한다. [사용 안내 §1](USER_GUIDE.md)에 따라 카메라 관리에서 시험용 그룹과 서로 다른 새 ID 네 개를 등록한다. IP는 `127.0.0.1`, 주소는 위 표의 전체 URL을 쓴다. 다른 ID를 썼다면 대응표에 남긴다. 트리에서 하나씩 선택해 **연결**하고 **4분할**로 전환한다.

**자동 재접속 설정**에서 활성화와 실제 재시도 한도·대기·제한 시간을 기록한다. [기본 정책](../Models/CameraReconnectPolicy.cs)은 활성, 최초 2초, 두 배 증가와 ±20% 변동, 상한 60초, 최대 10회, 연결 제한 15초, 동시 2대다. 저장된 설정을 우선한다. 60초 동안 네 패턴, ID, 프레임 증가와 이동 표시, ONLINE, PID 유지를 대조한다. 같은 패턴 반복이나 정지 화면은 실패다.

## 4. CAM-02만 중단하고 재송출

1. 같은 PC 시계로 CAM-02 창에서만 `q`를 누른 시각을 기록한다. 종료 시각과 코드 0도 따로 적는다. 앱의 연결 해제 버튼을 누르면 재접속 의도가 취소되므로 사용하지 않는다.
2. 타일과 이벤트 로그에서 최초 OFFLINE·ERROR·STALLED 시각, 대기와 재접속 시도 횟수를 기록한다. 검사 창에서 다음을 실행한다.

```powershell
Get-Date -Format o
.\scripts\Stage21\Test-Streams.ps1 -OfflineChannel 2
$LASTEXITCODE
Get-Process -Id $sourceIds[0,2,3] | Select-Object Id,ProcessName,StartTime
```

d2에서 ffprobe 코드 1, 빈 JSON 객체, 해당 주소의 DESCRIBE 404 응답이 함께 확인되어야 `RTSP_404`로 인정한다. 다른 세 경로가 LIVE여야 전체 코드가 0이다. 최초 정상 수신과 서버 로그를 함께 대조한다. 404는 경로 부재로도 생긴다. 도구·연결 오류, JSON 오류, 시간 초과, 패킷 부족과 형식 불일치는 실패다. d1·d3·d4의 번호 증가, 상태, PID 유지 및 불필요한 재접속 이벤트 여부를 따로 확인한다.

3. 장애가 확인되면 재시도가 소진되기 전에 2번 송출 창에서 재실행한다. 명령 시각, 출력된 새 PID와 시작 시각, 서버 게시 시각을 구분해 적는다. 검사 중에도 앱의 첫 움직임을 놓치지 않도록 관찰한다.

```powershell
Get-Date -Format o
.\scripts\Stage21\Start-Source.ps1 -Channel 2
```

4. 검사 창에서 재확인한다.

```powershell
$newId = [int](Read-Host '새 CAM-02 FFmpeg PID')
Get-Process -Id ($sourceIds[0,2,3] + $newId) | Select-Object Id,ProcessName,StartTime
.\scripts\Stage21\Test-Streams.ps1
$LASTEXITCODE
```

[Watchdog](../Services/CameraWatchdogService.cs)은 2초 주기로 디코딩 또는 표시 통계의 진행을 확인한다. 4초 이상 증가해 ONLINE이 되고 복구 후 10초 안정화를 거쳐 [재접속 서비스](../Services/CameraReconnectService.cs)가 RECOVERED를 표시한다. 첫 움직임, ONLINE, RECOVERED 시각을 따로 적는다. EXHAUSTED 또는 수동 연결은 자동 복구 성공으로 세지 않는다.

**제안 기준**은 재송출 시작 후 60초 이내에 수동 연결 없이 CAM-02가 정상화되고 이후 60초 동안 네 채널이 모두 진행하는 것이다. 다른 세 채널에서 정지·장애·불필요한 재연결이 없어야 한다. 제품 보장 시간이 아니다. 증거가 부족하면 미판정으로 둔다.

## 5. 사용자 시험표와 종료

시각은 같은 시계의 날짜·시각·시간대까지 적는다. 감지 지연은 최초 장애 시각에서 q 입력 시각을 뺀 값, 화면 복구 시간은 첫 움직임 시각에서 새 FFmpeg 시작 시각을 뺀 값이다. 시도를 세기 전에 실제 정책과 앱 ID를 기록한다.

| 구간 | 시각 / 관찰 길이 | CAM-01 번호 전→후 | CAM-02 번호 전→후 | CAM-03 번호 전→후 | CAM-04 번호 전→후 | PID·상태·이벤트·CSV |
|---|---|---|---|---|---|---|
| 정상 60초 | — | — | — | — | — | — |
| d2 중단 | — | — | — | — | — | — |
| 복구 후 60초 | — | — | — | — | — | — |

| 측정 항목 | 사용자 실측 |
|---|---|
| 정책 / q 입력 / 종료 / 최초 장애 / 감지 지연 | — |
| 재송출 시작 / 게시 / 첫 움직임 / 화면 복구 시간 | — |
| ONLINE / RECOVERED / 시도 횟수 / 수동 개입 | — |
| 나머지 세 채널의 이상·재접속 여부 / 최종 판정 | 미판정 |

각 구간에서 `docs/screenshots/stage21` 아래에 순서대로 `21_01_four_sources.png`, `21_02_one_offline.png`, `21_03_reconnected.png`를 저장한다. 필요하면 아래 명령으로 폴더를 만든다. 비밀정보와 개인 경로를 가린다. 정지 캡처와 함께 위 표에 전후 번호와 이벤트 시각을 남긴다.

```powershell
New-Item -ItemType Directory -Path .\docs\screenshots\stage21 -Force | Out-Null
```

앱에서 연결 해제 후 안전 종료를 기다린다. 각 송출 창에서 `q`로 종료 코드를 확인한 다음 전용 서버 창에서만 Ctrl+C를 누른다. 검사 창에서 잔여 PID와 리스너를 확인한다. PID가 재사용되면 프로세스명과 시작 시각으로 구분한다. 이름으로 일괄 종료하지 않는다.

```powershell
$ownedIds = @($serverId) + $sourceIds
if ($newId) { $ownedIds += $newId }
Get-Process -Id $ownedIds -ErrorAction SilentlyContinue | Select-Object Id,ProcessName,StartTime
netstat.exe -ano -p tcp | Select-String ':58554\s+\S+\s+LISTENING'
```
