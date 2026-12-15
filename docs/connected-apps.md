# 연동 앱 목록

Streaming Chat Ranker 허브에 붙어서 돌아가는 프로그램들입니다.
직접 만든 앱이 있으면 아래 표에 한 줄 넣는 PR을 보내 주세요. 만드는 법은 [연동 개발 가이드](integration-guide.md)에 있습니다.

| 앱 | 만든 곳 | 하는 일 | 받는 정보 |
| --- | --- | --- | --- |
| [Chat Boss Battle](../src/ChatBossBattle) | Etienne0112 | 시청자 채팅으로 보스를 때리는 OBS 오버레이. 이 저장소에 같이 들어 있는 예제 앱입니다. | 채팅 |

## 예제

| 예제 | 언어 | 설명 |
| --- | --- | --- |
| [`examples/csharp-console`](../examples/csharp-console) | C# | `HubClient.cs` 파일 하나로 채팅을 받아 콘솔에 찍기 |
| [`examples/node`](../examples/node) | JavaScript (Node 22+) | 패키지 없이 허브 프로토콜을 직접 구현 |
| [`examples/python`](../examples/python) | Python | `websockets` 패키지로 허브 프로토콜을 직접 구현 |
| [`examples/web-overlay`](../examples/web-overlay) | HTML | OBS 브라우저 소스로 쓰는 채팅 표시 페이지 |
