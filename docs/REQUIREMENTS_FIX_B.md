# 17.6-B 종료 처리 및 인증정보 보호

2026-12-23 · 기준 커밋 `ad9953f` · `fix/shutdown-credential-protection`

저장소 감시의 마지막 상태 로그 누락을 원본 서비스에서 재현하고 수정했다. 같은 시점에 종료를 요청했을 때 8/9에서 9/9로 바뀌었다. 비표시 WPF 시험에서 재생 채널의 검증이 지연되어도 녹화 프로세스 대역은 종료 요청을 받았다. 마지막 MP4와 CSV는 DB 명령 실패 중에 남았고 복구 뒤 한 행만 등록됐다. 실제 인증 RTSP 서버와 화면을 함께 쓰는 검증은 아래 절차로 남겼다.

## 1. 범위와 판정

`../prompts/17_6_B_shutdown_credentials.md`를 끝까지 읽고 8개 섹션, B01~B12 12개, 마지막 제목 `8. 산출물 및 최종 보고`, 종료 문자열 `VMS-FIX-B-END` 일치를 작업 전에 보고했다. AGENTS.md, PROJECT_STATUS.md, REQUIREMENTS_AUDIT.md의 S17-09·S17-05, REQUIREMENTS_FIX_A.md의 후속 83개 결과와 Monitor 사본 기록, 관련 소스와 시험을 대조했다.

| ID | 판정 | 근거 및 경계 |
|---|---|---|
| B01 | 충족 | Git 루트는 VideoMonitorPortfolio/VideoMonitor, 예상 브랜치 일치. 시작 시 status, diff, cached 모두 비어 있었다. 임시 파일, 격리 PostgreSQL, 합성 입력만 사용했다. |
| B02 | 충족 | 2절의 소유권과 수정 전 순서, 4절의 기준선 및 로그 누락 재현. 기존 앱의 네이티브 교착이나 잔류 프로세스는 확인하지 못했다. |
| B03 | 충족 | MainWindow_Closing, ShutdownAsync, StopLiveAsync, WindowWork에서 중복 진입과 새 작업을 차단한다. 녹화와 재생 요청이 대기보다 앞선다. |
| B04 | 충족 | ShutdownSteps, RecordingWindow.ReleasePlaybackAsync, 각 서비스의 StopAsync에서 완료를 확인한다. 지연과 실패를 표시하고 의존 자원을 유지한다. |
| B05 | 충족 | RecordingDeletionService.StopAsync와 배치 게이트, RecordingManager.DisposeAsync, 마지막 CSV·저널·재시작 시험. Fix A의 영속 형식과 재처리 검증 조건은 유지했다. |
| B06 | 충족 | StorageMonitoringService.CheckAsync, LogAsync, RunAsync와 ShutdownTests의 상태 8회, DB 로그 9개 및 실패 시험. |
| B07 | 충족 | CameraManagementWindow의 PasswordBox, RtspAddress.Edit/Describe, DiagnosticText.Redact, DB 로그 및 CSV 양방향 검사. 실제 인증 연결은 NOT_RUN이다. |
| B08 | 충족 | 기존 TEXT 열에서 DPAPI CurrentUser를 사용한다. 명시적 한 건 전환, 원본 보존, 손상값과 갱신 실패를 시험했다. 서로 다른 계정·PC의 실제 전환은 NOT_RUN이다. |
| B09 | 충족 | RecordingService의 ArgumentList와 자식 환경, stderr 필터, 시험 표식 검사. OS 명령줄 조회 위험은 남는다. |
| B10 | 충족 | ShutdownTests/Program.cs의 동기화 대역과 실제 WPF Dispatcher·PostgreSQL·LibVLC 시험을 구분했다. |
| B11 | 충족 | 4절의 원본 프로젝트별 수정 전후 실행 결과. 사본으로 원본을 대체하지 않았다. |
| B12 | 충족 | 이 보고서와 PROJECT_STATUS.md, Git 확인, 사용자 통합 절차. |
| S17-09 | 부분 충족 | 확인된 순서와 예외 전파 문제를 수정하고 지연·실패 경로를 시험했다. 실제 관제·녹화·재생 동시 종료와 네이티브 무응답의 현장 검증이 남았다. |
| S17-05 | 부분 충족 | 입력·표시·로그·신규 저장 경로를 보호한다. OS 명령줄, 기존 평문과 백업, 동일 계정의 접근 및 공유 DB 호환 제약이 남는다. |

## 2. 종료 진입점과 자원 수명

### 수정 전 조사

- App.xaml은 StartupUri로 MainWindow를 띄우고 App.xaml.cs에는 별도 종료 관리가 없다. 기본 창 수명에서 마지막 창이 닫히면 Dispatcher를 더 사용할 수 없으므로 Closing에서 대기를 시작한다.
- 기준 MainWindow.xaml.cs 1016~1056의 MainWindow_Closing은 수동 삭제 중 닫기를 거부했다. 재생·진단·초기화 완료 뒤에야 녹화 DisposeAsync를 호출했다. 1073~1111의 ReleaseResourcesAsync는 세션 하나가 실패하면 뒤의 타일과 DB 정리까지 건너뛸 수 있었다. 재생 창 종료, DB 로그, 진단 수집과 보존 작업은 Dispatcher를 사용한다. UI 동기 대기는 이 경로의 잠재적 교착 원인이다.
- RecordingWindow.xaml.cs 555~600의 ReleasePlaybackAsync는 검색·채널 오류를 기록한 뒤에도 플레이어 해제를 계속했다. PlaybackChannel.CloseFile은 Stop 반환 후 핸들을 닫는다. Stop 실패 시 보호가 남은 플레이어까지 해제하거나 공유 엔진을 먼저 해제할 위험이 있었다. RecordingManager는 전체 중지용 CleanupAsync에서 정리 오류를 흡수했다.
- 진단 Export_Click은 수집기 중지와 별도 작업이었다. 저장소 창의 미리보기, 정책 저장, 무결성 검사, 자식 창이 먼저 닫힌 경우의 DB 사용도 추적이 부족했다. 늦게 실행되는 상태 통지와 초기화 이후의 작업 생성은 잠재 위험이었다. 수정 전 실제로 재현한 실패는 아래 저장소 로그 누락이다.

### 수정 후 순서와 실패 처리

1. **진입 차단** · MainWindow.xaml.cs의 MainWindow_Closing은 첫 호출에서 닫기를 취소하고 종료 플래그를 세운다. 이후 요청을 무시하고 최종 성공 시에만 다시 Close한다. Loaded와 InitializeMainAsync의 await 이후, 새 창과 연결·녹화, Dispatcher 콜백도 상태를 확인한다. 설정 모달은 ShowSettingsDialog로 추적한다. CameraManagementWindow.xaml.cs와 CameraReconnectWindow.xaml.cs는 진행 중 저장이 끝나면 닫는다.
2. **중지 전달** · ShutdownAsync는 녹화 관리자와 재생 창에 먼저 요청한다. 삭제, 자동 보존, 진단, 감시, 등록 재처리와 관제에도 중지를 전달한다. Services/ShutdownSteps.cs는 동기 예외와 비동기 실패를 단계별로 분리한다. UI는 동기 Wait/Result를 호출하지 않는다. 10초가 지나면 제목에 대기 상태를 표시하고 계속 기다린다. 실패 시 정상 종료를 선언하지 않고 창을 비활성 상태로 유지한다. 실패한 종료를 자동 재시도하지 않는다.
3. **삭제와 자식 창** · Services/RecordingDeletionService.cs는 신규 수동·자동 진입을 막고 같은 게이트를 비동기로 기다린다. 삭제 전이면 안전하게 건너뛰고 남은 수동 후보는 NOT_PROCESSED다. 삭제 후 FinishAsync와 커밋에는 종료 토큰을 전달하지 않는다. DELETING, DELETE_FAILED 복구 판정과 등록 보류 보호도 유지했다. Services/AutomaticRetentionService.cs는 감시 구독을 해제하고 실행 및 취소 콜백 완료 후 CTS를 정리한다. StorageWindow, RecordingRetentionWindow, RecordingIntegrityWindow의 코드 비하인드는 Services/WindowWork.cs로 창이 닫힌 뒤에도 작업을 추적한다.
4. **관제** · Services/CameraStreamSession.cs의 BeginShutdown에서 연결 세대를 무효화한다. CameraReconnectService는 새 재접속을 막고 통지 큐를 비운다. CameraWatchdogService는 타이머와 신호를 정리하고 통계 조회·알림 종료 후 CTS를 해제한다. StopLiveAsync는 그 뒤 타일별 작업 꼬리와 플레이어 세마포어를 유지하며 네이티브 Stop, 이벤트 분리, UI의 VideoView 분리, 작업 스레드의 MediaPlayer 해제, 락과 화면 해제를 수행한다. 한 타일의 실패가 다른 타일의 정리를 중단시키지 않는다.
5. **재생** · RecordingWindow의 직접 닫기와 메인 창 종료는 같은 작업을 기다린다. 위치 타이머·이벤트를 끊고 검색과 Services/MultiChannelPlaybackService.cs의 채널 작업을 종료한다. Services/PlaybackChannel.cs는 로딩 취소 콜백 완료를 확인한다. 작업자가 네이티브 Stop을 끝낸 뒤 파일 보호 핸들을 놓는다. 보호가 남은 채널은 강제로 해제하지 않는다. 관제와 재생 모두 정리가 확인된 뒤에만 메인이 공유 LibVLC를 해제한다.
6. **녹화와 복구** · Services/RecordingManager.cs는 카메라별 대기열을 유지하며 종료 작업을 공유하고 StopCoreAsync 실패를 전달한다. Services/RecordingService.cs는 표준 입력 q와 최대 15초의 정상 종료 기회를 유지한다. 기존 fallback은 자신이 시작한 Process만 대상으로 하며 실제 종료를 기다린다. ffprobe도 소유한 프로세스만 정리한다. 마지막 개행 CSV 행을 확인하고 MP4 검증과 RecordingJournal.Save 후 DB 등록, 양의 ID 확인 후 Confirm 순서를 보존했다. 종료 취소는 백그라운드 재처리에만 적용한다. 등록 실패 시 보류 파일, 검사·영속화 실패 시 영상과 CSV를 보존한다. 미완료 파일의 성공을 추정하지 않는다.
7. **진단과 풀** · DiagnosticsWindow.xaml.cs와 Services/SystemDiagnosticsService.cs는 종료 시 새 내보내기를 막고 기존 CSV 작업과 진단 수집을 기다린다. 호출자에게 전달된 CSV 저장 실패는 파일 작업이 끝나면 다른 정리를 막지 않는다. 메인은 초기화, 녹화와 저널, 조회·삭제·창 작업, 감시와 로그 기록의 완료를 확인한 뒤 DatabaseService를 해제한다. 관제 로그 접수를 닫고 남은 기록을 기다린다. 저널 종료 실패 시 풀을 남기고 안전한 영상 엔진 정리는 계속한다.

### 저장소 감시 경합

Fix A의 obj/FixAMonitor 사본은 결과 수신 후 마지막 로그를 최대 1초 더 기다렸다. 원본 서비스는 ResultUpdated·StatusChanged 발행 뒤 시작·전환 로그에 감시 종료 토큰을 연결했다. 상태 수신은 DB 기록 완료를 뜻하지 않는다. 종료 직후 토큰이 취소되면 종료 로그만 남고 마지막 전환이 빠졌다.

새 시험은 DISABLED → WARNING → WARNING → CRITICAL → NORMAL → ERROR → NORMAL → DISABLED를 만든다. 마지막 ResultUpdated 내부에서 StopAsync를 호출하고 8번째 로그를 TaskCompletionSource로 멈춘다. 두 번째 StopAsync가 같은 미완료 작업인지 확인한 뒤 쓰기를 허용한다. 시작 1개, 초기 상태 포함 전환 7개, 종료 1개를 기대한다. 원본 서비스에서 두 번 실패했고 재확인 출력은 8/9였다. 수정 후 9/9, WARNING 1개, 녹화 행 0개다. 기다리는 Sleep이나 로그 수 완화는 없다.

Services/StorageMonitoringService.cs는 발행한 검사에 속한 로그를 각각 독립적인 3초 제한 토큰으로 시도하고 종료 로그까지 기다린다. 각 구독자의 예외는 분리한다. DB 실패 시 기록 성공을 보장하지 않는다. 토큰을 무시하는 외부 작업은 강제 해제하지 않으며 앱의 대기 안내가 유지된다.

## 3. 인증 주소의 저장·표시·이전

| 경로 | 이전 | 적용 결과 |
|---|---|---|
| CameraManagementWindow.xaml 및 코드 비하인드 | 선택 시 일반 TextBox에 저장 주소 전체 복원 | 새 주소는 PasswordBox에서 입력한다. 카메라를 바꾸면 입력란을 비우며 보호 주소는 상태 문구로만 표시한다. 목록은 건물·ID·이름·IP만 사용한다. |
| Models/Camera.cs와 Models/RtspAddress.cs | 원본 문자열만 사용 | 연결 원본은 RtspUrl에 두고 JSON 직렬화에서 제외한다. Describe와 Edit는 표시 및 편집용이다. 주소 유지 모드에서는 인증정보를 다시 입력할 필요가 없다. |
| Services/DatabaseService.cs | 매개변수로 원문 저장 | SaveCameraAsync, UpdateCameraAsync는 인증정보 또는 쿼리가 있는 주소를 UTF-8로 변환한 뒤 Windows DPAPI CurrentUser로 보호한다. 기존 cameras.rtsp_url TEXT 열에 버전 접두사와 Base64 보호값을 쓴다. 보호 실패 시 평문으로 대체하지 않는다. LoadCameraGroupsAsync는 행별로 복호화한다. |
| 카메라 세션 및 프로세스 | 원본을 LibVLC와 FFmpeg에 전달 | CameraStreamSession은 원본 URI를 Media에 전달한다. FFmpeg는 UseShellExecute=false와 개별 ArgumentList 항목을 유지한다. stderr는 소진하고 고정 경고만 남긴다. ffprobe에는 로컬 MP4만 전달한다. 두 자식에서만 FFREPORT 환경을 제거한다. [FFmpeg 도구의 보고서 옵션](https://www.ffmpeg.org/ffprobe.html) |
| 로그·화면·CSV | 기존 정규식은 공백이나 깨진 주소의 일부를 남길 수 있음 | Models/CameraHealthResult.cs의 DiagnosticText.Redact에서 인코딩을 풀어 검사하고 의심되는 메시지 전체를 가린다. Watchdog·재접속·재생, DB 저장과 재조회, 예외 표시, 진단 CSV가 이를 사용한다. 보수적으로 일반 @ 포함 메시지도 가려질 수 있다. 진단은 기존 25열 스냅샷만 내보낸다. 녹화 CSV와 저널, 보존·재접속 설정에는 카메라 연결 원문을 추가하지 않았다. |

**전환 방법** · 기존 평문은 읽기만 해도 변경되지 않는다. 카메라 관리에서 한 대를 선택하고 ‘기존 평문을 Windows 사용자 보호로 전환’ → ‘정보 수정’ → 경고 확인을 거친다. 같은 주소의 명시적 교체도 보호 저장을 수행한다. ‘기존 주소 및 인증 유지’는 SQL에서 기존 열을 유지한다. ‘기존 주소에서 인증 삭제’는 올바른 주소의 userinfo만 제거한다. 토큰이 있는 쿼리까지 없애려면 인증 없는 전체 주소로 교체한다. 원본을 분리할 수 없으면 전체 주소를 다시 입력한다. 녹화 중 주소 변경은 기존처럼 거부한다. UI 등록은 중복 ID 덮어쓰기를 차단하고 수정은 조회한 updated_at과 비교한다. 외부에서 시각을 갱신하지 않은 변경까지 검출할 수는 없다.

**계정과 복구** · 같은 Windows 사용자와 PC를 기본 배포 환경으로 선택했다. 다른 PC의 로밍 프로필 등 예외는 [Microsoft DPAPI 설명](https://learn.microsoft.com/en-us/windows/win32/api/dpapi/nf-dpapi-cryptprotectdata)을 참고한다. 여러 PC가 공유하는 DB에서는 모든 클라이언트의 버전과 접근 계정을 확인한 뒤 전환한다. 구버전은 보호값을 읽을 수 없다. 잠긴 행은 빈 연결값과 복호화 실패 안내를 사용한다. 원래 사용자로 다시 열거나 ‘새 주소 입력 또는 교체’로 재입력 후 명시적으로 덮어쓴다. 다른 계정으로 교체하면 원래 계정의 사용도 제한될 수 있다. 별도의 키나 인증 서버를 만들지 않았다. 운영 마이그레이션과 스키마 변경은 수행하지 않았다.

**한계** · 동일 계정에서의 복호화, 실행 중 메모리와 네이티브 라이브러리, 권한 있는 프로세스 조회 도구의 [Windows CommandLine](https://learn.microsoft.com/en-us/windows/win32/cimwin32prov/win32-process)에는 원본 노출 가능성이 남는다. ArgumentList와 앱의 가림 처리는 실제 프로세스 명령줄을 숨기지 않는다. 외부 서버·디버거·덤프·사용자 클립보드까지 통제할 수 없다. 기존 DB 페이지, WAL, 백업, 과거 로그의 평문이 자동으로 제거되지 않는다. 실제 노출이 확인되면 자격증명을 교체하고 해당 사본의 접근권한을 점검한다.

## 4. 검증 기록

Windows NT 10.0.26300, SDK 11.0.101, net10.0-windows, WindowsDesktop 10.0.16, PostgreSQL 18.7, FFmpeg 9.1과 같은 폴더의 ffprobe, LibVLCSharp 3.10.2, VideoLAN.LibVLC.Windows 3.0.24 환경에서 프로젝트 루트를 기준으로 실행했다. 아래 빌드는 모두 `-p:NuGetAudit=false -v:q`를 붙였다. 패키지 보안 감사는 수행하지 않았다.

| 빌드 명령 | 수정 전 코드 | 최종 코드 | 최종 경고 / 오류 |
|---|---:|---:|---:|
| `dotnet build VideoMonitor.csproj` | 0 | 0 | 0 / 0 |
| `dotnet build VideoMonitor.csproj -c Release` | 0 | 0 | 0 / 0 |
| `dotnet build SafetyTests/SafetyTests.csproj` | 0 | 0 | 0 / 0 |
| `dotnet build Tests/AutomaticRetentionTests.csproj` | 0 | 0 | 0 / 0 |
| `dotnet build WatchdogTests/WatchdogTests.csproj` | 0 | 0 | 0 / 0 |
| `dotnet build ShutdownTests/ShutdownTests.csproj` | 신규 | 0 | 0 / 0 |

기본 bin/Debug 및 bin/Release 빌드에 잠금이 없었다. Fix A의 artifacts/FixA-Release 출력은 사용하거나 수정하지 않았다. 두 구성의 obj 아래 생성된 8개 Window.g.cs와 XAML, 코드 비하인드 및 RecordingWindow.Multi.cs에서 각 구성마다 이름 134개와 이벤트 연결 75개를 대조했다. 누락 0개다.

시험 표에서 `기존 DLL`은 `dotnet Tests/bin/Debug/net10.0-windows/AutomaticRetentionTests.dll`이다. 각 셀은 종료 코드와 PASS 단언 수다.

| 실행 | 수정 전 | 최종 | 증거 |
|---|---|---|---|
| `powershell.exe -NoProfile -ExecutionPolicy Bypass -File SafetyTests/Run.ps1` | 0 / 59 | 0 / 59 | 선점·결과 기록 실패, 복구, 링크, 보류, 동시 재등록 |
| 기존 DLL `--isolated-db` | 0 / 83 | 0 / 83 | 공통 62 + 실제 DB 21, 결과 커밋 실패 후 차단과 복구 포함 |
| 기존 DLL `--playback-guards` | 0 / 66 | 0 / 66 | 같은 공통 62 + 채널 4, 재생 핸들·세대 대조 |
| 기존 DLL `--stability` | 0 / 31 | 0 / 31 | 합성·절단 MP4, 실제 FFmpeg 루프백 입력 단절, stderr 대역, 진단 |
| `dotnet WatchdogTests/bin/Debug/net10.0-windows/WatchdogTests.dll` | 0 / 68 | 0 / 68 | 재접속 대기·진행 중 취소, 제한, 종료 후 통지와 세션 검증 |
| `powershell.exe -NoProfile -ExecutionPolicy Bypass -File SafetyTests/Run.ps1 -ShutdownTests -Port 57987` | 원본 서비스에서 로그 8/9, 코드 1 | 0 / 57 | 신규 시험만 집계. 중간 실행과 공통 단언을 전체 합계로 중복 계산하지 않는다. |

- 기존 격리 DB는 전용 클러스터의 미실행 상태를 확인하고 다음과 같이 실행했다. 시험이 SHOW data_directory로 경로 확인 후 새 스키마와 임시 NTFS 파일만 사용한다. SafetyTests/Run.ps1은 기본 57986, 신규 시험 57987에서 매회 임시 클러스터와 임의 암호를 생성한다. 각 서버의 종료 출력은 `server stopped`였다. 남은 임시 폴더와 test.pw는 공유하지 않는다.

```powershell
$pg = 'C:\Program Files\PostgreSQL\18\bin'
$t = 'obj\SafeDeletionTests'
if (Test-Path "$t\pg\postmaster.pid") { throw '시험 서버 상태 확인 필요' }
& "$pg\pg_ctl.exe" -D "$t\pg" -l "$t\server.log" -o "-p 57984 -h 127.0.0.1" -w start
if ($LASTEXITCODE) { throw '전용 서버 시작 실패' }
try {
    dotnet Tests/bin/Debug/net10.0-windows/AutomaticRetentionTests.dll --isolated-db
    $code = $LASTEXITCODE
} finally {
    & "$pg\pg_ctl.exe" -D "$t\pg" -m fast -w stop
}
if ($LASTEXITCODE -or $code) { throw '시험 또는 서버 종료 확인 필요' }
```

- VideoMonitor.csproj는 새 ShutdownTests 프로젝트의 소스를 앱 빌드에서 제외하고 해당 시험에 내부 접근을 허용한다. SafetyTests/Run.ps1에 시험 선택 스위치를 추가했다. 기존 시험 본문과 단언은 변경하지 않았다. 원본 감시 전용 시험은 obj 밖에 없어 ShutdownTests/Program.cs에 재현했다. Fix A Monitor 사본의 통과 횟수는 포함하지 않았다.
- 신규 시험 1~14는 감시와 실패 구독자, 15~36은 DPAPI·편집·SQL 실패·비노출·진단, 37~39는 PostgreSQL 트리거와 advisory lock으로 파일 삭제 후 필수 기록을 막고 종료 대기를 확인한다. 성공 1건, 미처리 1건이며 두 번째 파일은 남았다.
- 40~44는 실제 FFmpeg로 합성 MP4를 만들고 비표시 WPF 관리 창을 선택하며 실제 LibVLC의 Playing 이벤트와 중지 후 독점 열기를 확인한다. 45~54는 실제 STA Dispatcher와 MainWindow, RecordingWindow, 관제 플레이어를 사용한다. Loaded 대신 격리 풀을 주입했다. 채널 DB 검증과 창 저장 완료는 동기화 대역이다. 네이티브 Stop을 강제로 멈추지 않았다. FFmpeg 대역은 q를 받은 뒤에만 마지막 CSV를 쓰며 stderr에 합성 입력을 전달한다. 중복 Closing, 재생 지연 중 자식 회수, 풀 유지, 실패 주입 및 단일 Closed를 확인했다.
- 55~57은 격리 스키마에서 recordings 이름을 일시 변경해 등록을 실패시켰다. 종료 후 MP4·CSV와 영속 저널 보존, 실제 ffprobe 재검사, 복구 후 COMPLETED 한 행을 확인했다. 서버 네트워크 단절은 대체하지 않는다.
- 중간 실패를 기록한다. 신규 프로젝트 첫 복원은 샌드박스에서 NU1301 6개로 코드 1이었고 허용된 빌드에서 성공했다. 초기 비표시 시험은 관리 창 바인딩 전 선택과 재생 초기 선택 콜백 때문에 각각 38개 뒤 실패, 40개 뒤 시간 초과가 났다. 바인딩을 적용하고 Dispatcher 초기 작업이 끝난 뒤 시험하도록 수정했다. 추가 갱신 거절 시험은 SQL 함수 구분자 오기로 18개 뒤 42601이 났고 시험 SQL을 수정했다. 모두 코드 1이었다. 최종 원본·신규 시험 실패는 없다.

## 5. 사용자 통합 검증 절차

아래 화면 조작은 모두 **NOT_RUN**이다. 전용 Windows 시험 계정 또는 VM에서 새 PowerShell 창을 열고 프로젝트 루트로 이동한다. 4절에서 Debug·Release 빌드와 자동 시험을 먼저 완료한다. 외부 카메라와 운영 DB로 향하는 통신을 차단한다. 시험용 NTFS 경로, 새 클러스터, 사용하지 않는 포트, 별도 로컬 RTSP 서버가 필요하다. 운영 셸이나 기존 앱 인스턴스는 사용하지 않는다.

### 전용 환경 준비

```powershell
$ErrorActionPreference = 'Stop'
$pg = 'C:\Program Files\PostgreSQL\18\bin'
$port = 57988
$base = Join-Path $env:TEMP ('VM-FixB-UI-' + [guid]::NewGuid().ToString('N'))
$data = Join-Path $base 'pg'
$rec = Join-Path $base 'files'
New-Item -ItemType Directory -Path $rec | Out-Null
$env:PGPASSWORD = [guid]::NewGuid().ToString('N')
[IO.File]::WriteAllText("$base\test.pw", $env:PGPASSWORD)
& "$pg\initdb.exe" -D $data -U vm_fixb --auth=scram-sha-256 --pwfile="$base\test.pw" --encoding=UTF8 --locale=C
if ($LASTEXITCODE) { throw 'initdb 실패' }
function Invoke-FixBQuery([string]$Sql) {
    & "$pg\psql.exe" -X -h 127.0.0.1 -p $port -U vm_fixb -d postgres -At -v ON_ERROR_STOP=1 -c $Sql
    if ($LASTEXITCODE) { throw '시험 쿼리 실패' }
}
function Start-FixBServer {
    & "$pg\pg_ctl.exe" -D $data -l "$base\test.log" -o "-h 127.0.0.1 -p $port" -w start
    if ($LASTEXITCODE) { throw '시험 서버 시작 실패' }
    if ([IO.Path]::GetFullPath((Invoke-FixBQuery 'SHOW data_directory')) -ne $data) { throw '다른 DB' }
}
function Stop-FixBServer {
    if ([IO.Path]::GetFullPath((Invoke-FixBQuery 'SHOW data_directory')) -ne $data) { throw '다른 DB' }
    & "$pg\pg_ctl.exe" -D $data -m fast -w stop
    if ($LASTEXITCODE) { throw '시험 서버 종료 확인 필요' }
}
Start-FixBServer
$env:VIDEOMONITOR_DB = "Host=127.0.0.1;Port=$port;Database=postgres;Username=vm_fixb;Password=$env:PGPASSWORD"
$env:VIDEOMONITOR_RECORDINGS = $rec
$env:VIDEOMONITOR_FFMPEG = 'C:\VideoMonitor\ffmpeg-9.1-essentials_build\bin\ffmpeg.exe'
$app = (Resolve-Path '.\bin\Release\net10.0-windows\VideoMonitor.exe').Path
$vm = Start-Process -FilePath $app -PassThru
```

오류가 나면 진행하지 않는다. 저장소 관리의 경로가 $rec인지, 자동 삭제가 꺼져 있는지 확인한다. 새 DB의 기본 외부 카메라에 연결하지 않는다. 재실행 시 같은 셸의 마지막 줄만 다시 실행한다. 설정은 시험 계정의 새 범위에만 저장한다. 셸 환경, 비밀번호 파일, 명령줄과 원본 주소는 캡처하지 않는다.

로컬 시험 서버를 127.0.0.1:58554에 준비한다. 합성 송출 경로는 루프백에서만 쓰기를 허용하고 읽기 인증을 시험 계정으로 설정한다. 같은 주소에서 인증 없이 읽는 별도 경로도 준비한다. 아래 명령은 별도 시험 셸에서 실행한다. 서버와 송출은 앱의 소유 프로세스가 아니다.

```powershell
& 'C:\VideoMonitor\ffmpeg-9.1-essentials_build\bin\ffmpeg.exe' -re -f lavfi -i 'testsrc2=size=320x180:rate=10' -an -c:v libx264 -g 10 -f rtsp -rtsp_transport tcp rtsp://127.0.0.1:58554/fixb
```

### 화면별 확인과 합격 조건

| 상태 | 조작 | 확인할 결과 |
|---|---|---|
| NOT_RUN | 아무 작업 없이 메인 창을 닫고 재실행한다. 초기화 도중에도 반복한다. | 한 번만 닫히고 뒤늦게 감시나 녹화 창이 생기지 않는다. |
| NOT_RUN | CAM-01을 로컬 인증 주소로 교체한다. 일회성 시험 암호의 특수문자는 URL 인코딩한다. 저장 후 다시 선택하고 앱을 재실행한다. | 입력은 기본 비표시이며 재선택 시 비어 있다. 등록 목록·트리·상태·툴팁에 인증정보가 없다. 관제와 녹화가 모두 가능하다. |
| NOT_RUN | 주소 유지로 이름만 바꾸고 연결한다. 시험 서버의 읽기 암호를 바꾸고 전체 주소를 교체한다. 인증 삭제 후 인증 필요 경로와 미인증 경로를 각각 시험한다. | 유지·교체한 주소로 연결된다. 인증 삭제 후 인증 필요 경로는 거부되고 미인증 경로는 연결된다. 마스킹 문자열이 입력이나 연결값으로 재사용되지 않는다. |
| NOT_RUN | 별도 격리 평문 시험 행에서 3절 전환을 실행한다. 다른 시험 계정에서 같은 격리 DB를 조회한다. | 전환 전에는 기존 원본 유지, 전환 후 보호 접두사 확인. 복호화 불가 시 안내와 원본 보존, 원래 계정으로 재조회 또는 명시적 재입력 확인. |
| NOT_RUN | 합성 송출을 2개 세그먼트 이상 녹화하고 완료본 하나를 재생한다. 관제·녹화·재생 중 재생 창 닫기와 메인 창 닫기를 연속 요청한다. | 중복 종료나 새 창이 없다. UI가 응답하고 마지막 MP4·CSV·DB 또는 보류 기록이 남는다. 아래 PID 대조로 소유 자식이 없는지 확인한다. |
| NOT_RUN | 시험 송출만 정상 중지하고 재접속 대기와 시도 중에 각각 닫는다. 다시 송출한다. | 종료 이후 새 연결이나 장애 통지에 따른 창 재생성이 없다. 시험 서버 및 외부 프로세스는 유지된다. |
| NOT_RUN | 합성 녹화 중 Stop-FixBServer를 실행하고 새 구간을 남긴 뒤 메인 창을 닫는다. Start-FixBServer 후 같은 루트와 계정으로 앱을 연다. | .registration의 보류와 MP4·CSV 보존, 복구 후 파일별 한 행과 PENDING 해제, 검색·재생을 확인한다. 불확실한 파일은 손으로 지우지 않는다. |
| NOT_RUN | 시험 전용 만료 후보를 만들고 정책 저장·미리보기·삭제 중 각각 닫는다. 승인한 시험 복사본만 선택한다. | 새 배치가 차단된다. 삭제가 시작된 파일은 결과가 기록되며 불명확하면 복구 전까지 후속 삭제가 막힌다. 미선택·재생 중·등록 대기 파일의 해시와 존재가 유지된다. |
| NOT_RUN | 진단 창에서 새 CSV로 내보내자마자 메인을 닫는다. 같은 파일 이름도 다시 시험한다. | 기존 지원 범위인 단회 내보내기가 완료되거나 실패 안내가 나온다. 기존 파일을 덮어쓰지 않는다. 정상 파일은 헤더와 각 행이 25열이다. |
| NOT_RUN | 위 시나리오를 짧게 반복하고 오류·이벤트, DB, CSV, 저널 및 캡처를 확인한다. | 시험 표식이 남지 않는다. 캡처 전에 합성 입력도 가리고 주소나 환경변수 원문을 증거로 공유하지 않는다. |

삭제용 자료는 [Fix A 사용자 절차](REQUIREMENTS_FIX_A.md)의 만료 복사본 생성 원리를 따른다. 이 시험에서는 새 $rec 아래 합성 MP4를 고유 이름으로 복사하고 그 복사본만 7일보다 오래된 COMPLETED 이력으로 등록한다. 원본 시각은 바꾸지 않는다. 기간 7일, 공간 정책과 자동 삭제 끄기로 미리보기와 선택 범위를 확인한다. 실제 디스크를 채우지 않는다. 짧은 배치에서 종료 시점을 잡기 어려우면 자동 시험 37~39의 트리거 대기 근거를 함께 확인한다.

```powershell
# 앱이 살아 있을 때 확보한 자식 PID와 생성 시각만 대조한다.
$owned = Get-CimInstance Win32_Process -Filter "ParentProcessId=$($vm.Id) AND Name='ffmpeg.exe'" |
    Select-Object ProcessId,CreationDate
# 종료 후 같은 프로세스가 있으면 조사한다. 명령줄 출력이나 강제 종료는 하지 않는다.
foreach ($child in $owned) {
    Get-CimInstance Win32_Process -Filter "ProcessId=$($child.ProcessId)" |
        Where-Object CreationDate -eq $child.CreationDate | Select-Object ProcessId,CreationDate
}
Invoke-FixBQuery "SELECT camera_id, rtsp_url LIKE 'dpapi-cu-v1:%' FROM cameras"
Invoke-FixBQuery "SELECT status,count(*) FROM recordings GROUP BY status"
Invoke-FixBQuery "SELECT count(*) FROM (SELECT file_path FROM recordings GROUP BY file_path HAVING count(*) > 1) d"
Invoke-FixBQuery "SELECT count(*) FROM event_logs WHERE message ~* 'rtsps?://|%40|@'"
```

표식 검사에는 값 자체를 출력하지 않는 일치 여부 또는 건수만 사용한다. 실제 누출이 의심되면 캡처를 공유하지 말고 위치만 기록한다. 앱과 자신이 실행한 시험 송출을 정상 종료한 후 Stop-FixBServer로 전용 서버를 닫고 시험 셸을 닫는다. 테스트용 암호와 보류 파일이 남을 수 있는 임시 폴더는 접근을 제한한다.

## 6. 변경 보존과 남은 범위

- 최종 Git 점검은 status, diff 및 --stat, diff --cached, diff --check로 수행했다. 기존 Tests/와 WatchdogTests/는 .gitignore 대상이며 소스 수정 없이 빌드·실행했다. PROJECT_STATUS.md도 기존 무시 대상이므로 로컬 갱신분은 기본 diff에 표시되지 않는다. 새 ShutdownTests, Models/RtspAddress.cs, Services/ShutdownSteps.cs, Services/WindowWork.cs와 이 보고서는 스테이징하지 않았다. 기존 화면 캡처 및 Fix A 산출물은 변경하지 않았다.
- Git 추적 파일에서 RTSP userinfo와 비밀번호 할당 패턴을 값 출력 없이 검색했다. SafetyTests/Program.cs와 docs/REQUIREMENTS_FIX_A.md의 후보는 시험 파일 읽기와 변수 참조였다. 확인한 범위에서 실제 비밀은 발견되지 않았다. 모든 바이너리·이미지 내용이나 과거 이력에 대한 전수 보안 감사는 아니다. 새 스크린샷을 만들지 않았다.
- 운영 DB, 기존 사용자 설정과 실제 녹화 파일은 변경하지 않았다. 새 패키지, 제품 스키마 변경, 운영 마이그레이션, 외부 프로세스 강제 종료, Git commit·push·merge·브랜치 변경과 이력 재작성은 없었다.
- OS 강제 종료, 전원 중단, 반환하지 않는 네이티브 Stop, 실제 인증 서버 통합, 다중 PC 환경은 NOT_RUN이다. 안전 대기에는 고정 완료 시간 보장이 없다. 타일·그룹 등 17.6-C와 장시간 부하 및 시험 프로젝트 전반 정리인 17.6-D는 시작하지 않았다.

VMS-FIX-B-END
