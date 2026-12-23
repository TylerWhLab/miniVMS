# 17.6-C 카메라 관리 및 관제 개선

2026-12-23 · 자동 검증 결과와 화면 검증 절차

카메라 등록 수와 동시 관제 수를 분리했다. DB에서 읽은 카메라를 최대 네 칸에 배정하며, 다섯 번째 카메라부터는 사용자가 교체 대상을 지정할 수 있다. 타일을 바꾸어도 녹화는 해당 ID로 계속 관리된다. 신규 설치와 마지막 항목 삭제 후에는 빈 상태를 유지한다.

## 1. 기준선과 범위

- 작업 전 `../prompts/17_6_C_camera_management.md` 전체를 읽고 8개 섹션, C01~C12 12개, 마지막 제목 `8. 산출물 및 최종 보고`, 종료 문자열 `VMS-FIX-C-END` 일치를 보고했다.
- 프로젝트 루트는 `VideoMonitorPortfolio/VideoMonitor`이며 브랜치는 `fix/camera-management-monitoring`이다. 시작 HEAD `0081639039507e2c5cbd7171a87b3a78fd62b2bb`에 B 병합 결과(#12)와 A(#11)가 포함되며 main과 일치했다. 시작 시 status, diff, cached에 변경·미추적·충돌 항목이 없었다.
- AGENTS.md, PROJECT_STATUS.md, docs/REQUIREMENTS_AUDIT.md, docs/REQUIREMENTS_FIX_A.md, docs/REQUIREMENTS_FIX_B.md를 앱 코드 및 원본 시험과 대조했다. 아래의 ‘전’은 감사 당시 줄 번호가 아니라 위 HEAD를 기준으로 한다. 결함 재현은 코드 분기 확인과 실제 시험을 구분했다. 수정 전 실제 RTSP 화면 재현은 하지 않았다.
- 운영 DB·실제 녹화·기존 설정·외부 카메라·타 프로세스를 변경하지 않았다. 임시 NTFS, 전용 PostgreSQL, 루프백, 합성 영상과 시험 프로세스만 사용했다. 앱의 테이블·열·FK·저널 형식과 패키지 목록은 그대로다. 자동 커밋·푸시·병합은 수행하지 않았다.

## 2. 요구사항 판정

줄 번호는 설명 대상 메서드의 시작 또는 관련 구간이다. 경로의 M은 MainWindow.xaml.cs, S는 MainWindow.Slots.cs, E는 CameraManagementWindow.xaml.cs, D는 Services/DatabaseService.cs, R은 Services/CameraReconnectService.cs를 뜻한다. 시험 번호는 최종 CameraManagementTests 출력 순서다. ‘충족’은 명시한 구현과 자동 시험 범위에 대한 판정이다. 화면·장치별 미검증 범위는 6절에 별도 표시했다.

| ID | 판정 | 변경 전 → 변경 후 및 근거 |
|---|---|---|
| C01 | 충족 | 사전 일치 확인 및 Git·감사·코드 대조 후 기준선 실행. 1·3·5절에 기록했다. |
| C02 | 충족 | M 전 260,425,581의 고정 ID → M 94,260,293,339,433,1110과 S 14,53,56,144의 실제 카메라 조회 및 명시적 교체. MainWindow.xaml 174–209,368–548. 시험 21,28,31–33,40–43. |
| C03 | 충족 | 기존 창 전용 해제를 슬롯 교체에도 적용했다. S 88,100,144, Services/CameraStreamSession.cs 58,113,140–180 및 M 493,1029에서 이전 세대 무효화·대기·해제를 확인한다. 시험 34,39–43,46–50. |
| C04 | 충족 | M 전 817–832의 네 REC 분기 → M 493,714–818, Models/Camera.cs 39–51, MainWindow.xaml 111–130,268–285. Services/RecordingManager.cs 81–92,110,194,215,228. 시험 35–38,42,44–45 및 stability. |
| C05 | 충족 | E 전 61,151,222,330 → E 141,178,233,305,367,415,423과 M 1056의 선택 복원. D 291,351,389, Services/RecordingJournal.cs 59 및 기존 FK 166. ID 고정, 보류·녹화·이력 보호. 시험 8,14–20,29–30,38,47,53–56과 ShutdownTests. |
| C06 | 충족 | 선택만 가능하던 그룹에 CameraManagementWindow.xaml 49–68, E 60–138, Models/CameraGroup.cs 8–23, D 244–287,405로 생성·조회·이름 변경·빈 그룹 삭제를 추가했다. 시험 3–13,18,51–52. |
| C07 | 충족 | D 전 244–308의 기본 그룹과 예제 재삽입 → D 99–242,405에서 스키마 준비와 빈 그룹 포함 조회만 수행한다. 시험 2,21–27,51–52. |
| C08 | 충족 | R 전 75–95에서 활성 시도를 유지하던 정책 처리 → R 75–117,147,217,298,319–382에서 정책 변경 시 대기 재산정과 진행 작업 반환을 구분한다. CameraReconnectWindow.xaml.cs 27–60, D 85, M 460. 시험 24–26,57–70과 WatchdogTests. |
| C09 | 충족 | Models/CameraHealthResult.cs 20, Models/CameraReconnectState.cs 19, S 26, MainWindow.xaml 257–285에 장애 시작·최근/다음 시도 및 REC 설명을 반영했다. CameraReconnectWindow.xaml의 정책 안내를 수정했다. 시험 29,34,37,42,45 및 B 가림 회귀. |
| C10 | 충족 | CameraManagementTests/CameraManagementTests.csproj, Program.cs 12–174,179–301, PolicyTests.cs 8–끝, Run.ps1 1–52, LegacyFixture.sql. VideoMonitor.csproj 12–14에서 앱 컴파일 제외 및 내부 접근 설정. 독립 시험 70개. |
| C11 | 충족 | 기본 출력 두 구성, 원본 6개 시험과 신규 시험을 실행했다. 공통 62개를 중복 합산하지 않았다. 명령·중간 실패·판정은 5절에 기록했다. |
| C12 | 충족 | 이 문서와 로컬 PROJECT_STATUS.md에 결과와 남은 검증을 반영했다. 원 감사 및 A/B 문서와 기존 시험 소스를 보존했다. |

## 3. 원 감사 항목 대조

| 원 ID | 판정 | 재현 및 확인 결과 |
|---|---|---|
| S01-01 | 충족 | M 전 260–267,590–606에서 다른 ID는 배정되지 않음을 코드로 확인했다. S 53–182에서 ID와 슬롯을 분리했다. STA에서 5대, 중복, 확대 전환, 실패, 이전 세대 콜백을 재현했다. 실제 RTSP 재생은 미검증이다. |
| S02-01 | 충족 | D 전 244–308과 E 전 61–88에서 0대 재삽입과 그룹 편집 부재를 확인했다. D 244–287,405와 E 76에서 기존 키로 그룹을 관리한다. 새 DB, 동시 변경, 마지막 삭제 후 재초기화를 실제 DB에서 확인했다. |
| S04-01 | 충족 | M 전 817–832에서 타일 밖 REC 표시가 없었다. M 493,714에서 현재 소유 상태를 다시 읽었다. 프로세스 대역으로 교체 중 유지와 늦은 통지를, stability에서 실제 FFmpeg 입력 단절 후 회수를 시험했다. |
| S14-03 | 충족 | 전용 표시에는 시작 시각이 없고 로그에는 있었다. Services/CameraWatchdogService.cs 341–397의 시각을 S 26과 트리 장애 툴팁에 표시한다. 시험 34,47에서 실패 표시와 그룹 이동을 확인했다. |
| S15-01 | 충족 | R 전 88에서 ON 변경 시 진행 작업을 취소하지 않았다. 순서 대기 취소 중 새 WAITING이 사라지는 경합도 새 시험에서 재현해 수정했다. 최종 시험 57–70에서 대기·진행·검증, OFF와 종료를 확인했다. |
| S15-02 | 충족 유지 | Models/CameraReconnectPolicy.cs 5–36 기본값 및 지터·상한을 유지했다. R 298에서 세대 발급 시 차감한다. 시험 60–68과 WatchdogTests에서 대기 시간과 동시성·소진을 확인했다. |
| S15-03 | 충족 유지 | CameraStreamSession.cs 58–111,153–180의 직렬화와 R 217의 안정 판정을 유지한다. 시험 39–41,46,57–59에서 지연 작업과 8초·10초 경계를 확인했다. |
| S15-04 | 충족 유지 | R 147,217,319와 Models/CameraReconnectState.cs 19–40에서 종료·시각·상태·오류 가림을 확인했다. WatchdogTests와 ShutdownTests로 회귀 검증했다. 실제 전용 송출 복구 시간 측정은 미검증이다. |

## 4. 동작과 안전 조건

### 관제와 녹화

- 화면 네 개는 창이 소유한다. 처음에는 camera_id를 OrdinalIgnoreCase로 정렬해 최대 네 대를 배정한다. 그룹 이동·이름 편집은 기존 배정을 유지한다. 빈 자리만 다시 채우며 연결은 사용자가 요청한다. 배정은 재시작 시 다시 계산한다.
- 이미 배정된 ID는 그 자리로 연결한다. 미배정 ID는 빈 칸 자동 선택 또는 슬롯 지정이 가능하다. 점유 중이면 기존·신규 이름을 확인한다. 비동기 게이트 안에서 대상과 예상 기존 카메라를 다시 검사해 뒤늦은 교체를 거절한다.
- 재접속 취소와 세대 무효화 후 앞선 작업, 네이티브 Stop, 이벤트 해제, 화면 분리, 플레이어 해제를 기다린다. 해제 작업을 공유해 실패한 세션은 재사용하지 않는다. 정리 실패 시 이유를 표시하고 새 배정을 막는다. 새 연결 실패 시에는 새 ID에서 오류를 표시한다. 종료는 새 작업을 차단하고 슬롯과 재생 종료가 확인된 뒤 엔진을 해제한다.
- 녹화 시작·정지는 트리에서 선택한 한 대에 적용한다. 전체 시작은 모든 등록 카메라, 전체 정지는 관리자의 활성 및 대기 세션을 대상으로 한다. 타일 교체·관제 연결 해제는 독립 녹화에 중지 요청을 보내지 않는다. REC는 소유 프로세스의 실행·종료·확인 중 상태를 뜻한다. 프레임 유입, 정상 MP4 생성, DB 등록은 각각 별도로 확인한다.
- 관제 연결 요청·장애 시작·최근 시도·다음 예정은 로컬 시각이다. 장애 경과는 감시 서비스의 경과 시간이다. 다음 예정은 지연 만료 예정이며 동시성 한도에 걸리면 순서를 기다린다.

### 관리와 데이터 보호

- 그룹 이름은 양끝 공백 제거 후 1~100자다. 빈 값, 제어 문자, 인증 주소 의심 문자열을 거부한다. 화면은 대소문자를 무시해 중복을 검사하며 DB는 기존 UNIQUE 비교 규칙을 따른다. 다른 앱이 동시에 대소문자만 다른 이름을 넣는 것까지 DB에서 차단하지는 않는다.
- ID와 PostgreSQL 행 버전 xmin을 함께 확인한다. 이름 변경은 기존 그룹과 소속을 유지한다. 삭제는 빈 그룹만 확인 후 가능하다. 카메라 저장은 이름과 그룹 ID를 확인하고 행을 잠근다. 그룹을 암묵적으로 만들거나 소속을 옮기지 않는다. 충돌·DB 장애 시 성공 표시 없이 다시 조회하도록 안내한다.
- 등록한 카메라 ID는 고정이다. 주소 유지 시 DB 값을 그대로 두며 교체 시 기존 PasswordBox와 DPAPI 경로를 쓴다. updated_at으로 수정·삭제 충돌을 확인한다. 녹화 중 주소 변경·삭제를 거절한다. 관제 세션이 있으면 사용자 확인과 해제 후 DB에 적용한다. DB 실패 시 기존 목록을 유지하며 관제는 다시 연결해야 한다.
- 삭제 전 등록 보류 마커와 해당 ID의 세션 CSV를 읽기 전용으로 확인한다. 확인 불가 시 보수적으로 거절하므로 손상된 보류 기록이 다른 카메라 삭제까지 막을 수 있다. 이력과 재생 중 파일은 기존 FK와 재생 보호 경로를 따른다. 카메라 삭제가 녹화 이력·파일·저널을 지우지 않는다. 로컬 활성 세션 확인은 여러 PC 사이의 분산 잠금까지 제공하지 않는다.

### 정책을 바꿀 때

- 검증된 설정을 임시 파일에 저장하고 교체한 뒤에만 새 정책을 적용한다. 취소·저장 실패·동일 값은 재예약하지 않는다. 조절 가능한 값은 사용 여부, 최초/최대 대기, 횟수, 연결 제한 시간, 동시 수다. 2배 증가·±20% 지터·10초 안정 확인은 고정이다.
- WAITING은 남은 대기를 취소하고 최신 값으로 다시 계산한다. RECONNECTING은 취소하고 연결 중인 세대에 취소를 알린다. 이미 시작한 호출은 반환할 때까지 점유를 유지한다. 한도를 줄이면 기존 점유가 새 한도 아래로 내려갈 때까지 다음 시도를 시작하지 않는다. ON에서 영상이 돌아온 VERIFYING은 안정 확인까지 점유와 판정을 유지한다. OFF는 자동 시도를 취소하며 이후 자연 회복 감시는 계속한다.
- 대기 중에는 횟수를 쓰지 않는다. TryBegin에서 세대를 발급한 시점부터 차감하므로 실제 Play보다 많을 수 있다. ON 변경과 OFF/ON으로 사용 횟수를 지우지 않는다. 현재 장애에서 소진되면 상한을 높여도 자동으로 다시 열리지 않는다. 수동 재연결이나 안정 복구 이후 새 장애에서 다시 시작한다. 수동 중지·삭제·교체·종료가 정책 변경보다 우선한다.

## 5. 자동 검증 기록

Windows NT 10.0.26300, .NET SDK 11.0.101, .NET 10.0.16 WPF, PostgreSQL 18.7, FFmpeg 9.1, LibVLCSharp 3.10.2 환경에서 실행했다. 앱 기본 출력 경로를 사용했다. NuGetAudit=false이므로 패키지 보안 감사는 **NOT_RUN**이다. 새 패키지는 없다.

### 빌드 명령

처음 6개는 전후 공통이며 마지막은 신규 프로젝트로 수정 후 실행했다. 최종 각 명령이 종료 코드 0, 경고 0개, 오류 0개로 PASS했다. 수정 전에도 해당 6개 모두 동일했다. Debug와 Release별로 창 8개의 XAML x:Name을 생성된 .g.cs 필드와 대조하고 이벤트를 XAML 및 코드 비하인드와 비교했다. 각각 이름 141개, 이벤트 80개, 불일치 0개였다.

```powershell
dotnet build VideoMonitor.csproj -p:NuGetAudit=false -v:q
dotnet build VideoMonitor.csproj -c Release -p:NuGetAudit=false -v:q
dotnet build SafetyTests/SafetyTests.csproj -p:NuGetAudit=false -v:q
dotnet build Tests/AutomaticRetentionTests.csproj -p:NuGetAudit=false -v:q
dotnet build WatchdogTests/WatchdogTests.csproj -p:NuGetAudit=false -v:q
dotnet build ShutdownTests/ShutdownTests.csproj -p:NuGetAudit=false -v:q
dotnet build CameraManagementTests/CameraManagementTests.csproj -p:NuGetAudit=false -v:q
```

### 실행 명령과 결과

수정 전 전용 DB 시험은 아래 명령으로 실행했다. 57984는 기존 격리 시험 전용 데이터 디렉터리다. 이 블록은 기준선 기록용으로, 수정 후 재검증에는 다음 블록을 사용한다.

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File SafetyTests/Run.ps1
$pg='C:\Program Files\PostgreSQL\18\bin'
$t='obj\SafeDeletionTests'
& "$pg\pg_ctl.exe" -D "$t\pg" -l "$t\server.log" -o "-p 57984 -h 127.0.0.1" -w start
if ($LASTEXITCODE) { Get-Content "$t\server.log" -Tail 5; exit 1 }
try {
    dotnet "Tests\bin\Debug\net10.0-windows\AutomaticRetentionTests.dll" --isolated-db
    $code=$LASTEXITCODE
} finally { & "$pg\pg_ctl.exe" -D "$t\pg" -m fast -w stop }
exit $code
```

ShutdownTests의 수정 전 명령은 별도 프로세스에서 실행했다.

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File SafetyTests/Run.ps1 -ShutdownTests -Port 57987
```

수정 후 아래 각 명령을 별도로 실행했다. 마지막 세 개는 수정 전에도 같은 명령을 사용했다.

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File CameraManagementTests/Run.ps1 -Suite Camera
powershell.exe -NoProfile -ExecutionPolicy Bypass -File CameraManagementTests/Run.ps1 -Suite Safety
powershell.exe -NoProfile -ExecutionPolicy Bypass -File CameraManagementTests/Run.ps1 -Suite Isolated
powershell.exe -NoProfile -ExecutionPolicy Bypass -File CameraManagementTests/Run.ps1 -Suite Shutdown
dotnet Tests/bin/Debug/net10.0-windows/AutomaticRetentionTests.dll --playback-guards
dotnet Tests/bin/Debug/net10.0-windows/AutomaticRetentionTests.dll --stability
dotnet WatchdogTests/bin/Debug/net10.0-windows/WatchdogTests.dll
```

| 시험 | 수정 전 코드 / PASS | 수정 후 코드 / PASS | 검증 내용 |
|---|---|---|---|
| CameraManagementTests | NOT_RUN · 신설 | 0 / 70 | 새 DB, 그룹, 5대, STA, 세대·종료·정책 |
| SafetyTests | 0 / 59 | 0 / 59 | 파일·삭제 충돌 보호, 보류·재처리와 가림 |
| isolated-db | 0 / 83 | 0 / 83 | 이력, 실패 복구, 자동 정리와 DB 보호 |
| playback-guards | 0 / 66 | 0 / 66 | 재생 보호, 지연 탐색과 채널 오류 격리 |
| stability | 0 / 31 | 0 / 31 | 실제 FFmpeg 합성 입력 단절과 REC, 시작·종료 순서 |
| WatchdogTests | 0 / 68 | 0 / 68 | 자연 복구, 재시도, 안정화, 취소 및 종료 |
| ShutdownTests | 0 / 57 | 0 / 57 | DPAPI·로그·CSV 가림, 합성 MP4 재생, 지연 종료, DB 장애 후 등록 |

- isolated-db와 playback-guards의 공통 62개는 중복 합산하지 않았다. 반복 실행 역시 별도 합계에 더하지 않았다.
- Tests와 WatchdogTests는 Git 무시 상태로 로컬에 존재했다. SafetyTests와 ShutdownTests는 추적 중이다. 모두 기존 소스로 빌드해 원본 DLL을 실행했다. 기존 시험 소스·기대값·단언을 바꾸지 않았다. 로컬 무시 파일이 없는 새 체크아웃은 두 프로젝트의 시험을 그대로 재현할 수 없다.
- C07로 예제 생성이 사라졌다. SafetyTests/Program.cs 67, Tests/IsolatedDatabase.cs 77, ShutdownTests/Program.cs 136,218은 기존 그룹 또는 CAM-01을 전제한다. 따라서 종전 DB 실행 명령만으로는 빈 DB에 기준 데이터가 준비되지 않는다. 신규 Run.ps1에서만 매번 임시 클러스터를 만들고 SHOW data_directory를 대조한 후 세 기존 시험에 한해 LegacyFixture.sql을 설치한다. 무작위 시험 스키마의 cameras 생성 직후 전용 이벤트 트리거가 그룹 한 개·카메라 한 대를 넣는다. 제품 DB와 신규 Camera 시험에는 이 트리거가 없다. SQL을 운영 DB에서 실행하지 않는다.
- 57989(Camera), 57986(Safety), 57984(Isolated), 57987(Shutdown) 포트에 각각 루프백으로 바인딩했다. 별도 프로세스에서 생성한 임시 암호는 출력하지 않았다. 각 시험 서버는 finally에서 해당 데이터 디렉터리만 지정해 종료했고 server stopped를 확인했다. 시험 디렉터리는 자동 삭제하지 않는다. 임시 암호 파일과 서버 로그는 공유하지 않는다.

### 중간 실패와 대역 경계

- **FAIL → PASS** · 샌드박스의 pg_ctl 제한 토큰 오류로 세 기존 시험용 임시 서버 시작이 실패했다(각 코드 1). 신규 시험 빌드도 NuGet 접근 제한 NU1301로 실패했다(코드 1, 경고 0, 오류 4). 허용된 실행 환경에서 다시 실행했다.
- **FAIL → PASS** · 최초 기준 데이터 준비에서 같은 테이블의 DDL 이벤트가 중복되어 Safety와 Isolated가 PostgreSQL 23505로 실패했다(각 코드 1). 생성 명령만 선별하고 스키마를 중복 제거한 후 원본 시험을 다시 실행했다.
- **FAIL → PASS** · 신규 시험 초기 버전에서 58개 통과 직후 순서 대기 관찰이 시간 초과했다(코드 1). Cancel이 이전 작업의 finally를 동기 실행하면 최신 WAITING을 이전 상태 정리가 덮었다. R 108–114에서 상태 갱신 후 취소하도록 수정했다. 단언을 유지하고 61개, 안정화 추가 후 64개, 최종 70개로 확대했다. 최종 신규 시험은 두 차례 모두 코드 0으로 통과했다. 임의 Sleep 없이 타이머 대역, 채널 및 완료 신호로 순서를 제어했다.
- 신규 1–20,51–56은 실제 격리 PostgreSQL과 DPAPI, 재조회·버전 충돌, 시험 테이블 이름 변경을 이용한 SQL 오류, 임시 파일과 재생 핸들·저널을 사용했다. 재시작은 새 DatabaseService로 재초기화한 결과다. 전체 앱 재실행은 사용자 검증에 남겼다.
- 21–50은 비표시 STA Dispatcher에 실제 WPF 창과 LibVLC 플레이어를 생성했다. 자동 Loaded 대신 격리 의존성을 사용했다. 연결 오류는 잘못된 주소로 유도했다. 확인 대화상자의 물리 클릭은 생략하고 내부 배정과 공통 차단 경로를 호출했다. 작업 지연은 완료 신호를 주입했다. 녹화 자식은 입력 q를 기다리고 종료하는 대역이다. 57–70의 영상 통계·연결 반환·타이머도 대역이다. 실제 RTSP 연결·영상 복구로 집계하지 않았다.

## 6. 실제 WPF 사용자 검증 절차

**NOT_RUN · 실제 화면 캡처 없음.** 이 절은 사용자가 전용 Windows 계정 또는 격리 VM에서 수행할 절차다. 운영 환경과 통신을 차단하고 새 PowerShell 세션에서 프로젝트 루트로 이동한다. 기존 앱과 기존 설정을 사용하지 않는다. 자동 시험의 임시 클러스터도 재사용하지 않는다.

1. **별도 환경을 준비한다.** 5절의 Release 빌드 후 [B 보고서 5절](REQUIREMENTS_FIX_B.md#5-사용자-통합-검증-절차)의 ‘전용 환경 준비’ PowerShell 블록을 사용한다. 포트를 미사용 57990으로, 임시 폴더 접두사를 VM-FixC-UI-로 바꾼다. 나머지 변수와 함수는 유지한다. SHOW data_directory가 새 pg 폴더와 일치하고 앱의 저장소 관리 경로가 새 files 폴더인지 확인한다. 경로가 다르거나 자동 삭제가 켜져 있으면 중단한다. 재시작은 앱 종료를 확인한 뒤 같은 셸에서 그 블록의 마지막 앱 실행 줄만 다시 실행한다.
2. **빈 상태와 마지막 삭제를 먼저 시험한다.** 신규 DB에 그룹과 카메라가 없고 4칸이 빈 슬롯인지 본다. 전체 녹화 시작, 녹화 검색 / 재생의 검색, 자동 재접속 설정 열기·취소를 시험한다. 카메라 관리에서 임시 그룹을 만들고 녹화하지 않을 임시 ID 한 개를 등록한다. 그 카메라를 삭제하고 재시작해 빈 그룹이 남는지 본다. 빈 그룹 삭제에서 취소한 뒤 다시 확인해 삭제한다. 재시작해 예제 그룹과 카메라가 생기지 않아야 한다. 이력 FK가 생기기 전의 별도 시험이다.
3. **로컬 입력을 준비한다.** 전용 루프백 RTSP 서버를 준비하고 B 보고서의 합성 영상 명령을 사용한다. 읽기·쓰기 모두 루프백으로 제한한다. 서로 구분하려면 송출 경로 다섯 개에 다른 색이나 시험용 번호를 넣는다. 서버가 동시 읽기를 지원하면 같은 합성 입력으로 기능을 점검할 수도 있다. 인증 시험에는 일회성 로컬 계정만 쓴다. 계정·원본 주소·환경 변수·명령줄을 캡처하지 않는다.
4. **그룹과 다섯 대를 등록한다.** 카메라 관리에서 그룹 두 개를 만든다. 공백과 같은 이름을 거절하는지 본다. 새 카메라 입력으로 ZONE-11, ZONE-22, ZONE-33, ZONE-44, ZONE-55를 등록한다. 소속 그룹 이름을 바꾸고 비어 있지 않은 그룹 삭제를 시도한다. 삭제가 거절되고 소속과 ID가 유지돼야 한다. 한 대를 선택해 주소 유지로 다른 그룹으로 옮긴다. 트리 선택과 타일이 같은 카메라를 가리켜야 한다. ID는 읽기 전용이며 주소 입력란은 비어 있어야 한다.
5. **배정과 교체를 확인한다.** 재실행 후 ID 순으로 첫 네 대가 표시되는지 확인하고 각각 선택해 연결한다. 선택 화면 확대, 다른 배정 카메라 선택, 4분할 복귀를 시험한다. ZONE-55를 선택해 빈 슬롯 자동 선택으로 연결하면 기존 네 연결이 유지돼야 한다. 슬롯 2를 지정해 취소한 뒤 다시 확인한다. ZONE-22만 교체되고 나머지 영상은 유지돼야 한다. 이미 배정된 ZONE-55를 다시 연결해 중복 타일이 생기지 않는지 확인한다. 교체와 연결 해제를 연속 요청해 이전 ID의 오류·화면이 새 ID로 넘어오지 않는지 본다.
6. **독립 녹화와 이력을 확인한다.** 타일 밖 ZONE-22를 트리에서 선택해 녹화를 시작한다. 트리 REC와 시험용 자식 프로세스 실행을 확인한다. 슬롯에 배정하고 관제를 연결 해제한 뒤 다시 다른 ID로 교체해도 녹화는 유지돼야 한다. 녹화 중 주소 수정과 삭제가 거절되는지 본다. 30초 이상 녹화 후 정지하고 REC 해제, 완료 이력과 파일 재생을 각각 확인한다. 이력 있는 ID 삭제는 거절되어야 한다. 전체 시작과 전체 정지는 타일 밖까지 포함해야 한다. 한 입력을 끊고 프로세스가 종료될 때 REC가 꺼지는지도 확인한다.
7. **인증과 실패를 확인한다.** 녹화하지 않는 연결 카메라의 주소 변경에서 관제 중지 확인을 취소한다. 기존 연결이 유지돼야 한다. 다시 승인하면 기존 연결과 재접속이 정리돼야 한다. 새 주소로 수동 연결한다. 인증 주소 유지·교체 후 재선택과 재실행을 확인한다. 트리, 타일, 툴팁, 이벤트, 진단 CSV에 인증값이 없어야 한다. 별도 시험 인스턴스에서 같은 그룹 이름을 먼저 변경하면 오래된 창의 수정이 거절돼야 한다. DB 장애는 전용 서버에서만 재현하며 실패 시 성공 안내나 허위 목록 변경이 없어야 한다.
8. **정책 변경과 복구를 확인한다.** 전용 송출만 중단한다. 장애 시작, 경과, 횟수, 다음 예정 시각을 기록한다. WAITING에서 최초/최대 대기를 10/20초에서 2/5초로 바꾼다. 저장한 경우에만 다음 대기가 바뀌어야 한다. RECONNECTING에서 동시 수를 2에서 1로, 연결 제한을 15초에서 30초로 변경한다. 앞선 호출이 반환되기 전에 같은 ID로 중첩 시도하면 안 된다. 횟수를 줄여 소진시킨 후 OFF/ON과 상향 변경으로 되살아나지 않는지 본다. 송출을 복원하고 수동 연결 또는 소진 전 자동 복구를 시험한다. VERIFYING에서 ON 상태로 값을 바꿔도 안정 확인 10초 전에는 성공으로 표시하지 않아야 한다. 수동 중지·교체 후 예전 ID가 자동으로 연결되지 않아야 한다.
9. **종료와 복구를 확인한다.** 다중 재생, 저장소 관리, 관제 교체와 녹화가 겹칠 때 앱을 닫는다. 소유 프로세스 종료, 마지막 세그먼트와 재시작 후 등록 상태를 확인한다. B 보고서 5절의 격리 DB 중단·복구 절차에서는 예제 ID 대신 직접 만든 시험 ID를 쓴다. 보류 영상·CSV가 남고 복구 후 동일 파일이 한 번만 등록되는지 확인한다. 종료 후 해당 셸의 Stop-FixBServer 함수를 실행해 새 서버의 종료를 확인한다. 직접 시작한 시험 송출과 서버만 정상 종료한다.

실제 RTSP 서버와 화면 조작, 네이티브 호출이 영구히 반환하지 않는 경우, 다른 PC의 자격 증명 호환, 장시간 부하는 미검증이다. FFmpeg의 프로세스 명령줄 노출 가능성은 B와 같다. 종료 시간은 고정 상한을 보장하지 않는다. 전체 시험 추적 정리와 장시간 성능 검증은 D 범위로 남겼다.

## 7. 최종 작업 트리

git status --short --untracked-files=all, git diff, git diff --cached, git diff --check를 확인했다. 기존 추적 파일 15개 수정과 신규 MainWindow.Slots.cs, CameraManagementTests 아래 5개, 이 문서가 변경 대상이다. 스테이징과 충돌은 없고 공백 검사도 통과했다. 신규 파일은 Git 추적 가능하며 add하지 않았다. PROJECT_STATUS.md는 기존 무시 규칙을 유지한 채 로컬에서 갱신했다. 원 감사, A/B 보고서 및 기존 시험 소스에 변경이 없다.
