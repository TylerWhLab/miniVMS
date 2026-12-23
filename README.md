# VideoMonitor · Windows 영상 관제 및 녹화

RTSP 실시간 영상과 녹화본을 다시 보는 WPF 데스크톱 프로젝트입니다. 영상보안 개발 포트폴리오로서 **녹화 파일과 DB가 어긋났을 때의 복구**, **재생 중인 파일 보호**, **비동기 종료 순서**에 중점을 둡니다.


## 1. 관제
![관제 화면 4개](docs/screenshots/01_live.png)
<br>
*· 4개의 화면으로 실시간 영상 관제 중인 실제 화면*

- 실시간 관제
- 카메라 별 연결 관리
- 자동 재접속 기능


## 2. 녹화
![녹화 화면](docs/screenshots/02_recording.png)
<br>
*· 상단 녹화 버튼으로 개별 영상 또는 전체 영상 녹화가 가능하고 REC:ON 출력*
- ffmpeg 녹화 기능 사용


## 3. 선택 화면 확대
![화면 확대](docs/screenshots/03_single.png)
<br>
*· 선택한 카메라 영상 하나만 볼 수 있도록 확대*


## 4. 녹화본 다시 보기
![녹화검색버튼](docs/screenshots/04_01_playback_btn.png)
<br>
*· 녹화본 검색/재생 버튼*
![녹화본](docs/screenshots/04_playback.png)
<br>
*· 아래 빨간박스(24시간) 내에서 영상 유무 확인과 클릭 시 해당 시간대 녹화본이 재생*
- 하나의 녹화본 다시 보기
- 같은 시간대 여러 CCTV 녹화본 같이 다시 보기


## 5. H/W 사용량 및 상태 진단
![진단](docs/screenshots/05_diagnostics.png)
<br>
*· CSV 파일을 통해 실행 기간 동안 메모리 누수 확인*
- 디스크 감시, DB 연결 상태, 녹화본 보존 정책, 자원 추이와 진단 CSV를 제공


## 6. 드라이브 확인
![드라이브](docs/screenshots/06_storage.png)
<br>
*· 녹화본 용량과 개수*


## 구성
```mermaid
flowchart LR
  C[RTSP] --> V[LibVLC 관제]
  C --> F[FFmpeg]
  F --> S["MP4와<br/>세그먼트 CSV"]
  S --> J[검사와 등록 저널]
  J --> D[(PostgreSQL)]
  V --> W[WPF]
  D --> P[검색 및 재생]
  S --> P
  P --> W
  W --> M[감시와 보존 정책]
  M --> D
```
FFmpeg의 segment CSV 기능을 사용하면 분할 녹화하면서 각 영상의 파일명, 시작 시간, 종료 시간을 CSV로 기록

## 사용한 영상
영상은 테스트용으로 만든 WPF 실시간 시계앱을 ffmpeg로 실시간 송출(https://github.com/TylerWhLab/VmsTestClock)



[구조](docs/ARCHITECTURE.md) · [DB](docs/DATABASE.md) · [호출 순서](docs/SEQUENCE_DIAGRAMS.md) · [문제 해결](docs/TROUBLESHOOTING.md)
