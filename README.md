<p align="center">
  <img src="image/README/logo.png" width="72" height="72" alt="SimplyShare">
</p>
<h1 align="center">SimplyShare v1.1</h1>
<p align="center">
  <strong>마우스와 키보드 한 세트로 두 대의 Windows PC를 오가세요.</strong><br>
  모니터가 나란히 있으면 마우스를 옆으로 넘기고, 같은 네트워크의 다른 방에 있는 PC는 화면을 열어 조작할 수 있습니다.
</p>
<p align="center">
  <a href="https://github.com/dimohy/SimplyShare/releases/download/v1.1/SimplyShare-v1.1-win-x64.zip"><strong>Windows 11 x64용 다운로드</strong></a>
  · <a href="https://github.com/dimohy/SimplyShare/releases/tag/v1.1">릴리스 노트</a>
  · <a href="docs/verification-v1.1.md">시험 결과와 재현 방법</a>
</p>

> **사용하기 전에** · 제 컴퓨터 한 대에서만 확인했습니다. 실제로 PC 두 대를 연결하면 환경에 따라 일부 기능이 제대로 동작하지 않을 수 있습니다.

<p align="center">
  <img src="image/README/devices-light.png" width="45%" alt="밝은 테마의 메인 창. 서재 노트북을 선택한 모습">
  <img src="image/README/devices-dark.png" width="45%" alt="어두운 테마의 메인 창. 메인 창에서 파일, 화면과 입력을 공유하는 모습">
</p>

기기를 선택하면 파일과 폴더를 보내거나, 화면과 입력을 공유할 수 있습니다. 대화가 필요할 때만 채팅창을 여세요. 오른쪽 위의 반원 아이콘으로 밝은 테마와 어두운 테마를 바꿀 수 있습니다.

## 두 PC 연결하기

1. 두 PC 모두 ZIP **전체를 새 폴더에 풀고** `SimplyShare.exe`를 실행합니다. 폴더에는 쓰기 권한이 있어야 합니다. 처음 실행할 때 다른 PC에 표시할 이름을 입력합니다.
2. **주변 기기**에서 상대를 선택합니다. 자동으로 찾지 못하면 한쪽에서 **내 코드 복사**를 누르고, 상대가 **직접 연결**에 코드를 붙여 넣어 연결합니다. 초대 코드는 신뢰할 수 있는 경로로 전달하세요.
3. **설정**에서 허용할 IPv4 대역을 `192.168.100.*`처럼 한 줄씩 지정할 수 있습니다. 비워 두면 앱에서 대역을 제한하지 않습니다.

> **기존 사용자** · 두 PC에서 트레이 메뉴의 **종료**를 선택한 뒤 v1.1로 바꿔 주세요. 이전 버전과 통신 및 배포 형식이 달라서 처음에는 양쪽을 직접 업데이트해야 합니다.

Windows 11 x64와 Vulkan을 지원하는 그래픽 드라이버가 필요합니다. .NET 11 Native AOT로 빌드했으므로 .NET 런타임은 따로 설치할 필요가 없습니다. 실행 파일 옆에 DLL과 글꼴, 라이선스, `SimplyShare.ssu`를 그대로 두세요. 메인 창을 닫거나 최소화하면 트레이에 남습니다.

## 나란히 놓인 두 모니터에서

오른쪽에 노트북을 두고 왼쪽 데스크톱의 마우스와 키보드를 쓴다고 가정해 보겠습니다. **화면을 공유하지 않고** 다음과 같이 사용할 수 있습니다.

1. 데스크톱에서 노트북을 선택하고 방향을 **오른쪽**으로 지정합니다. 연결을 시작한 쪽에서 정하면 상대편에는 반대 방향이 표시됩니다.
2. 양쪽 메인 창에서 **입력 공유**를 켭니다. 마우스를 데스크톱 오른쪽 끝 너머로 움직이면 노트북 왼쪽의 비슷한 높이에 포인터가 나타납니다.
3. 노트북에서 입력할 곳을 클릭하고 글을 씁니다. 왼쪽 끝을 넘어가면 다시 데스크톱을 조작할 수 있습니다.

위아래로 놓은 모니터도 같은 방법으로 연결합니다. **Ctrl+Esc**를 누르거나 **입력 공유**를 끄면 제어를 중단합니다.

## 다른 PC의 화면을 보면서

<p align="center">
  <img src="image/README/control-dark.png" width="100%" alt="파란 테두리와 제어 중 안내가 표시된 화면 보기 창. Duxel 풍차 언덕의 노을 풍경">
</p>

- **화면 요청**을 누르면 상대에게 요청이 갑니다. 상대가 **수락**하면 보기 창이 열립니다. 상대가 응답하기 전에는 요청을 취소할 수 있습니다.
- **내 화면 공유**를 누른 뒤 **공유**를 선택하면 내 주 모니터 전체를 보냅니다. 상대는 **화면 보기**로 열 수 있습니다.
- 처음에는 **보기 전용**입니다. 연결된 뒤 양쪽에서 **입력 공유**를 켜고 영상 안의 원하는 위치를 클릭하세요. 파란 테두리와 **제어 중** 표시가 보이면 클릭, 드래그, 휠과 키 입력이 상대 PC에 전달됩니다. 여백을 클릭해도 제어가 시작되지 않습니다.
- **Esc**를 누르거나 다른 창으로 이동하면 제어를 놓습니다. 화면을 보내는 쪽도 **Ctrl+Esc**로 중단할 수 있습니다. 공유를 끝낸 뒤 가장자리로 마우스를 넘기려면 입력 공유를 다시 켜세요.
- 동시에 서로의 화면을 볼 수 있습니다. **공유 중지**는 내가 보내는 화면만, **보기 종료**나 보기 창 닫기는 내가 보는 화면만 끝냅니다.

<details>
<summary>상대의 요청을 수락하는 화면과 보기 전용 창</summary>

<p align="center">
  <img src="image/README/request-dark.png" width="336" alt="메인 창에 표시된 화면 공유 요청과 거절, 수락 버튼">
</p>

![밝은 테마에서 제어 권한 없이 보는 풍차 언덕](image/README/view-light.png)

</details>

화면이 움직일 때 **초당 60장 이상**을 목표로 합니다. 주 모니터의 비율을 유지해 최대 1280×800으로 전송합니다. 작은 변화는 바뀐 영역만 무손실로 보내고, 움직임이 크고 양쪽에서 지원하면 Windows Media Foundation의 H.264를 사용합니다. 움직임이 멎으면 선명한 화면으로 맞추고 같은 프레임을 반복 전송하지 않습니다. 실제 속도는 주사율, GPU, 네트워크에 따라 달라집니다.

## 파일, 클립보드와 대화

<p align="center">
  <img src="image/README/quick-light.png" width="40%" alt="빠른 전송에서 파일이나 클립보드 내용을 보낼 기기를 고르는 화면">
  <img src="image/README/chat-dark.png" width="54%" alt="대화와 파일 전송 기록, 여러 줄을 입력할 수 있는 별도 채팅창">
</p>

| 하고 싶은 일 | 사용 방법 |
| --- | --- |
| 파일과 폴더 보내기 | 기기를 선택하고 **파일 보내기**를 누르거나 파일과 폴더를 메인 창에 끌어다 놓습니다. 아래쪽에서 진행률을 보거나 전송을 취소할 수 있습니다. |
| 여러 기기에 보내기 | **빠른 전송**에서 필요하면 **모두 선택**을 켭니다. **파일 선택**이나 **클립보드 보내기**를 누르고 대상과 내용을 확인해 전송합니다. |
| 파일 받기 | 보낸 기기와 파일 정보를 확인하고 **받기** 또는 **거절**을 누릅니다. 파일 자동 수락은 동의한 기기의 현재 인증서에만 적용되며 앱을 종료하면 풀립니다. |
| 받은 파일 찾기 | **받은 파일**을 누릅니다. 기본 위치는 `%USERPROFILE%\Downloads\SimplyShare`입니다. 같은 이름의 파일이 있으면 번호를 붙여 모두 보존합니다. |
| 텍스트 공유 | 한 번 보낸 텍스트는 수락하면 클립보드와 대화 기록에 반영됩니다. 양쪽에서 **클립보드**를 켜면 새로 복사한 텍스트가 자동으로 전달됩니다. 비밀번호 같은 민감한 내용을 복사하기 전에 끄세요. |
| 대화하기 | **채팅**이나 **새 메시지 보기**로 열어 **전송** 또는 **Ctrl+Enter**로 보냅니다. 메시지는 두 번 클릭해 크게 읽을 수 있습니다. 채팅을 닫아도 연결과 화면 공유는 유지됩니다. |

<details>
<summary>파일 수신 확인 창</summary>

![서재 노트북에서 보낸 파일의 이름과 크기를 확인하고 수락하는 창](image/README/transfer-light.png)

</details>

화면 예시에는 샘플 기기와 대화, [Duxel](https://duxel.slogs.dev/)의 공개 데모를 사용했습니다.

## 연결과 업데이트

기기끼리 직접 통신하는 P2P 방식입니다. 같은 네트워크에서 기기를 찾을 때는 UDP 52525, [QUIC](https://learn.microsoft.com/dotnet/fundamentals/networking/quic/quic-overview) 연결에는 UDP 52526을 사용합니다. 두 포트를 서로 다르게 설정하고 변경 후에는 앱을 다시 실행합니다. 초대 코드로 연결하려면 상대 IPv4 주소와 포트에 직접 접근할 수 있어야 합니다. 인터넷 중계 서버나 자동 NAT 통과 기능은 없습니다.

초대 코드에는 주소, 포트, 기기 이름과 ID, 실행 중인 앱의 인증서 지문이 들어 있습니다. 앱을 다시 실행하거나 주소가 바뀌면 새 코드를 복사하세요. 연결할 때 상대 인증서의 지문을 대조합니다. 자동 검색 메시지에는 서명이 없으므로 표시 이름만으로 상대를 신뢰하지 마세요. 신뢰하는 네트워크에서 아는 기기에만 권한을 부여하세요.

**스마트 업데이트**는 주변 기기에서 더 높은 버전을 발견하면 배포자 서명, 버전, 실행에 필요한 아홉 파일의 크기와 SHA-256을 확인합니다. **나중에**를 눌러 미루고 메인 창 위쪽 **새 버전**에서 다시 열 수 있습니다. 전송과 공유를 마치고 **설치 후 재시작**을 눌러야 앱을 교체합니다.

기존 배포본을 백업한 뒤 새 앱의 첫 화면과 QUIC 수신기가 정상적으로 시작되는지 확인합니다. 교체나 시작에 실패하면 이전 버전으로 복구합니다. 권한 문제나 파일 잠금 때문에 복구가 끝나지 않았다면 앱을 종료하고 `.SimplyShare-update-…\previous`의 파일을 보존하세요. 이전에 검증한 ZIP 전체를 새 폴더에 풀어 다시 실행할 수도 있습니다.

`SimplyShare.ssu`는 앱이 검증하는 배포 서명입니다. Windows Authenticode와는 별개입니다. 처음 받는 ZIP은 릴리스에 게시된 SHA-256과 비교하세요. 설정은 `%LOCALAPPDATA%\SimplyShare`에, 진단 기록은 그 아래 `logs`에 저장합니다.

## 개발과 검증

[.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0), Visual Studio의 C++ 빌드 도구와 Windows SDK를 사용합니다. `global.json`은 SDK 11.0.101과 같은 기능 밴드의 최신 패치를 선택합니다. 앱과 Windows API 연동, 업데이트와 시험 도구는 C#으로 작성했습니다. UI에는 [Duxel.Windows.App](https://www.nuget.org/packages/Duxel.Windows.App/0.6.5)과 [Duxel.Fluent2](https://www.nuget.org/packages/Duxel.Fluent2/0.6.5) 0.6.5의 Compact 모드를 적용했습니다.

```powershell
dotnet build SimplyShare.slnx -c Release --warnaserror
dotnet run -c Release --file VerifyTransfer.cs -- --features --video --dxgi --capture
dotnet publish src/SimplyShare/SimplyShare.csproj -c Release -r win-x64 -o artifacts/local/win-x64
```

빌드에는 개인 키가 필요 없습니다. 공식 배포본의 서명을 검사하려면 이 저장소 루트에서 `dotnet run --file SignRelease.cs -- verify <압축을 푼 폴더>`를 실행합니다. [검증 기록](docs/verification-v1.1.md)에 실제 입력 시험, 성능 측정, 스마트 업데이트 복구와 서명 절차를 정리했습니다.

## 라이선스

[MIT](LICENSE). Duxel과 Fluent System Icons의 라이선스 및 제3자 고지 파일을 함께 배포합니다.
