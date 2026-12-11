# 변경 내역

형식: [Keep a Changelog](https://keepachangelog.com/ko/1.1.0/), 버전: [Semantic Versioning](https://semver.org/lang/ko/).
새 버전을 낼 때는 `Directory.Build.props`의 `<Version>`과 이 파일의 제목을 같이 올리고, `v<버전>` 태그를 붙이면
CI가 설치 파일과 함께 릴리스를 만듭니다 ([개발 문서](docs/GUIDE.md#릴리스-만들기)).

## [Unreleased]

### 바뀜
- **이름을 iPad Display에서 DualPad로 변경** (Apple 상표를 피한 고유 이름). 저장소, 앱(`DualPad.exe`), 설치 파일(`DualPadSetup.exe`),
  데이터 폴더(`%LOCALAPPDATA%\DualPad`)가 새 이름을 씁니다. 0.1.x에서 업데이트하면 설정, 인증서, 허용한 iPad를 그대로 옮기고
  예전 실행 파일·바로 가기·방화벽 규칙·자동 실행 항목은 정리합니다. iPad 홈 화면 아이콘 이름은 새로 추가할 때부터 바뀝니다.

### 추가
- 진단 zip에 그래픽 카드 목록(모니터가 없는 노트북 외장 GPU 포함), 가상 모니터 드라이버 상태와 모드 수, 드라이버 설정·로그를 포함
- GitHub 이슈 양식: 호환성 보고, 문제 신고
- 설치 프로그램이 설치 전에 개인정보 안내와 설치 내용(드라이버, 방화벽 규칙 등)을 보여 주고,
  **새 버전 자동 확인**을 켤지 고를 수 있음 (기본 켜짐, 설치·업데이트할 때마다 한 번 반영, 이후 설정 창에서 변경)
- [개인정보 처리 방침](PRIVACY.md), README에 코드 서명 정책 (SignPath Foundation 신청 준비)

## [0.1.0] - 2026-12-11

첫 공개 버전입니다.

### 기능
- iPad(Safari 홈 화면 앱)를 Windows PC의 **보조 모니터**로: 가상 모니터를 iPad 해상도·방향에 자동으로 맞춤, iPad 앱을 열면 켜지고 닫으면 꺼짐
- GPU 인코딩(NVIDIA NVENC, AMD AMF, Intel Quick Sync; HEVC 우선, 안 되면 H.264), GPU가 없으면 CPU(OpenH264)
- iPad **터치로 PC 조작** (탭·드래그·길게 누르기·두 손가락 스크롤), **애플 펜슬**을 Windows 펜으로 (필압·기울기·호버)
- 설정 창: 화질 프리셋, 120Hz(실험), 코덱, 캡처할 모니터
- 자동 복구: 잠금 화면, ffmpeg 종료, 네트워크 끊김, PC/호스트 재시작
- **기기 승인**: 처음 연결하는 iPad는 PC에서 코드를 확인하고 허용해야 화면을 보고 조작 가능
- **쉬운 iPad 설정**: PC의 QR 코드 → 단계별 안내 페이지(인증서 설치·신뢰, 홈 화면 추가)를 스스로 확인
- **설치 프로그램**: ffmpeg(LGPL)·가상 모니터 드라이버·방화벽 규칙까지 한 번에, 깨끗한 제거
- 목록에 없는 iPad 해상도는 관리자 확인 한 번으로 추가
- 새 버전 알림 (하루 한 번 GitHub 확인, 설정에서 끌 수 있음)
