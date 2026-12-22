# 17.6-A 데이터 안전성 및 녹화 정합성

2026-12-23 · `fix/data-safety-consistency` · 기준 HEAD `180bc95`

## 2026-12-23 후속 검증 · A11 원본 격리 DB 시험

**수정한 원본 프로젝트에서 83개 단언이 두 차례 모두 통과했다.** SafetyTests 59개도 모두 통과했다. 반복 실행을 한 번만 세면 총 142개다. 이번 변경은 `Tests/IsolatedDatabase.cs`와 이 보고서에 한정했다. 아래 최초 판정과 실행 기록에는 수정 전 실패와 당시 호환 사본 결과를 그대로 남겼다.

### 실패 원인과 기대값 수정

- 수정 전 원본을 다시 빌드해 공통 62개와 DB 7개 통과 후 기존 86행의 `재실행 설정 유지` 실패를 재현했다. 공간 정책을 저장하면 `DatabaseService.SaveRetentionPolicyAsync`가 볼륨 ID와 사용자 총량을 `Volume`에 기록한다. 기존 기대값은 `UpdatedAt`만 반영했다. 또한 저장할 때는 호스트의 실제 볼륨을 조회하고 실행할 때는 10 GiB 대역을 사용해 두 단계의 검증 기준이 달랐다.
- `Tests/IsolatedDatabase.cs` 57~68, 95~109행에서 저장·재개방·감시·실행이 같은 10 GiB 대역을 쓰도록 했다. 재개방 시 `UpdatedAt`과 예상 `StorageVolume("test-volume", 10 GiB)`을 포함한 정책 전체를 비교한다. 11 GiB 목표 저장이 거절되고 기존 정책·버전·볼륨·승인이 유지되는지 확인하는 단언 한 개를 추가했다.
- 같은 파일 130~149, 174~184행에서 복구 전 차단과 배치 실행 실패를 구분했다. 결과 커밋 실패 시 오류와 복구 필요 상태를 확인한다. 다음 요청은 `BeginAutomatic`에서 차단되므로 종료 전 상태의 `ERROR`, 복구 미완료 사유, 직전 `LastResult` 객체 유지와 후속 파일 보존을 확인한다. 복구 뒤에도 후속 파일이 남고 `DELETED`가 정확히 두 건인지 검사한다. 일반 실행은 계속 새 결과를 기다린다. 기존 DB 단언 20개를 유지했으며 제품의 안전 조건은 변경하지 않았다.

### 실행 결과

| 실행 명령 | 종료 코드 | 결과 |
|---|---:|---|
| `dotnet build Tests/AutomaticRetentionTests.csproj -p:NuGetAudit=false -v:q` | 0 | 수정 전후 모두 경고 0, 오류 0. 수정 후 MSBuild 서버 연결 시간 초과로 프로세스 내 빌드가 완료됨 |
| `dotnet build VideoMonitor.csproj -p:NuGetAudit=false -v:q` | 0 | Debug 경고 0, 오류 0 |
| `dotnet build SafetyTests/SafetyTests.csproj -p:NuGetAudit=false -v:q` | 0 | 경고 0, 오류 0 |
| `dotnet Tests/bin/Debug/net10.0-windows/AutomaticRetentionTests.dll --isolated-db` | 수정 전 1, 수정 후 0·0 | 수정 전 정책 비교 실패. 수정 후 각 실행에서 자동 보존 38개, 재생 24개, DB 21개 통과 |
| `powershell.exe -NoProfile -ExecutionPolicy Bypass -File SafetyTests/Run.ps1` | 0 | 기존 T1~59 전부 통과. 공간 정책·삭제 중단·녹화 복구·무결성 검사에서 회귀 미관찰 |

원본 시험은 PostgreSQL 18 전용 클러스터 `obj/SafeDeletionTests/pg`를 127.0.0.1:57984에서 매회 기동하고, SafetyTests는 새 임시 클러스터를 127.0.0.1:57986에서 기동했다. 두 시험 모두 `SHOW data_directory` 결과를 대조한 뒤 새 스키마와 임시 파일을 사용했다. 매 실행 후 서버 종료를 확인했다. 운영 DB와 실제 녹화본은 사용하지 않았다. 이번 후속 검증은 자동 시험에 한정하며 기존 수동 검증 대기 항목은 유지한다.

## 최초 검증 당시 판정

**판정**  구현과 격리 검증을 마쳤다. 실제 WPF 조작 및 장시간 미디어 운용은 사용자 검증 대기다. 기존 격리 DB 시험 원본은 새 볼륨 정보에 대한 비교에서 실패했다. 아래에 수정하지 않은 원본 결과와 시험 사본 결과를 분리했다.

## 작업 경계와 사전 확인

- 지시 파일 전체 8개 섹션, A01~A12 12개, 마지막 섹션 `8. 산출물 및 최종 보고`, 끝 문자열 `VMS-FIX-A-END`를 확인했다. AGENTS, 진행 현황, 안정성 감사와 요구사항 감사, 현재 소스와 시험을 대조했다.
- `git rev-parse --show-toplevel` 결과는 `C:/Users/tyler/source/repos/VideoMonitorPortfolio/VideoMonitor`다. `git branch --show-current`, `git status --short -uall`, `git diff`, `git diff --cached`로 시작 시점을 확인했다. 추적 파일 변경은 사용자 .gitignore 하나였고 스테이징은 비어 있었다. Tests 5개, WatchdogTests 3개, docs/screenshots 7개가 미추적 상태였다. 과거 PROJECT_STATUS의 두 테스트 폴더가 Git 제외 대상이라는 설명과 현재 상태가 달랐다.
- 감사의 6개 대상에서 지적한 동작은 수정 전 코드와 일치했다. 감시 서비스에는 총량 검사가 이미 있었고 수동 저장·미리보기·실행에 빈틈이 있었다. 실제 녹화는 CSV를 받은 뒤 등록한다. 시작 시 기존 복구는 삭제 전용이었다. 기존 감사 파일 두 개는 그대로 두었다.
- DB 스키마, 패키지 종류·버전, 운영 데이터, 기존 설정, 실제 녹화본, 스크린샷을 변경하지 않았다. 스키마 초기화와 시험 장애 주입은 격리 PostgreSQL 전용이었다. 외부 프로세스 종료, 디스크 고갈, 커밋·푸시·브랜치 변경을 하지 않았다.

## 요구사항 추적표

줄 번호는 수정 후 파일의 시작점 또는 관련 구간이다. 서비스는 `Services/`, 모델은 `Models/`, 창은 프로젝트 루트에 있다. T 번호는 새 `SafetyTests/Program.cs`의 실행 순서다.

| ID · 감사 | 상태 | 파일과 메서드 | 수정 전 → 수정 후 | 근거와 남은 위험 |
|---|---|---|---|---|
| A01 · 전체 | 조사·일부 사전 재현 | MainWindow.xaml.cs 696~778, RecordingRetentionWindow.xaml.cs 132·178·227, RecordingManager.cs CreateRecordingService 145, RecordingService.cs ProcessSegmentListAsync 348 | 정책·파일 보호·CSV·복구 순서 추적 → 공통 검증 위치 결정 | 사전 실행에서 101 GiB 후보 3개, 첫 선점 오류 뒤 다음 파일 1개 소실. 녹화 유실은 사전 코드 분석, 수정 후 장애 주입 |
| A02 · S10-01, S11-05 | 구현 | RecordingRetentionPolicy.cs SpaceError 21·Validate 42, StorageManagementService.cs Measure 29·GetDiskInfo 53, DatabaseService.cs Load/SaveRetentionPolicyAsync 537·573, StorageMonitoringService.cs Evaluate 106 | 양수·범위만 확인 → 실제 볼륨·사용자 총량 재확인, 오류 시 저장 거절 | T3, T13~24. 실제 할당량·착탈 변경은 대역 |
| A03 · S11-05 | 구현 | RecordingRetentionService.cs Scan 23·SelectCandidates 105, RecordingDeletionService.cs DeleteAsync 42·CurrentReason 145·최종 검사 209~258, AutomaticRetentionService.cs ReadDisk 158·ExecuteAsync 245 | 여유만 비교 → 승인 범위 안에서 목표 달성·측정 오류 시 공간 삭제 중단, 만료 재판정, 미달 표시 | T18~35. 다른 프로세스가 최종 측정 뒤 용량을 변경할 수 있음 |
| A04 · S11-04, S17-04 | 구현 | RecordingDeletionResult.cs MustStop 8·Add 27, RecordingDeletionService.cs 42~115, AutomaticRetentionService.cs 312~317, RecordingRetentionWindow.xaml.cs 253~273 | 수동 배치 계속 → 실패 공통 판정, 미처리·성공 분리, 중단 사유와 복구 안내 | T2~12. 응답 유실은 실제 선커밋 직후 예외 대역 |
| A05 · S11-04, S17-04 | 구현·보호 유지 | RecordingDeletionService.cs TryBegin 21·BeginAutomatic 23·DeleteOneAsync 134·RecoverAsync 331·RecoverOneAsync 365, RecordingFileGuard.cs Verify 81·DeleteVerified 88 | 자동만 이전 오류 차단 → 양쪽 모두 미복구 이력과 복구 완료 여부 확인 | T5~12, T29~35. DB와 파일 사이 원자성 없음 |
| A06 · S04-02 | 구현 | RecordingService.cs 348~439, RecordingJournal.cs Save 68·Read 89·Confirm 115, RecordingManager.cs 145~179, MainWindow.xaml.cs SaveRecordingSegmentAsync 955 | DB 시도 전 오프셋 전진 → 보류 확정 뒤 전진, 양의 등록 ID 확인 뒤 해제 | T36~40, T44~45, T58~59. 저장 불가 시 CSV 수동 확인 필요 |
| A07 · S04-02, S17-04 | 구현 | RecordingJournal.cs RunAsync 127·ReplayAsync 163·AuditListsAsync 199·ListedFiles 213, DatabaseService.cs InsertRecordingAsync 659·SearchRecordingsAsync 729, RecordingService.cs VerifyVideoAsync 310 | 등록 재처리 없음 → 원본·저장 범위 검증과 기존 일치 재등록, 이전 RECORDING 대조 | T42~56. 실제 OS 강제 종료는 미시험 |
| A08 · S04-02, S17-04 | 구현 | MainWindow.xaml.cs 764~783·1054~1070, RecordingJournal.cs Snapshot 44·Pending 57, RecordingRetentionService.cs 65~85, RecordingDeletionService.cs 174·231 | 세션 해제 후 등록 대기 보호 공백 → 미리보기 및 최종 삭제에서 보류 제외, 연결 복구 알림과 종료 취소 | T38, T44~47, T57. 대규모 적체·사용자 간 동시 운용은 미측정 |
| A09 · S09-01 | 구현 | RecordingService.cs SessionSnapshot 27, RecordingIntegrityService.cs CheckAsync 12·Scan 61·CheckUnregistered 182, RecordingIntegrityItem.cs 7~21, RecordingIntegrityResult.cs Add 12, RecordingIntegrityWindow.xaml 36~55 및 .xaml.cs RunCheck 21·UpdateResults 77 | 2분 경과 후 미등록, RECORDING 일괄 오류 → 세션과 보류 구분, 검사 전후 대조 | T39~43, T46~47. 크기 비교는 영상 디코딩 검사가 아님 |
| A10 · 전체 | 자동화 | SafetyTests/Program.cs 30~203·204~345, Run.ps1 1~24, SafetyTests.csproj, VideoMonitor.csproj 12 | 재현용 시험 부재 → 독립 실행 프로젝트, 앱 컴파일 대상에서 분리 | T1~59. 시험 서버와 입력 대역 구분은 아래 참조 |
| A11 · 전체 | 빌드 성공·회귀 예외 명시 | 아래 실행표, Tests/IsolatedDatabase.cs 84~87 | 기존 시험 유지 → 원본과 호환 시험 사본 비교 | 원본 DB 시험 실패. 기본 Release 출력 잠금. 별도 Release 출력 성공 |
| A12 · 전체 | 기록 완료 | docs/REQUIREMENTS_FIX_A.md, PROJECT_STATUS.md 상단 | 구현·검증 결과, 작업 경계와 수동 절차 기록 | PROJECT_STATUS.md는 기존 Git 제외 파일 |

## 저장과 복구 동작

### 공간·기간 및 삭제

1. 설정 창의 정수 1 GiB는 1,073,741,824바이트다. DB의 기존 `minimum_gb`와 자동 한도 계산은 유지한다. RecordingRetentionWindow.xaml, StorageWindow.xaml.cs의 FormatBytes, StorageMonitoringResult.cs의 Capacity가 이진 단위를 표시한다. StorageInfo.cs에 볼륨 ID, RecordingRetentionResult.cs에 공간 차단 사유를 추가했다.
2. Windows의 GetVolumePathName, GetDiskFreeSpaceEx로 녹화 경로에 대해 호출자가 사용 가능한 총량과 여유를 읽는다. GetVolumeNameForVolumeMountPoint로 볼륨 GUID를 확인한다. 활성 정책 저장 시 DB 작업 전과 로컬 파일 교체 전에 검사한다. 설정은 기존 `%LOCALAPPDATA%\VideoMonitor\retention-<범위 해시>.json`에 DB 버전과 함께 저장한다. 활성 공간 정책은 자동 기능을 끈 경우도 기록한다. DB와 로컬 설정이 동시에 커밋된다는 보장은 없다. 버전이 다르면 기존 자동 승인을 사용하지 않는다.
3. 이전 설정에 볼륨 정보가 없거나 볼륨·할당량이 달라졌으면 공간분을 차단한다. 경로와 용량을 확인하고 다시 저장해야 한다. 입력값과 저장값이 일치한 새 미리보기만 수동 삭제할 수 있다. 미저장 입력 미리보기는 현재 볼륨의 유효성을 검사한다. 설정 자체를 임의로 끄지 않는다.
4. 수동 배치의 공간 목표가 충족되거나 측정에 실패하면 공간 전용 파일을 건너뛴다. BOTH는 원래 승인된 만료 조건을 종료 시각으로 다시 확인한다. 공간 조건이 해제되면 EXPIRED로 기록한다. 자동 경로는 기존의 별도 승인, 시작 대기, 최근 감시 결과와 현재 정책·볼륨 일치, CRITICAL 이중 확인, 재시도 주기와 개수·바이트 상한을 적용한다. 감시 ERROR이면 기존처럼 자동 배치 전체를 차단한다. 선택 범위가 부족해도 파일을 더 고르지 않는다.
5. 공유 배치 게이트 → 세션 예약·재생 핸들·중복 참조·보류 확인 → NTFS 상위 경로와 파일 식별 확인 → DB 선점 DELETING 커밋 → 정책·이력 잠금 및 최종 확인 → 검증한 핸들로 삭제·부재 확인 → DELETED 커밋 순서다. 파일을 시작한 뒤에는 종료 토큰으로 필수 결과 기록을 취소하지 않는다.
6. 재생·정책 변경 등 안전한 SKIPPED는 계속한다. DB 선점 충돌·응답 불명·최종 갱신 실패와 FAILED 또는 RECOVERY_REQUIRED는 중단한다. 남은 수동 선택은 NOT_PROCESSED로 표시하고 성공 건수·바이트에서 뺀다. 배치 해제 후에도 복구 확인 전까지 새 삭제를 막는다. 앱 재시작 시 DELETING/DELETE_FAILED에 대해 원본 일치 시 COMPLETED, 부재 확정 시 DELETED, 불명확하면 점검 상태를 유지한다. 복구는 영상을 삭제하지 않는다.

### 녹화 등록과 무결성

- 보류 위치는 `<VIDEOMONITOR_RECORDINGS>\.registration\<세션ID>_yyyyMMdd_HHmmss.mp4.json`이다. MP4와 CSV는 원래의 카메라별 연·월·일 폴더에 남는다. 기존 녹화 루트의 ACL을 상속하므로 앱 계정과 관리자만 쓰도록 제한한다. 이 폴더에는 신뢰하지 않는 사용자의 쓰기를 허용하지 않는다.
- JSON의 Entry에는 재처리 GUID, DB 대상·사용자·검색 경로·루트 범위 해시, 원본 볼륨·파일 ID·시각으로 구성된 Stamp, Row가 있다. Row에는 카메라 ID, 정규 경로, CSV와 파일 이름으로 검증한 시작·종료 시각 및 길이, 크기, COMPLETED 또는 ERROR와 고정 오류 설명이 들어간다. 접속 문자열과 RTSP 주소는 넣지 않는다. SHA-256 체크섬은 우발적 손상 감지용이다. 관리자가 악의적으로 바꾼 내용을 인증하지는 못한다.
- 녹화 서비스는 개행까지 기록된 현재 세션 CSV 행만 처리한다. 쓰기·삭제를 막는 읽기 핸들을 유지하고 ffprobe로 첫 영상의 길이·패킷·오류를 검사한다. 새 임시 파일에 쓰고 Flush(true) 후 같은 폴더에서 덮어쓰기 없는 이름 변경으로 확정한다. 프로세스 내 파일 조작은 잠금으로 직렬화한다. 확정 뒤 오프셋을 전진하고 DB 등록을 최대 두 번 시도한다. 응답이 없으면 보류를 유지한다. 파일 검사·보류 저장이 두 번 실패하면 해당 세션의 등록 처리를 멈추고 CSV와 영상을 보존하며 오류를 남긴다. 이후 같은 세션의 미처리 구간도 확인해야 한다.
- 시작 시 기존 삭제 복구를 먼저 시도하고 녹화 관리자 초기화 시 백그라운드에서 CSV·RECORDING 이력 대조와 보류 처리를 시작한다. 등록 실패 또는 진단 DB ERROR → ONLINE 전환을 감지하면 다시 요청한다. 요청은 한 비트로 합치며 시작 직후와 30초 주기에 요청당 최대 두 차례 검사한다. 종료 시 취소하고 DB 해제 전에 작업을 기다린다. 장애 중에는 DB 이벤트 로그가 누락될 수 있다.
- 재처리는 보류 경로·파일명·범위·체크섬·시간·크기·식별자를 확인하고 COMPLETED는 ffprobe를 다시 통과해야 한다. DB의 고유 file_path 및 동일 메타데이터 확인 SQL을 재사용한다. DB가 이미 같은 행을 저장했다면 같은 ID를 받는다. 오류 영상을 완료로 올리지 않는다. 다른 행, 삭제 상태, 없는 카메라, 손상·누락·변경 파일은 덮어쓰지 않는다. CSV만 있거나 .tmp만 남은 경우, 이전 RECORDING은 임의 등록하지 않는다.
- ACTIVE는 현재 세션 접두사가 예약된 녹화로 이상 필터에서 빠진다. PENDING은 영속 보류 또는 CSV 대조가 필요한 항목으로 이상 필터에 포함한다. 근거 없는 RECORDING과 ERROR·INTERRUPTED는 ERROR다. NORMAL은 크기 일치, MISSING은 완료 파일 누락, SIZE_MISMATCH는 크기 차이, EMPTY는 0바이트, ORPHAN은 활성·등록 대기 근거가 없는 안정된 미등록 파일이다. 최근 2분 이내 미등록 파일과 쓰기 충돌은 보류한다. 검사 전후 이력, 보류 목록, 세션, 파일 식별·크기를 대조해 변경 항목은 다음 검사로 미룬다. 검사는 DB와 파일을 수정하지 않는다.

## 실행 기록

프로젝트 루트에서 실행했다. 새 시험에는 기존 버전의 Npgsql만 사용한다. Windows, .NET 10 Windows 대상 빌드 도구, PostgreSQL 18, 같은 폴더의 FFmpeg·ffprobe가 필요하다. 테스트 스크립트는 127.0.0.1의 지정 포트에서 새 클러스터를 시작하고 SHOW data_directory로 임시 폴더와 일치한 뒤 새 스키마에만 쓴다. 임시 암호를 생성하며 서버는 finally에서 종료한다. 시험 증거와 클러스터는 `%TEMP%\VM-FixA-<GUID>`에 남는다. test.pw, 연결 문자열, 민감한 로그는 공유하지 않는다.

| 명령 또는 실행 대상 | 종료 코드 | 경고/오류 또는 확인 건수 |
|---|---:|---|
| `dotnet build VideoMonitor.csproj -p:NuGetAudit=false -v:q` | 0 | Debug 경고 0, 오류 0 |
| `dotnet build VideoMonitor.csproj -c Release -p:NuGetAudit=false -v:q` | 1 | 경고 10, 오류 2. 실행 중인 VideoMonitor가 대상 exe 잠금, MSB3027·MSB3021 |
| 위 Release에 `-o artifacts/FixA-Release`만 추가 | 1 | 샌드박스 NuGet NU1301 오류 2. 허용 환경 재시도 시 기존 WPF 중간 .baml 누락 BG1002 오류 7 |
| `dotnet build VideoMonitor.csproj -c Release -p:NuGetAudit=false -v:q -o artifacts/FixA-Release -p:IntermediateOutputPath=obj/FixA-Release/` | 0 | Release 별도 출력 및 중간 폴더, 경고 0, 오류 0. 실행 중 앱은 그대로 유지 |
| `dotnet build SafetyTests/SafetyTests.csproj -p:NuGetAudit=false -v:q` | 0 | 경고 0, 오류 0 |
| `powershell.exe -NoProfile -ExecutionPolicy Bypass -File SafetyTests/Run.ps1` | 0 | 최종 59개. 별도 PostgreSQL 18, 임시 NTFS 파일, 서버 정상 종료 |
| `dotnet build Tests/AutomaticRetentionTests.csproj -p:NuGetAudit=false -v:q` 및 `dotnet build WatchdogTests/WatchdogTests.csproj -p:NuGetAudit=false -v:q` | 각각 0 | 각 경고 0, 오류 0. 첫 Tests 복원 NU1301 오류 1, 승인된 환경에서 재빌드 |
| `dotnet Tests/bin/Debug/net10.0-windows/AutomaticRetentionTests.dll --playback-guards` | 0 | 66개. 자동 보존 38, 시계·재생 보호 24, 채널 4 |
| 같은 DLL `--stability` | 0 | 31개. 진단, 실제 합성 MP4·절단 파일·루프백 입력 단절 및 자식 프로세스 대역 |
| `dotnet WatchdogTests/bin/Debug/net10.0-windows/WatchdogTests.dll` | 0 | 감시·재접속 68개 |
| 기존 AutomaticRetentionTests.dll `--isolated-db` 원본 | 1 | 공통 62개와 DB 7개 후 IsolatedDatabase.cs 86의 재실행 설정 비교 실패. 신규 Volume 필드 없는 예상값 사용. 이후 DB 단언은 원본 미실행 |
| 격리 호환 사본 Manual, Monitor, Auto | 각각 0 | 최종 40개, 44개, DB 20개. Auto의 공통 62개 재실행은 별도 합산하지 않음 |

- 변경 전 신규 시험의 첫 실행은 종료 1이었다. 100 GiB 대역에서 101 GiB 후보 3개를 출력했고 선점 트리거 예외 후 성공 1건이 발생했다. 수정 뒤에는 후보가 없고 후속 파일 모두 보존된다.
- 새 시험 T1~12는 실제 PostgreSQL 트리거로 선점과 결과 기록을 실패시킨다. 선커밋 응답 유실은 실제 UPDATE 뒤 AfterClaimCommit에서 예외를 주입한다. 복구 시 새 삭제 서비스 인스턴스를 쓴다. T13~31은 용량·볼륨·조회 오류 대역과 실제 정책 저장·삭제, T32~35는 중복·외부 경로와 실제 하드링크·Junction이다.
- T36~59는 합성 영상, 실제 ffprobe, 시험 실행 파일의 FFmpeg 대역, 격리 스키마의 테이블 이름 일시 변경으로 두 번의 SQL 실패를 유발한다. 새 서비스·풀과 동시 재처리, 기존 동일 행 재확인, 손상·변경·누락·삭제 이력·잘못된 카메라와 메타데이터 충돌, 저장 경로 장애, 2분 초과 보류 및 검색을 확인했다. 등록 장애는 명령 실패로 주입했고 네트워크 패킷 유실이나 실제 앱 강제 종료를 실행하지 않았다.
- 초기 시험 개발 중 최상위 Scan 이름 충돌(CS8801·CS1501), nullable 전달(CS8601), pg_ctl 샌드박스 제한 토큰 오류를 각각 함수명 수정, 기본 저널 초기화, 승인된 환경 실행으로 해결했다. 중간 실패에는 앞 시험 행을 합산하던 만료 건수, 자식 프로세스 의존 DLL 누락, 검색의 UTC 시각을 로컬 파일명으로 검증한 시험 입력 문제가 있었다. 대상 ID 제한·의존 파일 복사·로컬 시각 복원 후 다시 통과했다. 공간 근거가 없는 자동 혼합 미리보기에서 기존 35개 뒤 실패하던 문제는 기간 후보만 계산하고 실제 자동 공간 실행 단계에서 오류를 거절하도록 분리했다.
- 사본은 `obj/FixAManual`, `obj/FixAMonitor`, `obj/FixAAuto`에서 각 `dotnet build obj/FixA<이름>/<이름>.csproj -p:NuGetAudit=false -v:q`(각 0, 경고·오류 0), `dotnet obj/FixA<이름>/bin/Debug/net10.0-windows/<이름>.dll --isolated-db`를 실행했다. 기존 시험 전용 `obj/SafeDeletionTests/pg`를 pg_ctl로 127.0.0.1:57984에 시작하고 data_directory 확인 후 매번 별도 스키마에서 실행하고 종료했다. 임의의 실행 중 서버에 연결하지 않는다.
- 사본에서는 수동 복구 선행, 의도한 미복구 장애 뒤 다른 시험을 위한 상태 격리, 실제 총량 이내 목표, 임시 설정 디렉터리, 저장·실행 시 동일한 가상 볼륨과 볼륨 포함 기대값, 배치 진입 전 차단을 반영했다. Monitor 첫 실행은 상태 통지 직후 종료와 마지막 로그 쓰기가 경합해 41개 뒤 실패했다. 사본에서 로그를 최대 1초 기다린 뒤 원래 9개 로그 기대값을 유지해 통과했다. 이 종료 경합은 제품에서 변경하지 않았다. 이 사본들은 추가 비교용이다. 새 시험은 obj에만 존재하는 도구에 의존하지 않는다.
- 두 구성에서 MainWindow, StorageWindow, RecordingRetentionWindow, RecordingIntegrityWindow의 XAML과 .g.cs를 비교했다. 이름 78개와 서로 다른 이벤트 처리기 28개가 모두 연결됐다. WPF 화면은 직접 조작하지 않았다.

## 사용자 검증 절차

### 1. 전용 환경 준비

Windows의 새 PowerShell 창에서 프로젝트 루트를 연다. 시험용 고정 NTFS 경로, 외부 카메라 네트워크가 차단된 환경과 비어 있는 포트를 사용한다. 실행 중인 운영 앱이나 그 설정을 사용하지 않는다. 먼저 위의 별도 Release 빌드, SafetyTests 빌드와 Run.ps1을 실행해 59개 및 server stopped를 확인한다. 아래는 UI 확인을 위한 **별도의 새 시험 클러스터**다. 운영용 셸에서 실행하지 않는다. 자동 시험과 별도로 이 절차의 실제 UI 동작은 미검증이다.

```powershell
$ErrorActionPreference = 'Stop'
$pg = 'C:\Program Files\PostgreSQL\18\bin'
$port = 57987
$base = Join-Path $env:TEMP ('VM-FixA-UI-' + [guid]::NewGuid().ToString('N'))
$data = Join-Path $base 'pg'
$rec = Join-Path $base 'files'
New-Item -ItemType Directory -Path $rec | Out-Null
$pw = Join-Path $base 'test.pw'
$env:PGPASSWORD = [guid]::NewGuid().ToString('N')
[IO.File]::WriteAllText($pw, $env:PGPASSWORD)
& "$pg\initdb.exe" -D $data -U vm_fixa --auth=scram-sha-256 --pwfile=$pw --encoding=UTF8 --locale=C
if ($LASTEXITCODE) { throw 'initdb failed' }
function Start-FixAServer {
    & "$pg\pg_ctl.exe" -D $data -l "$base\test.log" -o "-h 127.0.0.1 -p $port" -w start
    if ($LASTEXITCODE) { throw 'start failed' }
}
function Invoke-FixASql([string]$Sql) {
    & "$pg\psql.exe" -X -h 127.0.0.1 -p $port -U vm_fixa -d postgres -At -v ON_ERROR_STOP=1 -c $Sql
    if ($LASTEXITCODE) { throw 'query failed' }
}
Start-FixAServer
if ([IO.Path]::GetFullPath((Invoke-FixASql 'SHOW data_directory')) -ne $data) { throw 'wrong cluster' }
$env:VIDEOMONITOR_DB = "Host=127.0.0.1;Port=$port;Database=postgres;Username=vm_fixa;Password=$env:PGPASSWORD;Timeout=4;Command Timeout=6"
$env:VIDEOMONITOR_RECORDINGS = $rec
$env:VIDEOMONITOR_FFMPEG = 'C:\VideoMonitor\ffmpeg-9.1-essentials_build\bin\ffmpeg.exe'
$app = (Resolve-Path '.\artifacts\FixA-Release\VideoMonitor.exe').Path
Start-Process -FilePath $app
```

오류가 있으면 앱을 열지 말고 중단한다. 시험 폴더와 DB 디렉터리, 저장소 관리의 경로가 같은 시험 루트 아래인지 확인한다. 새 DB의 기본 카메라는 외부 주소로 연결하지 않는다. **저장소 관리 → 녹화 보존 정책**에서 자동 삭제가 꺼져 있는지 확인한다. 경로와 화면만 캡처하고 암호나 환경변수 전체를 출력하지 않는다.

### 2. 녹화와 보류 복구

1. 시험용 로컬 RTSP 중계 서버가 127.0.0.1:58554에서 준비된 경우에만 다른 시험 창에서 아래 합성 입력을 송출한다. 카메라 관리에서 시험 CAM-01을 같은 로컬 주소로 설정한다. 실제 카메라 정보는 입력하지 않는다.

```powershell
& 'C:\VideoMonitor\ffmpeg-9.1-essentials_build\bin\ffmpeg.exe' -re -f lavfi -i 'testsrc2=size=320x180:rate=10' -an -c:v libx264 -g 10 -f rtsp -rtsp_transport tcp rtsp://127.0.0.1:58554/fixa
```

2. CAM-01 녹화 시작 후 **저장소 관리 → 무결성 검사**에서 ACTIVE와 완료된 구간을 확인한다. 정상 등록 직후에는 해당 보류 파일이 사라져야 한다. 녹화 검색 / 재생에서 시험 날짜의 영상과 일시 정지를 확인한다.
3. 시험 전용 셸에서만 `& "$pg\pg_ctl.exe" -D $data -m fast -w stop`으로 방금 만든 서버를 중단한다. 녹화를 2분 이상 유지하고 정지한다. `Get-ChildItem "$rec\.registration" -Force` 및 `Get-ChildItem $rec -Recurse -Filter 'session_*.csv'`로 양쪽을 확인한다. DB 장애 중에는 DB 검사 화면 대신 이벤트 목록의 보류 ID와 파일 시각을 캡처한다.
4. `Start-FixAServer`로 같은 서버를 기동하고 SHOW data_directory를 다시 대조한다. 진단 ONLINE 후 30초 주기 두 번까지 기다린다. 무결성 검사와 검색을 다시 실행한다. 동일 경로 한 행, 정상 파일의 PENDING 해제, 검색 및 재생을 확인한다. 재시작 시험은 별도 녹화에서 보류 후 앱을 정상 종료하고 서버를 복구한 다음 같은 셸에서 `Start-Process -FilePath $app`으로 연다.
5. 실제 ORPHAN 비교에는 `$시험파일경로 = (Get-ChildItem $rec -Recurse -Filter '*.mp4' | Select-Object -First 1).FullName`으로 시험 MP4 하나를 고른 후 `Copy-Item -LiteralPath $시험파일경로 -Destination "$rec\orphan.mp4"`로 복제하고 2분 넘게 기다린다. CSV와 무관한 복사본은 ORPHAN, 활성은 ACTIVE, 보류 기록 또는 CSV만 남은 파일은 PENDING이어야 한다. 기존 RECORDING의 종료 근거가 없으면 ERROR 또는 보류로 남아야 한다. 이상 항목만 표시와 다시 검사를 확인한다.

```powershell
Invoke-FixASql 'SELECT recording_id,camera_id,file_path,started_at,ended_at,file_size_bytes,status,deletion_reason FROM recordings ORDER BY recording_id'
Invoke-FixASql 'SELECT file_path,count(*) FROM recordings GROUP BY file_path HAVING count(*)>1'
Invoke-FixASql 'SELECT occurred_at,level,message FROM event_logs ORDER BY id DESC LIMIT 30'
```

### 3. 공간 정책 및 수동 중단

1. 녹화를 정지하고 자동 삭제를 계속 꺼 둔다. 시험 총량을 `[IO.DriveInfo]::new([IO.Path]::GetPathRoot($rec)).TotalSize / 1GB`로 확인한다. 사용 가능한 총량보다 큰 정수를 넣어 정책 저장과 삭제 대상 미리보기를 실행한다. 기존 설정 수정 시각·DB 값 불변, 공간 후보 0건, 차단 사유가 기대값이다. `Invoke-FixASql 'SELECT * FROM recording_retention_policy'`로 대조한다. 실제 디스크를 채우지 않는다.
2. 공간 목표와 할당량 변경, 미리보기 후 여유 회복은 SafetyTests의 T13~28로 검증한다. UI에서는 기간과 공간을 모두 끈 상태 및 유효한 값 저장, 입력값 수정 후 이전 선택 무효화, 자동 승인 기본값 아니오를 확인한다. 미만료 파일은 별도 공간 승인 없이 자동 삭제되지 않아야 한다.
3. 아래 명령은 **방금 만든 전용 클러스터의 폐기 가능한 시험 영상 3개 이상**에만 쓴다. 녹화·재생을 정지하고 경로를 다시 확인한다. 만료 시각을 모사하고 선점 예외를 주입한다.

```powershell
if ([IO.Path]::GetFullPath((Invoke-FixASql 'SHOW data_directory')) -ne $data) { throw 'wrong cluster' }
Invoke-FixASql @'
UPDATE recordings SET started_at=started_at-interval '10 days', ended_at=ended_at-interval '10 days'
 WHERE status='COMPLETED' AND camera_id='CAM-01';
CREATE FUNCTION fixa_fail() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
  IF NEW.status='DELETING' THEN RAISE EXCEPTION 'test'; END IF;
  RETURN NEW;
END $$;
CREATE TRIGGER fixa_fail BEFORE UPDATE ON recordings FOR EACH ROW EXECUTE FUNCTION fixa_fail();
'@
Get-ChildItem $rec -Recurse -Filter '*.mp4' | Get-FileHash
```

4. **저장소 관리 → 녹화 보존 정책**에서 기간만 7일로 저장한다. **삭제 대상 미리보기 → 세 건 선택 → 선택 파일 삭제**에서 첫 확인은 아니오로 취소하고, 다시 실행할 때 시험 경로만 확인해 승인한다. 중단 사유·복구 필요, 미처리 2건, 성공 0건·0바이트와 해시 불변을 확인한다. 재시도 시 새 삭제가 막혀야 한다.
5. `Invoke-FixASql 'DROP TRIGGER fixa_fail ON recordings; DROP FUNCTION fixa_fail()'`로 시험 장애만 해제한다. 앱을 정상 종료하고 같은 환경에서 다시 열어 상태와 해시를 대조한다. 최종 갱신 실패와 커밋 응답 유실은 T8~12의 전용 자동 시험으로 확인한다. 추가 삭제가 없어야 한다. 미복구 이력이 있으면 자동 삭제를 끄고 원본과 DB, CSV, 보류 파일을 보존한다. 수동으로 상태를 바꾸거나 보류 파일을 지우지 않는다.
6. 정책 입력·차단, 미리보기, 삭제 결과와 상세 목록, 재시작 전후 무결성·검색, 시험 쿼리 결과·파일 해시·이벤트 시각을 보관한다. 앱을 정상 종료하고 자신이 시작한 합성 송출만 종료한다. `& "$pg\pg_ctl.exe" -D $data -m fast -w stop`으로 시험 서버를 종료하고 시험 셸을 닫는다. 기존 사용자 설정이나 실제 녹화 폴더는 건드리지 않는다.

## 잔여 위험과 종료 확인

- 앱 강제 종료·전원 중단, 실시간 RTSP 장기 운용, 실제 서버 중단을 동반한 WPF 조작, 물리 볼륨 전환, 실제 저장 공간 고갈과 접근권한 변경은 미검증이다. 같은 디스크에 영상과 보류를 저장하므로 디스크 자체가 고장 나면 둘 다 잃을 수 있다. ACL, DB와 녹화 저장소의 별도 백업이 필요하다.
- CSV와 기존 이력의 전체 대조, ffprobe 재검사, 파일별 중복 참조 조회와 잠금 비용은 대량 이력에서 측정하지 않았다. 다중 PC 동시 변경이나 검사 종료 직후 변경은 스냅샷만으로 보장할 수 없다. 동일 크기 손상과 전체 프레임 검증은 별도 과제다.
- 최종 git status, diff, diff --cached, diff --check와 최초 18개 파일의 SHA-256을 대조했다. 기존 사용자 변경 및 감사 원본이 보존됐고 스테이징은 비어 있다. 새 소스와 문서는 커밋하지 않았다.
- 사용자 통합 검증 진행 가능. 종료 전반, 인증정보, 관제 타일, 그룹 CRUD, 재접속, 진단 CSV, 시험 프로젝트 전체 정리는 후속 범위다. 이 작업에서 다음 단계를 시작하지 않는다.
