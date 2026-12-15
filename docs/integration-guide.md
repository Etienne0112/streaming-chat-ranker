# 연동 개발 가이드

Streaming Chat Ranker는 스트리머 컴퓨터에서 **허브**를 엽니다. 다른 프로그램은 이 허브에 붙어서
치지직·SOOP·트위치·유튜브 채팅을 **한 가지 형식으로** 받고 채팅 랭킹도 물어봅니다.
플랫폼마다 다른 접속 방식은 Streaming Chat Ranker가 맡습니다. 연동 앱은 플랫폼을 몰라도 됩니다.

- 주소: `ws://127.0.0.1:17891/hub` (WebSocket, JSON 텍스트 메시지)
- 이 컴퓨터 안에서만 접속됩니다. 인터넷은 물론이고 같은 공유기에 물린 다른 기기에서도 안 됩니다.
- 처음 접속하는 앱은 스트리머가 **허용**을 눌러 줘야 합니다. 그때 받은 토큰이 있으면 다음부터는 바로 붙습니다.
- 프로토콜 버전: `1`

돌아가는 예제는 [`examples/`](../examples) 폴더와 [`src/ChatBossBattle`](../src/ChatBossBattle)(보스전 앱)에 있습니다.

## 가장 빠른 방법 (C#)

[`HubClient.cs`](../src/StreamingChatRanker.Core/Client/HubClient.cs) 파일 하나만 프로젝트에 복사하세요.
.NET 기본 라이브러리만 쓰고 접속, 승인 요청, 토큰 저장, 구독, 재접속을 다 해 줍니다.

```csharp
using StreamingChatRanker.Client;

await using var client = new HubClient(new HubClientOptions
{
    AppName = "My Chat Game",                 // 승인 창과 '연동 앱' 목록에 표시됩니다
    Developer = "내 이름 또는 팀 이름",
    Description = "채팅으로 조작하는 미니게임",
    TokenFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MyChatGame", "hub-token.txt"),
    Events = ["chat"],
});

client.StateChanged += (state, detail) => Console.WriteLine($"[{state}] {detail}");
client.Chat += chat =>
{
    if (chat.Counted)
    {
        Console.WriteLine($"{chat.Platform} {chat.Nickname}: {chat.Text}");
    }
};
client.Start();
```

스트리머가 연동을 거절하거나 승인 창을 그냥 두면 상태가 `Refused`로 바뀌고 더는 묻지 않습니다.
사용자가 "다시 연결" 같은 버튼을 눌렀을 때 `client.Retry()`를 부르면 승인을 다시 요청합니다.

다른 언어라면 아래 프로토콜대로 직접 만들면 됩니다. 30줄 안팎이면 됩니다.

## 접속 순서

1. `ws://127.0.0.1:17891/hub`에 접속합니다. 17891번을 다른 프로그램이 쓰고 있으면 Streaming Chat Ranker는
   17892부터 17900까지 가운데 처음 비어 있는 포트를 씁니다. 접속이 안 되면 이 범위를 차례로 두드려 보세요.
2. 서버가 먼저 `hello`를 보냅니다.
3. 저장해 둔 토큰이 있으면 `auth`, 없으면 `auth.request`를 보냅니다.
4. `subscribe`로 받을 이벤트를 고릅니다.
5. 앱이 꺼지거나 해서 연결이 끊기면 몇 초 뒤 1번부터 다시 합니다.

```text
앱                                   Streaming Chat Ranker
 │  ── WebSocket 접속 ─────────────────▶ │
 │  ◀──────────────── hello ───────────  │
 │  ── auth.request {app} ────────────▶  │  (스트리머에게 승인 창 표시)
 │  ◀──────── result {token} ─────────   │
 │  ── subscribe {events:["chat"]} ───▶  │
 │  ◀──────── result ─────────────────   │
 │  ◀──────── event chat … ───────────   │
```

## 메시지 형식

### 서버가 처음 보내는 메시지

```json
{ "type": "hello", "data": { "app": "Streaming Chat Ranker", "version": "2.0.0", "protocol": 1,
  "events": ["chat", "ranking", "status"] } }
```

### 요청과 응답

요청에는 `id`와 `type`을 넣습니다. `id`는 아무 값이나 괜찮고 응답에 그대로 돌아옵니다.

```json
{ "id": "1", "type": "ranking.get", "period": "today", "top": 5 }
```

```json
{ "type": "result", "id": "1", "request": "ranking.get", "ok": true, "data": { } }
```

```json
{ "type": "result", "id": "1", "request": "ranking.get", "ok": false,
  "error": { "code": "unauthorized", "message": "먼저 auth 요청으로 인증해야 합니다." } }
```

| 요청 `type` | 추가 필드 | 응답 `data` | 인증 필요 |
| --- | --- | --- | --- |
| `ping` | 없음 | `{ "time": 1765771200000 }` | 아니요 |
| `auth.request` | `app: { name, developer, description?, website? }` | `{ "token": "…", "app": { "id", "name" } }` | 아니요 |
| `auth` | `token` | `{ "app": { "id", "name" } }` | 아니요 |
| `subscribe` | `events: ["chat", "ranking", "status"]` 중 원하는 것 | `{ "events": [현재 구독 목록] }` | 예 |
| `unsubscribe` | `events: […]` | `{ "events": [현재 구독 목록] }` | 예 |
| `ranking.get` | `period?`, `top?`, `platform?` | 랭킹(아래 참고) | 예 |
| `status.get` | 없음 | 연결 상태(아래 참고) | 예 |

`auth.request`의 응답은 스트리머가 승인 창에서 고른 뒤에야 옵니다(길면 120초). `name`과 `developer`는
꼭 넣어야 하고 40자까지 보입니다. `description`과 `website`는 200자까지입니다.

오류 코드:

| `code` | 뜻 | 해야 할 일 |
| --- | --- | --- |
| `bad_request` | JSON이 아니거나 필수 값이 없음 | 요청을 고칩니다. |
| `unauthorized` | 인증 전이거나 토큰이 틀림(연동 해제 포함) | 저장한 토큰을 버리고 `auth.request`를 다시 보냅니다. |
| `denied` | 스트리머가 거절함 | 알아서 다시 묻지 마세요. 사용자가 다시 시도할 때만 요청합니다. |
| `busy` | 다른 앱의 승인 창이 떠 있음 | 몇 초 뒤 다시 시도합니다. |
| `timeout` | 승인 창에 답하지 않음 | 사용자가 다시 시도할 때 요청합니다. |
| `unknown_request` | 모르는 `type` | 요청 이름을 확인합니다. |

### 이벤트

구독한 이벤트는 `{"type":"event","event":"이름","data":{…}}` 형식으로 옵니다.

#### `chat` — 채팅 한 줄마다

```json
{ "type": "event", "event": "chat", "data": {
  "platform": "twitch", "userId": "12345", "userKey": "twitch:12345", "nickname": "Viewer",
  "text": "안녕하세요", "time": 1765771200000,
  "isStreamer": false, "isModerator": false, "hidden": false,
  "counted": true, "reason": "counted" } }
```

| 필드 | 설명 |
| --- | --- |
| `platform` | `chzzk`, `soop`, `twitch`, `youtube` |
| `userId` | 그 플랫폼 안에서의 사용자 ID |
| `userKey` | `플랫폼:userId`. 플랫폼이 달라도 겹치지 않으니 사람을 구분할 때는 이 값을 쓰세요. |
| `nickname` | 표시 이름. 바뀌는 값이라 식별자로 쓰면 안 됩니다. |
| `text` | 채팅 내용. 블라인드된 채팅(`hidden: true`)은 빈 문자열입니다. |
| `time` | Streaming Chat Ranker가 받은 시각(Unix 밀리초) |
| `isStreamer`, `isModerator` | 방송인 본인인지, 매니저/모더레이터인지 |
| `counted` | 랭킹에 셌는지 |
| `reason` | `counted`, `cooldown`(도배 방지), `streamer`, `hidden`, `excluded`(제외 닉네임), `paused`(집계 일시정지) |

**웬만하면 `counted`가 `true`인 채팅만 쓰세요.** 스트리머가 정해 둔 도배 방지, 봇 제외, 본인 채팅 제외가
이미 걸러진 값이라 랭킹과 같은 기준으로 움직입니다. 채팅이 전부 필요하면 `counted`를 안 보면 됩니다.

#### `ranking` — 랭킹이 바뀔 때마다

오늘 랭킹 상위 50명이 옵니다. 다른 기간이나 인원은 `ranking.get`으로 물어보세요.

```json
{ "type": "event", "event": "ranking", "data": {
  "period": "today", "dateKey": "2026-12-15", "rangeStart": "2026-12-15",
  "totalMessages": 165, "participantCount": 8, "revision": 42,
  "rankings": [ { "rank": 1, "userKey": "chzzk:ab12…", "platform": "chzzk", "nickname": "별빛고양이", "count": 42 } ] } }
```

`ranking.get`의 `period`는 `today`(기본), `week`(월요일 시작), `month`, `all`입니다. `top`은 1~1000이고 기본은 10입니다.
`platform`을 주면 그 플랫폼 안에서만 순위를 매깁니다. `dateKey`는 스트리머가 정한 "하루 시작 시각"으로 따진 날짜입니다.

#### `status` — 플랫폼 연결 상태가 바뀔 때마다 (`status.get`과 같은 내용)

```json
{ "type": "event", "event": "status", "data": {
  "app": "Streaming Chat Ranker", "version": "2.0.0",
  "platforms": [ { "platform": "chzzk", "mode": "unofficial", "state": "connected",
                   "summary": "연결됨", "channelName": "채널 이름" } ] } }
```

`state`: `stopped`, `connecting`, `waiting`(방송 시작 대기), `connected`, `reconnecting`, `needs_login`, `error`.
`mode`: `unofficial`, `official`.

## 웹 페이지(OBS 브라우저 소스)에서 쓰기

브라우저의 `WebSocket`으로 같은 프로토콜을 씁니다. 토큰은 `localStorage`에 넣어 두세요.
[`examples/web-overlay`](../examples/web-overlay)에 예제가 있습니다.

- 웹 페이지가 승인을 요청하면 승인 창에 그 페이지의 출처(Origin)가 같이 나옵니다.
- OBS 브라우저 소스는 저장소를 따로 씁니다. 일반 브라우저에서 받은 토큰은 OBS에 없어서
  OBS에서 처음 열 때 승인을 한 번 더 받아야 합니다.
- HTTP 주소(`/api/…`)는 다른 출처의 웹 페이지에서 `fetch`로 못 읽습니다. 웹 페이지에서는 WebSocket을 쓰세요.

## 승인 없이 쓸 수 있는 HTTP 주소

닉네임과 채팅 수만 든 랭킹은 승인 없이 읽힙니다. 채팅 내용은 허브로만 나갑니다.

| 주소 | 내용 |
| --- | --- |
| `GET /overlay/ranking?period=today&top=5&platform=twitch&icons=0` | 랭킹 오버레이 페이지 |
| `GET /api/ranking?period=today&top=10&platform=chzzk` | 랭킹 JSON (`top` 1~100) |
| `GET /api/events?period=today&top=10` | Server-Sent Events. 접속 직후와 랭킹이 바뀔 때마다 `event: ranking` |
| `GET /api/overlay/style` | 랭킹 오버레이 모양(색, 크기, 글꼴, 직접 쓴 CSS). [오버레이 꾸미기 안내](overlay-customizing.md) |
| `GET /api/state` | 플랫폼 연결 상태와 오늘 랭킹 상위 20명 |
| `GET /health` | `ok` |

## 지켜 주세요

- **토큰은 사용자별 폴더에 두세요**(예: `%LOCALAPPDATA%\내앱\`). 다른 데로 보내면 안 됩니다.
- 시청자 닉네임과 채팅은 개인정보일 수 있습니다. 필요한 만큼만 쓰고 바깥 서버로 보낼 거라면
  스트리머에게 분명히 알리세요.
- 거절(`denied`)당했는데 알아서 계속 다시 묻지 마세요. 한 연결에서 세 번 거절되면 요청을 더 받지 않습니다.
- 메시지 하나는 64KB까지입니다. 받는 쪽이 너무 느리면 오래된 이벤트부터 버립니다(대기 2,000개).
- Streaming Chat Ranker가 꺼져 있을 때 "Streaming Chat Ranker를 먼저 실행해 주세요" 같은 안내를 띄워 주세요.

## 프로토콜이 바뀌면

`hello`의 `protocol` 숫자가 올라가면 예전 방식과 안 맞는 변경이 생겼다는 뜻입니다. 필드는 같은 버전 안에서도
늘어납니다. 모르는 필드와 모르는 이벤트는 그냥 넘기게 만들어 주세요.

## 내 앱을 목록에 올리기

연동 앱을 만드셨다면 [`docs/connected-apps.md`](connected-apps.md)에 한 줄 넣는 PR을 보내 주세요.
