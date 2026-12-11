# DualPad

**iPad를 Windows PC의 보조 모니터로.** Mac 없이, 앱 스토어 앱 없이, 무료 오픈소스입니다.
(0.1 버전까지의 이름: iPad Display)

- iPad 홈 화면의 DualPad 앱을 열면 PC에 모니터가 하나 늘어나고, 닫으면 사라집니다
- 화면 크기와 가로·세로 방향을 iPad에 맞춰 자동으로 바꿔서 글자가 선명합니다
- 그래픽 카드(NVIDIA·AMD·Intel)로 인코딩해서 지연이 짧습니다 (같은 Wi-Fi 또는 USB-C 유선)
- iPad **터치로 PC 조작**, **애플 펜슬**은 Windows 펜으로 (필압·기울기)
- 처음 연결하는 iPad는 PC에서 허용해야 화면을 볼 수 있습니다

> 개발 중인 초기 버전(0.x)입니다. Windows 11 + NVIDIA/Intel 그래픽 + iPad Pro(M4)에서 확인했고,
> AMD 그래픽 등 다른 환경은 아직 확인 중입니다. 문제가 있거나 잘 되는 환경이 있으면 [호환성 보고](https://github.com/habin-dev/dualpad/issues/new?template=compatibility.yml)로 알려 주세요.

## 준비물

- Windows 10 2004 이상 또는 Windows 11 (64비트)
- iPadOS 16.4 이상, Safari
- PC와 iPad가 **같은 네트워크** (같은 공유기의 Wi-Fi/유선, 또는 USB-C 이더넷 직결)

## 설치

1. **[DualPadSetup.exe 다운로드](https://github.com/habin-dev/dualpad/releases/latest/download/DualPadSetup.exe)**
   ([모든 버전](https://github.com/habin-dev/dualpad/releases))
2. 실행하고 **다음**을 누릅니다 (관리자 확인 한 번).
   SmartScreen이 "Windows의 PC 보호" 창을 띄우면 **추가 정보 → 실행**을 누르세요 ([코드 서명 준비 중](#코드-서명-정책-code-signing-policy)).
   설치 전에 개인정보 안내와 설치 내용을 보여 주고, **새 버전 자동 확인**을 켤지 고를 수 있습니다.
3. 설치 프로그램이 앱, 화면 인코더(ffmpeg), 가상 모니터 드라이버, 방화벽 허용까지 한 번에 설치합니다.

## iPad 연결 (처음 한 번)

설치가 끝나면 PC에 **iPad 연결하기** 창이 QR 코드와 함께 뜹니다 (나중에는 트레이 아이콘 › **iPad 연결하기…**).

1. iPad 카메라로 QR 코드를 찍고 링크를 엽니다 (Safari).
2. 페이지 안내대로 **인증서를 설치하고 신뢰**를 켭니다. 다 되면 페이지가 알아서 다음 단계로 넘어갑니다.
3. **디스플레이 열기** → Safari 공유 버튼 → **홈 화면에 추가**.
4. 홈 화면의 DualPad 앱을 열면 PC에 **"새 iPad 연결 요청"** 창이 뜹니다. iPad와 코드가 같으면 **허용**.

이후에는 **iPad 앱을 열기만 하면** 됩니다. PC는 켜질 때 트레이에서 조용히 기다립니다.

화면이 잘 보이게 하려면: Windows 설정 › 디스플레이에서 새 모니터를 iPad를 둔 쪽으로 끌어다 놓고, 배율은 **200%** 정도를 권장합니다.

## 쓰는 법

| iPad에서 | PC에서 |
|---|---|
| 탭 | 클릭 |
| 끌기 | 드래그 |
| 길게 누르기 | 우클릭 |
| 두 손가락으로 밀기 | 스크롤 |
| 애플 펜슬 | 펜 입력 (필압·기울기·호버) |

화질, 120Hz(실험), 터치 조작 켜기/끄기, 허용한 iPad 관리는 트레이 아이콘을 더블클릭하면 나오는 **설정** 창에서 바꿉니다.

## 제거

설정 › 앱 › 설치된 앱 › **DualPad** › 제거. 앱, 가상 모니터 드라이버, 방화벽 규칙, 자동 실행이 지워지고
설정과 허용한 iPad 목록을 지울지 물어봅니다. iPad에서는 홈 화면 아이콘과 설정 › 일반 › VPN 및 기기 관리의 인증서 프로파일을 지우세요.

## 문제가 있을 때

- iPad에서 페이지가 계속 로딩만 됨: PC와 iPad가 같은 Wi-Fi인지, 연결하기 창의 주소 목록에서 **(Wi-Fi)** 주소를 골랐는지 확인하세요.
  공유기의 게스트 네트워크나 회사·카페 Wi-Fi는 기기끼리 연결을 막는 경우가 많습니다.
- 확장이 아니라 PC 화면이 그대로 보임: Win + P → **확장**.
- 그 밖에는 [자세한 안내의 문제 해결](docs/GUIDE.md#문제-해결)을 보시고, 트레이 메뉴 › **진단 정보 저장**으로 만든 zip을 이슈에 첨부해 주세요.

## 더 보기

- [자세한 안내](docs/GUIDE.md): 기능별 동작, 유선 연결, 설정 파일, 자동 복구, 로그, 보안, 개발
- [변경 내역](CHANGELOG.md) · [보안 문제 알리기](SECURITY.md) · [개인정보 처리 방침](PRIVACY.md)

## 개인정보

PC 화면과 입력은 같은 네트워크 안에서 PC와 iPad 사이로만 오갑니다. 인터넷으로 나가는 통신은 하루 한 번
GitHub에 새 버전이 있는지 묻는 것뿐이며(설치할 때 또는 설정 창에서 끌 수 있음), 사용 기록이나 PC 정보는 어디에도 보내지 않습니다.
자세한 내용과 설치 프로그램이 바꾸는 항목: [개인정보 처리 방침](PRIVACY.md)

## 코드 서명 정책 (Code signing policy)

> **상태: 신청 준비 중.** 지금까지의 릴리스는 서명되어 있지 않습니다. 아래는 승인된 뒤 적용할 정책입니다.
> *Status: application in preparation. Releases so far are unsigned; this is the policy that will apply once approved.*

Free code signing provided by [SignPath.io](https://about.signpath.io/), certificate by [SignPath Foundation](https://signpath.org/).

- **서명 대상**: 이 저장소의 소스에서 GitHub Actions로 빌드한 `DualPad.exe`와 `DualPadSetup.exe`만 서명합니다.
  설치 파일에 함께 들어가는 FFmpeg와 Virtual Display Driver는 각 프로젝트가 배포한 그대로 포함합니다.
  *Only binaries built from this repository by GitHub Actions are signed; bundled upstream binaries are included as published.*
- **역할 / Team roles**
  - Committers and reviewers: [habin-dev](https://github.com/habin-dev) (외부 기여는 모두 Pull Request로 받아 리뷰 후 병합)
  - Approvers: [habin-dev](https://github.com/habin-dev) (릴리스마다 서명 요청을 직접 승인)
- **개인정보 / Privacy**: [개인정보 처리 방침 / Privacy policy](PRIVACY.md). 새 버전 확인(설치할 때 끌 수 있음) 외에는
  사용자가 요청하지 않는 한 다른 네트워크 시스템으로 정보를 보내지 않습니다.
  *This program will not transfer any information to other networked systems unless specifically requested by the user
  or the person installing or operating it, except the optional daily update check described in the privacy policy.*

## 후원

DualPad는 무료입니다. 계속 개발하는 데 도움을 주고 싶다면 [GitHub Sponsors](https://github.com/sponsors/habin-dev)로 후원해 주세요.
잘 되는 환경을 [호환성 보고](https://github.com/habin-dev/dualpad/issues/new?template=compatibility.yml)로 알려 주시는 것도 큰 도움이 됩니다.

## 라이선스

[MIT](LICENSE). 함께 배포하는 프로그램: [FFmpeg](https://ffmpeg.org/) (LGPL 빌드),
[Virtual Display Driver](https://github.com/VirtualDrivers/Virtual-Display-Driver) (MIT),
[QRCoder](https://github.com/codebude/QRCoder) (MIT), .NET (MIT) —
자세한 고지는 [installer/THIRD-PARTY-NOTICES.txt](installer/THIRD-PARTY-NOTICES.txt) (설치 폴더의 `licenses`).

iPad와 Apple Pencil은 Apple Inc.의 상표입니다. DualPad는 Apple과 관련이 없는 독립 프로젝트입니다.
