# VideoMonitor 시험 기록

## 2026-12-31 · PR #21 병합 후 화면 근거 보완

아래의 합성 경로 d2 시험과 별개로, 거리 영상을 사용한 WPF 화면에서 CAM-04의 자동 복구가 확인됐다. 아래쪽의 캡처 대기·미판정 문구는 캡처 추가 전의 상태다. 합성 입력과 앱의 채널 매핑은 확인되지 않았다.

| 화면 시각(KST) | 관찰 결과 |
|---|---|
| [01:51:33](screenshots/stage21/21_01_four_sources.png) | 서로 다른 영상 4개, 정상 4. CAM-02는 이미 자동 복구 3/10·22.3초 표시 |
| [01:53:03](screenshots/stage21/21_02_one_offline.png) | CAM-04 LibVLC 오류, WAITING 2/10. 정상 3·장애 1 |
| [01:54:03](screenshots/stage21/21_03_reconnected.png) | 정상 4. CAM-04 RECOVERED 4/10·자동 42.0초 |

세 화면에서 모든 채널은 REC OFF다. 마지막 이벤트 로그는 장애 시작 01:52:56, 4차 시도 01:53:28, 수신 복구 01:53:38, 안정화 완료 01:53:50을 기록했다. 장애부터 수신까지 42.0초, 마지막 시도부터 안정화까지 22.0초다. 재송출 시각을 알 수 없어 재송출 기준 60초 내 복구는 미판정이다. 전후 각 60초 연속 진행, 타 채널 무중단, 녹화 복구도 입증하지 않는다.

## 2026-12-31 · 21단계 독립 RTSP 4채널

**송출과 패킷 수신 PASS · WPF 자동 복구 미판정**. 기준은 `c6625e1` 작업 트리에 추가한 [전용 시험 환경](STAGE21_RTSP.md)이다. 아래 실측은 Codex가 수행했다. 사용자의 앱 시험·검토 결과는 아직 없다.

### 시험 계획

- 서로 다른 패턴을 각각 별도 프로세스로 게시한다. 정상 → d2만 q로 종료 → d2 재시작 순으로 d1~d4의 패킷과 송출 PID를 대조한다.
- 사용자 전용 시험에서는 60초간 네 타일을 관찰한 뒤 장애 감지 지연, 시도 횟수, 재송출부터 첫 움직임까지의 시간, ONLINE 및 RECOVERED 시각을 기록한다. 수동 개입 없이 60초 내 정상화, 이후 60초간 네 타일 진행, 다른 세 채널 이상 없음이 제안 기준이다. 시험표와 캡처 3장은 대기 중이다.

### 자동 실측

Windows PowerShell 5.1, MediaMTX v1.22.1, FFmpeg·ffprobe 9.1 essentials. 사용자 DB 환경변수를 제외한 별도 프로세스로 각 스크립트를 실행했다. 실행 정책이 Restricted여서 호출별로 `powershell.exe -NoProfile -ExecutionPolicy Bypass -File`을 썼다. [실행 순서와 경로 인수](STAGE21_RTSP.md)를 따른다. 기본 탐색, PATH의 FFmpeg와 명시 경로를 확인했다.

최종 회차의 시각은 KST다. `Get-NetTCPConnection`은 CIM 접근 거부(0x80041003)로 `netstat.exe -ano`와 프로세스 핸들을 대조했다. 01:25:36.651에 시작한 서버 PID 6680의 리스너는 127.0.0.1:58554/TCP 하나였다. 아래 시각은 로컬 `validation-output/stage21` CSV의 파일명 접두사다. 수신 수치는 경로별 H.264 1280×720, 15/1 fps 영상 패킷 수다.

| 실행 · CSV 접두사 | d1 | d2 | d3 | d4 | 검사 종료 코드 |
|---|---:|---:|---:|---:|---:|
| 정상 · 20261231-012541-865 | 8 | 8 | 8 | 8 | 0 |
| `-OfflineChannel 2` · 20261231-012547-970 | 8 | DESCRIBE 404 | 8 | 8 | 0 |
| 재송출 · 20261231-012554-572 | 8 | 8 | 8 | 8 | 0 |

- d2 PID 7216은 q 입력 후 01:25:47.369에 코드 0으로 종료했다. 01:25:49.424에 시작한 d2 검사는 50ms 만에 404를 받았다. 01:25:52.684에 PID 11444로 다시 송출했다. d1·d3·d4는 PID 21672·23856·23004와 시작 시각이 유지됐다. 이 표는 순차 수신 표본이며 장애 구간 전체의 무중단이나 WPF 복구 시간을 입증하지 않는다.
- 별도 회차에서 FFmpeg로 각 경로의 15프레임 간격 두 장을 디코딩해 네 패턴·CAM 표기와 이동 표시를 확인했다. 번호는 순서대로 75→90, 60→75, 45→60, 45→60이었다. 로컬 `check-1.png`~`check-4.png`는 수신 확인용이다. 실물 카메라나 서버 장애 격리, 앱 캡처에 해당하지 않는다.
- 중간 회차에서 자동 Ctrl+C 전송 후 8초 내 서버가 종료되지 않아 소유 핸들로 회수했다. 전용 콘솔의 신호 수신 조건과 표준 입력을 조정해 다시 실행했다. 최종 회차는 모든 송출 q 종료 코드 0, 전용 콘솔 Ctrl+C 후 서버 정상 종료 로그와 코드 0, 시험 프로세스 및 리스너 잔여 없음까지 확인했다.

### 실패 재현과 방어 확인

- 초기 PATH 조회 실패 시 빈 값을 유효성 검사 대상 경로 변수에 할당해 설치 경로 탐색 전에 중단됐다. 조회 결과를 임시 변수로 분리한 뒤 정상 실행했다. 세 ps1의 5.1 파서 오류 0건, UTF-8 BOM 확인. 송출 인수의 출력부를 `-frames:v 20 -f null -`로 바꾼 메모리 내 시험에서 네 필터가 각각 인코딩에 성공했다.
- 송출 채널 0·5·1.2, 중단 채널 5, 세 실행 파일 누락, MTX_ 변수, 시험 소켓의 포트 선점은 각각 코드 1이었다. 환경값 노출은 없었다. 별도 FFmpeg로 d1 중복 게시 및 d5 게시 시 서버가 기존 게시자 존재와 미설정 경로를 사유로 거부했다.
- d2 송출 중 중단을 기대한 검사에서 LIVE가 검출돼 코드 1이었다. 공백 경로의 임시 검사 대역으로 잘못된 JSON, d2 무응답, 대량 stderr와 오류 종료, 패킷 1개를 주입했다. 각각 INVALID_JSON, TIMEOUT, PROBE_ERROR, SHORT_READ로 실패했다. d2는 약 10초에 회수했고 전체 코드 1, 잔여 대역 프로세스 0개였다.

### 원본 경로 Release 재검사

```powershell
dotnet build .\VideoMonitor.csproj -c Release
dotnet run --project .\DiagnosticsTests\DiagnosticsTests.csproj -c Release
```

두 기본 호출은 샌드박스에서 api.nuget.org:443 접근이 거부돼 NU1301, 코드 1이었다. 재시도 셸에서만 `NUGET_PACKAGES`를 기존 로컬 패키지 캐시로 지정하고 `NuGetAudit=false`를 설정했다. 첫 빌드는 WPF 중간 파일 `VideoMonitor_Content.g.cs` 누락으로 CS2001이 발생했다. 진단 실행 과정에서 다시 빌드한 뒤 같은 두 명령을 재실행해 **빌드 경고 0·오류 0, 진단 54/54, 각 코드 0**을 확인했다. MainWindow·DiagnosticsWindow의 XAML 이름 48개와 이벤트 연결 18개를 Release 생성 코드 및 처리기와 대조했다.

이번 결과는 원본 경로와 기본 Release 출력에 한정한다. 새 패키지 설치나 취약점 감사는 수행하지 않았다. 아래 20단계 별도 추출본 결과 및 과거 394개 단언과 합산하지 않는다. 실제 배율 전환, 반복 크기 변경·전체 화면·Esc, 실환경 28열 로그의 창 재열기 전후 연속성, 장시간 4관제·4녹화·4재생, 녹화 FFmpeg 비정상 종료 복구, 967ms 관찰값과 파일명 정밀도의 인과관계는 미검증이다.

## 2026-12-31 · 20단계 검증 정리

기준 커밋 652d194. UI 수정은 main에 반영됐다. 검증 범위는 아래 항목으로 한정한다.

| 근거 | 결과 | 한계 |
|---|---|---|
| 커밋의 추적 파일을 별도 짧은 경로에 추출해 Release 빌드 | 경고 0, 오류 0 | 로컬 NuGet 캐시 사용, 취약점 감사 제외. 원래 작업 폴더의 실행 파일 잠금 해소 여부는 미확인 |
| DiagnosticsTests Release 재실행 | 54개 PASS. 비표시 WPF에서 100·125·150% 배치와 그래프, CSV 동작 등을 검사 | 실제 디스플레이 조작과 전체 회귀 스크립트는 이번에 실행하지 않음 |
| [기본 4채널](screenshots/stage20/20_01_header_fixed_4.png) · [최소 창](screenshots/stage20/20_02_header_minimum.png) | 제목 전체 표시, 버튼 한 줄과 두 줄 확인 | 반복 크기 변경 및 Esc 복귀 횟수는 알 수 없음 |
| [41분 6초 진단](screenshots/stage20/20_05_diagnostics_40min.png) | 494건, CPU 10.27%, 본체 Working Set 552.1 MiB, 두 선 표시. 관제 4, 녹화 4, 재생 0 | 그 시점의 표시에 한함. 40분 내내 녹화 또는 그래프 무중단을 뜻하지 않음 |

### 진단 CSV 대조

2026-12-30 17:48:24.877~18:31:39.705 KST에 걸친 520개 데이터 행이다. 첫 표본과 마지막 표본 사이 약 43분 15초, UptimeSeconds 기준 519개 간격은 4.740~5.421초다. 494번째 행의 측정 시각과 CPU, Working Set이 캡처와 반올림 범위에서 일치했다.

마지막 357개 표본에서 관제 플레이어·녹화 프로세스·녹화 카메라가 각각 4였다. 해당 구간은 18:01:59.732~18:31:39.705로 약 29분 40초다. 전체 표본에서 재생 플레이어는 0이었다. 이 계수로 파일 재생 가능성이나 프레임 누락을 판정할 수 없다.

로컬 파일 20_diagnostics_continuous.csv는 25열이다. 소유 FFmpeg CPU·Working Set과 MissingSamples 열이 없어 28열 성능 로그의 실환경 증거로 쓰지 않는다. 실제 4채널에서 기록 시작 → 진단 창 닫기 → 15초 이상 대기 → 재열기 → 기록 중지 후 28열, 표본 증가, 시간 간격과 누락 수를 확인할 것. 기존 파일은 보존한다.

### 재현 명령

~~~powershell
dotnet build .\VideoMonitor.csproj -c Release
dotnet run --project .\DiagnosticsTests\DiagnosticsTests.csproj -c Release
~~~

기존 작업 기록의 MSB3027·MSB3021은 실행 중인 exe 잠금이었다. 이번 격리 시험의 긴 임시 경로에서는 LibVLC 파일 복사 시 260자 경로 제한으로 MSB3021이 발생했다. 짧은 경로에 같은 커밋을 다시 추출해 해결했다. 같은 오류 코드라도 메시지와 대상 경로를 함께 확인한다.

## 17.6-D 시험 기록

> **18단계 근거 대조 · 2026-12-23**
> [최초 감사 53개](REQUIREMENTS_AUDIT.md) → [최종 판정](REQUIREMENTS_FINAL_AUDIT.md)은 구현 충족 47개·부분 6개다. 아래 기록은 17.6-D 당시 실행 결과이며 이번 문서화에서는 재실행하지 않았다. [경로 대조](REQUIREMENTS_FIX_D_RECHECK.md)와 [시계열 재집계](PERFORMANCE_REPORT.md)를 함께 본다.

**복사본 비교 시점** · 17.6-D 실행 직전의 SHA-256 차이 0건은 당시 기록이다. 18단계에서 현재 작업 트리와 보존된 복사본을 다시 비교하면 84개 중 79개가 바이트 단위로 같고 시험 파일 5개는 CRLF와 LF 차이만 있다. 줄바꿈 통일 후 84개 모두 일치한다. 대상은 Tests의 AutomaticRetentionTests.csproj·PlaybackTests.cs·StabilityTests.cs와 WatchdogTests의 ReconnectTests.cs·WatchdogTests.csproj다.

|증거 유형|판정과 적용 범위|
|---|---|
|자동 단언|전용 경로 단일 실행 PASS. 456 − (보존 38 + 재생 24) = 394/394. 독립 시험 사례 수로 환산하지 않는다.|
|실제 구성요소|격리 PostgreSQL 4종, 고정 NTFS 파일, 합성 MP4와 FFmpeg·ffprobe, LibVLC 재생·정지 등 아래 명시된 조건에서 PASS|
|대역 및 비표시 창|시간·용량·프레임·녹화 자식·4+4+4 계수와 비표시 STA를 이용한 개별 단언 PASS. 통합 관점 PARTIAL|
|경로 대조|기본 TEMP 3종 FAIL(112/199)과 동일 DLL의 전용 경로 PASS를 모두 보존한다. 미통과 87개에는 실패 지점과 그 뒤의 미실행 단언이 포함된다.|
|사용자 수동 시험|[정지 화면 7장](SCREENSHOT_INDEX.md)의 촬영 조건·수행자·지속 시간은 NOT_VERIFIED. 실제 Release WPF·RTSP 통합, 장애 조합, 동시 부하·장시간·반복, 타 계정 DPAPI, 실제 clean clone·빈 캐시 시험은 17.6-D 기준 NOT_RUN|

재검증 명령에서 `$runner`는 동일 복사본의 scripts/Validate.ps1, `$ownTmp`는 시험 계정 소유의 새 고정 NTFS 루트다. 아래는 과거 대조 명령이다. 새 시험은 [격리 절차](INSTALLATION.md)를 먼저 따른다.

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File $runner -SkipBuild -Dedicated -SuiteSet Deletion
powershell.exe -NoProfile -ExecutionPolicy Bypass -File $runner -SkipBuild -Dedicated -TempRoot $ownTmp
```

---

2026-12-23 · Windows 전용 · 결과는 [실행별 원본 수치](evidence/validation-summary.csv), [성능 기록](PERFORMANCE_TEST_RESULTS.md), [최종 감사](REQUIREMENTS_FINAL_AUDIT.md)와 함께 본다.

**보완 검증 최종 결과는 394/394 PASS**다. [보완 보고서](REQUIREMENTS_FIX_D_RECHECK.md) 및 [두 경로의 실행 수치](evidence/recheck-summary.csv)를 참조한다. 실제 앱 통합·장시간 시험은 NOT_RUN이다.

## 1. 재현 방법

전용 Windows 계정이나 VM에서 저장소 루트로 이동한다. PowerShell 5.1, .NET 10 Desktop Runtime과 대상 프레임워크를 지원하는 SDK, 동일한 폴더의 FFmpeg와 ffprobe, PostgreSQL의 initdb·postgres·pg_ctl·psql이 필요하다. 사용 환경은 SDK 11.0.101, 런타임 10.0.16, FFmpeg 9.1, PostgreSQL 18.7이다. 기존 사용자 설정을 상속하는 일상 셸과 운영 DB를 사용하지 않는다.

- 새 로컬 고정 NTFS 시험 루트를 준비한다. 임시 폴더 생성과 삭제 권한, 드라이브부터 **모든 상위 폴더**에 대한 속성 읽기와 보호 핸들 열기가 가능해야 한다. Junction이나 심볼릭 링크를 루트로 쓰지 않는다. 실제 데이터와 분리한다.
- 기본 경로가 다르면 스크립트의 `-Pg`에 PostgreSQL bin 폴더, `-Ffmpeg`에 실행 파일, `-TempRoot`에 전용 임시 폴더를 전달한다. 전용 조건을 확인한 뒤 `-Dedicated`를 붙인다. 이 옵션은 사용자의 확인 표시이며 계정 격리를 생성하지 않는다.
- 기본 전체 실행은 첫 번째 명령, 별도 소스 검증은 두 번째 명령이다. 각각 **독립적으로** 실행한다. 최초 검증은 아래의 분리 명령을 썼다. 보완 검증은 같은 복사본에서 경로 대조 후 전체를 한 번에 실행했다.

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/Validate.ps1 -Dedicated
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/Validate.ps1 -SourceCopy -Dedicated
```

실행기는 도구와 버전, 스위치 조합을 확인한다. 각 DB 시험 전에 포트 점유 여부를 검사해 사용 중이면 중단한다. 새 임의 디렉터리, 임의 SCRAM 암호와 127.0.0.1만 사용한다. postgres 프로세스를 직접 시작해 소유한 PID와 postmaster.pid를 비교한다. psql과 시험 코드에서 SHOW data_directory를 확인한 후에만 시험용 스키마를 만든다. finally에서 동일한 디렉터리와 PID일 때만 fast stop하고 프로세스 반환을 확인한다. 기존 클러스터를 재사용하지 않는다.

결과는 `validation-output/<실행 ID>/summary.csv`와 같은 폴더의 각 시험별 .log에 있다. 로그는 통과 문구와 오류 종류 위주로 필터링한다. 일부 문구는 가림 처리되어 CSV의 실행 중 집계보다 적을 수 있다. 코드 0, 기대 단언 수 일치, DB 시험은 경로 확인과 소유 서버 종료까지 요구한다. 스크립트 자체의 디스크 접근 오류가 있으면 해당 실행도 실패로 다룬다. 새 임시 DB, test.pw, 시험 MP4와 대형 빌드 결과는 공개하지 않는다. 자동 정리로 다른 데이터를 지우지 않도록 임시 폴더는 남긴다.

## 2. 실제 실행 및 빌드 근거

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/Validate.ps1 -BuildOnly
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/Validate.ps1 -SkipBuild -Dedicated
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/Validate.ps1 -BuildOnly -SourceCopy
$copy = 'validation-output/42b8dba24cc743bc8b9741cc1271ff93/src'
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$copy/scripts/Validate.ps1" -SkipBuild -Dedicated -SuiteSet Other
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$copy/scripts/Validate.ps1" -SkipBuild -Dedicated -SuiteSet Deletion
dotnet list VideoMonitor.csproj package --vulnerable --include-transitive
```

- 처음 작업 트리의 BuildOnly는 c26ec9b8c0ad4889a6bed0785aadff0f에서 0, 전체 SkipBuild 실행 a3e4d325fe864b2b973d1d5c98840d4d는 1이다. 빌드는 NuGet 복원을 허용한 환경에서 수행하고 시험 실행은 별도 샌드박스 계정에서 했다. 앱 기본 Debug·Release와 6개 시험 프로젝트 빌드 경고·오류 각 0개다.
- 시험 예외 처리와 DB 시각 보완 후 일반 작업 트리 재빌드 051c9cac360d44a383e9f8a6c5872d06에서 앱 두 구성은 통과했으나 ShutdownTests 출력의 VideoMonitor.dll 잠금으로 MSB3026/3027/3021이 발생했다. 경고 10개, 오류 2개, 코드 1이다. 재시도 1회 지정도 코드 1이었다. 잠금을 가진 프로세스를 종료하지 않았다.
- 최종 소스 복사 빌드 42b8dba24cc743bc8b9741cc1271ff93은 0이다. `git ls-files --cached --others --exclude-standard` 중 빌드용 소스·프로젝트·XAML·스크립트 84개만 복사했다. 해시 차이 0개다. 기존 bin, obj, 배포 artifacts, 비밀 파일, 사용자 설정은 가져오지 않았다. 새 복사본의 기본 Debug와 Release 및 시험 6개를 각각 빌드했고 8개 단계 모두 경고·오류 0, 코드 0이다. 창 8개의 XAML 이름 147개·이벤트 연결 81개를 구성별로 생성 파일과 대조해 불일치가 없었다. 실제 clone과 빈 패키지 캐시에서의 검증은 NOT_RUN이다.
- 복사본의 시험 기록은 위 $copy 아래 validation-output의 f216661a50284117ba05d8178b8c58fb(Other, 0), 944fc831c7f44b8c87e274a26920088c(Deletion, 1)이다. 공개 요약에서 각각 other, deletion이다.
- 실제 빌드 명령은 `dotnet build VideoMonitor.csproj -c Debug -p:NuGetAudit=false -v:q`, Release는 같은 명령의 구성만 Release로 바꿨다. 시험은 `dotnet build <프로젝트 파일> -p:NuGetAudit=false -v:q`다. 스크립트의 프로젝트 배열과 테스트별 DLL·인수를 참조한다. 보안 감사는 별도로 실행했다. 첫 조회는 샌드박스 NU1301, 코드 1이었다. 허용된 재조회는 코드 0이며 현재 원본 기준 앱의 직접·전이 의존성에서 알려진 취약 패키지 보고가 없었다. 별도 FFmpeg·PostgreSQL 실행 파일과 취약점 DB 자체의 완전성까지 검증한 결과는 아니다.
- 초기 신규 시험 빌드는 WPF 생성 파일 누락 CS2001, 편집 중 모델 연동 미완료 CS1061, 시험 큐 형식 오타 CS0234로 각각 실패했다. 앱 선행 빌드·모델 연결과 ConcurrentQueue 수정 뒤 해소했다. Windows PowerShell의 BOM 없는 한글 정규식 해석 오류도 코드 1로 확인해 유니코드 이스케이프로 바꿨다.

## 3. 시험 소스와 단언 보존

Tests의 프로젝트와 C# 4개, WatchdogTests의 프로젝트와 C# 2개를 추적 후보로 복원했다. 실제 계정 정보가 아닌 가림 시험 표식과 임시 암호 파일 참조를 확인했다. 생성물은 제외했다. 기존 fixture는 C의 LegacyFixture.sql 이벤트 트리거였다. 이를 제거하고 SafetyTests/Program.cs, ShutdownTests/Program.cs, Tests/IsolatedDatabase.cs에서 새 스키마 초기화 직후 CreateGroupAsync와 SaveCameraAsync로 그룹 및 CAM-01 한 건을 명시적으로 준비한다. 제품은 빈 DB를 유지한다. CameraManagementTests도 자체 그룹과 카메라를 준비한다.

- 기존 공통 38개 보존 + 24개 재생 = 62개다. isolated-db는 이에 DB 21개를 더하고 playback-guards는 채널 4개를 더한다. 기준은 59 + 83 + 66 + 31 + 68 + 57 + 70 − 62 = **372개**다. 반복 실행은 더하지 않았다.
- 기존 안정성 시험은 10ms 단위로 조회 실패·복구를 연속 검증한다. 각 표본마다 검사를 호출하도록 시험의 databaseInterval만 0으로 명시했다. 기존 검사 횟수와 단언은 유지했다. 제품 기본은 약 30초다. 기존 예외의 미처리로 JIT 선택창이 발생할 수 있어 세 콘솔 시험의 진입점에서 실패를 잡고 예외 종류·줄과 코드 1을 반환한다. 단언을 제거하거나 조건을 완화하지 않았다.
- obj/DiagnosticsCheck의 단독 창 수명·표본 원리는 DiagnosticsTests에 반영했다. obj/FixAAuto·FixAManual·FixAMonitor 등은 과거 호환 사본 또는 추가 시험이며 이번 372개에는 포함되지 않는다. PlaybackUI·WatchdogUI·ReconnectUI 등은 이전 임시 경로·별도 입력을 전제한 통합 도구다. 이번에 실행하거나 동일한 자동 검증으로 간주하지 않았다.

## 4. 결과와 실패 분석

### 최초 검증과 실패 기록

| 시험 | 기준 | 최초 통과 / 코드 | 소스 복사본 통과 / 코드 | 판정 |
|---|---:|---:|---:|---|
| SafetyTests | 59 | 3 / -532462766 | 3 / 1 | FAIL |
| isolated-db | 83 | 72 / 1 | 72 / 1 | FAIL |
| playback-guards | 66 | 66 / 0 | 66 / 0 | PASS |
| stability | 31 | 31 / 0 | 31 / 0 | PASS |
| WatchdogTests | 68 | 68 / 0 | 68 / 0 | PASS |
| ShutdownTests | 57 | 37 / -532462766 | 37 / 1 | FAIL |
| CameraManagementTests | 70 | 70 / 0 | 70 / 0 | PASS |
| DiagnosticsTests | 신규 22 | 22 / 0 | 22 / 0 | PASS |

최초 검증에서는 기준선 중 **285/372개 통과**였다. 중복 제거 후 87개가 통과하지 않았다. 이를 87개의 단언 실패로 세지 않았다. Safety의 네 번째 단언과 isolated-db의 DB 전용 11번째 단언에서 실패했다. Shutdown은 37개 뒤 삭제 결과 대기 중 시간 초과로 다음 단언에 도달하지 못했다. 신규 22개는 별도 집계다.

- 상위 폴더를 RecordingFileGuard.cs 36–50과 같은 접근·공유 모드로 여는 별도 읽기 검사에서 임시 폴더 기준 세 단계 위와 작업 폴더 기준 네 단계 위의 공통 프로필 폴더가 Windows 오류 5로 거절됐다. RecordingDeletionService.cs 201 부근에서 파일을 보호해야 선점·삭제로 진행한다. 선점 실패 뒤 미처리 집계, 실제 만료 파일 삭제, 삭제 뒤 DB 결과 기록 대기까지 도달하는 시험의 전제와 맞지 않는다. 이 환경에서 세 경로의 정상 완료를 입증할 수 없다.
- 별도 NTFS 임시 폴더를 생성해 쓰기 가능 여부만 확인했다. 샌드박스 쓰기는 거절됐고 일반 계정은 표식 파일만 쓸 수 있었다. ACL과 제품의 보호 조건은 변경하지 않았다. 시험 데이터에만 접근했으며 DB 시험의 새 서버는 경로 확인 및 종료를 검증했다.
- 실패한 초기 실행에서 미처리 예외로 JIT 디버거 선택창이 보고됐다. 이후 처리된 오류로 반환되는 것을 재검증했다. 초기 디버거가 잠근 것으로 추정되는 출력의 실제 점유 주체는 확인하지 않았다.

### 보완 검증 결과

동일한 소스 복사본의 빌드 입력 84개가 현재 작업 트리와 일치했다. 기존 기본 TEMP의 삭제 시험만 다시 실행해 Safety 3/59, isolated-db 72/83, Shutdown 37/57과 각 코드 1을 재현했다. 동일한 접근 및 공유 조건에서 샌드박스가 개인 프로필의 속성을 읽지 못했고, 일반 로그인에서는 이 경로의 핸들이 모두 열렸다. 샌드박스 자체의 새 임시 폴더에서는 7/7개가 열렸다. 해당 경로를 `-TempRoot`로 지정해 전체를 실행했다.

| 시험 | 통과 / 기준 | 종료 코드 |
|---|---:|---:|
| SafetyTests | 59 / 59 | 0 |
| isolated-db | 83 / 83 | 0 |
| playback-guards | 66 / 66 | 0 |
| stability | 31 / 31 | 0 |
| WatchdogTests | 68 / 68 | 0 |
| ShutdownTests | 57 / 57 | 0 |
| CameraManagementTests | 70 / 70 | 0 |
| DiagnosticsTests | 22 / 22 | 0 |

공통 62개를 제외한 기존 372개와 신규 22개가 모두 통과했다. DB 4종의 경로 대조와 소유 서버 종료를 확인했다. 세 실패는 시험 경로 권한에 따른 것으로 판정했다. 제품 코드·스크립트·단언은 변경하지 않았다. 아래 장애 표에는 보완 결과를 반영했다.

## 5. 진단과 장애 시험

14:46:47.814~14:46:47.881 KST에 진단 변경 전 Release에서 같은 빌드로 창을 생성했다. `dotnet build DiagnosticsTests/DiagnosticsTests.csproj -c Release --no-dependencies --no-restore -v:q`와 해당 Release DLL 실행은 코드 0이었다. 첫 샘플 전 비활성, 첫 샘플을 받은 서비스로 창을 열었을 때 활성 두 단언이 통과했다. 4+4+4는 VmsDiagnostics 계수 대역이다. 기존 창은 ICommand/CanExecute 없이 XAML의 IsEnabled=False를 ShowSample에서 바꾸고, 파일 대화상자 후 쓰기 동안 비활성화했다. Dispatcher·창 수명과 모달에서 입력 제한은 가능하지만 사용자가 관찰한 지속 비활성은 재현하지 못했다. 실제 부하와 물리 클릭은 NOT_RUN이다.

| 조건 및 방식 | 예상 | 실제·근거 | 복구와 판정 |
|---|---|---|---|
| 진단 취소·중복 파일·쓰는 중 오류 | 덮어쓰기 금지, 실패 안내와 재시작 | D1–9,17. 실제 CreateNew와 스트림 오류 대역 | 다른 이름 재시작 PASS |
| 느린 writer와 수집 종료 | 누락 감지, 대기분 배출 뒤 파일 반환 | D15–18,22. 대역으로 64개 대기 후 초과, 실제 740개 이상 누적 | 독점 열기 PASS |
| DB 확인 지연·장애 | 중첩 없이 UNKNOWN→ERROR→ONLINE 전이 | D19–20, T4–12. 조회 함수 대역, I 최초 6건은 실제 격리 SQL 오류 | 복구·취소 PASS, 물리 DB 재시작 NOT_RUN |
| 단일·전체 송출 중단과 정책 변경 | 재시도 한도·세대 유지 | W42–68, C57–70. 프레임·시간 대역 | 최신 정책 복귀 PASS, 실제 송출 NOT_RUN |
| 소유 FFmpeg 입력 단절 | REC 해제, 소유 프로세스만 정리 | T20–31. 루프백 협상 중 실제 입력 단절과 별도 종료 대역 | 종료 확인 PASS, 정상 녹화 중 강제 장애 NOT_RUN |
| MP4 손상·누락·접근 실패 | 오류 파일을 정상으로 취급하지 않음 | T17–19 실제 합성 및 절단, P 검증 오류 대역 | 절단 감지 PASS. 실재생 누락·권한 UI NOT_RUN |
| 모의 공간 부족·저장소 오류 | CRITICAL만 공간 삭제, 오류 시 차단 | P5–23, B2–14, I 정책. 용량 대역 | 전이 및 격리 파일 삭제·목표 도달 중단 PASS (I 17–18) |
| 활성 재생·등록 대기 보호 | 파일과 이력 보존 | P 재생21–24·공통36–38, C53–56 | A 29,38,44 및 B 43–44 PASS. 보호 중 거부 및 중지 후 반환 확인 |
| 선점·결과 기록 실패 | 후속 중단, 이력 복구 | A 4–12, I 11–16, B 38–39. 격리 파일과 실제 SQL 트리거 | 후속 중단, 결과 커밋·복구 PASS |
| DB 중단 중 녹화·종료와 재시작 | 저널 보존과 한 번만 등록 | T23, I 초기 SQL, A 37–46, B 55–57. 시험 테이블 이름 변경과 녹화 자식 대역 | 등록 복구 PASS. 서버 실제 중단과 앱 재기동 NOT_RUN |
| 여러 작업 중 종료 | 공유 자원은 실제 반환 후 해제 | B38–54·C48–50·W67–68·D12–13,22. 비표시 창, 합성 파일 재생과 지연 대역 | 개별 PASS, 4+4+4·삭제·연속 CSV 동시 종료 NOT_RUN |

네이티브 작업 반환 지연 대역은 무응답 장치를 실제로 재현한 결과가 아니다. 실제 디스크 고갈, 전원 차단, 타 프로세스 강제 종료는 수행하지 않았다. [사용자 절차](REQUIREMENTS_FIX_D.md)를 참조한다.
