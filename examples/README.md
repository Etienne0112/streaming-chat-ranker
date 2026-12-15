# 연동 예제

Streaming Chat Ranker를 켜 둔 채로 실행하세요. 승인 창이 한 번 뜨고 그 뒤로는 집계된 채팅이 찍힙니다.
프로토콜은 [연동 개발 가이드](../docs/integration-guide.md)에 설명해 두었습니다.

| 폴더 | 실행 방법 | 필요한 것 |
| --- | --- | --- |
| [`csharp-console`](csharp-console) | `dotnet run` | .NET 10 SDK |
| [`node`](node) | `node chat-logger.mjs` | Node.js 22 이상 (패키지 설치 없음) |
| [`python`](python) | `pip install websockets` 후 `python chat_logger.py` | Python 3.10 이상 |
| [`web-overlay`](web-overlay) | `index.html`을 브라우저로 열거나 OBS 브라우저 소스의 로컬 파일로 추가 | 없음 |

더 큰 예제가 필요하면 같은 방식으로 만든 보스전 앱 [`src/ChatBossBattle`](../src/ChatBossBattle)을 보세요.

## 공통으로 하는 일

1. `ws://127.0.0.1:17891/hub`에 접속합니다. 안 되면 17900까지 차례로 해 봅니다.
2. 저장해 둔 토큰이 있으면 `auth`를 보냅니다. 없으면 `auth.request`로 승인을 받고 토큰을 저장합니다.
3. `subscribe`로 `chat` 이벤트를 구독합니다.
4. `counted`가 `true`인 채팅만 씁니다.
5. 연결이 끊기면 3초 뒤 다시 접속합니다.

토큰은 예제마다 `%LOCALAPPDATA%` 아래 자기 폴더에 저장합니다. 웹 예제만 브라우저의 localStorage를 씁니다.
연동을 끊으려면 Streaming Chat Ranker의 **연동 앱** 화면에서 **연동 해제**를 누르세요.
