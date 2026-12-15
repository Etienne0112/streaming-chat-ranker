# 로그인 중계 서버 (relay)

치지직 **공식 연결**에만 쓰는 아주 작은 서버입니다. 비공식 연결만 쓴다면 없어도 됩니다.

## 왜 필요한가요

치지직은 로그인 코드를 토큰으로 바꿀 때와 하루마다 토큰을 갱신할 때 애플리케이션의
**Client Secret**을 달라고 합니다. Secret을 데스크톱 앱 안에 넣어 두면 누구든 꺼내 볼 수 있습니다.
그래서 Secret은 이 서버에만 두고 앱은 이 서버를 거쳐 토큰을 받습니다.

하는 일은 네 가지가 전부입니다.

| 주소 | 하는 일 |
| --- | --- |
| `GET /chzzk/callback` | 치지직 로그인을 마친 브라우저를 내 컴퓨터의 앱(`127.0.0.1`)으로 돌려보냅니다. |
| `POST /chzzk/token` | 로그인 코드에 Secret을 붙여 치지직에서 토큰을 받고 앱에 그대로 넘깁니다. |
| `POST /chzzk/refresh` | 만료된 토큰을 같은 식으로 갱신합니다. |
| `POST /chzzk/revoke` | 로그아웃할 때 토큰을 없앱니다. |

저장하는 것도 없고 기록(log)도 안 남깁니다. 채팅은 이 서버를 지나가지 않습니다.
스트리머 컴퓨터가 치지직에서 직접 받습니다.

## 배포 순서

치지직 애플리케이션 등록 화면에서 **로그인 리디렉션 URL**을 묻습니다. 그래서 서버부터 올려 주소를 받아 둡니다.

1. [Cloudflare](https://dash.cloudflare.com/sign-up) 계정을 만듭니다. Workers 무료 요금제면 됩니다.
2. 이 폴더에서 로그인하고 한 번 배포합니다.

   ```powershell
   npx wrangler login
   ```

   ```powershell
   npx wrangler deploy
   ```

   끝나면 `https://streaming-chat-ranker-relay.<내 서브도메인>.workers.dev` 같은 주소가 나옵니다.
3. [치지직 개발자 센터](https://developers.chzzk.naver.com/)에서 애플리케이션을 등록합니다.
   - 애플리케이션 ID: `streaming-chat-ranker` (원하는 값으로 바꿔도 됩니다)
   - 애플리케이션 이름: `Streaming Chat Ranker`
   - 로그인 리디렉션 URL: `<2번에서 나온 주소>/chzzk/callback`
   - API Scope: **채팅 메시지 조회**, **유저 정보 조회**
4. 받은 **Client ID**를 `wrangler.toml`의 `CHZZK_CLIENT_ID`에 적습니다. **Client Secret**은 아래 명령으로
   직접 넣습니다. Secret은 파일에 적지 마세요. 다른 사람이나 AI에게 보내서도 안 됩니다.

   ```powershell
   npx wrangler secret put CHZZK_CLIENT_SECRET
   ```

5. 다시 배포합니다.

   ```powershell
   npx wrangler deploy
   ```

6. 앱에 Client ID와 서버 주소를 알려 줍니다. 둘 다 남이 알아도 괜찮은 값입니다.
   - 내 컴퓨터에서 먼저 시험해 보려면 `%LOCALAPPDATA%\StreamingChatRanker\official-api.json` 파일을 만듭니다.

     ```json
     {
       "chzzkClientId": "여기에 Client ID",
       "relayUrl": "https://streaming-chat-ranker-relay.<내 서브도메인>.workers.dev"
     }
     ```

   - 모두에게 열려면 `src/StreamingChatRanker.Core/Auth/OfficialApi.cs`의 `BuiltIn()`에 같은 값을 넣고
     새 버전을 냅니다.

## 확인

```powershell
curl.exe https://streaming-chat-ranker-relay.<내 서브도메인>.workers.dev/
```

`Streaming Chat Ranker relay`라고 나오면 서버가 살아 있는 겁니다.

## 알아 둘 점

- 토큰은 하루면 만료되고 앱이 알아서 갱신합니다. 그래서 공식 연결을 쓰는 동안은 이 서버가 계속 떠 있어야 합니다.
  서버가 멈추면 공식 연결은 다시 로그인해야 합니다. 그동안은 비공식 연결로 바꿔 쓰면 됩니다.
- 치지직은 Scope를 90일 동안 한 번도 안 쓴 애플리케이션을 지울 수 있습니다.
- 트위치 공식 연결은 Secret이 없어도 되는 방식(Device Code)이라 이 서버를 안 씁니다.
