# 호출 순서와 오류 경계

`e87a081`의 창 코드와 `Services/` 기준이다. 화살표는 호출·이벤트·결과의 인과관계다. Dispatcher 전환, 내부 잠금과 로그는 핵심 지점만 표시한다. 일부 참여자는 소유 객체와 작업자를 묶었다. 실제 실행 추적이나 시간 측정 자료는 아니다.

## Q1 · 관제 연결과 수동 해제

```mermaid
sequenceDiagram
    participant W as MainWindow
    participant S as CameraStreamSession
    participant H as CameraWatchdogService
    participant P as MediaPlayer
    W->>W: ConnectTest_Click → PlayCameraStreamAsync
    opt 다른 슬롯이 필요함
        W->>W: 확인 후 AssignSlotAsync 및 이전 세션 정리
    end
    W->>S: StartAsync
    S->>S: 기존 재접속 취소와 이전 작업 대기
    S->>H: RegisterConnection으로 세대 교체
    S->>P: StopPlayer 후 새 감시 구독
    alt 주소와 세대 및 연결 의도 유효
        S->>P: Play로 TCP 미디어 요청
        P-->>H: CameraPlayerMonitor 이벤트와 통계
    else 주소 오류 또는 요청 취소
        S->>H: 오류 또는 취소 신호
    end
    W->>S: DisconnectTest_Click → StopByUser
    S->>H: StopByUser
    S->>S: 예약 취소 후 StopAfterAsync
```

`MainWindow.Slots.cs`에서 교체 실패 시 새 연결을 중단한다. 재생 요청 반환값만으로 ONLINE을 만들지 않는다. 해제와 녹화 중지는 독립적이다.

## Q2 · Watchdog와 재접속

```mermaid
sequenceDiagram
    participant H as CameraWatchdogService
    participant R as CameraReconnectService
    participant S as MainWindow와 세션
    H->>H: PollAsync → CheckAll → Evaluate
    H-->>R: OnHealth
    alt 연결 의도와 장애 및 재시도 여유
        R->>R: Evaluate → RunAsync 지연 및 동시 실행 대기
        R->>S: ReconnectAsync
        S->>R: ConnectAsync에서 TryBegin
        R->>H: 새 연결 세대 등록
        S->>S: 현재 요청 확인 후 Stop과 Play
        H-->>R: 영상 진행과 안정화 통지
        R->>R: 검증 후 RECOVERED 또는 다음 재평가
    else 일시 버퍼링 또는 중지
        R->>R: 신규 시도 생략 또는 취소
    end
    opt 정책 변경
        R->>R: ApplyPolicy로 상태 정리 후 취소와 재평가
    end
```

OFFLINE·ERROR·STALLED가 장애 대상이다. 이전 연결 호출이 반환할 때까지 점유를 보존하며 소진한 시도는 복원하지 않는다. ON 유지 중 이미 회복된 같은 세대는 안정화 검증을 계속한다.

## Q3 · 녹화 시작, 중지와 예기치 않은 종료

```mermaid
sequenceDiagram
    participant W as MainWindow
    participant M as RecordingManager
    participant R as RecordingService
    participant F as FFmpeg
    W->>M: StartAsync 또는 StartAllAsync
    M->>M: Enqueue → StartCoreAsync
    M->>R: StartAsync
    R->>R: 도구와 주소 확인 후 세션 예약
    R->>F: Start 후 stderr 소비
    R-->>W: 매니저를 통한 상태 통지
    R->>R: MonitorAsync에서 종료 감시와 ScanAsync
    alt 사용자 중지
        W->>M: StopAsync 또는 StopAllAsync
        M->>R: StopCoreAsync → StopAsync
        R->>F: q 전송과 종료 대기
        opt 시간 초과 또는 입력 실패 후 생존
            R->>F: TerminateAsync로 소유 프로세스 종료 요청 및 반환 대기
        end
    else 비정상 종료
        F-->>R: 예기치 않은 종료 또는 오류 코드
    end
    R-->>W: 종료 상태와 정상 여부 통지
    R->>R: 마지막 ScanAsync
```

시작 실패 시 생성한 프로세스와 세션을 정리한다. 종료 대기 기본 15초 후 강제 종료 요청이 거절돼도 소유권을 버리지 않는다. 정상은 중지 요청과 코드 0이 모두 필요하다. REC 해제는 마지막 파일 등록 완료보다 빠를 수 있다. 자동 재녹화는 없다.

## Q4 · 등록과 재시작 복구

```mermaid
sequenceDiagram
    participant R as RecordingService
    participant J as RecordingJournal
    participant W as 매니저와 MainWindow
    participant D as DatabaseService
    R->>R: ProcessSegmentListAsync → TrySegment와 VerifyVideoAsync
    R->>J: Save로 식별값과 결과 영속화
    J-->>R: 항목 ID
    R->>W: RegisterAsync → SegmentCompleted
    W->>D: SaveRecordingSegmentAsync → InsertRecordingAsync
    alt 등록 ID 확인
        W-->>R: RecordingId
        R->>J: Confirm
    else 등록 미확인
        R->>J: RequestRecovery
    end
    J->>D: RunAsync에서 CheckConnectionAsync
    J->>J: 최초 AuditListsAsync와 ReplayAsync 재검증
    J->>D: InsertRecordingAsync
    D-->>J: 신규 또는 일치하는 기존 ID
    J->>J: Confirm
```

불완전한 마지막 줄은 대기한다. 형식 오류는 제외하고 검사 결과가 거짓이면 ERROR로 기록한다. 파일 검사·저널 저장 예외가 재시도 뒤에도 계속되면 세션 등록을 중단하고 CSV를 보존한다. DB 예외는 즉시 한 번 더 시도한다. 복구 시 범위·파일·행 불일치나 DB 장애면 보류가 남는다.

## Q5 · 검색, 단일 재생, Seek와 연속 전환

```mermaid
sequenceDiagram
    participant W as RecordingWindow
    participant D as DatabaseService
    participant C as PlaybackChannel
    participant P as MediaPlayer
    W->>D: SearchAsync → SearchRecordingsAsync
    D-->>W: 완료 구간
    W->>W: 버전 확인 후 목록과 RenderTimeline
    W->>C: PlayRecording → UpdateSingle → Update
    C->>C: RunAsync → OpenAsync에서 읽기 보호
    C->>D: CanPlayAsync
    alt 현재 요청이며 검증 통과
        C->>P: Play 후 Sample에서 위치 설정
        W->>C: 슬라이더 이동으로 UpdateSingle 또는 타임라인 PlayRecording
        C->>P: 새 요청의 Time 적용
        P-->>C: EndReached
        C-->>W: ENDED
        W->>W: PositionTimer_Tick에서 조건부 다음 PlayRecording
    else 오류 또는 취소
        C->>C: 이전 결과 폐기 또는 오류 상태와 파일 정리
    end
```

검색 오류는 UI에 표시한다. 단일 타임라인은 검색 시작일 기준이며 빈 구간 클릭은 안내한다. 목록 다음 파일이 있고 일시정지 중이 아니어야 자동 전환한다. 오류에서는 타이머를 멈춘다.

## Q6 · 다중 동기화

```mermaid
sequenceDiagram
    participant W as RecordingWindow
    participant M as MultiChannelPlaybackService
    participant T as MasterPlaybackClock
    participant C as 채널별 PlaybackChannel
    W->>M: 검색 후 Register
    M->>T: Reset 후 첫 시작점으로 Seek
    W->>M: Play 또는 SeekAll에서 Seek
    M->>T: Prepare에서 Pause와 Seek
    M->>C: UpdateChannels로 파일과 오프셋 전달
    loop PositionTimer_Tick
        W->>M: Tick
        M->>T: Current 읽기
        M->>C: 트랙 Find 후 Update
        C-->>M: 채널 상태
        opt 준비 완료 또는 대기 한도 도달
            M->>M: CompleteSeek와 재개 여부 적용
        end
        M-->>W: 변경된 상태 통지
    end
```

준비 중 PAUSED·NO_RECORDING·ERROR는 대기 종료 가능한 상태다. 5초 상한 후에도 개별 채널 오류가 사라졌다고 볼 수 없다. 빈 구간은 NO_RECORDING, 다음 구간은 공통 시각에 맞춰 연다. `PlaybackSynchronization.ShouldCorrect`의 임계값은 [구조 문서](ARCHITECTURE.md)에 있다.

## Q7 · 비파괴 정합성 검사

```mermaid
sequenceDiagram
    participant W as RecordingIntegrityWindow
    participant I as RecordingIntegrityService
    participant D as DatabaseService
    participant F as 파일과 저널
    W->>I: CheckAsync
    I->>D: GetIntegrityRowsAsync
    I->>F: Snapshot과 Scan
    I->>D: GetIntegrityRowsAsync 재조회
    I->>F: 세션과 보류 및 식별값 재대조
    I-->>W: 안정된 분류와 제외 건수
```

변경 중인 항목은 미루며 최근 2분 이내 생성·수정 등 미등록 파일의 유예 조건이 있다. 접근 오류와 누락을 구분한다. 자동 등록·삭제는 하지 않는다.

## Q8 · 수동과 자동 삭제의 합류점

```mermaid
sequenceDiagram
    participant W as RecordingRetentionWindow
    participant A as AutomaticRetentionService
    participant X as RecordingDeletionService
    participant D as PostgreSQL
    participant G as RecordingFileGuard
    alt 수동
        W->>W: PreviewAsync 결과 선택과 확인
        W->>X: DeleteAsync 및 TryBegin
    else 자동
        A->>A: CheckAsync에서 동의와 주기 및 디스크 확인
        A->>X: BeginAutomatic
        A->>A: ExecuteAsync에서 후보와 상한 확인
    end
    X->>X: DeleteItemAsync에서 예약 후 DeleteOneAsync
    X->>G: Open과 Verify
    X->>D: ID 잠금과 조건부 DELETING 확정
    X->>D: 별도 트랜잭션과 재검사
    alt 삭제 조건 유지
        X->>G: DeleteVerified 및 부재 확인
        X->>D: FinishAsync로 DELETED와 커밋
    else 정책 변경 등으로 제외
        X->>D: COMPLETED 복원과 사유
    end
    opt 선점 또는 처리 결과 불확실
        X->>X: 후속 중단 및 복구 필요 표시
    end
```

수동은 내부 반복, 자동은 `ExecuteAsync`에서 서비스에 건별로 위임한다. 보호 실패 시 삭제에 진입하지 않는다. 복구는 [상태도 D1](DATABASE.md) 참조.

## Q9 · 정상 종료

```mermaid
sequenceDiagram
    participant W as MainWindow
    participant R as 녹화와 재생
    participant B as 서비스와 창 작업
    participant L as 관제 세션
    participant E as 공유 엔진과 DB
    W->>W: MainWindow_Closing에서 최초 닫기 보류
    W->>R: DisposeAsync와 ShutdownAsync 시작
    W->>B: 삭제와 보존 및 진단과 감시 중지 요청
    W->>B: 저널 취소와 창 작업 정리
    W->>L: BeginShutdown과 StopLiveAsync
    R-->>W: 마지막 세그먼트 처리와 재생 보호 반환 결과
    L-->>W: 재접속과 감시 및 슬롯 정리 결과
    B-->>W: 초기화와 작업 및 CSV 종료 결과
    W->>W: Dispatcher 양보와 로그 완료 확인
    W->>E: 각각 안전 조건을 충족한 자원 해제
    alt 모두 완료
        W->>W: Close 재호출
    else 미확인
        W->>W: 실패 표시와 미확인 자원 유지
    end
```

겹쳐 실행되는 종료 작업의 완료 화살표는 의존성을 요약한다. 10초 안내 후에도 실제 반환을 기다린다. 네이티브 무응답을 포함하는 실환경 종료는 NOT_RUN이다.
