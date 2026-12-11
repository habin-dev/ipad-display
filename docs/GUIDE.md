# iPad Display 자세한 안내

[← README](../README.md) · 처음 쓰는 분은 README의 설치·연결 순서만 보셔도 됩니다.
이 문서는 기능별 자세한 동작, 설정 파일, 문제 해결, 개발 정보를 모은 것입니다.

iPad 쪽은 Mac 없이 쓸 수 있도록 Safari 웹 앱(홈 화면에 추가하는 PWA)입니다.

```
Windows 호스트 (C# .NET 8 트레이 앱)                                     iPad (Safari PWA)
┌──────────────────────────────────────────────────────────┐        ┌───────────────────────────┐
│ ffmpeg: ddagrab(GPU, dup_frames=0) → NVENC/AMF/QSV/x264  │        │ WebSocket                 │
│        → FLV(stdout)                                     │        │   → WebCodecs VideoDecoder│
│ FlvReader → StreamHub(GOP 캐시) → 클라이언트별 송신 큐   │─ wss ─▶│   → <canvas>              │
│ Kestrel: HTTP 8080(인증서 설치) / HTTPS 8443(앱 + /ws)   │◀─ ping/로그/통계 ─│ 자동 재연결 │
│ 감시기: ffmpeg 재시작, 디스플레이 변경, 인코더 폴백      │        └───────────────────────────┘
└──────────────────────────────────────────────────────────┘
```

## 현재 상태

| 단계 | 내용 | 상태 |
|---|---|---|
| **P0** | 현재 모니터 미러링 + 자동 복구 | **완료** (Windows 11 + NVIDIA + iPad Pro M4 실기 확인) |
| **P1** | 가상 디스플레이(IddCx VDD)로 확장, iPad 화면에 1:1 | **완료** (실기 확인: 가로 2752x1936 / 세로 2064x2624 자동 전환) → [확장 모니터로 쓰기](#확장-모니터로-쓰기-p1-가상-디스플레이) |
| **P2** | 터치로 PC 조작 (탭=클릭, 끌기=드래그, 길게 누르기=우클릭, 두 손가락=스크롤) | **구현 완료** (실기 확인 전) → [iPad 터치로 조작하기](#ipad-터치로-조작하기-p2) |
| **P3** | 애플 펜슬을 Windows 펜으로 (필압·기울기·호버, `InjectSyntheticPointerInput` PT_PEN) | **구현 완료** (실기 확인 전) → [애플 펜슬](#애플-펜슬-p3) |
| **P4** | 설정 창, 화질 프리셋, 120Hz 실험 | **완료** (실기: 설정 창·120Hz 확인) → [설정 창](#설정-창-p4) |
| **D1** | 기기 승인: 처음 연결하는 iPad는 PC에서 허용해야 화면·조작 가능 | **완료** (실기 확인) → [기기 승인](#기기-승인-d1) |
| **D3** | iPad 연결 쉽게: QR 코드 창, 스스로 확인하는 설치 안내, 홈 화면 추가 안내 | **완료** (실기 확인) |
| **D2** | 설치 프로그램 하나로 끝: ffmpeg·가상 모니터 드라이버·방화벽·시작 메뉴, 깨끗한 제거, 새 iPad 해상도 자동 추가 | **완료** (실기: 노트북 Windows 11 + Intel/NVIDIA에서 설치·확장 확인, 제거는 CI에서 확인) → [설치](#설치) |

이 저장소의 개발 환경(Linux)에서 확인한 것:

- 전체 솔루션 빌드(Windows 트레이 앱 포함), `win-x64` 자체 포함 단일 exe publish 성공
- 단위 테스트 69개 (FLV 파서, 코덱 문자열, 혼잡 제어, GOP 재전송, 인증서 체인, 설정, ffmpeg 명령 구성)
- **종단 간 테스트**: 실제 ffmpeg(libx264/libx265) → 호스트 → WebSocket → 헤드리스 Chromium WebCodecs 디코딩.
  ffmpeg 강제 종료 복구, 재시작 요청, 디코더 오류 복구, 호스트 재시작 후 자동 재연결,
  잠금 화면 대기·해제 후 복귀, 정적 화면 중간 참여(GOP 캐시), HEVC 실패 시 H.264 자동 전환, 가상 디스플레이 해상도·회전 맞춤(가짜 디스플레이), 터치 제스처→마우스 입력(탭·길게 누르기·드래그·두 손가락 스크롤·끊김 시 버튼 해제), 펜(호버·필압·기울기·손바닥 무시), iPad 연결에 따른 가상 모니터 붙이기/떼기, 클라이언트 로그 수집까지 15개 시나리오 통과

실기(Windows 11, NVIDIA GPU, ffmpeg 9.1, iPad Pro 13" M4 / Safari, Wi-Fi)에서 확인한 것:

- ddagrab 캡처 + `hevc_nvenc`가 자동 선택되고, iPad Safari WebCodecs에서 HEVC 디코딩·홈 화면 앱 전체 화면 동작
- RTT 5~12 ms, 정적 화면에서 약 2 fps / 1.7 Mbit/s (`dup_frames=0`)
- 자동 복구: PC 잠금/해제, ffmpeg 강제 종료, iPad 백그라운드·화면 꺼짐 후 복귀, 호스트 재시작 후 재연결

아직 실기에서 확인하지 않은 것: AMF/QSV 인코더, USB-C 이더넷 직결, 장시간 사용.
문제가 생기면 아래 [로그 수집](#로그-수집)으로 zip을 만들어 주세요.

### 기획에서 바뀐 점

- **ffmpeg 출력: Annex-B 대신 FLV.** `dup_frames=0`이면 화면이 멈춰 있을 때 새 프레임이 나오지 않는데,
  Annex-B 스트림에서는 다음 프레임의 시작 코드가 와야 이전 프레임이 끝난 것을 알 수 있습니다.
  그러면 마지막 변경(예: 방금 입력한 글자)이 다음 변경 때까지 iPad에 안 나타납니다.
  FLV는 프레임마다 길이와 키프레임 플래그를 붙여 즉시 기록하므로 인코딩되자마자 전송됩니다
  (H.264는 표준 FLV, HEVC는 enhanced FLV → ffmpeg 6.1 이상 필요). 디코더에는 avcC/hvcC를 description으로 넘깁니다.
- **GOP 캐시.** 정적인 화면에서는 키프레임이 오래 안 올 수 있으므로, 호스트가 마지막 키프레임부터의 프레임을 보관했다가
  새로 접속한 클라이언트나 혼잡 후 복구 중인 클라이언트에 바로 보냅니다 (명세의 "다음 키프레임까지 버림"은 그대로 하되,
  0.7초 안에 키프레임이 안 오면 캐시로 복구).
- **HTTP 포트(8080) 추가.** 인증서를 설치하기 전에는 HTTPS를 신뢰할 수 없으므로, 설치 안내 페이지와 CA 인증서만 HTTP로 제공합니다.

## 준비물

- Windows 10 1809 이상 / Windows 11 (64비트)
- (설치 프로그램을 쓰지 않을 때만) **ffmpeg 6.1 이상**, `ddagrab` 필터 포함 빌드. 예: <https://www.gyan.dev/ffmpeg/builds/> 의 `ffmpeg-release-essentials.zip`
- iPadOS 16.4 이상 (WebCodecs). HEVC는 iPad에서 실제로 디코딩되는지 자동 확인 후 안 되면 H.264로 전환합니다.
- (유선) iPad용 USB-C 이더넷 어댑터 + LAN 케이블
- (직접 빌드할 경우) .NET 8 SDK

## 설치

### 방법 A: 설치 프로그램 (권장)

| 버전 | 다운로드 |
|---|---|
| 최신 버전 (권장) | <https://github.com/habin-dev/ipad-display/releases/latest/download/IpadDisplaySetup.exe> |
| `main` 최신 빌드 (테스트용) | <https://github.com/habin-dev/ipad-display/releases/download/main-build/IpadDisplaySetup.exe> |
| 개발 중 (작업 브랜치, 테스트용) | <https://github.com/habin-dev/ipad-display/releases/download/dev/IpadDisplaySetup.exe> |

`IpadDisplaySetup.exe`를 실행하고 **다음**만 누르면 됩니다 (관리자 확인 한 번). 설치 프로그램이 하는 일:

- `C:\Program Files\iPad Display`에 앱과 **ffmpeg**(LGPL 빌드: NVENC/AMF/Quick Sync, GPU가 없으면 OpenH264) 설치
- **가상 모니터 드라이버**([Virtual Display Driver](https://github.com/VirtualDrivers/Virtual-Display-Driver), MIT, 서명됨) 설치,
  설정 파일(`C:\VirtualDisplayDriver\vdd_settings.xml`)에 iPad 해상도(아래 표)와 60/120Hz를 미리 추가
  (주사율은 60/120Hz만 남김: 해상도×주사율 조합이 너무 많으면 드라이버가 모니터를 아예 만들지 못함)
  (체크를 끄면 주 모니터 미러링으로만 동작)
- **방화벽** 허용 규칙(모든 네트워크 프로필, USB-C 유선 직결 포함), 시작 메뉴 바로가기
- 이미 설치되어 있으면 실행 중인 앱을 닫고 **업데이트** (설정·허용한 iPad는 그대로)

설치 후 앱이 바로 실행되고 **iPad 연결하기** 창(QR 코드)이 뜹니다 → [실행 방법](#실행-방법) 4번부터.

미리 넣는 해상도 (가로·세로 모두): iPad Pro 13" 2752x2064, 12.9"/Air 13" 2732x2048, Pro 11" M4 2420x1668,
Pro 11"/Air 11" 2388x1668, Air 10.9"/iPad 10세대·A16 2360x1640, mini 6·7 2266x1488, iPad 7~9세대 2160x1620, 2048x1536,
그리고 iPad Pro 13" M4 홈 화면 앱 실측 크기 2752x1936 / 2064x2624.
목록에 없는 크기의 iPad가 연결되면 PC에 **"iPad 해상도 추가"** 안내가 뜹니다. **예**를 누르면 Windows 관리자 확인 창이 한 번 뜨고,
해상도를 추가한 뒤 가상 모니터를 다시 시작합니다 (iPad마다 처음 한 번; 나중에 하려면 트레이 메뉴 **iPad 해상도를 가상 모니터에 추가…**).

**제거**: 설정 › 앱 › 설치된 앱 › iPad Display › 제거. 앱, ffmpeg, 방화벽 규칙, 시작 시 자동 실행, 그리고 설치 프로그램이 넣은
가상 모니터 드라이버까지 지웁니다 (설치 전에 직접 설치해 둔 드라이버는 그대로 둠). 설정·인증서·허용한 iPad 목록을 지울지 물어봅니다.
드라이버 설치·제거 기록: `%ProgramData%\IpadDisplay\driver.log`.

> 아직 코드 서명이 없어서 처음 실행 시 SmartScreen이 막으면 **추가 정보 → 실행**을 누르세요 (D4에서 서명 예정).
> 드라이버는 Microsoft가 아니라 SignPath Foundation이 서명했으므로, 설치하는 동안에만 그 게시자를 "신뢰할 수 있는 게시자"에
> 넣었다가 설치가 끝나면 바로 뺍니다 (Windows의 "이 장치 소프트웨어를 설치하시겠습니까?" 창 없이 설치하기 위해).

### 방법 B: exe만 받기 (수동 설치)

CI를 통과한 빌드는 `IpadDisplay.exe` 하나로도 올라갑니다. 이 경우 ffmpeg, 가상 모니터 드라이버, 방화벽은 직접 준비합니다
(아래 [실행 방법](#실행-방법), [확장 모니터로 쓰기](#확장-모니터로-쓰기-p1-가상-디스플레이) 참고).

| 버전 | 다운로드 |
|---|---|
| 최신 버전 (권장) | <https://github.com/habin-dev/ipad-display/releases/latest/download/IpadDisplay.exe> |
| `main` 최신 빌드 (테스트용) | <https://github.com/habin-dev/ipad-display/releases/download/main-build/IpadDisplay.exe> |
| 개발 중 (작업 브랜치, 테스트용) | <https://github.com/habin-dev/ipad-display/releases/download/dev/IpadDisplay.exe> |

받은 파일로 기존 `IpadDisplay.exe`를 덮어쓰면 됩니다 (실행 중이면 트레이에서 먼저 종료).
어떤 커밋의 빌드인지는 [Releases](https://github.com/habin-dev/ipad-display/releases) 페이지에, 실행 중인 버전은 로그 첫 줄(`host 0.1.0+<커밋>`)에 나옵니다.
보조 스크립트(`allow-firewall.ps1`, `collect-logs.ps1`)도 같은 Releases 페이지에 있습니다.

### 방법 C: PC에서 직접 빌드

```powershell
git clone https://github.com/habin-dev/ipad-display.git
cd ipad-display
.\scripts\publish.ps1            # dist\IpadDisplay.exe 하나 (.NET 런타임 포함)
.\scripts\build-installer.ps1    # dist\IpadDisplaySetup.exe (Inno Setup 6.3 이상 필요; ffmpeg·드라이버를 받아 해시 확인 후 포함)
```

## 실행 방법

1. **ffmpeg 배치** (설치 프로그램을 썼다면 건너뜀): `ffmpeg.exe`를 `IpadDisplay.exe`와 같은 폴더에 두세요.
   (또는 `%LOCALAPPDATA%\IpadDisplay\ffmpeg\bin\ffmpeg.exe`, PATH, 또는 `config.json`의 `FfmpegPath`)
2. **실행**: `IpadDisplay.exe`를 더블클릭하면 알림 영역(트레이)에 모니터 모양 아이콘이 생깁니다 (cmd 창 필요 없음).
   처음 실행할 때 **Windows 시작 시 자동 실행**이 등록되므로, 이후에는 PC를 켜면 트레이에서 조용히 대기합니다
   (트레이 메뉴에서 끌 수 있음).
   - 아이콘 색: 파랑=대기, 노랑=캡처 시작 중, 초록=전송 중, 주황=복구 중, 회색=캡처 대기(잠금 화면 등), 빨강=ffmpeg 문제
   - 처음 실행 시 Windows 방화벽 창이 뜨면 **개인 네트워크** 허용
3. **방화벽(유선 직결 시 필수, 설치 프로그램을 썼다면 건너뜀)**: USB-C 이더넷으로 PC와 iPad를 직접 연결하면 Windows가 그 연결을
   "식별되지 않은 네트워크(공용)"로 분류해서 막습니다. 관리자 PowerShell에서 한 번 실행하세요.
   ```powershell
   powershell -ExecutionPolicy Bypass -File .\scripts\allow-firewall.ps1
   ```
4. **iPad 설정(1회)**: 처음 실행하면 PC에 **iPad 연결하기** 창이 QR 코드와 함께 뜹니다
   (나중에는 트레이 메뉴 → **iPad 연결하기…**). iPad 카메라로 QR을 찍어 Safari에서 엽니다.
   카메라가 안 되면 창에 나온 주소(`http://<PC 주소>:8080/setup`)를 Safari에 입력하세요.
   설정 페이지가 단계별로 안내하고, 각 단계가 끝났는지 스스로 확인합니다
   (설정 앱에서 돌아오면 자동으로 다시 확인). PC의 창에도 iPad가 어느 단계까지 왔는지 표시됩니다.
   1. 인증서 다운로드 → 허용
   2. 설정 앱 → 프로파일이 다운로드됨 → 설치
   3. **설정 › 일반 › 정보 › 인증서 신뢰 설정 → "iPad Display Local CA" 켜기** (빠뜨리기 쉬움)
   4. 디스플레이 열기 → Safari 공유 버튼 → **홈 화면에 추가**. Safari 탭에서 열면 연결하지 않고 이 안내만 보여 줍니다
      (탭과 홈 화면 앱은 저장소가 달라서, 탭에서 연결하면 PC에서 두 번 허용해야 하기 때문). "Safari에서 그냥 쓰기"로 건너뛸 수 있습니다.
   5. 홈 화면 앱을 처음 열면 iPad에 6자리 코드가 나오고, PC에 **"새 iPad 연결 요청"** 창이 뜹니다.
      코드가 같으면 **허용**을 누르세요 (한 번만; [기기 승인](#기기-승인-d1) 참고).
5. 이후에는 **iPad 홈 화면의 iPad Display 앱을 열면 켜지고, 닫으면 꺼집니다.** PC에서 누를 것은 없습니다.
   - 앱을 열면: 가상 모니터가 iPad 해상도로 붙고(마지막으로 둔 위치에) 화면 전송이 시작됩니다.
   - 앱을 닫거나 다른 앱으로 가면: 5초 뒤 가상 모니터가 떨어집니다(그 모니터의 창은 Windows가 주 모니터로 옮김).
     5초 안에 돌아오면 그대로 이어집니다. 시간은 `VirtualDisplayOffDelaySeconds`로 바꿀 수 있습니다.
   - PC가 꺼져 있거나 호스트가 재시작되어도 iPad 앱은 자동으로 다시 연결합니다.

> 화면 자동 잠금을 막으려고 Wake Lock을 요청하지만, iPadOS 버전에 따라 홈 화면 앱에서 동작하지 않을 수 있습니다.
> 그럴 땐 설정 › 디스플레이 및 밝기 › 자동 잠금 을 조정하세요.

### 유선 연결 (USB-C 이더넷)

- PC와 iPad를 **공유기 없이 직접** 연결하면 DHCP가 없어 양쪽이 잠시 후 `169.254.x.x` 주소를 자동으로 받습니다 (최대 1분 정도).
  트레이의 접속 주소 목록에 `169.254...` 항목이 나타나면 그 주소로 접속하세요.
- 주소가 바뀌어도 서버 인증서는 자동으로 다시 발급되며 iPad에 다시 설치할 필요는 없습니다 (CA는 그대로).
- 주소가 매번 바뀌는 게 불편하면 양쪽에 고정 IP를 지정하세요. 예: PC 이더넷 어댑터 `10.10.10.1/24`, iPad(설정 › 이더넷) `10.10.10.2/24`.
- 공유기에 같이 연결하는 경우는 Wi-Fi와 같은 방식으로 PC의 LAN 주소를 쓰면 됩니다.

### 실행 옵션

```
IpadDisplay.exe                 트레이 앱 (일반 사용; 더블클릭)
IpadDisplay.exe --autostart     Windows 시작 시 자동 실행용 (시작 알림 풍선 없이 조용히 대기)
IpadDisplay.exe --console       콘솔 창에 로그를 실시간 출력 (문제 확인용)
IpadDisplay.exe --data <폴더>   데이터 폴더 변경 (기본 %LOCALAPPDATA%\IpadDisplay)
IpadDisplay.exe --list-displays 캡처할 수 있는 모니터 목록, 지원 해상도, "auto"가 고를 모니터 출력
```

## 확장 모니터로 쓰기 (P1: 가상 디스플레이)

기본 상태(가상 디스플레이 없음)에서는 주 모니터를 **미러링**합니다. iPad를 **별도의 확장 모니터**로 쓰려면
Windows에 가상 모니터를 하나 만들어야 합니다. 서명된 오픈소스 드라이버
[Virtual Display Driver](https://github.com/VirtualDrivers/Virtual-Display-Driver)를 사용합니다.

**설치 프로그램([방법 A](#방법-a-설치-프로그램-권장))을 썼다면 1~2단계는 이미 되어 있습니다.** 3단계(배율 등)만 확인하세요.
아래는 exe만 받아 수동으로 설치하는 경우입니다.

### 1. 드라이버 설치

관리자 PowerShell에서:

```powershell
winget install --id=VirtualDrivers.Virtual-Display-Driver -e
```

또는 [Releases](https://github.com/VirtualDrivers/Virtual-Display-Driver/releases)에서 Windows 10/11용 설치 파일을 받아
**Virtual Driver Control** 앱에서 **Install**을 누릅니다. `vcruntime140.dll` 오류가 나면 Microsoft Visual C++ 재배포 패키지를 먼저 설치하세요.
설치되면 장치 관리자 › 디스플레이 어댑터에 **Virtual Display Driver**가 생기고, 설정 › 디스플레이에 모니터가 하나 늘어납니다.

### 2. iPad 해상도 추가

`C:\VirtualDisplayDriver\vdd_settings.xml`을 메모장(관리자)으로 열고, 모니터 수를 1로 두고 `<resolutions>` 안에
iPad Pro 13" 해상도를 가로·세로 두 방향 모두 추가합니다 (다른 기존 항목은 그대로 둬도 됩니다).

```xml
<monitors>
    <count>1</count>
</monitors>
...
<global>
    <g_refresh_rate>60</g_refresh_rate>
</global>
<resolutions>
    <resolution>
        <width>2752</width>
        <height>2064</height>
        <refresh_rate>60</refresh_rate>
    </resolution>
    <resolution>
        <width>2064</width>
        <height>2752</height>
        <refresh_rate>60</refresh_rate>
    </resolution>
</resolutions>
```

저장 후 드라이버를 다시 시작합니다: Virtual Driver Control의 드라이버 재시작, 또는 장치 관리자에서 Virtual Display Driver를
**사용 안 함 → 사용**, 또는 PC 재부팅. iPad Pro 11"는 2420x1668 / 1668x2420을 넣으면 됩니다.

> 해상도 항목 이름과 적용 방법은 드라이버 문서를 기준으로 했지만 버전에 따라 다를 수 있습니다.
> `IpadDisplay.exe --list-displays`로 가상 모니터의 지원 해상도 목록에 2752x2064가 보이면 성공입니다.

### 3. Windows 디스플레이 설정

설정 › 시스템 › 디스플레이에서:

- 여러 디스플레이: **디스플레이 확장**
- 가상 모니터를 끌어서 실제 iPad를 둔 쪽(왼쪽/오른쪽)에 배치
- 배율: **200%** 권장 (iPad 화면은 264ppi라 100%면 글자가 매우 작습니다. 200%면 1376x1032 크기의 레티나 화면처럼 쓰게 됩니다)

### 4. 호스트가 알아서 하는 것

- **캡처 대상 자동 선택**: 설정 `Display`가 `auto`(기본)이면 가상 디스플레이를 찾아 캡처하고, 없으면 주 모니터를 미러링합니다.
  트레이 메뉴 **캡처할 모니터**에서 직접 고를 수도 있습니다 (선택은 `config.json`에 저장).
- **해상도 자동 맞춤**: iPad가 연결되면 가상 모니터를 iPad 해상도로 바꾸고, iPad를 세로로 돌리면 2064x2752로 바꿉니다
  (`AutoResolution`, 트레이 메뉴에서 끌 수 있음). 드라이버가 제공하는 해상도로만 바꾸며 **실제 모니터는 절대 바꾸지 않습니다.**
  원하는 해상도가 없으면 트레이 풍선과 상태(`/api/status`의 `display.resolutionWarning`)로 알려 줍니다.
- 해상도가 iPad와 정확히 같으면 iPad에서 1:1로 그려지므로 글자가 가장 선명합니다.
- **iPad 상태 표시줄(시계·배터리)**: 화면을 한 번 탭하면 전체 화면으로 전환해 상태 표시줄을 숨기려고 시도합니다.
  전체 화면이 안 되는 환경에서는 상태 표시줄 **아래**부터 그리고, 가상 모니터도 그 크기(예: 2752x2000)에 맞추려고 합니다.
  그 크기가 드라이버에 없으면 PC에 "iPad 해상도 추가" 안내가 뜹니다 (설치 프로그램으로 넣은 드라이버일 때; 수동 설치라면 트레이/로그에 나온 크기를 `vdd_settings.xml`에 추가).
  실기 예 (iPad Pro 13" M4, iPadOS 홈 화면 앱, 전체 화면 불가): 가로 **2752x1936**, 세로 **2064x2624**. 추가 후에는 PC 재부팅이 확실합니다.
- **작업 표시줄**: 설정 › 개인 설정 › 작업 표시줄 › 작업 표시줄 동작에서 "모든 디스플레이에 작업 표시줄 표시"를 켜고,
  "작업 표시줄 앱 표시 위치"를 "모든 작업 표시줄"로 두면 iPad 쪽에도 아이콘이 보입니다.

### 주의

- 가상 모니터는 **iPad가 연결된 동안에만** 데스크톱에 붙어 있습니다 (`ManageVirtualDisplay`). iPad 연결이 끊기고 5초
  (`VirtualDisplayOffDelaySeconds`) 뒤, 그리고 호스트를 종료할 때 떨어집니다. 위치·해상도는 기억해 두었다가 다음에 같은 자리에 붙입니다.
  드라이버는 설치된 채로 남고, Windows 설정 › 디스플레이에서 "이 디스플레이 연결 끊기"를 누른 것과 같은 상태가 됩니다.
- 드라이버 문서에 따르면 **GPU 드라이버를 업데이트하기 전에는 Virtual Display Driver를 제거**하는 것이 좋습니다.
  화면이 안 나오는 문제가 생기면 `Win + P`로 표시 모드를 바꾸거나 안전 모드에서 장치를 제거하세요.
- 제거: 설치 프로그램이 넣었다면 iPad Display를 제거할 때 함께 지워집니다. 직접 설치했다면 설정 › 앱 › 설치된 앱 › Virtual Display Driver › 제거.

## iPad 터치로 조작하기 (P2)

iPad 화면을 만지면 PC 마우스로 동작합니다 (캡처 중인 모니터 위에서).

| iPad 동작 | PC에서 |
|---|---|
| 한 손가락 탭 | 왼쪽 클릭 (빠르게 두 번 탭 = 더블클릭, 두 번째 탭은 첫 탭 위치로 맞춰 줌) |
| 한 손가락으로 끌기 | 왼쪽 버튼 드래그 (창 이동, 텍스트 선택 등) |
| 길게 누르기 (0.55초) | 오른쪽 클릭 (파란 원이 잠깐 표시됨) |
| 두 손가락으로 위/아래/좌/우 | 스크롤 (iPad처럼 손가락 방향으로 내용이 움직임) |
| 두 손가락 탭 | 오른쪽 클릭 |
| 세 손가락 탭 | 통계(HUD) 표시/숨김 |

- 트레이 메뉴 **iPad 터치로 PC 조작**(설정 `AllowInput`)으로 끄고 켤 수 있습니다.
- Windows 보안 정책상 **관리자 권한으로 실행된 창**(작업 관리자, 관리자 PowerShell 등)은 일반 권한으로 실행한 호스트가 조작할 수 없습니다.
  필요하면 `IpadDisplay.exe`를 관리자 권한으로 실행하세요.
- 연결이 끊기거나 손가락을 뗀 신호가 사라져도 눌린 마우스 버튼은 자동으로 해제됩니다 (끊김 즉시, 최대 20초).

## 애플 펜슬 (P3)

애플 펜슬은 Windows에 **진짜 펜**(Windows Ink)으로 들어갑니다. 필압(0~1024), 기울기, 호버(펜을 화면 위에 띄우면 커서 이동)가
전달되므로 Photoshop, Clip Studio, OneNote, Krita, Windows Ink 지원 앱에서 필압이 그대로 적용됩니다.

- 펜이 닿아 있거나 화면 위에 떠 있는 동안(그리고 직후 0.6초)은 **손바닥/손가락 터치를 무시**합니다.
- 펜 입력을 넣을 수 없는 환경(구버전 Windows 등)에서는 자동으로 마우스(왼쪽 버튼 드래그)로 동작하고 로그에 남깁니다.
- 트레이 메뉴 **애플 펜슬을 펜으로**를 끄면(설정 `PenMode: "mouse"`) 항상 마우스로 동작합니다. 필압을 모르는 앱에서 드래그가 더 자연스러울 때 사용하세요.
- 상태 페이지(`/api/status`)의 `input.pen`이 현재 방식(`pen`/`mouse`), `input.penSamples`가 받은 펜 샘플 수입니다.
- `IpadDisplay.exe --self-test-input`으로 이 PC에서 펜 입력을 넣을 수 있는지 확인할 수 있습니다 (클릭 없이 호버만 합니다).

## 기기 승인 (D1)

같은 Wi-Fi에 있는 다른 기기가 몰래 화면을 보거나 PC를 조작하지 못하도록, **처음 연결하는 iPad는 PC에서 허용해야** 합니다.

1. iPad에서 앱을 열면 iPad에 **"PC에서 이 iPad를 허용해 주세요"**와 6자리 코드가 나옵니다.
2. PC에는 **"새 iPad 연결 요청"** 창이 맨 위에 뜹니다(트레이 알림도 함께). 두 코드가 **같을 때만 허용**을 누르세요.
   2분 안에 응답하지 않거나 창을 닫으면 거부됩니다.
3. 허용한 iPad는 기억되어 다음부터는 바로 연결됩니다. 허용 전에는 화면도, 가상 모니터도, 입력도 동작하지 않습니다.
4. 거부되면 iPad는 스스로 다시 요청하지 않습니다(PC에 창이 계속 뜨지 않도록). iPad 화면을 탭하면 다시 요청합니다.
   같은 주소에서 거부된 뒤 30초 동안은 새 요청이 무시되고, 한 번에 최대 3개까지만 대기합니다.
5. **설정 창 › 허용한 iPad**에서 목록을 보고 **허용 해제**할 수 있습니다. 연결 중이면 바로 끊깁니다.

- iPad는 무작위 비밀 값(32바이트)을 앱 저장소에 보관하고, PC는 그 해시만 `%LOCALAPPDATA%\IpadDisplay\paired-devices.json`에 저장합니다.
  Safari 탭과 홈 화면 앱은 저장소가 따로라서 각각 한 번씩 허용해야 합니다. 앱을 지웠다 다시 추가해도 다시 허용해야 합니다.
- 승인을 끄려면 `config.json`의 `RequireApproval`을 `false`로 (권장하지 않음).

## 설정 창 (P4)

트레이 아이콘을 **더블클릭**하거나 우클릭 → **설정…**을 누르면 설정 창이 열립니다. **적용**을 누르면 바로 반영됩니다
(화질·프레임레이트·코덱·모니터를 바꾸면 캡처가 1초 정도 다시 시작됨).

| 항목 | 설명 |
|---|---|
| 화질 | **선명**(글자 우선, 유선/좋은 Wi-Fi, 최대 60 Mbit/s) · **균형**(기본, 30) · **절약**(Wi-Fi가 약할 때, 12) · **직접 설정**(화질 값·비트레이트 상한 입력) |
| 프레임레이트 | 60 fps / **120 fps (실험)** |
| 코덱 | 자동(HEVC 우선) / HEVC / H.264 |
| 캡처할 모니터 | 자동(가상 모니터 우선) / 주 모니터(미러링) / 특정 모니터 |
| 가상 모니터 | iPad가 연결된 동안에만 사용 + 끊긴 뒤 끄기까지 시간, 해상도 자동 맞춤 |
| 입력 | iPad 터치로 PC 조작, 애플 펜슬을 펜으로 |
| 시작 | Windows 시작 시 자동 실행 |

창 아래에 지금 상태(인코더, fps, 비트레이트, 연결된 iPad 수)와 경고가 표시됩니다.

### 120Hz 실험

1. 설정 창에서 프레임레이트를 **120 fps (실험)**으로 바꾸고 적용합니다. 캡처·인코딩이 120 fps로 바뀌고,
   가상 모니터도 120Hz 모드로 바뀝니다 (`vdd_settings.xml`의 `<g_refresh_rate>`에 120이 있어야 함; 기본 설정에 들어 있음).
2. iPad Safari는 기본적으로 화면을 **60Hz로만** 그립니다. iPad가 실제로 몇 Hz로 그리는지 재서 호스트에 알려 주며,
   120 fps인데 60Hz로 그리고 있으면 설정 창·트레이에 경고가 나옵니다. iPad 통계(세 손가락 탭)의 `display ... Hz`로도 볼 수 있습니다.
3. 120Hz로 그리게 하려면 iPad **설정 › 앱 › Safari › 고급 › Feature Flags**에서 **Prefer Page Rendering Updates near 60fps**를 끄고
   iPad Display 앱을 다시 엽니다 (메뉴 위치·이름은 iPadOS 버전에 따라 다를 수 있음).
4. 120 fps는 비트레이트와 GPU 부하가 늘어납니다. 체감 차이가 없거나 끊기면 60 fps로 되돌리세요.

## 설정 (`%LOCALAPPDATA%\IpadDisplay\config.json`)

처음 실행 시 기본값으로 생성됩니다. 트레이 메뉴 → **설정 파일 열기**. 수정 후에는 앱을 재실행하세요.
파일이 깨져 있으면 기본값으로 실행하고 로그에 경고를 남깁니다 (파일은 건드리지 않음).

| 키 | 기본값 | 설명 |
|---|---|---|
| `HttpPort` / `HttpsPort` | 8080 / 8443 | 설정 페이지 / 디스플레이 포트 |
| `FfmpegPath` | `""` | 비우면 자동 탐색 |
| `Codec` | `auto` | `auto`(iPad와 인코더가 되면 HEVC, 아니면 H.264), `hevc`, `h264` |
| `Encoder` | `auto` | 특정 인코더 강제. 예: `h264_nvenc` |
| `Display` | `auto` | 캡처할 모니터: `auto`(가상 디스플레이 우선, 없으면 주 모니터), `primary`, `DISPLAY3` 같은 장치 이름, `index:N`. 트레이 메뉴에서도 선택 |
| `AutoResolution` | true | 가상 디스플레이를 iPad 해상도·방향에 자동으로 맞춤 (실제 모니터는 바꾸지 않음) |
| `ManageVirtualDisplay` | true | iPad가 연결된 동안에만 가상 모니터를 붙이고, 끊기면 떼기 |
| `VirtualDisplayOffDelaySeconds` | 5 | 마지막 iPad가 끊긴 뒤 가상 모니터를 떼기까지 기다리는 시간(초) |
| `StartWithWindows` | true | Windows 로그인 시 트레이로 자동 실행 (트레이 메뉴에서도 전환) |
| `AllowInput` | true | iPad 터치·펜슬로 PC 조작 허용 (트레이 메뉴에서도 전환) |
| `PenMode` | `pen` | 애플 펜슬: `pen`(Windows 펜, 필압·기울기·호버) 또는 `mouse` |
| `OutputIndex` | 0 | (P0 호환용) `Display`가 비어 있을 때만 쓰는 ddagrab `output_idx` |
| `FrameRate` | 60 | 최대 프레임레이트 (120 = 실험) |
| `QualityPreset` | `balanced` | `sharp`(17 / 60 Mbit/s), `balanced`(20 / 30), `saver`(25 / 12), `custom`(아래 두 값을 그대로 사용) |
| `BitrateMbps` | 30 | 비트레이트 상한 (`custom`일 때만 사용) |
| `Quality` | 20 | 고정 품질 값(cq/crf). 낮을수록 선명하고 커짐 (`custom`일 때만 사용) |
| `GopSeconds` | 1.0 | 키프레임 간격(초) |
| `IdleStopSeconds` | 30 | 클라이언트가 모두 끊기고 이 시간이 지나면 ffmpeg 중지 |
| `StallRestartSeconds` | 90 | 클라이언트가 있는데 이 시간 동안 프레임이 없으면 ffmpeg 재시작 (0=끔) |
| `MaxQueueDelayMs` / `MaxQueueBytes` | 150 / 6MB | 혼잡 판단 기준. 넘으면 다음 키프레임까지 프레임 버림 |
| `EncoderArgs` | `{}` | 인코더별 튜닝 인자 교체. 예: `{"h264_nvenc": "-preset p1 -tune ull -rc cbr -b:v 40M"}` |
| `LanOnly` | true | 사설/링크로컬/루프백 주소에서 온 접속만 허용 |
| `RequireApproval` | true | 처음 연결하는 iPad는 PC에서 허용해야 함 ([기기 승인](#기기-승인-d1)) |
| `LogLevel` | `Information` | `Debug`로 바꾸면 더 자세히 기록 |
| `LogRetentionDays` | 7 | 로그 보관 일수 |
| `CheckForUpdates` | true | 하루 한 번 GitHub에서 새 버전을 확인해 트레이로 알림 (자동 설치는 하지 않음). 설치 프로그램의 "새 버전 자동 확인" 선택이 설치할 때마다 한 번 반영됨 |
| `InstallerChoiceApplied` | "" | 마지막으로 반영한 설치 프로그램 선택의 시각 (자동 기록, 직접 바꿀 필요 없음) |

## 자동 복구 동작

| 상황 | 동작 |
|---|---|
| ffmpeg가 죽음 | 즉시 재시작. 짧은 시간 안에 반복 실패하면 0.5초→30초 지수 백오프, 끝없이 재시도 |
| 같은 인코더가 3번 연속 시작 실패 | 그 인코더를 10분간 제외하고 다음 인코더로 (NVENC → AMF → QSV → x264, 각각 GPU 직결/다운로드 방식) |
| 해상도·배치·주사율 변경 | `DisplaySettingsChanged` 이벤트 + 2초 폴링으로 감지 → 1.5초 디바운스 후 재시작 |
| PC 잠금 화면, UAC 창 | Windows가 화면 캡처를 막는 동안 "캡처 대기" 상태로 기다림 (0.5초 → 최대 5초 간격 재시도). 인코더 탓으로 보지 않으므로 HEVC→H.264로 내려가지 않음 |
| 잠금 해제 | 즉시 재시작 (같은 인코더·코덱으로) |
| 절전 복귀 | 인코더를 우선순위대로 다시 테스트하며 재시작 |
| 15초 안에 첫 프레임이 없음 / 클라이언트가 있는데 90초간 프레임 없음 | ffmpeg 재시작 |
| 호스트 비정상 종료 | Job Object로 ffmpeg도 함께 종료 (고아 프로세스가 GPU를 붙잡지 않게) |
| 네트워크 주소 변경 | 서버 인증서 자동 재발급 (CA 유지, iPad 재설치 불필요) |
| 네트워크 혼잡 | 대기 큐가 150ms/6MB를 넘으면 큐를 비우고 다음 키프레임까지 버림. 0.7초 안에 키프레임이 없으면 GOP 캐시로 즉시 복구 |
| iPad: 연결 끊김/무응답 | 2초마다 ping, 6.5초 무응답이면 재연결 (0.5초→5초 백오프, 무한 재시도). 마지막 화면은 계속 표시 |
| iPad: 디코더 오류/멈춤 | 디코더 재생성 + 호스트에 재동기화 요청. HEVC가 반복 실패하면 H.264로 전환하고 기억 |
| iPad: 앱 전환 후 복귀 | 연결 상태 확인 후 필요하면 즉시 재연결, 화면 재동기화 |
| 호스트 업데이트 | iPad 앱이 버전 차이를 감지해 한 번 자동 새로고침 |

## 로그 수집

문제가 생기면 **트레이 아이콘 우클릭 → 진단 정보 저장 (바탕화면에 zip)** 을 눌러 생긴 zip을 보내 주세요.
들어 있는 것: 최근 3일 로그, `config.json`, 현재 상태(`status.json`), ffmpeg 버전/경로, 인코더 테스트 결과,
네트워크 주소, 모니터 구성, 그래픽 카드 목록, 가상 모니터 드라이버 상태(모드 수·렌더링 GPU)와 `vdd_settings.xml`,
드라이버 로그(최근 3개, 파일마다 마지막 1 MB), 드라이버 설치 로그. PC 이름과 네트워크 주소가 들어 있으니 공개 이슈에 올리기 전에 확인하세요.

| 무엇 | 어디서 |
|---|---|
| 호스트 로그 | `%LOCALAPPDATA%\IpadDisplay\logs\host-YYYYMMDD.log` (트레이 → 로그 폴더 열기). ffmpeg 출력과 **iPad 쪽 로그도 같은 파일에 `[Client cN]`으로 기록**됩니다 (Mac 없이 iPad 오류 확인 가능) |
| 실시간 로그 | `IpadDisplay.exe --console` |
| 현재 상태 | PC 브라우저에서 `http://localhost:8080/api/status` (트레이 → 상태 보기). 파이프라인 상태, 사용 중인 인코더와 ffmpeg 명령줄, fps/비트레이트, 클라이언트별 전송/버림/혼잡 횟수, iPad가 보낸 통계 |
| iPad 화면 통계 | iPad에서 **세 손가락 탭**으로 HUD 표시 (코덱, 해상도, 수신/표시 fps, Mbit/s, RTT, 디코딩·화면 갱신 대기·그리기 시간, 버린 프레임, 재연결 횟수) |
| 트레이 앱이 아예 안 뜰 때 | `powershell -ExecutionPolicy Bypass -File .\scripts\collect-logs.ps1 [-FfmpegPath C:\ffmpeg\bin\ffmpeg.exe]` → 로그, GPU/모니터/네트워크/방화벽 정보, 인코더별 2초 캡처 테스트 결과를 바탕화면 zip으로 저장 |

로그에서 먼저 볼 줄:

- `ffmpeg: ... — ffmpeg version ...`, `ffmpeg encoders available: ...` — ffmpeg 탐지
- `Encoder ... works` / `Encoder ... not usable: <이유>` — 인코더 자동 선택 결과
- `Starting capture #N with <인코더>: ffmpeg <전체 명령줄>` — 그대로 복사해 직접 실행해 볼 수 있음 (끝의 `pipe:1`을 `test.flv`로 바꾸면 파일로 저장)
- `Stream generation N: <코덱> via <인코더>` — 스트림 (재)시작
- `Capture target: DISPLAYn ...` — 어떤 모니터를 캡처하는지와 전체 모니터 목록 (선택이 바뀔 때마다)
- `Switched DISPLAYn from ... to ...` / `offers no ... mode` — 가상 디스플레이 해상도 자동 맞춤 결과
- `ffmpeg stopped (...)`, `Display change ...`, `Restart requested: ...` — 복구 동작
- `Capture unavailable ...` / `Capture available again` — 잠금 화면 등으로 캡처가 막혔다가 풀림
- `[Client cN] ...` — iPad 쪽 이벤트(연결, 디코더 오류, HEVC 전환 등)와 60초마다 통계
  (`decodeMs`, `rafWaitMs`, `drawMs`: iPad에서 디코딩·화면 갱신 대기·그리기에 걸린 시간, `coalesced`: 화면 갱신 전에 더 새 프레임이 와서 건너뛴 프레임)
- `[Client cN] slow rendering: ...` — iPad 쪽 그리기가 느릴 때 (분당 최대 1번)

## 문제 해결

| 증상 | 확인할 것 |
|---|---|
| iPad에서 `:8080/setup`이 안 열림 | PC 주소가 맞는지, 방화벽(`allow-firewall.ps1`), 같은 네트워크인지 |
| "설치 확인"이 ✗ | 3단계 "인증서 신뢰 설정"을 켰는지. 켠 뒤 Safari를 완전히 닫았다가 다시 열기 |
| "보안 연결이 아닙니다" | `https://...:8443/` 로 열었는지 (홈 화면 아이콘은 https 주소에서 추가해야 함) |
| "호스트에 연결할 수 없음" | 호스트 실행 여부, 포트 8443 방화벽, PC 주소 변경 여부 |
| 트레이가 빨간색 | ffmpeg 경로/버전. `ddagrab`이 없는 빌드면 6.1 이상 essentials/full 빌드로 교체 |
| 화면이 안 나오고 주황색 반복 | 로그의 `not usable:` 이유 확인. `Encoder`를 `libx264`로 강제해 캡처 자체가 되는지 확인 |
| 글자가 흐림 | 미러링 중이면 PC 해상도를 iPad에 맞춰 늘려 보여 주므로 흐립니다 → [가상 디스플레이](#확장-모니터로-쓰기-p1-가상-디스플레이) 사용. 그래도 흐리면 `Quality`를 낮추기(예: 16), `BitrateMbps` 올리기 |
| 가상 디스플레이가 아니라 주 모니터가 나옴 | `IpadDisplay.exe --list-displays`에서 가상 모니터가 `virtual`로 표시되는지 확인. 아니면 트레이 › 캡처할 모니터에서 직접 선택 |
| 가상 디스플레이 해상도가 안 바뀜 | 트레이 풍선/`/api/status`의 `resolutionWarning` 확인. "모드가 없습니다"면 트레이 메뉴 **iPad 해상도를 가상 모니터에 추가…** (수동 설치 드라이버라면 `vdd_settings.xml`에 추가하고 드라이버 재시작) |

## 개발

```
src/IpadDisplay.Core/          공통 런타임 (net8.0): ffmpeg 감독, FLV 파서, 스트림 허브, 웹 서버, 인증서, 로깅
  wwwroot/                     iPad 웹 클라이언트 (어셈블리에 포함됨)
src/IpadDisplay.Host/          Windows 트레이 앱 (net8.0-windows): 트레이, 디스플레이 감시, Job Object
tools/IpadDisplay.DevServer/   크로스플랫폼 개발 서버: 테스트 패턴(lavfi) + libx264/libx265
tests/IpadDisplay.Tests/       xunit 단위 테스트
tests/e2e/run-e2e.js           Playwright 종단 간 테스트
installer/                     Inno Setup 스크립트, 함께 배포하는 프로그램의 라이선스·고지
scripts/                       publish / 설치 프로그램 빌드 / 방화벽 / 오프라인 로그 수집 (PowerShell)
```

```bash
dotnet build IpadDisplay.sln          # Linux/macOS에서도 Windows 트레이 앱까지 빌드됨 (EnableWindowsTargeting)
dotnet test tests/IpadDisplay.Tests
```

```bash
cd tests/e2e && npm install && npx playwright install chromium && node run-e2e.js
```

Windows 없이 웹 클라이언트 작업하기 (ffmpeg 필요):

```bash
dotnet run --project tools/IpadDisplay.DevServer -- --pattern moving --size 2752x2064 --www src/IpadDisplay.Core/wwwroot
```

`--www`를 주면 내장 파일 대신 폴더의 파일을 제공하므로 수정 후 새로고침만 하면 됩니다.
`--pattern sparse`는 2초마다 한 프레임만 내보내 `dup_frames=0`의 정적 화면을 흉내 냅니다.
`--lock-file <경로>`를 주면 그 파일이 있는 동안 Windows 잠금 화면처럼 캡처가 실패합니다.
`--fake-displays`는 주 모니터 + 가상 모니터가 있는 것처럼 동작해 모니터 선택·해상도 자동 맞춤을 시험할 수 있습니다.

### 릴리스 만들기

1. `Directory.Build.props`의 `<Version>`을 올리고, [CHANGELOG.md](../CHANGELOG.md)에 `## [x.y.z] - 날짜` 항목을 씁니다.
2. 그 커밋이 `main`에 들어간 뒤 `vx.y.z` 태그를 붙여 푸시합니다 (`git tag v0.2.0 && git push origin v0.2.0`).
3. CI가 그 버전으로 앱·설치 파일을 빌드하고(태그와 `<Version>`이 다르면 실패), CHANGELOG의 해당 항목을 설명으로
   **릴리스**를 만듭니다. 이 릴리스가 `releases/latest` 다운로드 주소와 앱의 새 버전 알림에 쓰입니다.

브랜치 푸시는 테스트용 미리보기 릴리스만 갱신합니다: `main` → `main-build`, 그 밖의 브랜치 → `dev`
(버전 `x.y.z-dev.<실행 번호>`, 새 버전 알림 대상 아님).

### 프로토콜 요약

- 바이너리(호스트→iPad): 16바이트 헤더 `[type=1][flags bit0=key][reserved 2][generation u32 LE][timestamp µs f64 LE]` + 길이 접두 NAL 유닛
- 텍스트 JSON: 호스트→iPad `welcome`, `config`(codec, description=avcC/hvcC base64, gen), `pong` /
  iPad→호스트 `hello`(지원 코덱, 화면 크기), `ping`, `resync`, `stats`, `log`
- 입력(iPad→호스트, 위치는 영상 프레임 기준 0~1):
  `{"t":"in","e":"move|down|up|wheel","b":0|1|2,"x","y","dx","dy"}` (터치 제스처는 iPad에서 판별),
  `{"t":"pen","e":"hover|down|move|up|leave","pts":[[x,y,필압0~1,tiltX,tiltY,twist],...]}`, 회전 시 `{"t":"screen",...}`

## 보안 참고

LAN 전용입니다 (`LanOnly`로 공인 IP 접속은 차단). 화면 보기와 조작은 **PC에서 허용한 iPad만** 할 수 있습니다([기기 승인](#기기-승인-d1)).
허용하지 않은 기기도 인증서 설치 안내 페이지(HTTP 8080)와 CA 인증서는 받을 수 있습니다.
상태(`/api/status`)·승인 목록(`/api/pairing`)은 이 PC에서만 열리고, 상태를 바꾸는 요청(`/api/pairing/*`, `/api/restart`)은
이 PC에서 `X-Ipad-Display: 1` 헤더를 붙인 경우만 받습니다(PC의 브라우저에 열린 웹페이지가 대신 누르지 못하도록).
공용 Wi-Fi 같은 믿을 수 없는 네트워크에서는 쓰지 않는 것이 좋습니다.
로컬 CA의 개인 키는 `%LOCALAPPDATA%\IpadDisplay\certs\ca.pfx`에 있으며, 이 파일이 유출되면 iPad가 신뢰하는 인증서를
만들 수 있으므로 공유하지 마세요 (진단 zip에는 포함되지 않습니다). iPad에서 CA를 지우려면 설정 › 일반 › VPN 및 기기 관리에서 프로파일을 삭제하세요.

인터넷으로 나가는 통신은 **새 버전 확인** 하나뿐입니다: 하루 한 번 `api.github.com`에 최신 릴리스를 묻고(PC 정보는 보내지 않음,
GitHub에는 IP 주소가 보임), 새 버전이 있으면 알리기만 합니다. 설치 프로그램의 "새 버전 자동 확인", 설정 창 또는 `CheckForUpdates`로 끌 수 있습니다
(설치 프로그램의 선택은 `HKLM\SOFTWARE\IpadDisplay`의 `CheckForUpdates`/`CheckForUpdatesSetAt`에 기록되고, 앱이 사용자 설정에 한 번 옮깁니다).
전체 내용은 [개인정보 처리 방침](../PRIVACY.md).
보안 문제는 공개 이슈 대신 [SECURITY.md](../SECURITY.md)의 방법으로 알려 주세요.
