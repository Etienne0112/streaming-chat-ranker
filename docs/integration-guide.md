# 연동 개발 가이드

Streaming Chat Ranker는 스트리머의 컴퓨터에서 **허브**를 엽니다. 다른 프로그램은 이 허브에 접속해서
치지직·SOOP·트위치·유튜브 채팅을 **하나의 형식으로** 받고, 채팅 랭킹을 조회할 수 있습니다.
플랫폼별 접속 방식은 Streaming Chat Ranker가 처리하므로, 연동 앱은 플랫폼을 몰라도 됩니다.

- 주소: `ws://127.0.0.1:17891/hub` (WebSocket, JSON 텍스트 메시지)
- 이 컴퓨터 안에서만 접속됩니다. 인터넷이나 같은 공유기의 다른 기기에서는 접속할 수 없습니다.
- 처음 접속하는 앱은 스트리머가 **허용**을 눌러야 하고, 그때 받은 토큰으로 다음부터는 바로 접속합니다.
- 프로토콜 버전: `1`

실제로 동작하는 예제는 [`examples/`](../examples) 폴더와 [`src/ChatBossBattle`](../src/ChatBossBattle)(보스전 앱)에 있습니다.

## 가장 빠른 방법 (C#)

[`HubClient.cs`](../src/StreamingChatRanker.Core/Client/HubClient.cs) 파일 하나를 프로젝트에 복사하면 됩니다.
.NET 기본 라이브러리만 사용하고, 접속·승인 요청·토큰 저장·구독·재접속을 모두 처리합니다.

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

스트리머가 연동을 거절하거나 승인 창에 응답하지 않으면 상태가 `Refused`가 되고 더 이상 묻지 않습니다.
사용자가 "다시 연결" 같은 버튼을 눌렀을 때 `client.Retry()`를 부르면 승인을 다시 요청합니다.

다른 언어에서는 아래 프로토콜을 그대로 구현하면 됩니다. 30줄 안팎이면 충분합니다.

## 접속 순서

1. `ws://127.0.0.1:17891/hub`에 접속합니다. 17891번을 다른 프로그램이 쓰고 있으면 Streaming Chat Ranker는
   17892, 17893 … 17900 중 비어 있는 첫 포트를 씁니다. 접속에 실패하면 이 범위를 차례로 시도하세요.
2. 서버가 먼저 `hello`를 보냅니다.
3. 저장해 둔 토큰이 있으면 `auth`, 없으면 `auth.request`를 보냅니다.
4. `subscribe`로 받을 이벤트를 고릅니다.
5. 연결이 끊기면(앱 종료 등) 몇 초 뒤 1번부터 다시 합니다.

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

요청에는 `id`(아무 값이나 가능)와 `type`을 넣습니다. 응답은 같은 `id`를 돌려줍니다.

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

`auth.request`는 스트리머가 승인 창에서 고를 때까지 응답이 오지 않습니다(최대 120초). `name`과 `developer`는
필수이고 각각 40자까지, `description`과 `website`는 200자까지 표시됩니다.

오류 코드:

| `code` | 뜻 | 해야 할 일 |
| --- | --- | --- |
| `bad_request` | JSON이 아니거나 필수 값이 없음 | 요청을 고칩니다. |
| `unauthorized` | 인증 전이거나 토큰이 틀림(연동 해제 포함) | 저장한 토큰을 버리고 `auth.request`를 다시 보냅니다. |
| `denied` | 스트리머가 거절함 | 자동으로 다시 묻지 말고, 사용자가 다시 시도할 때만 요청합니다. |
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
| `userKey` | `플랫폼:userId`. 플랫폼이 달라도 겹치지 않으므로 사용자를 구분할 때는 이 값을 쓰세요. |
| `nickname` | 표시 이름. 바뀔 수 있으므로 식별자로 쓰지 마세요. |
| `text` | 채팅 내용. 블라인드된 채팅(`hidden: true`)은 빈 문자열입니다. |
| `time` | Streaming Chat Ranker가 받은 시각(Unix 밀리초) |
| `isStreamer`, `isModerator` | 방송인 본인, 매니저/모더레이터 여부 |
| `counted` | 랭킹 집계에 포함됐는지 여부 |
| `reason` | `counted`, `cooldown`(도배 방지), `streamer`, `hidden`, `excluded`(제외 닉네임), `paused`(집계 일시정지) |

**`counted`가 `true`인 채팅만 쓰는 것을 권장합니다.** 스트리머가 설정한 도배 방지, 봇 제외, 본인 채팅 제외가
이미 반영되어 있어서 랭킹과 같은 기준으로 동작하게 됩니다. 모든 채팅이 필요하면 `counted`를 무시하면 됩니다.

#### `ranking` — 랭킹이 바뀔 때마다

오늘 랭킹 상위 50명이 옵니다. 다른 기간이나 인원은 `ranking.get`으로 조회하세요.

```json
{ "type": "event", "event": "ranking", "data": {
  "period": "today", "dateKey": "2026-12-15", "rangeStart": "2026-12-15",
  "totalMessages": 165, "participantCount": 8, "revision": 42,
  "rankings": [ { "rank": 1, "userKey": "chzzk:ab12…", "platform": "chzzk", "nickname": "별빛고양이", "count": 42 } ] } }
```

`ranking.get`의 `period`는 `today`(기본), `week`(월요일 시작), `month`, `all`이고, `top`은 1~1000(기본 10),
`platform`을 주면 그 플랫폼만 따로 순위를 매깁니다. `dateKey`는 스트리머가 정한 "하루 시작 시각" 기준 날짜입니다.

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

브라우저의 `WebSocket`으로 같은 프로토콜을 쓰면 됩니다. 토큰은 `localStorage`에 저장하세요.
[`examples/web-overlay`](../examples/web-overlay) 참고.

- 웹 페이지가 보낸 승인 요청에는 승인 창에 페이지 출처(Origin)가 함께 표시됩니다.
- OBS 브라우저 소스는 OBS마다 저장소가 따로이므로, 일반 브라우저에서 받은 토큰이 OBS에서는 없습니다.
  OBS에서 처음 열 때 한 번 더 승인하게 됩니다.
- HTTP 주소(`/api/…`)는 다른 출처의 웹 페이지에서 `fetch`로 읽을 수 없습니다. 웹 페이지에서는 WebSocket을 쓰세요.

## 승인 없이 쓸 수 있는 HTTP 주소

닉네임과 채팅 수만 담긴 랭킹은 승인 없이 읽을 수 있습니다. (채팅 내용은 허브에서만 받을 수 있습니다.)

| 주소 | 내용 |
| --- | --- |
| `GET /overlay/ranking?period=today&top=5&platform=twitch&icons=0` | 랭킹 오버레이 페이지 |
| `GET /api/ranking?period=today&top=10&platform=chzzk` | 랭킹 JSON (`top` 1~100) |
| `GET /api/events?period=today&top=10` | Server-Sent Events. 접속 직후와 랭킹이 바뀔 때마다 `event: ranking` |
| `GET /api/state` | 플랫폼 연결 상태와 오늘 랭킹 상위 20명 |
| `GET /health` | `ok` |

## 지켜 주세요

- **토큰은 사용자별 폴더에 저장하고**(예: `%LOCALAPPDATA%\내앱\`), 다른 곳으로 보내지 마세요.
- 시청자의 닉네임과 채팅은 개인정보가 될 수 있습니다. 필요한 만큼만 쓰고, 외부 서버로 보낼 때는
  스트리머에게 분명히 알리세요.
- 거절(`denied`)당했을 때 자동으로 계속 다시 묻지 마세요. 한 연결에서 세 번 거절되면 더 이상 요청을 받지 않습니다.
- 메시지 하나는 64KB를 넘을 수 없습니다. 받는 쪽이 너무 느리면 오래된 이벤트부터 버려집니다(대기 2,000개).
- Streaming Chat Ranker가 꺼져 있을 때를 대비해 "Streaming Chat Ranker를 먼저 실행해 주세요" 같은 안내를 보여 주세요.

## 프로토콜이 바뀌면

`hello`의 `protocol` 숫자가 올라가면 호환되지 않는 변경이 있다는 뜻입니다. 필드가 추가되는 것은 같은 버전 안에서도
일어날 수 있으니, 모르는 필드와 모르는 이벤트는 무시하도록 만들어 주세요.

## 내 앱을 목록에 올리기

연동 앱을 만들었다면 [`docs/connected-apps.md`](connected-apps.md)에 한 줄 추가하는 PR을 보내 주세요.
