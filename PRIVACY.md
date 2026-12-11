# Privacy policy / 개인정보 처리 방침

The installer shows this text before installing (installer/PRIVACY-ko.txt, installer/PRIVACY-en.txt).
설치 프로그램이 설치 전에 같은 내용을 보여 줍니다.

## English

**What is exchanged.** The PC screen, touch and Apple Pencil input travel only between your PC and your iPad,
inside your own network (Wi-Fi/Ethernet or a USB-C cable). They are never sent to any other server.
iPad Display collects no usage data, statistics, crash reports or PC information, and has no account or telemetry.

**The only internet request: checking for new versions.** When "Check for new versions automatically" is on
(an installer option, on by default, and a checkbox in the settings window), the app sends one HTTPS request a day
to `api.github.com` asking for the latest release of this project. GitHub receives your public IP address and a
`User-Agent: IpadDisplay/<version>` header; nothing else is sent. GitHub's handling of this data is described in the
[GitHub General Privacy Statement](https://docs.github.com/site-policy/privacy-policies/github-general-privacy-statement).
A new version is only announced in the tray. Nothing is downloaded or installed automatically. Turn the option
off and the app makes no internet requests at all (the menu item "Check for updates" still works when you click it).

**Data stored on your PC.** Settings, logs, the local certificate authority and the list of allowed iPads are kept in
`%LOCALAPPDATA%\IpadDisplay`; driver logs in `%ProgramData%\IpadDisplay`. The "save diagnostics" menu item writes a
zip file to your PC; it is shared only if you attach it to an issue yourself (the CA private key is never included).

**What the installer changes on your system.**
- Program files in `C:\Program Files\iPad Display` (app, ffmpeg, licenses).
- Optional virtual display driver ([Virtual Display Driver](https://github.com/VirtualDrivers/Virtual-Display-Driver),
  signed by SignPath Foundation): a virtual monitor device and `C:\VirtualDisplayDriver\vdd_settings.xml`.
  While the driver is being installed, its signing certificate is temporarily added to the machine's
  "Trusted Publishers" store so that Windows installs it without a prompt; it is removed right after.
- A Windows Firewall rule that allows incoming connections to `IpadDisplay.exe`, so the iPad can connect.
- "Start with Windows" is registered only when you turn it on in the settings window.

Uninstalling (Settings › Apps › Installed apps › iPad Display) removes all of these; you are asked whether to delete
your settings and the list of allowed iPads too.

**Third-party components** (FFmpeg, Virtual Display Driver, QRCoder, .NET) run locally and make no network requests.

## 한국어

**주고받는 정보.** PC 화면, 터치, 애플 펜슬 입력은 내 네트워크(Wi-Fi/유선 또는 USB-C 케이블) 안에서 PC와 iPad 사이로만
오가며 다른 서버로 보내지 않습니다. 사용 기록, 통계, 오류 보고, PC 정보는 수집하지 않고 계정이나 원격 측정(텔레메트리)도 없습니다.

**인터넷 통신은 새 버전 확인 하나뿐.** "새 버전 자동 확인"이 켜져 있으면(설치 옵션, 기본 켜짐, 설정 창에서도 변경 가능)
하루 한 번 `api.github.com`에 이 프로젝트의 최신 릴리스를 HTTPS로 묻습니다. GitHub에는 공인 IP 주소와
`User-Agent: IpadDisplay/<버전>` 헤더만 전달됩니다 ([GitHub 개인정보 처리 방침](https://docs.github.com/site-policy/privacy-policies/github-general-privacy-statement)).
새 버전이 있으면 트레이에 알리기만 하고 자동으로 받거나 설치하지 않습니다. 끄면 인터넷 통신을 전혀 하지 않습니다
(트레이의 "새 버전 확인"을 직접 누를 때만 확인합니다).

**PC에 저장되는 정보.** 설정, 로그, 로컬 인증 기관(CA), 허용한 iPad 목록은 `%LOCALAPPDATA%\IpadDisplay`,
드라이버 로그는 `%ProgramData%\IpadDisplay`에 있습니다. "진단 정보 저장"은 PC에 zip 파일을 만들 뿐이며,
직접 이슈에 첨부할 때만 공유됩니다 (CA 개인 키는 포함하지 않음).

**설치 프로그램이 바꾸는 것.**
- `C:\Program Files\iPad Display`에 프로그램 파일 (앱, ffmpeg, 라이선스)
- 선택 항목인 가상 모니터 드라이버 ([Virtual Display Driver](https://github.com/VirtualDrivers/Virtual-Display-Driver),
  SignPath Foundation 서명): 가상 모니터 장치와 `C:\VirtualDisplayDriver\vdd_settings.xml`.
  드라이버를 설치하는 동안에만 서명 인증서를 "신뢰할 수 있는 게시자"에 추가해 Windows 확인 창 없이 설치하고, 끝나면 바로 제거합니다.
- iPad가 접속할 수 있도록 `IpadDisplay.exe`의 수신 연결을 허용하는 Windows 방화벽 규칙
- "Windows 시작 시 실행"은 설정 창에서 직접 켤 때만 등록됩니다.

제거(설정 › 앱 › 설치된 앱 › iPad Display)하면 위 항목이 모두 지워지고, 설정과 허용한 iPad 목록을 지울지 물어봅니다.

**함께 배포하는 구성 요소**(FFmpeg, Virtual Display Driver, QRCoder, .NET)는 PC 안에서만 동작하며 네트워크 통신을 하지 않습니다.
