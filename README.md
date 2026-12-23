# VideoMonitor · Windows 영상 관제와 녹화 관리

RTSP 영상을 보고, 필요한 시간대의 녹화본을 찾아 여러 채널에서 비교하는 WPF 데스크톱 프로젝트입니다. 영상보안 개발 포트폴리오로서 **녹화 파일과 DB가 어긋났을 때의 복구**, **재생 중인 파일 보호**, **비동기 종료 순서**에 중점을 둡니다.

![S01 두 그룹과 네 관제 타일](docs/screenshots/01_live.jpg)

*S01 · 합성 시험 신호가 표시된 4분할 관제. 녹화와 연결 상태를 따로 표시합니다.*

## 구현 범위

- 카메라·그룹 관리와 실시간 관제. 기존 배정을 유지하며 네 슬롯을 채우고 교체 시 확인합니다. 프레임 진행 감시와 제한된 자동 재접속을 제공합니다.
- 개별 또는 등록 전체에 FFmpeg 녹화를 요청합니다. 첫 영상 스트림을 복사해 약 30초 단위로 분할하고 ffprobe 검사 결과를 기록합니다.
- 기간 검색과 단일 연속 재생, 하루 단위 다중 재생, 공통 시계·타임라인·파일 내 탐색을 지원합니다.
- 디스크 감시, DB와 파일 대조, 보존 후보 미리보기, 수동·자동 삭제, 자원 추이와 진단 CSV를 제공합니다.

![S04 다중 재생과 타임라인](docs/screenshots/04_playback.jpg)

*S04 · 기준 채널 목록과 네 줄의 녹화 구간. 오차는 화면을 찍은 순간의 표시입니다.*

## 구성

C# · WPF · `net10.0-windows`. `VideoMonitor.csproj` 참조는 LibVLCSharp.WPF 및 WinForms 3.10.2, VideoLAN.LibVLC.Windows 3.0.24, Npgsql 11.0.0입니다. 기존 검증 환경은 SDK 11.0.101, Desktop Runtime 10.0.16, PostgreSQL 18.7, FFmpeg 9.1입니다.

```mermaid
flowchart LR
  C[RTSP] --> V[LibVLC 관제]
  C --> F[FFmpeg]
  F --> S[MP4와 세그먼트 CSV]
  S --> J[검사와 등록 저널]
  J --> D[(PostgreSQL)]
  V --> W[WPF]
  D --> P[검색 및 재생]
  S --> P
  P --> W
  W --> M[감시와 보존 정책]
  M --> D
```

## 장애 경계에서 내린 결정

1. **등록 응답이 사라지면** `RecordingJournal.Save`로 먼저 남긴 기록을 재검증합니다. `InsertRecordingAsync`는 같은 경로의 메타데이터까지 일치해야 기존 ID를 반환합니다.
2. **삭제와 재생이 겹치면** 읽기 핸들과 삭제 예약으로 충돌을 막습니다. `RecordingDeletionService`는 DELETING을 먼저 기록하고 결과가 불확실하면 다음 파일 처리를 멈춥니다.
3. **창을 닫는 중에는** `MainWindow.ShutdownAsync`가 녹화와 재생에 먼저 중지를 요청합니다. 마지막 파일 등록과 로그, 네이티브 작업의 반환을 확인한 뒤 공유 자원을 해제합니다.

## 실행과 검증

[설치 절차](docs/INSTALLATION.md)에 따라 전용 Windows 환경에 빈 PostgreSQL DB와 고정 NTFS 폴더, FFmpeg·ffprobe를 준비합니다. `VIDEOMONITOR_DB`, `VIDEOMONITOR_RECORDINGS`, `VIDEOMONITOR_FFMPEG`를 해당 셸에 설정하고 저장소 루트에서 실행합니다.

```powershell
dotnet build VideoMonitor.csproj -c Release
dotnet run --project VideoMonitor.csproj -c Release --no-build
```

첫 실행은 테이블을 초기화합니다. [사용 안내](docs/USER_GUIDE.md)에 따라 그룹을 만들고 시험 카메라를 등록하세요.

|근거|판정|
|---|---|
|[최종 구현 감사](docs/REQUIREMENTS_FINAL_AUDIT.md)|53개 중 충족 47개, 부분 충족 6개|
|[17.6-D 보완 회귀](docs/TEST_REPORT.md)|자동 단언 **394/394 PASS**. 출력 456개에서 중복 62개 제외|
|[성능 근거](docs/PERFORMANCE_REPORT.md)|120.011초는 진단 시험 프로세스 단독 자료. 실제 앱 성능 5종·반복 시험 NOT_RUN|

네 관제 슬롯과 최대 네 재생 채널은 설계 범위입니다. 실제 WPF·RTSP 통합, 4+4+4 부하, 장시간 운용, 타 계정 DPAPI와 clean clone·빈 캐시 검증은 NOT_RUN입니다. 캡처와 자동 단언으로 최대 처리량을 판단할 수 없습니다.

개인 취업 포트폴리오 목적이며 AI가 이 문서 작성과 근거 대조를 보조했습니다. 개발 인원, 본인의 설계·구현·검증 기여 및 제품 코드의 AI 활용 범위는 확인이 필요합니다.

[구조](docs/ARCHITECTURE.md) · [DB](docs/DATABASE.md) · [호출 순서](docs/SEQUENCE_DIAGRAMS.md) · [문제 해결](docs/TROUBLESHOOTING.md) · [화면 색인](docs/SCREENSHOT_INDEX.md) · [면접 실습](docs/TECHNICAL_INTERVIEW.md) · [포트폴리오 원고](docs/PORTFOLIO_SOURCE.md)
