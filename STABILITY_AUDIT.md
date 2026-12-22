# VideoMonitor 시스템 안정화 감사와 장애 시험

2026-12-22 · feature/system-stabilization

## 범위와 판정 기준

변경 전 작업 트리는 깨끗했다. AGENTS.md와 PROJECT_STATUS.md를 확인했고 프로젝트 루트에 README.md는 없었다. 파일·이력 손실, 프로세스 통제 상실, 인증정보 노출 가능성을 High로 분류했다. 복구 가능한 표시·진단·운영 비용 문제는 Medium으로 분류했다. 이번 조사에서 Critical로 확정한 사례는 없다. 정적으로 확인한 경로와 변경 후 실제로 주입한 상황을 구분했다. 아래 재현 절차는 전용 DB·일회용 파일·시험 프로세스에서만 수행한다.

## 문제, 근거와 검증

| ID · 심각도 | 파일 / 클래스와 메서드 | 수정 전 조건과 영향 · 재현 방법 | 조치 | 수정 후 확인 |
|---|---|---|---|---|
| S01 High | Services/RecordingManager.cs · StartAsync, StopAsync, DisposeAsync | 코드 분석. 정지 전에 사전에서 제거하므로 정지 직후 같은 ID를 시작하면 두 프로세스가 겹치고 늦은 OFF가 새 REC를 지울 수 있었다. 시작 중 종료를 요청하면 정지가 거부됐다. | ID별 비동기 작업 순서 보장, 종료 후 제거, 시작 시 설정 복사, 종료 중 신규 등록 차단. 기존 서비스의 종료 통지는 동일 인스턴스에만 적용 | 대역 프로세스로 중복 시작, 정지와 즉시 재시작, 시작 직후 Dispose, 상태 순서 확인 |
| S02 High | Services/RecordingService.cs · StartAsync, MonitorAsync, StopAsync | 코드 분석. 실행 성공 직후 stderr 초기화 실패, q 전송 중 파이프 단절, 목록 읽기 예외 시 프로세스를 놓치거나 감시가 끝날 수 있었다. 마지막 DB 처리가 늦으면 REC도 늦게 꺼졌다. | stderr 비동기 배출. WaitForExitAsync로 종료와 CSV 처리 분리. q, 15초 한도, 해당 Process만 Kill, 실제 종료 대기, 세션·Process 회수. CSV 예외는 다음 검사에 격리 | 실제 FFmpeg로 루프백 입력 협상 중 단절 및 회수. 대역으로 stderr 대량 출력, 비정상 종료, 정상 q 확인. OS 종료 거부와 강제 종료는 미주입 |
| S03 High | Services/RecordingService.cs · ProcessSegmentListAsync, VerifyVideoAsync | 코드 분석. CSV에 0보다 큰 손상 파일을 쓰면 크기만으로 COMPLETED가 됐다. | 현재 세션의 올바른 이름과 유효 시간만 허용. 쓰기와 삭제를 막는 읽기 핸들을 유지하고 같은 FFmpeg 배포본의 ffprobe로 MOV/MP4 파싱, 첫 영상 길이와 패킷, 오류 출력을 검사. 실패는 ERROR 또는 미등록으로 남김 | 실제 합성 파일 통과, 자른 MP4 거부, 대역 CSV의 손상 파일 ERROR. 모든 프레임 복호화는 검사하지 않음 |
| S04 High | MainWindow.xaml.cs · SaveRecordingSegmentAsync, Services/DatabaseService.cs · InsertRecordingAsync | 코드 분석. 저장 요청 중 DB가 끊기면 이벤트 처리기가 예외를 삼켜 호출자가 성공으로 간주했다. 응답만 유실되는 경우도 있다. | 실패를 호출자에게 전달. 1초 후 최대 한 번 재확인. 기존 고유 file_path에서 카메라·시각·길이·크기·상태·오류가 모두 일치해야 같은 ID를 반환. 다른 상태는 덮어쓰지 않음 | 대역 첫 저장 실패 후 등록, 격리 DB 등록 장애·동일 ID·상태 불일치 거부·복구 통과 |
| S05 High | CameraManagementWindow.xaml.cs · TryReadForm, Services/RecordingService.cs · CreateDirectory, TrySegment | 코드 분석. 경로 구분자나 상위 경로가 든 ID, 외부 경로 CSV, 주소에 호스트가 없는 경우를 검사하지 않았다. FFmpeg의 strftime이 경로의 %도 해석한다. | 폴더명, 주소, 생성 단계별 reparse point, 세션 경로와 타임스탬프 확인. 전체 GUID 사용. % 경로는 거부 | 경로와 URL 경계, 다른 경로의 CSV 행 제외 통과. 운영 저장소 권한은 별도 관리 필요 |
| S06 High | Services/RecordingService.cs · ErrorDataReceived, Services/DatabaseService.cs · SaveEventLogAsync, LoadRecentEventLogsAsync, FailureReason | 코드 분석. FFmpeg stderr 원문과 DB 예외에 주소·서버 응답이 포함될 수 있었다. 기존 관제 주소 필터만으로 모든 로그 경로를 처리하지 못했다. | stderr의 오류 유무만 한 번 알림. DB 오류는 종류·SQLSTATE, 이벤트 저장·조회에서 주소와 일반 인증 필드 가림. 저장소·자동 보존·삭제·무결성 화면에도 적용 | 대역 stderr 1,500행 원문 미전파, 필드 가림, 재접속 DB 로그 확인. 과거 DB 원문은 변경하지 않음 |
| S07 High | CameraManagementWindow.xaml.cs · UpdateButton_Click, DeleteButton_Click | 코드 분석. 녹화 중 원래 ID를 삭제하거나 변경하면 선택 정지 대상이 사라진다. 느린 DB 작업 중 선택 변경 시 다른 카메라에 갱신될 수 있다. | 등록·수정·삭제 중 다른 조작과 닫기를 막고 저장 대상 객체를 고정. 녹화 시작부터 정리까지 ID·주소 변경과 삭제 차단. 이름과 그룹 변경은 유지 | 빌드 및 XAML 확인. 실제 대화상자 조작은 사용자 시험 대기 |
| S08 Medium | Services/RecordingService.cs · ProcessSegmentListAsync | 코드 분석. 매초 누적 CSV를 처음부터 파싱하고 처리 경로를 계속 저장했다. 쓰는 중인 마지막 행도 처리할 수 있었다. | 완료된 줄까지 UTF-8 바이트 위치를 기억하고 다음 추가분만 읽음. 목록 축소 시 중단 및 오류 표시. 세션마다 위치 초기화 | 대역 CSV와 정상 종료 시 마지막 검사 통과. 대규모 장시간 부하는 미측정 |
| S09 Medium | Services/RecordingIntegrityService.cs · Scan | 코드 분석. ERROR, INTERRUPTED, RECORDING이 모두 건너뛰어져 비정상 종료 후 점검 대상이 보이지 않았다. | 원본 상태를 표시해 확인 요청. 상태 변경·자동 삭제 없음 | 세 상태 모두 경고로 집계. 삭제 복구 회귀 통과 |
| S10 Medium | MainWindow.xaml.cs · MainWindow_Closing, AddLog, ReleaseResourcesAsync | 코드 분석. 일반 로그 쓰기를 기다리지 않고 DB를 해제하고 마지막 녹화 종료 로그가 누락될 수 있었다. | 녹화 종료를 엔진 해제보다 앞서 요청. 종료 로그 및 저장 작업 대기 후 구독 해제와 공유 풀 반환 | 메인 창 종료, 재생 로딩 중 종료, 재접속 종료 로그 검사 통과 |
| S11 Medium | Services/DatabaseService.cs · 생성자, CheckConnectionAsync | 코드 분석. 환경변수에서 연결 또는 명령 제한을 0으로 설정하면 종료 시 DB 대기가 길어질 수 있었다. | 0인 경우에만 연결 15초, 명령 30초 사용. 별도 진단 SELECT 1은 3초 취소 요청 | 격리 서버를 중지하고 재기동한 뒤 같은 DatabaseService로 재연결 확인. 네트워크 단절 시 실제 소요 시간 상한을 보증하지 않음 |

## 소유권과 동시성 점검

- App.xaml과 App.xaml.cs는 MainWindow를 시작한다. 전역 예외를 무조건 처리하는 코드는 추가하지 않았다. 이벤트 진입점 밖의 작업은 Task로 기다리거나 개별 실패를 기록한다.
- MainWindow가 공유 LibVLC와 NpgsqlDataSource를 감싼 DatabaseService를 소유한다. CameraStreamSession은 관제 플레이어와 VideoView 연결을 맡는다. 연결 세대와 작업 순서, 플레이어 접근 세마포어, CameraPlayerMonitor의 구독 해제와 Media 참조 해제를 확인했다. Watchdog 통계와 재접속의 횟수·동시성·취소 정책은 유지했다.
- RecordingWindow는 재생 전용 플레이어와 DispatcherTimer를 소유한다. 검색 전 기존 결과를 비우고 검색 세대와 취소 토큰을 확인한다. MasterPlaybackClock은 단조 시간을 사용한다. MultiChannelPlaybackService와 PlaybackChannel은 최신 요청을 선택하고 이전 파일을 정지한 뒤 핸들을 놓는다. 종료 시 검색·채널 작업과 로그를 기다리고 VideoView를 분리한다. 네이티브 Stop이 지연되면 안전한 종료도 지연된다.
- StorageWindow는 닫을 때 구독을 제거한다. StorageManagementService의 파일 집계는 백그라운드에서 실행하고 접근 실패를 구분한다. StorageMonitoringService와 AutomaticRetentionService는 메인 창이 관리한다. 저장소와 자동 보존 정책을 진단 서비스가 실행하거나 변경하지 않는다.
- 수동·자동 삭제는 RecordingDeletionService의 동일 배치 세마포어와 세션 접두사 예약을 사용한다. 재생은 로딩 전부터 FileShare.Read 핸들을 잡는다. 정책·DB 상태·중복 참조와 실제 파일의 식별자·크기·경로를 재검증한다. RecordingFileGuard는 로컬 NTFS, 상위 디렉터리 핸들, 연결 지점·하드링크 등을 검사한다. DB 조회에 실패하면 삭제를 승인하지 않는다. 파일 삭제와 DB 커밋은 원자적이지 않다. DELETING 또는 DELETE_FAILED는 시작 시 원본과 부재를 재검사하고, 증거가 부족하면 그대로 점검 대상으로 둔다. 시작 시 파일을 삭제하지 않는다.
- RECORDING, COMPLETED, ERROR, INTERRUPTED, DELETING, DELETED, DELETE_FAILED가 기존 상태다. 실제 녹화는 세그먼트 목록을 받은 뒤 등록하므로 앱 강제 종료 시 행 자체가 없을 수 있다. 크기 검사와 재생 가능성은 별개다. 기존 COMPLETED 파일을 일괄 재판정하지 않았다.
- DB 작업은 기존 데이터 소스와 매개변수 SQL, await using으로 명령·연결·리더를 관리한다. 재생과 삭제의 DB 재검사는 유지했다. 스키마와 인덱스 변경 없음. 추적 중인 소스·설정의 패턴 검사에서 하드코딩한 DB 비밀번호나 사용자 인증정보가 포함된 RTSP 주소를 발견하지 못했다. Git 이력 전체나 운영 환경에 대한 비밀정보 검사는 아니다.
- FFmpeg는 셸을 거치지 않고 ArgumentList로 실행한다. stdout은 파이프로 연결하지 않으며 stderr는 계속 읽는다. 검사 프로세스는 두 출력을 동시에 읽는다. 로컬 프로세스 명령줄과 카메라 DB에는 입력 주소가 존재할 수 있으므로 OS와 DB 읽기 권한을 제한한다. 이름 기반 일괄 종료, 주기적 강제 GC, 신규 패키지, 녹화 자동 재시작은 추가하지 않았다.

## 진단 사용법

관제 창 왼쪽 아래 **시스템 진단**을 연다. 창을 닫아도 서비스는 앱 종료까지 측정한다. 즉시 한 번, 이후 기본 5초마다 순차 측정한다. 최근 720개는 통상 약 한 시간이며 종료 시 메모리에서 사라진다. **CSV 내보내기**는 선택한 새 파일에 UTF-8 BOM으로 현재 이력의 복사본을 쓴다. 기존 파일은 덮어쓰지 않는다. 경로, 주소, DB 연결 문자열과 로그 원문은 수집하지 않는다.

- CPU는 두 표본의 TotalProcessorTime 차이를 Stopwatch 실측 경과 시간과 Environment.ProcessorCount로 나눈 백분율이다. 첫 표본과 계산할 수 없는 값은 UNKNOWN이다. 실행 시간은 프로세스 시작 시각 기준이다.
- Working Set은 물리 메모리 상주량, Private는 프로세스 전용 메모리다. 관리 힙은 GC.GetTotalMemory(false) 추정값이며 GC 힙 크기는 마지막 GC 기준이다. 첫 GC 전에는 GC 힙이 UNKNOWN이다. Private에서 관리 힙을 빼도 네이티브 할당량을 정확하게 구할 수 없다. GC 세대별 누계와 메모리 상승만으로 누수를 판정하지 않는다.
- 관제 플레이어 수에는 연결하지 않은 타일도 포함된다. 재생 플레이어는 열려 있는 재생 창의 소유 개수 합계다. 파일 보호는 실제 획득한 채널별 핸들 수다. 같은 파일의 서로 다른 핸들도 센다. ONLINE은 Watchdog의 관측값이며 재접속은 RECONNECTING과 VERIFYING 합계다.
- 녹화 실행 카메라는 소유 녹화 프로세스가 살아 있는 카메라다. 카메라당 하나이므로 현재 두 수치는 같다. 송출용 FFmpeg와 짧은 ffprobe 검사는 제외한다. 프로세스 생존, 프레임 수신, MP4 검증 성공과 DB 등록은 각각 다르다.
- DB 상태는 해당 시점의 SELECT 1 결과다. 접속 구성이 없으면 UNKNOWN이다. ONLINE은 초기화·스키마·쓰기 권한·개별 쿼리 성공을 보증하지 않는다. 시작 시 초기화 전체가 실패했다면 복구 후 앱을 다시 열어 확인한다. DB 장애 동안 이벤트는 화면에만 남을 수 있다.

## 검증 기록

변경 전 Debug 빌드 경고·오류 0건. 보존 공통 38, 재생 24, 채널 보호 4, Watchdog·재접속 68, 격리 자동 보존 DB 14로 중복 실행을 제외한 148개 검사 통과.

변경 후 Debug와 Release 빌드 경고·오류 0건. 샌드박스에서 NuGet 복원 NU1301이 발생해 허용 환경에서 다시 빌드했다. 패키지 취약점 감사는 끈 빌드다. 다음 수치는 같은 공통 테스트의 중복 실행을 제외한 검사 항목 수다.

| 검사 | 통과 | 실행 방법 또는 범위 |
|---|---:|---|
| 보존·재생 공통 및 채널 보호 | 66 | Tests/AutomaticRetentionTests.csproj --playback-guards |
| Watchdog 및 재접속 | 68 | WatchdogTests/WatchdogTests.csproj |
| 신규 안정성 | 31 | Tests/AutomaticRetentionTests.csproj --stability |
| 자동 보존·등록·조회 DB | 20 | Tests/AutomaticRetentionTests.csproj --isolated-db |
| PostgreSQL 중단·재시작 | 2 | 동일 테스트 앱 --observe-db-restart. 최초 스크립트의 종료 코드 판독 오류 후 재검증하여 0 확인 |
| 수동 삭제 / 저장소 감시 | 40 / 44 | obj/SafeDeletionTests 및 obj/StorageMonitoringTests, 격리 DB와 임시 파일 |
| 다중 재생 / Watchdog / 재접속 WPF | 29 / 12 / 12 | obj/PlaybackUI, obj/WatchdogUI, obj/ReconnectUI. 임시 MP4 및 미수신 입력 |
| 진단 WPF | 4 | obj/DiagnosticsCheck. 기본 주기 두 표본, 첫 CPU, 창 10회 생성·배치·닫기 후 구독 해제, 메인 창 종료 |
| 합계 | 328 | 개별 단언 기준. 실사용 장시간 성능 시험은 별도 |

프로젝트 디렉터리에서 실행하는 일반 검사 명령은 다음과 같다.

~~~powershell
dotnet build VideoMonitor.csproj -p:NuGetAudit=false
dotnet run --project Tests/AutomaticRetentionTests.csproj -- --playback-guards
dotnet run --project WatchdogTests/WatchdogTests.csproj
dotnet run --project Tests/AutomaticRetentionTests.csproj -- --stability
dotnet build VideoMonitor.csproj -c Release -p:NuGetAudit=false
~~~

안정성 검사는 FFmpeg와 같은 폴더의 ffprobe.exe가 필요하다. 기본 경로나 VIDEOMONITOR_FFMPEG를 사용한다. 자체 임시 폴더에서 합성 MP4와 별도 자식 프로세스를 사용한다. 실제 FFmpeg 입력 단절은 시험용 루프백 TCP 연결을 끊어 확인했다. 정상 RTSP 녹화 중의 스트림 유실은 별도 시험이다.

DB 검사는 이 작업 공간에 있던 전용 PostgreSQL 18 클러스터에서만 수행했다. 127.0.0.1 포트 57984에서 SHOW data_directory가 obj/SafeDeletionTests/pg와 일치해야 한다. DB 검사는 전용 서버 기동 후 --isolated-db로, 복구 관찰은 --observe-db-restart에서 DB READY를 확인하고 해당 전용 서버만 중지 및 재기동하여 확인한다. 실행이 끝나면 테스트 서버를 종료한다. 운영 서버에서 장애를 만들지 않는다. Tests, WatchdogTests, obj 및 PROJECT_STATUS.md는 기존 .gitignore에 포함된다. obj 도구와 클러스터는 로컬 전용이다.

## 사용자 통합 시험

1. 전용 Windows 계정과 폐기 가능한 PostgreSQL DB, 비어 있는 로컬 NTFS 디렉터리, 전용 시험 스트림을 준비한다. 해당 프로세스의 VIDEOMONITOR_DB, VIDEOMONITOR_RECORDINGS, VIDEOMONITOR_FFMPEG 설정을 확인한다. 시험용 경로를 다른 인스턴스와 공유하지 않는다. 자동 보존이 꺼져 있는지 확인한다.
2. Release 앱을 열어 진단 창의 CPU 첫 값, 다음 표본, DB 확인 시각, 서비스 상태와 유휴 플레이어 수를 기록한다. 빈 타일과 ONLINE을 구분한다. CSV를 새 이름으로 저장해 시간순·단위·UNKNOWN을 확인한다.
3. 시험 카메라 4개 연결과 해제를 10회 반복한다. 송출을 일시 중단하고 복구하여 일시적 버퍼링, 장애, 재접속, 안정화, 수동 해제 후 재시작 금지를 확인한다. 외부 송출 프로세스를 종료하지 않는다.
4. 2~4대에서 30초보다 길게 녹화한다. 개별 종료·즉시 수동 재시작 및 전체 종료를 반복한다. 녹화 중 ID·주소 수정 및 삭제 차단, 다른 카메라의 독립 동작, 마지막 파일 검색과 실제 재생을 확인한다. 녹화 중 시험 입력을 차단해 FFmpeg가 실제로 종료되면 REC도 꺼지고 수동 재녹화가 가능한지 본다. 실시간 화면 복구로 녹화가 다시 시작되면 안 된다.
5. 격리 DB에서만 연결을 일시 중단한다. 검색 실패 시 이전 결과가 남지 않는지, 종료 시 저장 실패와 유실 가능성이 표시되는지, DB 오류 상태에서 삭제가 진행되지 않는지 확인한다. 복구 후 새 검색 및 진단을 확인한다. 미등록 의심 파일은 쓰기 종료 후 2분 이상 기다린 뒤 무결성 검사로 확인한다. 임의로 정상 처리하지 않는다.
6. 쓰기 불가 시험 폴더와 한정된 테스트 볼륨 또는 테스트 대역으로 접근 거부·공간 부족을 확인한다. 시스템 드라이브를 채우지 않는다. 비어 있거나 손상된 복사본이 정상 검색에 나오지 않는지 확인한다. 실제 운영 파일은 사용하지 않는다.
7. 시간 표시가 같은 시험 영상으로 단일·4채널 재생, 연속 전환, 슬라이더·타임라인 연속 탐색, 공백, 배속, 일시정지를 확인한다. 로딩·재생 중 모든 핸들의 보호와 정지 후 해제를 점검한다. 삭제 검사는 전용 복사본에서만 한다. 저장소·재생·진단 창을 반복해서 열고 닫는다.
8. 관제·녹화·재생을 함께 실행하고 유휴, 부하, 종료 후 유휴 구간을 같은 조건에서 반복한다. 한 시간 이상 시험 시 이력이 밀리기 전에 CSV를 나눠 저장한다. 같은 부하에서 핸들·스레드·플레이어가 기준선으로 돌아오는지 확인한다. 반복 상승이 지속되면 별도 프로파일러로 관리 객체 참조와 네이티브 할당을 분리 조사한다.
9. 재생 로딩, 재접속 대기, 녹화 중 각각 앱을 정상 종료한다. VMS가 생성한 PID만 종료됐는지, 외부 송출이 계속되는지 확인한다. 다시 열어 오류·미등록 파일 및 삭제 복구 상태를 확인한다. 비정상 앱 종료나 OS 강제 종료 후 고아 프로세스 부재는 보증하지 않는다.

## 남은 과제

RTSP 장애 후 녹화 복구, 누락 구간 복원, 파일 병합은 제공하지 않는다. 향후 별도 구현 시 사용자의 녹화 의도, 저장소·DB 상태, 이전 PID 종료와 마지막 세그먼트 정합성을 확인한 뒤 카메라별 제한된 재시도와 새 세션으로 분리한다. 네이티브 호출 지연, OS의 프로세스 종료 거부, 물리 디스크 고갈, 실제 화면과 장시간 자원 사용은 추가 검증이 필요하다.
