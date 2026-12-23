# 17.6-D 시스템 진단 및 최종 검증

2026-12-23 · **PARTIAL · 18단계 진행 보류 권고**

진단 변경과 53개 재감사, 소스 복사 빌드는 완료했다. [보완 검증](REQUIREMENTS_FIX_D_RECHECK.md)에서 기존 **372/372개**와 신규 진단 **22/22개**, 합계 **394/394개**가 통과했다. 기본 TEMP에서 재현된 3종 실패는 샌드박스의 상위 폴더 접근 권한 문제로 확인했다. 실제 앱 통합과 장시간 시험은 사용자 요청과 환경 제약으로 NOT_RUN이다.

- [시험 명령·종료 코드·장애 시험·중간 실패](TEST_REPORT.md)
- [원문 53개 재감사](REQUIREMENTS_FINAL_AUDIT.md)
- [성능 결과와 남은 시험](PERFORMANCE_TEST_RESULTS.md)
- [공개 실행 요약](evidence/validation-summary.csv) 및 [진단 단독 CSV](evidence/diagnostics-standalone.csv)

## 1. 착수와 격리

../prompts/17_6_D_final_validation.md를 끝까지 읽고 8개 섹션, D01~D12 총 12개, 마지막 제목 ‘8. 산출물 및 최종 보고’, 끝 표식의 일치를 착수 전에 보고했다. AGENTS.md, PROJECT_STATUS.md, 최초 감사, FIX_A/B/C 보고서, 실제 소스와 시험을 대조했다.

Git 루트 VideoMonitorPortfolio/VideoMonitor, 브랜치 fix/final-validation, HEAD와 main 모두 9c601badcdd15d129c0e87874bc784625ce23745였다. A ad9953f(#11), B 0081639(#12), C 9c601ba(#13) 병합을 확인했다. 시작 시 status, diff, cached, 충돌과 미추적 항목은 없었다. Tests와 WatchdogTests는 기존 무시 파일로 존재했다.

**전용 계정 또는 VM이 필요한 이유**는 개인 사용자의 환경 변수, 계정별 DPAPI, 앱의 로컬 설정과 파일 접근 권한을 시험에서 분리하기 위해서다. 앱은 지정한 DB에 스키마·로그·이력·복구 정보를 쓰고 지정한 저장소에 녹화와 등록 대기 파일을 만든다. 잘못된 대상에서 삭제나 복구를 시험하면 기존 자료가 바뀔 수 있다. 다른 계정에서 기존 보호값을 읽지 못하는 경우도 있다. 계정 분리만으로 CPU·GPU·볼륨 여유·포트가 분리되지는 않는다. VM도 물리 저장 장치 경쟁은 남는다. 실제 시험 시 DB와 MediaMTX 포트 점유, CPU와 영상 디코더 사용, 디스크 증가, 임시 암호 파일과 새 시험 설정이 발생한다.

일반 로그인은 개인용으로 확인됐다. 따라서 **D01의 전용 환경이 필요한 실제 앱 통합 시험은 NOT_RUN**이다. 샌드박스 전용 계정의 임시 NTFS와 새 루프백 PostgreSQL에서 단위·컴포넌트 회귀만 수행했다. 최초 검증에서 일반 계정의 허용 작업은 빌드·패키지 조회·장치 확인 및 별도 시험 폴더 생성과 쓰기 점검이다. 해당 폴더에 샌드박스 쓰기가 거절돼 시험에 사용하지 않았다. 보완 검증 때 일반 계정에서는 상위 디렉터리의 읽기 전용 핸들만 대조했다. 모든 회귀는 샌드박스에서 실행했고 ACL은 변경하지 않았다. 운영 DB, 기존 녹화본, 사용자 설정, 외부 카메라와 다른 프로세스를 변경하지 않았다.

## 2. 요구사항 추적

| ID | 현재 판정 | 구현·실행 근거 |
|---|---|---|
| D01 | PARTIAL | 사전·병합·격리 확인 완료. 사용자 요청으로 실제 통합 NOT_RUN. |
| D02 | PARTIAL | 비표시 STA 진단 창에서 첫 측정 대기는 재현했다. 4+4+4 계수 대역에서 지속 비활성은 재현 실패. 취소·오류·종료 차단 PASS. 실제 앱은 NOT_RUN. |
| D03 | PASS | 연속 기록, 가림, 제한 큐, 누락·오류 표시, 중지·종료, CPU·메모리 차트와 DB 검사 분리. 진단 22개 및 stability 31개 PASS. |
| D04 | PASS | 기존 시험 소스 추적 후보와 명시적 FK 데이터 준비, C 이벤트 트리거 제거. 제품 샘플 복원과 단언 삭제 없음. |
| D05 | PASS | 84개 입력의 소스 복사 빌드와 패키지 조회 성공. 동일 복사본의 격리 경로 재검증에서 기존 372개와 신규 22개 전부 PASS. 실제 clone과 빈 캐시는 미시험. |
| D06 | NOT_RUN | 실제 Release UI와 MediaMTX, 인증 및 다른 계정 시험 보류. 5절에 합격 조건을 기록했다. |
| D07 | PARTIAL | 합성 파일·FFmpeg 협상 단절·격리 SQL·상태 대역을 시험했다. 삭제 관련 3종은 전용 임시 경로에서 재시험 PASS. 실환경 복합 장애 NOT_RUN. |
| D08 | NOT_RUN | 지정 유휴·관제·녹화·재생·장시간 앱 시나리오 5종은 보류했다. 별도 단독 측정은 목표 시간에 합산하지 않았다. |
| D09 | PARTIAL | 120.011초 단독 25표본, 비표시 진단 창 20회, CPU·메모리 분석. 실제 연결·녹화·재생·탐색 반복 NOT_RUN. |
| D10 | PASS | 최초 53개 ID를 같은 순서로 재감사했다. 구현 충족 47개와 부분 충족 6개, 실제 시험 상태를 분리했다. |
| D11 | PARTIAL | TEST_REPORT와 PERFORMANCE_TEST_RESULTS, 최초 수치 CSV 2개 및 보완 회귀 CSV 1개 작성. 실제 화면 캡처는 없으며 25~29번 대체 이미지를 만들지 않았다. |
| D12 | PASS | 이 문서와 로컬 PROJECT_STATUS 갱신, 작업 트리 확인 및 후속 진행 판단. |

## 3. 수정 근거와 파일

- DiagnosticsWindow.xaml 및 .xaml.cs 25–158. 이전에는 첫 표본이 와야 버튼이 활성화됐고 파일 선택 중 상태가 분리되지 않았다. 명령 바인딩은 없다. 현재 UpdateButtons는 표본 보유·작업 중·종료를 구분한다. SaveAsync는 모달 선택 전부터 중복을 차단하고 finally에서 복구한다. 창을 닫으면 구독만 해제하고 연속 기록은 서비스에 유지한다. DrawTrend는 최대 720개를 두 WPF 경로로 표시하고 미측정·누락 구간은 연결하지 않는다.
- Services/SystemDiagnosticsService.cs 17–73,94–199, Services/DiagnosticsCsv.cs 9–121. 단회 25열은 고정한다. 연속 파일은 뒤에 FfmpegCpuPercent, FfmpegWorkingSetBytes, MissingSamples를 추가한다. 새 파일만 열고 한 소비자가 UTF-8, 오프셋 포함 시각, invariant 수치와 CSV 인용 규칙으로 쓴다. 표본마다 flush하고 64개 대기열이 가득 차면 누락과 오류를 표시하며 수락한 표본을 배출한다. 파일 쓰기·닫기 실패와 경로 재사용은 실패로 기록한다. 정상 중지·앱 종료는 파일 반환까지 기다린다. 누락 수는 수집 간격의 단조 시간 추정 및 확인한 기록 손실이며 OS 정지 중의 정확한 횟수를 보장하지 않는다.
- Models/SystemDiagnosticsSnapshot.cs, Services/RecordingManager.cs 50, Services/RecordingService.cs 86, MainWindow.xaml.cs 125. 관리자 소유 프로세스만 조회해 앱과 별도 CPU·Working Set을 기록한다. 시작·종료로 프로세스 구성이 바뀌면 최초 계수를 미측정으로 둔다. DB는 최초 확인 뒤 매 5초 수집 중 약 30초마다 한 번, 3초 제한과 중첩 차단을 적용한다. 완료 시각과 상태를 보관하고 종료 시 진행 중 조회를 취소·회수한다. MainWindow 685의 ERROR 이후 ONLINE에서 등록 저널 복구 요청 경로를 유지했다.
- .gitignore, VideoMonitor.csproj, Tests/의 프로젝트 및 4개 소스, WatchdogTests/의 프로젝트 및 2개 소스, SafetyTests/Program.cs, ShutdownTests/Program.cs, CameraManagementTests/Program.cs 및 Run.ps1, 삭제한 LegacyFixture.sql, DiagnosticsTests/의 프로젝트·Program.cs, scripts/Validate.ps1. 새 라이브러리나 제품 DB 스키마 변경은 없다. 테스트별 준비·실패 반환 및 공통 62개 계산은 [시험 기록](TEST_REPORT.md)에 있다.

## 4. 회귀 결과와 우선순위

최종 소스 복사본에서 기본 Debug·Release와 시험 6개 모두 코드 0, 경고·오류 0이다. 최초 소스 복사 검증에서 비삭제 시험 묶음은 코드 0으로 재생 66, 안정성 31, Watchdog 68, 카메라 70, 신규 진단 22개가 통과했다. 삭제 시험 묶음은 코드 1이었다. Safety 3/59, isolated-db 72/83, Shutdown 37/57에서 멈췄다. 통과하지 않은 87개는 실패 지점과 이후 미실행을 포함한다. 최초 시험의 실행 분기, 실제 명령, 코드와 시간은 [실행 기록 2~4절](TEST_REPORT.md)에 있다.

**18단계 진행은 보류를 권고한다.** 보완 검증에서는 샌드박스 계정 자체의 고정 NTFS 임시 경로를 지정했다. 파일 가드와 단언을 그대로 유지한 채 Safety 59/59, isolated-db 83/83, Shutdown 57/57을 포함한 8종이 한 번의 전체 실행에서 통과했다. 삭제 결과 기록, 재시작 복구와 종료 후 마지막 세그먼트 등록을 격리 시험에서 확인했다. [실행별 결과](evidence/recheck-summary.csv)를 참조한다. 실제 앱 통합과 부하 시험은 여전히 남아 있다. 새 Critical 데이터 손실을 확인한 것은 아니다. S17-05의 명령줄 노출 가능성 및 기존 평문 전환은 High 잔여 위험이다. 개인 설정과 인증정보 캡처는 피하고 전용 시험 계정으로 검증한다.

## 5. 남은 사용자 검증 절차와 합격 기준

1번 자동 시험은 보완 검증에서 **PASS**했다. 아래 2~9번 실제 환경 절차는 **NOT_RUN**이다. 전용 Windows 계정이나 VM으로 옮기기 전에는 앱·송출·장애 시험을 시작하지 않는다. 기존 개인 프로필의 ACL을 완화하지 않는다.

1. **새 환경에서 자동 시험을 재현한다.** [전용 경로 선택과 명령](REQUIREMENTS_FIX_D_RECHECK.md)을 확인하고 기본 TEMP가 시험 계정의 경로일 때만 아래 예시를 쓴다. 상위 폴더를 모두 검사할 수 있는 시험 계정의 새 고정 NTFS 임시 경로에서 아래와 같이 실행한다. 실제 경로는 시험 계정 전용으로 지정한다. 충돌 없는 포트 57984·57986·57987·57989와 새 클러스터만 사용한다. 코드 0, 기존 372개와 진단 22개 전부 통과, 네 개 서버의 경로 대조와 종료 기록을 확인한다. 실패 시 파일과 결과를 보존하고 원인을 확인한다.

```powershell
$testRoot = Join-Path ([IO.Path]::GetTempPath()) ('VM-D-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $testRoot | Out-Null
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/Validate.ps1 -Dedicated -SourceCopy -TempRoot $testRoot
if ($LASTEXITCODE) { throw '회귀 검증 중단' }
```

2. **Release와 시험 저장소를 준비한다.** [B 5절의 전용 환경 준비](REQUIREMENTS_FIX_B.md#5-사용자-통합-검증-절차)를 새 PowerShell 세션에서 사용한다. 다른 서버가 없는 57990과 새 VM-FixD-UI- 임시 폴더, 시험용 FFmpeg 경로로 바꾼다. 임시 비밀번호, DB 문자열과 환경 변수 원문을 출력하지 않는다. SHOW data_directory 및 앱의 저장소 경로가 새 디렉터리와 일치하고 자동 삭제가 OFF인지 확인한다. 다르면 진행하지 않는다. 새 DB는 빈 상태가 정상이다.
3. **전용 송출을 준비한다.** 기존 MediaMTX 인스턴스·설정을 건드리지 않는다. 별도 시험 폴더에서 새 설정으로 RTSP만 활성화하고 rtspAddress를 127.0.0.1:58554, rtspTransports를 TCP로 한정한다. RTMP·HLS·WebRTC·SRT·기타 관리 리스너는 끈다. 외부 접근을 차단하고 실제 리스너를 확인한다. 전용 경로 d1~d5만 사용한다. 별도 시험 셸 5개에서 아래 $i를 1~5로 바꾸어 앞 단계에서 지정한 FFmpeg로 실행한다. 다른 패턴의 색상과 경로가 구분돼야 한다. 각 셸에서 q로 해당 송출만 종료한다.

```powershell
$i = 1
& $env:VIDEOMONITOR_FFMPEG -re -f lavfi -i "testsrc2=size=1280x720:rate=15" -vf "hue=h=$($i*60)" -an -c:v libx264 -b:v 2M -g 15 -f rtsp -rtsp_transport tcp "rtsp://127.0.0.1:58554/d$i"
```

4. **카메라와 인증을 검증한다.** [C 6절](REQUIREMENTS_FIX_C.md#6-실제-wpf-사용자-검증-절차)의 빈 목록 재시작, 그룹 두 개의 생성·중복·이름 변경·소속 이동·빈 그룹 삭제를 먼저 실행한다. 서로 다른 임의 ID 5개와 위 루프백 경로만 등록한다. 4분할과 선택 확대에서 다섯 번째 연결을 취소한 뒤 다시 승인한다. 지정한 한 칸만 바뀌고 이전 세대 알림이 없어야 한다. 타일 밖 녹화의 REC 유지와 녹화 중 주소 변경·삭제 거부, 정지 후 파일 재생 및 이력 FK 보호를 확인한다. 시험용 읽기 인증 경로를 별도로 만들고 [B 3·5절](REQUIREMENTS_FIX_B.md)의 주소 유지·교체·인증 삭제·기존 평문 명시 전환을 시험한다. 같은 계정 재시작 후 재연결, 별도 전용 계정의 복호화 거부 및 기존 값 보존, 노출 없는 UI·로그·CSV가 합격 기준이다.
5. **검색과 재생을 확인한다.** 30초 세그먼트를 여러 개 만들고 한 채널의 녹화를 잠시 중지해 공백을 만든다. 같은 날짜 검색에서 단일 이전·다음·EndReached, 슬라이더와 24시간 타임라인을 비교한다. 4개 채널을 골라 기준 채널 변경·일시정지·재개·0.5/1/2/4배·탐색·다음 파일 전환을 확인한다. 공백 채널은 NO_RECORDING, 다른 채널의 시계는 전진하고 다음 유효 구간으로 복귀해야 한다. 자정에 걸치는 세그먼트의 날짜별 클리핑과 오래된 탐색 취소를 확인한다.
6. **진단 창을 확인한다.** 실제 ONLINE 4대, 녹화 프로세스 4개, 재생 중 4개를 동시에 확인한 시각을 남긴다. 첫 샘플 전, 이후, 모달 선택 중, 취소 직후, 기존 파일 선택 실패 뒤, 새 경로 저장 뒤의 버튼 상태를 기록한다. 단회 파일은 25열, 연속 파일은 28열이어야 한다. 창을 닫고 다시 열어 경로·개수와 차트를 확인한다. 연속 기록이 720개를 넘어도 파일 행은 계속 늘어야 한다. 중지와 앱 종료 후 독점 열기, 마지막 행, 누락 표기와 인증정보 가림을 점검한다. 실패는 별도 시험 파일이나 오류 대역으로만 재현한다.
7. **장애와 복구를 분리해서 시험한다.** 한 송출과 전체 송출을 차례로 정상 중단·복원한다. 대기·시도·검증 중 설정 변경과 OFF, 수동 중지, 최대 횟수 이후 추가 시도 차단, 10초 안정 확인을 대조한다. 입력 단절로 앱 소유 FFmpeg 종료와 REC 해제를 확인한다. 전용 DB만 B 절차의 Stop-FixBServer로 정지하고 녹화 정지와 앱 종료를 각각 시험한다. 원본 MP4·CSV·보류 파일을 보존한 채 같은 전용 DB를 Start-FixBServer로 재기동한다. ONLINE 후 장애 구간 파일별 이력 한 행, 유효 파일의 보류 해제·검색·재생을 확인한다.
8. **저장소와 종료를 확인한다.** [A 사용자 절차](REQUIREMENTS_FIX_A.md#사용자-검증-절차)의 격리 파일만 사용한다. 누락·절단·접근 실패·모의 공간 부족을 구분하고 재생 중과 등록 대기의 삭제 차단을 확인한다. 삭제 결과 기록 실패 후 후속 처리 중단, 재시작 시 추가 삭제 0건과 이력 보존을 확인한다. 별도 반복에서 관제·녹화·재생·연속 CSV·재접속·시험 삭제 배치 도중 종료한다. 네이티브 사용 중 보호 해제 금지, 자식 회수, 마지막 세그먼트와 CSV 확정, 단일 종료를 확인한다. 실제 디스크 고갈이나 무응답 유도는 하지 않는다.
9. **성능과 종료 증거를 남긴다.** [측정 계획](PERFORMANCE_TEST_RESULTS.md)대로 용량을 확인하고 각 부하·반복 구간의 시작·종료와 사용 채널을 기록한다. 25~29번 화면은 실제 사용자 검증 때만 새 이름으로 저장한다. 자격 증명과 사용자 경로가 보이면 공개하지 않는다. 이번 작업에 실제 화면 캡처는 없다. 종료 시 앱과 직접 시작한 시험 송출, 시험 MediaMTX, 경로를 재검증한 전용 PostgreSQL만 정상 종료한다.

## 6. 작업 트리와 종료

git status --short --untracked-files=all, git diff, git diff --cached, git diff --check와 신규 파일 공백을 확인했다. 추적 변경은 14개(기존 fixture SQL 제거 포함)다. 최초 신규 후보 18개는 DiagnosticsTests 2개, Services/DiagnosticsCsv.cs, Tests 5개, WatchdogTests 3개, scripts/Validate.ps1, 이 문서 및 연결 문서 3개와 CSV 2개다. 최초 작업에서 PROJECT_STATUS.md는 기존 무시 상태로 로컬에서 갱신했다. 보완 검증은 기존 보고서 4개를 갱신하고 보완 보고서와 집계 CSV를 추가했다. 기존 감사·A/B/C 문서, 기존 사용자 파일과 시험 단언을 보존했다. 스테이징, 자동 commit·push·merge 및 18단계 착수는 하지 않았다.

VMS-FIX-D-END
