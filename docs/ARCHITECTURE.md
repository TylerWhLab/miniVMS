# 실행 구조와 자원 수명

`e87a081` 기준. `App.xaml`의 StartupUri는 `MainWindow.xaml`이다. XAML 이벤트를 창의 코드 비하인드가 받아 `Services/` 객체를 직접 조립하고 `Models/` 상태를 바인딩한다. `MainWindow.Slots.cs`와 `RecordingWindow.Multi.cs`는 각각 해당 창의 partial 클래스다. 별도 서버 계층이나 MVVM 프레임워크를 전제하지 않는다.

## A1 · 프로세스와 의존성

```mermaid
flowchart TB
  subgraph App[WPF 단일 앱]
    Main[MainWindow] --> Slots[CameraStreamSession]
    Main --> Rec[RecordingManager]
    Main --> Play[RecordingWindow]
    Main --> Store[StorageWindow]
    Main --> Diag[SystemDiagnosticsService]
    Slots --> Engine[공유 LibVLC]
    Play --> Engine
    Slots --> Watch[CameraWatchdogService]
    Watch --> Retry[CameraReconnectService]
    Retry --> Slots
    Rec --> RS[RecordingService]
    Store --> Guard[RecordingDeletionService]
    Mon[StorageMonitoringService] --> Auto[AutomaticRetentionService]
    Auto --> Guard
    Play --> DB[DatabaseService]
    Diag --> DB
    Guard --> DB
  end
  Engine -->|관제 입력| Source[RTSP 원본]
  RS -->|자식 실행| F[FFmpeg와 ffprobe]
  F --> Source
  DB -->|NpgsqlDataSource| PG[(PostgreSQL)]
  Guard --> Disk[(로컬 NTFS)]
```

화살표는 사용·통지 관계다. LibVLCSharp.WPF의 VideoView에 MediaPlayer를 붙인다. WinForms 패키지 참조도 있지만 창은 WPF다. RTSP 송출기와 PostgreSQL은 앱 수명 밖에 있다.

## A2 · 하나의 세그먼트가 재생되기까지

```mermaid
flowchart LR
  RT[RTSP] -->|TCP| VLC[LibVLC]
  VLC --> Tile[관제와 프레임 통계]
  RT -->|별도 TCP 입력| FF[FFmpeg]
  FF --> Video[MP4]
  FF --> CSV[세션 CSV]
  CSV --> Scan[완결 행과 경로 검사]
  Video --> Probe[ffprobe와 파일 식별]
  Scan --> Probe
  Probe --> Journal[등록 저널]
  Journal -->|신규 또는 재시도| Row[(recordings)]
  Row -->|ID 확인| Done[해당 저널 제거]
  Row -->|완료 구간 검색| Timeline[채널별 시간표]
  Timeline --> Channel[PlaybackChannel]
  Video -->|읽기 보호| Channel
  Channel --> VLC
```

- **관제** · `SyncSlots`는 빈 자리만 ID 순으로 배정한다. `PlayCameraStreamAsync`가 연결하고 `AssignSlotAsync`는 교체 게이트 안에서 이전 세션 반납을 기다린다. 슬롯과 실제 카메라 ID를 분리해 관제 밖 녹화가 유지된다. `CameraStreamSession.ConnectAsync`는 이전 작업, 주소·등록 상태와 revision을 검사하고 이전 Stop보다 먼저 감시 세대를 바꾼다. `CameraPlayerMonitor`가 세대별 이벤트와 프레임 수를 제공한다.
- **감시** · `CameraWatchdogService.Evaluate`는 2초 주기로 디코드 또는 표시 프레임 증가를 비교한다. 진행이 4초 이상 유지되면 ONLINE, 정상 수신 후 10초 버퍼링 또는 무진행은 STALLED 조건이다. `CameraReconnectService.Evaluate`는 연결 의도가 남은 장애만 예약한다. 기본 2초부터 두 배, ±20% 변동 후 60초 상한, 최대 10회, 동시 2대, 연결 제한 15초다. `ApplyPolicy`는 소모 횟수를 보존하고 이전 토큰을 취소한다. 영상 회복과 10초 안정화 확인을 분리한다. 녹화 재시작은 수행하지 않는다.
- **녹화** · `RecordingManager.Enqueue`가 카메라별 선행 Task를 기다린다. `StartAllAsync`는 대상을 병렬로 요청하고 개별 실패를 기록한다. `RecordingService.StartAsync`는 비디오 하나를 무음 복사하고 30초를 분할 목표로 준다. 셸 없이 ArgumentList로 전달하며 stderr를 비동기 소비한다. FFmpeg stdout은 리디렉션하지 않는다. 검사기 stdout·stderr는 따로 읽는다. `MonitorAsync`는 종료 통지와 마지막 목록 처리를 분리한다.
- **등록** · `ProcessSegmentListAsync`는 줄바꿈까지 읽고 세션·시간·크기와 첫 영상 스트림을 검사한다. `RecordingJournal.Save` → `RegisterAsync` → `SaveRecordingSegmentAsync` → `DatabaseService.InsertRecordingAsync` → `Confirm` 순이다. `RunAsync`는 시작·등록 실패·진단 DB ERROR 이후 ONLINE 전환 시 요청을 받아 30초 타이머에서 회당 최대 두 차례 복구를 시도한다. 이전 CSV와 미완료 이력은 경고 대상이다. [DB 경계](DATABASE.md) 참조.
- **검색·재생** · `RecordingWindow.SearchAsync`는 검색 CTS와 버전으로 늦은 응답을 거른다. 단일은 목록과 첫 채널, 동시는 `MultiChannelPlaybackService.Register`와 `PlaybackTimeline.Find`를 쓴다. 100ms DispatcherTimer에서 `PositionTimer_Tick`이 상태와 커서를 갱신한다. `MasterPlaybackClock`은 단조 경과 시간에 배속을 적용한다. `PlaybackChannel.Sample`은 다중 재생에서 약 1초마다 비교하며 절대 오차 1초 초과, 마지막 이동 후 3초 이상이면 보정한다. 500ms는 목표값이고 준비 대기는 5초다. 이 값들은 측정 성과가 아니다.
- **저장소** · `StorageMonitoringService`는 첫 검사 뒤 30초 주기와 즉시 요청을 직렬 처리한다. 볼륨 조회와 창의 MP4 집계를 분리한다. `RecordingIntegrityService.CheckAsync`는 전후 DB 행·보류·세션·파일 변화를 대조한다. `RecordingRetentionService.PreviewAsync`의 후보를 수동과 자동이 각각 재검사한다. `AutomaticRetentionService`는 시작 60초 보호와 동의·한도 검사를 거쳐 공용 삭제 서비스에 맡긴다.
- **진단** · `SystemDiagnosticsService.RunAsync`는 기본 5초, 최근 720개다. `ReadResources`는 Dispatcher로 UI 상태를 얻고 DB는 약 30초마다 별도로 확인한다. `RecordingManager.MeasureFfmpeg`는 소유한 자식만 센다. `DiagnosticsCsv`는 연속 기록에서 대기 64개와 단일 소비자를 사용한다. 초과·기록 오류를 표시하며 중지할 때 수락한 표본의 처리를 기다린다.

## 동시성에서 지켜야 할 경계

|소유자|경합과 보호|해제 기준|
|---|---|---|
|MainWindow와 슬롯|`_slotGate`, 세션별 `_tail`, `_playerAccess`, SessionId로 교체·네이티브 호출·늦은 이벤트를 제어|세션 Stop과 이벤트 해제, 뷰 분리·플레이어 정리 후 슬롯 뷰 반환|
|RecordingManager|ID별 대기 작업과 소유 프로세스. REC는 프로세스 상태를 Dispatcher에서 다시 조회|종료 미확인 시 중복 시작 차단. 종료·마지막 스캔을 기다림|
|RecordingWindow|채널마다 길이 1의 최신 요청 큐, Session과 FileVersion 검사|`OpenPlayback`의 읽기 핸들이 파일 사용권(lease)이다. 일시정지에도 유지하고 `CloseFile`의 Stop이 반환해야 닫음|
|삭제 서비스|수동·자동·복구가 공용 게이트 사용. `ReserveDeletion`으로 활성 세션 제외와 새 재생 차단|파일 보호와 DB 결과 처리 뒤 예약 반환. 결과 불명 시 배치 중단|
|창·DB|`WindowWork`가 창을 닫은 뒤 남은 작업도 추적. UI 통지와 DB 기록 완료는 별개|취소 요청 뒤 실제 Task와 로그가 끝나야 풀 해제|

## 기동과 종료

1. `MainWindow_Loaded` → `InitializeMainAsync`에서 Core·공유 LibVLC와 Watchdog를 시작한다. DB 환경변수를 읽고 스키마 초기화, 재접속 정책 로드, 삭제 복구, 그룹·최근 이벤트 로드, 자동 보존 객체 생성과 슬롯 갱신 요청을 진행한다.
2. `InitializeRecordingManager`에서 저널 작업과 이벤트를 연결한다. 설정 누락·VLC 오류는 초기 반환하며 DB 예외 후에도 DB 객체가 있으면 녹화 초기화를 시도할 수 있다. Loaded의 finally는 종료 중이 아니면 재접속·저장소 감시·존재하는 자동 보존·진단을 시작한다. 서비스 시작 자체가 DB 정상 증거는 아니다.
3. `MainWindow_Closing`은 최초 닫기를 보류하고 입력을 막는다. `ShutdownAsync`가 녹화·재생부터 중지를 전달하고 삭제, 자동 보존, 진단, 감시, 저널, 창 작업과 관제 종료를 시작한다. `StopLiveAsync`는 재접속·Watchdog 종료 후 교체 게이트를 거친다.
4. `ShutdownSteps`로 실패를 분리한다. 작업 반환과 Dispatcher 대기 통지·로그를 확인한다. 재생과 관제가 안전해야 엔진을, 초기화·등록·녹화·재생·창 작업 및 관련 서비스·로그가 안전해야 DB 풀을 해제한다. 10초 경과는 대기 안내다. 실패 시 비활성 창에 실패를 남기며 성공해야 다시 Close한다.

[상세 호출 순서](SEQUENCE_DIAGRAMS.md) · [문제 해결 사례](TROUBLESHOOTING.md) · [검증 한계](TEST_REPORT.md)
