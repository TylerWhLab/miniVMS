# PostgreSQL 데이터 모델

기준은 `Services/DatabaseService.cs`의 `InitializeAsync`(DDL 102~234행), 읽기·쓰기 SQL과 `Services/RecordingDeletionService.cs`다. 운영 DB 조회나 스키마 변경 없이 소스에 정의된 초기화 완료 상태를 정리했다.

## E1 · 관계

```mermaid
erDiagram
    camera_groups ||--o{ cameras : contains
    cameras ||--o{ recordings : owns
    camera_groups {
        bigint id PK
        varchar name UK
    }
    cameras {
        varchar camera_id PK
        bigint group_id FK
        text rtsp_url
        timestamptz updated_at
    }
    recordings {
        bigint recording_id PK
        varchar camera_id FK
        text file_path UK
        timestamptz started_at
        timestamptz ended_at
        varchar status
        text deletion_stamp
    }
    event_logs {
        bigint id PK
        timestamptz occurred_at
        text message
    }
    recording_retention_policy {
        boolean singleton PK
        bigint minimum_gb
        timestamptz updated_at
    }
```

ERD에는 대표 열을 표시했다. 로그와 보존 정책은 독립 테이블이다. 아래는 전체 열이다. `?`만 NULL 허용, IDENTITY는 모두 GENERATED ALWAYS AS IDENTITY, 별도 표기 없는 열에는 명시적 기본값이 없다.

|테이블|컬럼과 타입|키·기본값·제약|
|---|---|---|
|camera_groups|id BIGINT, name VARCHAR(100)|id IDENTITY PK, name UNIQUE|
|cameras|camera_id VARCHAR(50), name VARCHAR(100), group_id BIGINT|camera_id PK, group_id → camera_groups.id 기본 NO ACTION|
|cameras|ip_address VARCHAR(45), rtsp_url TEXT, updated_at TIMESTAMPTZ|두 문자열 기본 빈 값, 시각 NOW()|
|event_logs|id BIGINT, occurred_at TIMESTAMPTZ, level VARCHAR(20), message TEXT|id IDENTITY PK, 시각 NOW()|
|recordings|recording_id BIGINT, camera_id VARCHAR(50), file_path TEXT|recording_id IDENTITY PK, fk_recordings_camera → cameras.camera_id ON DELETE RESTRICT, 경로 UNIQUE|
|recordings|started_at TIMESTAMPTZ, ended_at TIMESTAMPTZ?, duration_seconds INTEGER?, file_size_bytes BIGINT?|chk_recording_time은 종료 ≥ 시작, chk_recording_duration과 chk_recording_size는 각각 0 이상. NULL 허용|
|recordings|status VARCHAR(20), error_message TEXT?, created_at TIMESTAMPTZ|기본 RECORDING, chk_recording_status는 아래 7종, 생성 CURRENT_TIMESTAMP|
|recordings|deleted_at TIMESTAMPTZ?, deletion_reason TEXT?, deletion_error TEXT?, deletion_stamp TEXT?|결과 확인 시각·사유·삭제 오류·원본 식별. 녹화 오류와 분리|
|recording_retention_policy|singleton BOOLEAN, age_enabled BOOLEAN, days INTEGER|PK 기본 TRUE와 CHECK(singleton)으로 최대 한 행. 기간 기본 FALSE, 30일, 허용 7/15/30/60/90|
|recording_retention_policy|space_enabled BOOLEAN, minimum_gb BIGINT, updated_at TIMESTAMPTZ|기본 FALSE, 20, CURRENT_TIMESTAMP. 최소값 1~8589934591, 단위 GiB|

최초 CREATE의 상태 4개에 이어 ALTER로 삭제 열을 보강한다. `pg_constraint`에서 이름과 DELETE_FAILED 포함 여부를 확인하고 필요한 경우 상태 CHECK를 교체한다. 기존 DB의 모든 임의 스키마 차이를 교정하는 도구는 아니다.

**명시적 인덱스** · PK와 UNIQUE 외에 다음 5개가 있다. 실행 계획과 대량 처리 속도는 미측정이다.

|이름|테이블과 키|
|---|---|
|idx_event_logs_occurred_at|event_logs(occurred_at DESC). 최근 로그 조회 SQL 자체는 id DESC|
|idx_recordings_camera|recordings(camera_id)|
|idx_recordings_started_at|recordings(started_at)|
|idx_recordings_camera_started|recordings(camera_id, started_at DESC)|
|idx_recordings_status|recordings(status)|

## 시각과 검색

`RecordingService.TrySegment`는 파일명의 세션 접두사 뒤 현지 시각을 해석한다. CSV의 종료와 시작 차로 ended_at을 계산하며 duration_seconds는 반올림한다. `InsertRecordingAsync`는 UTC로 변환한다. 검색은 `MasterPlaybackClock.DayBoundary`로 로컬 자정과 종료일 다음 자정을 각각 UTC로 바꾼다. 무효 시각은 분 단위로 전진하고 중의적인 시각은 큰 오프셋을 택한다. 일광절약시간 경계의 하루 길이가 달라질 수 있다.

`SearchRecordingsAsync` 배열 오버로드의 조건이다. $1은 ID 1~4개, $2는 시작, $3은 배타적 상한이다.

```sql
WHERE camera_id = ANY($1)
  AND status = 'COMPLETED'
  AND isfinite(started_at) AND isfinite(ended_at)
  AND ended_at > started_at
  AND started_at < $3 AND ended_at > $2
ORDER BY camera_id, started_at, recording_id
```

자정 전 시작해 다음 날까지 이어지는 파일도 겹치면 포함한다. 검색 시작에 끝나거나 상한에서 시작하면 제외한다. 제약이 허용하는 길이 0도 검색에서 빠진다. 열기 직전 `CanPlayAsync`가 ID·카메라·경로·양 끝 시각과 상태를 재확인한다.

## 충돌 처리와 정책 범위

- `RenameGroupAsync`와 `DeleteGroupAsync`는 ID와 시스템 열 `xmin::text`를 비교한다. 삭제에는 소속 없음도 필요하다. 카메라 저장 시 이름과 지정된 그룹 ID를 FOR SHARE로 확인한다. UI 신규 등록은 중복 덮어쓰기를 금지한다.
- `UpdateCameraAsync`와 `DeleteCameraAsync`는 기대 버전이 주어지면 updated_at을 비교한다. ID 변경은 거절하며 유지 모드에서는 기존 rtsp_url을 다시 쓰지 않는다. 외부 쓰기가 버전을 유지하거나 기대값이 NULL이면 충돌 검출에 한계가 있다. `Models/RtspAddress.cs`가 보호할 주소에 DPAPI CurrentUser를 적용한다.
- `SaveRetentionPolicyAsync`는 singleton UPSERT 시 clock_timestamp와 종전 값 + 1μs 중 큰 값으로 버전을 전진시킨다. 저장 자체에 이전 버전을 요구하는 CAS 조건은 없다. 자동 승인·주기·상한과 볼륨 정보는 조건에 따라 사용자별 `retention-{key}.json`에 저장한다. `LoadRetentionPolicyAsync`는 시각과 기본 정책 네 값이 일치할 때만 로컬 값을 결합한다.
- key는 서버·포트·DB·사용자·검색 경로·녹화 루트에서 비밀번호를 제외하고 산출한다. 저널 Scope에도 사용한다. `reconnect-{key}.json`은 별도 설정이다. 임시 파일 교체와 DB 커밋은 독립적이라 실패하면 버전 불일치로 승인이 무효가 될 수 있다.

## D1 · 녹화 이력과 복구

```mermaid
stateDiagram-v2
    [*] --> COMPLETED : 검증 성공 등록
    [*] --> ERROR : 영상 검사 실패 등록
    COMPLETED --> DELETING : 조건부 선점
    DELETING --> DELETED : 부재 확인과 커밋
    DELETING --> COMPLETED : 취소 또는 원본 확인
    DELETING --> DELETE_FAILED : 식별 불확실
    DELETE_FAILED --> COMPLETED : 원본 재확인
    DELETE_FAILED --> DELETED : 시작 시 부재 확인
```

RECORDING과 INTERRUPTED도 허용된다. 현행 세그먼트 경로는 완료 행에 대해 COMPLETED 또는 ERROR를 직접 등록한다. ACTIVE·PENDING·ORPHAN은 검사 결과다. 녹화 프로세스 종료만으로 INTERRUPTED를 쓴다고 해석하지 않는다.

1. 저널은 `.registration/<파일명>.json`에 항목 ID, 범위, 파일 식별값, 행과 체크섬을 둔다. 임시 파일 Flush(true) 후 이동한다. `InsertRecordingAsync`는 경로 충돌 시 삽입을 생략하고 카메라·경로·시각·길이·크기·상태·오류까지 동일한 행의 ID만 허용한다. NULL 오류는 IS NOT DISTINCT FROM으로 비교한다. ID 확인 후 같은 저널 ID만 제거한다. 다른 내용은 덮어쓰지 않는다.
2. `ReplayAsync`는 범위, 경로 구조, 체크섬, 식별·크기, 완료 영상의 재검사를 거친다. 저널 이전의 중단, CSV만 남은 경우와 오래된 RECORDING은 수동 대조가 필요하다. 체크섬은 영상 무결성 인증이 아니다.
3. `DeleteOneAsync`는 예약과 핸들 확인 후 녹화 ID별 `pg_try_advisory_lock`을 확보한다. 조건부 UPDATE로 DELETING을 먼저 확정한다. 다음 트랜잭션에서 잠금 대기 2초, 정책 SHARE와 recordings SHARE ROW EXCLUSIVE로 정책·중복·보류·사유를 재검사한다. `DeleteVerified` 뒤 `FinishAsync`가 상태와 오류·deleted_at을 갱신하고 커밋한다. 세션 잠금은 명시적으로 해제한다.
4. 파일 삭제는 SQL 롤백으로 되돌릴 수 없다. FAILED 또는 RECOVERY_REQUIRED면 남은 배치를 중단한다. `RecoverAsync`는 DELETING·DELETE_FAILED에 대해 `RecoverOneAsync`에서 FOR UPDATE와 식별값을 사용한다. 원본 일치 시 COMPLETED, 시작 시 부재 확인은 DELETED, 불확실하면 DELETE_FAILED 또는 갱신 전 상태를 남긴다. 재확인 시각은 실제 삭제 순간과 다를 수 있다. 복구 중 추가 삭제는 없다.

[삭제·등록 시퀀스](SEQUENCE_DIAGRAMS.md) · [격리 DB 근거](TEST_REPORT.md)
