# 17.6-D 자동 회귀 보완 검증

2026-12-23 KST · fix/final-validation · HEAD 9c601ba 및 기존 D 작업 트리

**자동 회귀 PASS — 기존 372/372개, 신규 진단 22/22개, 합계 394/394개.** 기본 TEMP에서 발생한 세 실패는 샌드박스가 다른 계정의 프로필 디렉터리를 열지 못해 발생했다. 같은 계정에서 시험용 임시 경로를 바꾸자 동일한 실행 파일로 모두 통과했다. 이 세 현상에서 제품 수정이 필요한 결함은 확인되지 않았다.

**실제 앱 통합과 장시간 시험은 NOT_RUN이다.** 개인 Windows 로그인 환경에서 전용 계정 또는 VM을 요구하는 D01의 실제 통합 절차를 계속 보류했다. D05 자동 회귀는 완료했고 17.6-D 전체는 PARTIAL이다.

## 1. 대조 방법과 결과

[최초 실행](evidence/validation-summary.csv)과 [이번 두 실행](evidence/recheck-summary.csv)을 분리했다. 17.6-D에서 Debug·Release와 시험 프로젝트 6개를 빌드한 복사본 `validation-output/42b8dba24cc743bc8b9741cc1271ff93/src`을 사용했다. 실행 전마다 현재 Git 추적·추적 후보 중 소스, XAML, 프로젝트, 스크립트 84개를 복사본과 SHA-256으로 대조했다. 차이는 0개였다. 이번에는 재빌드하지 않고 양쪽 모두 같은 Debug 시험 DLL을 사용했다.

| 시험 | 기본 TEMP 재현 · 통과/기준 | 전용 TEMP 전체 실행 · 통과/기준 | 전용 실행 시간 |
|---|---:|---:|---:|
| SafetyTests | 3/59 | 59/59 | 16.732초 |
| isolated-db | 72/83 | 83/83 | 13.253초 |
| ShutdownTests | 37/57 | 57/57 | 16.778초 |
| CameraManagementTests | 미대상 | 70/70 | 14.427초 |
| playback-guards | 미대상 | 66/66 | 3.480초 |
| stability | 미대상 | 31/31 | 4.812초 |
| WatchdogTests | 미대상 | 68/68 | 2.581초 |
| DiagnosticsTests | 미대상 | 22/22 | 12.253초 |

- 18:18:40에 시작한 `444f5126634f4b99af0a956d0a77daeb`에서 3종 각각 코드 1, 실행기 코드 1을 확인했다. 최초 미통과 87개에는 첫 실패 뒤 도달하지 못한 단언도 포함된다.
- 18:19:26에 시작한 `aba100c9d7fc4fd38973264fe6882ee8`에서 8종 각각 코드 0, 실행기 코드 0을 확인했다. 456개 통과 출력 중 isolated-db와 playback-guards가 공유하는 자동 보존 38개와 재생 24개를 한 번씩 제외했다. 기존 434 − 62 = 372개에 신규 22개를 더했다. 이전 실행의 통과 수는 합산하지 않았다.
- 두 실행의 DB 시험 총 7회에서 각각 새 루프백 PostgreSQL을 사용했다. 로그의 `Verified SHOW data_directory`와 `Verified owned server stopped`를 모두 확인했다. 마지막에 시험 포트 57984·57986·57987·57989의 리스너는 0개였다. 임시 클러스터와 시험 파일은 자동 삭제하지 않았다. 공개 CSV에는 경로, 비밀번호, 원시 로그를 포함하지 않았다.

## 2. 경로와 권한 확인

`Services/RecordingFileGuard.cs`의 생성자와 동일하게 드라이브부터 각 디렉터리에 대해 CreateFileW를 호출했다. FILE_READ_ATTRIBUTES(0x80), FILE_SHARE_READ, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS와 FILE_FLAG_OPEN_REPARSE_POINT(합계 0x02200000)를 사용했다. 열린 핸들은 검사 끝까지 유지하고 핸들과 경로의 속성에서 일반 디렉터리 여부와 재분석 지점을 확인한 뒤 반환했다. 독립 검사에서는 거부된 지점 뒤의 경로도 세었다. 제품은 첫 거부에서 즉시 중단한다.

| 실행 주체와 검사 대상 | 정상 핸들 / 대상 | 관찰 |
|---|---:|---|
| 샌드박스 · 기본 TEMP | 5/6 | 개인 프로필에서 오류 5 |
| 샌드박스 · 저장소 작업 폴더 | 6/7 | 같은 개인 프로필에서 오류 5 |
| 일반 로그인 · 기본 TEMP 및 작업 폴더 | 6/6, 7/7 | 읽기 전용 대조만 수행 |
| 샌드박스 · 자체 프로필의 임시 폴더와 그 아래 새 시험 루트 | 6/6, 7/7 | 고정 NTFS, 생성 성공 |
| 샌드박스 · 새 루트 아래 시험 파일 디렉터리 | 9/9씩 3곳, 8/8 1곳 | files 3곳과 isolated-db의 별도 임시 저장소 |

샌드박스의 기본 TEMP가 개인 사용자 프로필 아래를 가리켰다. 하위 파일을 생성할 수 있어도 모든 상위 경로를 보호할 수 있다는 보장은 없다. 이 환경에서는 드라이브부터 세 번째인 프로필에서 ERROR_ACCESS_DENIED가 발생했다. 계정별 대조와 경로별 재실행이 일치한다. 어떤 개별 ACL 항목이 거부를 유발했는지까지는 판정하지 않았다.

## 3. 세 실패의 원인과 회복 근거

`Services/RecordingDeletionService.cs`의 DeleteOneAsync는 DB를 DELETING으로 선점하기 전에 보호 핸들을 확보하고 파일을 확인한다. 선점 전 파일 검사에서 발생한 접근 오류는 수동 경로에서 SKIPPED, 자동 경로에서 RECOVERY_REQUIRED로 처리된다. 다음은 이 분기와 실행 로그를 대조한 결과다.

| 시험 | 기본 경로에서 중단한 이유 | 전용 경로에서 확인한 동작 |
|---|---|---|
| SafetyTests | 4번째 단언은 첫 행의 DB 선점 거부 후 복구 1건과 나머지 미처리 2건을 요구한다. 상위 폴더 거부로 선점 트리거에 도달할 수 없었다. | 4–12에서 선점 실패, 응답 유실, 삭제 후 결과 기록 실패, 재시작 추가 삭제 0건과 부재 확인을 검증했다. 32–35의 외부 경로·하드링크·Junction 보호도 통과했다. |
| isolated-db | 공통 62개와 DB 10개 통과 후 만료 파일 1개·4바이트 삭제와 실제 부재를 요구하는 DB 11번째 조건을 충족하지 못했다. | DB 11–18에서 만료 파일 삭제와 이력, 재생 보호, 커밋 실패 후 중단, 복구와 공간 목표 도달 시 중단을 확인했다. |
| ShutdownTests | 37번째에서 후보 2개를 확인했다. DELETED 기록 트리거의 advisory lock 대기 상태가 생기지 않아 38번째 단언 전에 제한 시간이 만료됐다. | 38–39에서 기록 완료 대기, 새 배치 차단과 잔여 후보 보존을 확인했다. 55–57에서 종료 중 마지막 파일 보류, 저널·CSV 가림과 복구 후 한 건 등록을 확인했다. |

격리 PostgreSQL과 임시 파일, FFmpeg 합성 MP4, LibVLC의 합성 파일 재생은 실제 구성 요소를 사용했다. 녹화 자식 프로세스, 여유 공간, 지연과 일부 상태는 대역이다. 시험 테이블 이름 변경이나 SQL 트리거를 통한 실패 주입은 실제 서버 전원 중단을 검증하지 않는다. 비표시 STA 창 시험은 사용자 화면 조작을 검증하지 않는다.

## 4. 실행 명령과 사용자 재현 절차

이번에는 복사본 경로를 `$src`에, 샌드박스 계정 자체의 AppData 아래 새 임시 하위 폴더를 `$ownTmp`에 지정하고 아래 순서로 실행했다. 첫 명령은 기존 실패의 대조용으로만 사용했다.

```powershell
$runner = "$src/scripts/Validate.ps1"
powershell.exe -NoProfile -ExecutionPolicy Bypass -File $runner -SkipBuild -Dedicated -SuiteSet Deletion
powershell.exe -NoProfile -ExecutionPolicy Bypass -File $runner -SkipBuild -Dedicated -TempRoot $ownTmp
```

**사용자가 새로 재현할 때는 아래 전체 실행만 사용한다.** 전용 Windows 계정이나 VM에서 저장소 루트로 이동한다. `-Dedicated`는 환경을 확인했다는 표시다. 이 옵션 자체가 계정을 격리하지 않는다. 개인 로그인에서는 실행하지 않는다. [필요 도구와 버전](TEST_REPORT.md)을 확인하고 설치 경로가 다르면 `-Pg`와 `-Ffmpeg`를 추가한다. 기존 사용자 경로를 물려받았을 수 있으므로 현재 계정의 SID에 등록된 프로필에서 새 경로를 만든다.

```powershell
$ErrorActionPreference = 'Stop'
$sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$key = "HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\$sid"
$homeDir = [Environment]::ExpandEnvironmentVariables((Get-ItemProperty -LiteralPath $key).ProfileImagePath)
$parent = Join-Path $homeDir 'AppData\Local\Temp'
$drive = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($parent))
if ($drive.DriveType -ne 'Fixed' -or $drive.DriveFormat -ne 'NTFS') { throw '고정 NTFS 필요' }
$dir = Get-Item -Force -LiteralPath $parent
while ($dir) {
    if ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw '상위 연결 경로 발견' }
    $dir = $dir.Parent
}
$testRoot = Join-Path $parent ('VM-Recheck-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $testRoot | Out-Null
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/Validate.ps1 -Dedicated -SourceCopy -TempRoot $testRoot
if ($LASTEXITCODE -ne 0) { throw '회귀 실패. 해당 실행의 summary.csv와 로그 확인 필요' }
```

위 예시의 사전 속성 조회만으로 보호 핸들 확보를 보증할 수 없다. 실제 파일 보호 조건은 시험에서 제품 코드가 검사한다. 접근 오류가 재현되면 ACL을 변경하지 않고 모든 상위 폴더에 접근 가능한 별도 전용 NTFS 경로를 선택한다. 실행기가 출력하는 ID에 해당하는 `validation-output/<ID>/summary.csv`에서 앱 두 구성과 시험 6개 빌드, 회귀 8종의 코드 0과 Success=True, 표의 단언 수 및 DB 로그 두 줄을 확인한다. 복사본 빌드는 추적 후보를 포함한다. 실제 Git clone과 빈 NuGet 캐시 검증은 NOT_RUN이다.

## 5. 변경 범위와 남은 검증

- [D 종합 보고서](REQUIREMENTS_FIX_D.md)와 [시험 기록](TEST_REPORT.md)에 D05 판정과 실패·통과 근거를 갱신했다. [53개 감사표](REQUIREMENTS_FINAL_AUDIT.md)는 관련 자동 시험 근거만 수정했고 구현 충족 47개, 부분 충족 6개를 유지했다. [성능 보고서](PERFORMANCE_TEST_RESULTS.md)에서 이전 120.011초 단독 측정과 이번 회귀 시간을 구분했다. 로컬 PROJECT_STATUS.md의 진행 상태와 [보완 집계 CSV](evidence/recheck-summary.csv)도 갱신했다.
- 이번 변경은 문서와 결과 CSV에 한정했다. 제품 코드·가드·삭제 안전장치·시험 단언·실행 스크립트와 기존 사용자 변경을 보존했다. 운영 DB, 실제 녹화 파일, 사용자 설정과 기존 디렉터리 ACL을 변경하지 않았다.
- 실제 Release와 MediaMTX, 인증 전환과 타 계정, 실제 동시 관제·녹화·재생, 장애 복구, 성능 5종과 반복 시험은 **미수행(NOT_RUN)**이다. 전용 환경에서 [D 보고서 5절](REQUIREMENTS_FIX_D.md#5-남은-사용자-검증-절차와-합격-기준)의 2~9번을 적용한다. commit, push, merge 및 18단계 착수는 하지 않았다.
