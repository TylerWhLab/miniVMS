# 장애 분석과 조치 근거

[최초 감사](REQUIREMENTS_AUDIT.md)에서 발견한 위험과 후속 재현을 구분한다. 아래 수정은 기존 Git 이력의 조치다. 대안은 설계 비교용이며 각 대안을 모두 시험했다는 의미는 없다. 재현은 [격리 환경](INSTALLATION.md)의 폐기용 데이터에 한한다.

## 1. 달성할 수 없는 공간 목표 · Fix A

- **재현** · 총 100 GiB 대역에서 최소 여유 101 GiB를 주자 수정 전 미리보기에 후보 3개가 나왔다. 양수와 범위만 검사하면 아무리 지워도 목표를 달성할 수 없다.
- **선택** · 목표를 임의로 낮추면 사용자가 승인한 조건이 달라진다. `RecordingRetentionPolicy.SpaceError`와 `StorageManagementService.Measure`로 사용자 총량·볼륨을 비교하고 `DatabaseService.SaveRetentionPolicyAsync`에서 저장을 거절한다. 저장 이후에도 공간 후보 산출과 삭제 시 재검사한다.
- **근거** · Fix A A01~03, Safety 13~35. 수정 후 해당 후보 0개. 실볼륨 교체·할당량 변경 및 최종 확인 뒤 타 프로세스의 쓰기는 미검증이다.

## 2. 첫 DB 선점 실패 뒤 후속 파일 삭제 · Fix A

- **재현** · 격리 DB에서 첫 DELETING 전이를 트리거로 거부했다. 기존 수동 배치는 후속 파일 한 건을 삭제했다. 개별 파일 검사로는 선행 결과 불명을 배치 전체에 전달할 수 없었다.
- **선택** · 오류 로그만 남기고 계속하면 판단이 불확실한 상태에서 삭제량이 늘어난다. `RecordingDeletionService.DeleteItemAsync`와 `RecordingDeletionItemResult.MustStop`이 FAILED·RECOVERY_REQUIRED를 공통 중단 조건으로 사용한다. 미처리는 NOT_PROCESSED로 구별한다. `BeginAutomatic`도 복구 미완료 시 차단한다.
- **근거** · Safety 4~12, isolated-db의 DB 11~16, Shutdown 38~39. 선점 실패·응답 유실 대역·결과 커밋 실패 후 나머지 보존과 재점검을 확인했다. 파일과 DB를 함께 롤백할 수는 없다.

## 3. 녹화 등록 응답 유실과 중복 · Fix A

- **조건** · 초기 감사에서 목록 오프셋 전진 뒤 등록이 실패하면 재시작 시 재처리 정보가 부족함을 확인했다. 실제 운영 영상 유실 사례는 확인하지 않았다. 시험에서는 테이블 이름 변경 등으로 DB 등록을 막고 복구했다.
- **선택** · 모든 MP4를 일괄 삽입하면 미완성 파일도 노출된다. `RecordingJournal.Save` 성공 뒤 오프셋을 전진시킨다. `ReplayAsync`가 파일을 검증하고 `DatabaseService.InsertRecordingAsync`는 경로와 내용이 모두 일치할 때만 기존 ID를 허용한다. `Confirm`은 같은 항목 ID만 지운다.
- **근거** · Safety 37~46, Shutdown 55~57. 등록 보류 보호와 복구 후 한 행을 확인했다. 저널 확정 전 전원 단절과 대량 적체는 미검증이다.

## 4. 종료 직전 감시 전환 로그 누락 · Fix B

- **재현** · 마지막 ResultUpdated 안에서 StopAsync를 호출하고 여덟 번째 쓰기를 TaskCompletionSource로 지연했다. 전환 통지는 끝났지만 같은 종료 토큰으로 DB 쓰기가 취소되어 총 9개 중 8개만 남았다.
- **선택** · 고정 Sleep은 기록 완료를 보장하지 않는다. `StorageMonitoringService.CheckAsync`가 발행한 검사 로그는 `LogAsync`의 독립 3초 제한으로 시도하고 `RunAsync`에서 종료 로그까지 기다린다.
- **근거** · Fix B 2절·ShutdownTests에서 동일 조건 9/9, 반복 WARNING 1개. DB 자체가 불통이면 기록 유실 가능성이 남는다.

## 5. 재생 반환 지연과 종료 자원 소유권 · Fix B

- **조건** · 이전 순차 종료는 재생 정리가 지연되면 녹화 중지 요청도 늦어지는 구조였다. 실제 네이티브 교착 재현 기록은 없다. 비표시 STA에서 검증 작업을 지연시키고 종료를 요청했다.
- **선택** · 시간 초과 뒤 강제 Dispose하면 사용 중인 핸들이 풀릴 수 있다. `MainWindow.ShutdownAsync`는 양쪽 중지를 먼저 시작하고 `RecordingWindow.ReleasePlaybackAsync`가 보호 경로와 작업 반환을 확인한다. `ShutdownSteps`가 실패를 분리한다.
- **근거** · Shutdown 40~57. 합성 MP4의 실제 LibVLC 재생·정지와 독점 열기, 지연 중 녹화 자식 대역의 중지 요청을 확인했다. 실제 동시 부하 종료와 장치 무응답은 NOT_RUN이다.

## 6. 인증 주소 보존과 DPAPI · Fix B

- **조건** · 기존 평문이 DB와 편집 화면, FFmpeg 인수에 남을 가능성을 코드에서 확인했다. 실제 유출 사고를 확인한 것은 아니다. 시험용 표식으로 유지·교체·손상값·로그 가림을 검사했다.
- **선택** · 일괄 변환은 공유 DB를 쓰는 다른 계정의 접근을 바꿀 수 있다. `RtspAddress.Store/Load/Edit`는 인증 표식이나 쿼리가 있는 주소를 CurrentUser로 보호하며 기존 평문은 명시적 전환을 기다린다. `DiagnosticText.Redact`로 로그를 가린다.
- **근거** · Shutdown 15~30, Camera 14·29, Diagnostics 14. 같은 계정에서의 보호와 표시 검증 범위다. 다른 계정·PC는 NOT_RUN이며 기존 백업·프로세스 명령줄·실행 중 메모리에 노출 가능성이 남는다.

## 7. 정책 변경 중 새 WAITING 소실 · Fix C

- **재현** · 동시 실행 순서를 기다리는 동안 정책을 바꾸는 시험에서 58개 통과 뒤 대기 상태 관찰이 시간 초과했다. Cancel이 동기적으로 이전 작업의 finally를 실행해 만든 새 WAITING을 뒤늦은 상태 정리가 덮었다.
- **선택** · 지연을 늘리는 방식에는 실행 순서 보장이 없다. `CameraReconnectService.ApplyPolicy`에서 기존 상태를 먼저 정리한 다음 취소한다. `RunAsync`가 실제 반환할 때 점유를 풀고 새 정책을 평가한다. 소진 횟수와 ON 상태의 회복 검증을 보존한다.
- **근거** · CameraManagementTests/PolicyTests.cs, C 57~70. 최종 70개 두 차례 통과는 한 세트로 센다. 프레임·시간 대역이므로 현장 송출 지연은 미확인이다.

## 8. CreateFileW 접근 거부 · 시험 환경 수정

- **재현** · 기본 TEMP에서 Safety 3/59, isolated-db 72/83, Shutdown 37/57에 멈췄다. `RecordingFileGuard`가 드라이브부터 속성 읽기와 공유 제한으로 상위 폴더를 여는데 다른 프로필에서 오류 5가 났다. 하위 파일 생성이 가능해도 보호 핸들이 열리지 않을 수 있다. `DeleteOneAsync`가 SQL 선점까지 가지 못했다.
- **선택** · ACL 변경·가드 완화 없이 같은 샌드박스 계정과 동일한 Debug DLL로 `-TempRoot`만 전용 고정 NTFS 경로로 바꿔 전체를 실행했다. 입력 84개의 SHA-256 차이 0건이다. 기본 TEMP 5/6, 자체 프로필의 새 루트 7/7 핸들이 열렸다.
- **근거** · [재검증 보고](REQUIREMENTS_FIX_D_RECHECK.md)와 [실행 CSV](evidence/recheck-summary.csv). 해당 세 시험 59/59, 83/83, 57/57. 제품 수정 없이 해결했으며 거부를 일으킨 개별 ACL 항목은 미확인이다.

## 9. 진단 CSV 지속 비활성 제보 · 원인 미확정

첫 표본 전 비활성은 변경 전 Release의 비표시 창에서 재현했다. 관제·녹화·재생 4+4+4 계수를 주입했을 때 첫 표본 뒤 활성화되어 **지속 비활성은 재현되지 않았다**. 실제 부하와 물리 클릭은 NOT_RUN이다.

항상 활성화하면 표본 부재와 중복 쓰기 상태가 가려진다. 현행 `DiagnosticsWindow.UpdateButtons`와 `SaveAsync`는 표본·파일 작업·종료 조건을 구분하고 안내한다. Diagnostics 1~22의 저장·취소·오류·종료 근거는 [시험 기록](TEST_REPORT.md)에 있다. 실제 재현 시 빌드, 모달 창, Dispatcher 응답, 표본 시각, 파일 작업과 채널 상태를 함께 기록한다. 원인 해결 판정은 NOT_VERIFIED다.

### 이력 대조

저장소의 `REQUIREMENTS_FIX_A.md`(ad9953f), `REQUIREMENTS_FIX_B.md`(0081639), `REQUIREMENTS_FIX_C.md`(9c601ba), [Fix D](REQUIREMENTS_FIX_D.md)(e87a081) 순으로 대조했다. A의 초기 원본 DB 기대값 실패와 호환 사본 기록은 후속 원본 시험 수정과 분리한다. C 시점에 제외됐던 Tests·WatchdogTests는 D에 추적되며 이전 이벤트 트리거 대신 시험별 준비 코드를 쓴다.
