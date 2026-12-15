# 오버레이 꾸미기 안내

랭킹 오버레이는 웹 페이지입니다. 그래서 색이나 크기 같은 건 앱에서 고르고, 그걸로 모자라면 CSS를 직접 써서 바꿉니다.
앱에서 바꾼 내용은 저장하는 순간 OBS에 띄워 둔 오버레이에도 들어갑니다. 새로 고침은 안 해도 됩니다.

## 앱에서 고르기

**오버레이 → 꾸미기**에 있는 항목입니다.

| 항목 | 설명 |
| --- | --- |
| 바탕 모양 | 어두운 유리 · 밝은 카드 · 배경 없음 · 네온 · 흑백. 누르면 색과 모서리가 한꺼번에 바뀝니다. 제목과 글꼴, 크기, CSS는 그대로 둡니다 |
| 강조 색 · 글자 색 · 배경 색 | 색 버튼을 눌러 고르거나 `#RRGGBB`를 직접 적습니다 |
| 배경 진하기 | 0이면 배경이 아예 없습니다. 이때는 **글자 그림자**를 켜야 밝은 화면 위에서도 글자가 읽힙니다 |
| 전체 크기 | 50~200%. OBS에서 소스를 늘리는 것보다 글자가 또렷합니다 |
| 너비 | 패널 너비(240~1000px). OBS 브라우저 소스 너비는 이보다 44px쯤 넉넉하게 잡으세요 |
| 모서리 둥글기 | 0이면 각진 모서리 |
| 제목 | 비워 두면 기간에 맞춰 "오늘의 채팅 랭킹"처럼 나옵니다 |
| 글꼴 | 이 컴퓨터에 깔린 글꼴 가운데서 고릅니다. OBS도 같은 컴퓨터에서 돌아야 그 글꼴로 보입니다 |
| 보여줄 것 | 제목, 전체 채팅 수, 순위 숫자, 채팅 횟수, 막대, 플랫폼 표시, 아래 날짜 줄, 등장 움직임 |

**처음 모양으로**를 누르면 꾸미기 설정 전체가 기본값으로 돌아갑니다. 직접 쓴 CSS도 같이 지워지니 필요하면 먼저 복사해 두세요.

## 주소로 바꾸기

OBS에 오버레이를 두 개 띄우고 서로 다르게 보이게 하고 싶을 때 씁니다. 주소 뒤에 붙인 값이 앱 설정보다 먼저입니다.

```text
http://127.0.0.1:17891/overlay/ranking?period=week&top=3&accent=FFE066&opacity=0&scale=130
```

| 옵션 | 값 |
| --- | --- |
| `title` | 제목 문구 |
| `accent`, `text`, `bg` | 색. `#` 없이 여섯 자리(`FFE066`) |
| `opacity` | 배경 진하기 0~100 |
| `scale` | 전체 크기 50~200 |
| `width` | 너비 240~1000 |
| `radius` | 모서리 둥글기 0~40 |
| `font` | 글꼴 이름 |
| `icons=0` | 플랫폼 표시 숨김 |
| `css=0` | 직접 쓴 CSS를 이 소스에서는 빼기 |

## CSS로 직접 꾸미기

**직접 꾸미기 (CSS)** 칸에 쓴 내용은 오버레이의 맨 마지막 스타일로 들어갑니다. 그래서 기본 모양을 덮어씁니다.
앱 안의 미리보기에는 CSS가 반영되지 않습니다. **브라우저로 보기**를 눌러 확인하세요.

### 구조

```html
<body class="animate">            <!-- 켜고 끈 항목에 따라 no-header, no-total, no-rank, no-count, no-bar, no-footer, shadow, clear -->
  <main class="panel">
    <header class="head">
      <div class="eyebrow">TODAY · CHAT</div>
      <h1>오늘의 채팅 랭킹</h1>
      <div class="total">165 CHAT</div>
    </header>
    <section class="list">
      <div class="row" data-rank="1" data-platform="chzzk">
        <div class="bar"></div>
        <span class="rank">01</span>
        <span class="who"><span class="badge">…</span><span class="name">닉네임</span></span>
        <span class="count">42<small>회</small></span>
      </div>
      …
    </section>
    <footer class="foot">…<span class="live"><i class="dot"></i>LIVE COUNT</span></footer>
  </main>
</body>
```

`data-platform`은 `chzzk`, `soop`, `twitch`, `youtube` 가운데 하나입니다.

### 변수

앱에서 고른 값은 CSS 변수로 들어옵니다. 직접 쓴 CSS에서도 그대로 가져다 쓰면 됩니다.

| 변수 | 내용 |
| --- | --- |
| `--accent`, `--accent-rgb` | 강조 색. `-rgb`는 `94, 234, 212` 꼴이라 `rgba(var(--accent-rgb), .3)`처럼 씁니다 |
| `--text`, `--text-rgb` | 글자 색 |
| `--bg-rgb`, `--bg-opacity` | 배경 색과 진하기(0~1) |
| `--radius`, `--width`, `--scale`, `--font` | 모서리, 너비, 크기, 글꼴 |

### 예시

1등 닉네임만 금색으로:

```css
.row:nth-child(1) .name { color: gold; }
```

1~3등에 메달 색 주기:

```css
.row[data-rank="1"] .rank { color: #f5c451; }
.row[data-rank="2"] .rank { color: #c5ced8; }
.row[data-rank="3"] .rank { color: #d9955b; }
```

트위치 시청자 줄만 보라색 테두리:

```css
.row[data-platform="twitch"] { border-color: #9146ff; }
```

줄 사이를 붙이고 구분선만 남기기:

```css
.list { gap: 0; }
.row { border-radius: 0; border-width: 0 0 1px; background: none; }
```

가로로 긴 한 줄 띠로 만들기(1~5등):

```css
.panel { max-width: none; }
.list { display: flex; }
.row { flex: 1; min-height: 44px; }
.bar { display: none; }
```

웹 글꼴 불러오기:

```css
@import url('https://fonts.googleapis.com/css2?family=Black+Han+Sans&display=swap');
.panel { font-family: 'Black Han Sans', sans-serif; }
```

웹 글꼴은 그 주소에서 글꼴 파일을 받아 옵니다. 방송 컴퓨터가 인터넷에 붙어 있어야 하고 글꼴을 주는 쪽에 접속 기록이 남습니다.

## 보스 오버레이

Chat Boss Battle의 오버레이도 같은 식으로 꾸밉니다. 보스 앱의 **오버레이** 화면에 꾸미기와 미리보기가 있습니다.

| 항목 | 설명 |
| --- | --- |
| 바탕 모양 | 배경 없음(처음 모양) · 어두운 유리 · 밝은 카드 · 네온 · 불꽃 |
| 강조 색 | 체력 바와 스테이지 번호 색. 체력이 얼마 안 남았을 때의 빨간색은 그대로입니다 |
| 글자 색 · 배경 색 · 배경 진하기 | 배경은 처음에 꺼져 있습니다(진하기 0) |
| 전체 크기 · 모서리 둥글기 · 글꼴 | 랭킹 오버레이와 같습니다 |
| 보여줄 것 | 보스 그림, 보스 이름, 스테이지 번호, 공격 알림, BOSS HP 글자, 체력 숫자, 체력 바, 글자 그림자, 맞을 때 흔들림 |

보스 이름과 스테이지 번호는 2.1에서 새로 생긴 항목이고 처음에는 꺼져 있습니다.

주소 뒤에 붙이는 값:

```text
http://127.0.0.1:17895/overlay?accent=FF8A3D&scale=130&hide=message,hplabel&show=name
```

| 옵션 | 값 |
| --- | --- |
| `accent`, `text`, `bg` | 색. `#` 없이 세 자리나 여섯 자리 |
| `opacity`, `scale`, `radius`, `font` | 랭킹 오버레이와 같습니다 |
| `hide`, `show` | 쉼표로 이은 목록. `boss`, `name`, `stage`, `message`, `hplabel`, `hpnumbers`, `hpbar` |
| `css=0` | 직접 쓴 CSS 빼기 |

CSS로 고칠 때 쓰는 이름:

```html
<body>                           <!-- no-boss, no-name, no-stage, no-message, no-hp-label, no-hp-numbers, no-hp-bar, shadow, no-hit-motion, clear -->
  <section class="boss-panel">
    <div class="boss-head"><span class="stage-label">STAGE 2</span><span class="boss-name">바위 골렘</span></div>
    <div class="boss-stage">
      <div class="boss-visual">   <!-- 맞으면 hit, 새로 나오면 spawn, 쓰러지면 defeated -->
        <img class="boss-image"> 또는 <div class="boss-fallback">👾</div>
      </div>
    </div>
    <div class="battle-message">닉네임님이 공격</div>   <!-- 막타 알림일 때 kill -->
    <div class="hp-row"><span class="hp-label">BOSS HP</span><span class="hp-value">162 / 250</span></div>
    <div class="hp-track"><div class="hp-fill"></div></div>   <!-- 체력이 적으면 hp-fill에 low -->
  </section>
</body>
```

변수는 `--accent`, `--accent-rgb`, `--accent-deep`, `--text`, `--text-rgb`, `--bg-rgb`, `--bg-opacity`, `--radius`, `--scale`, `--font`, `--hit-duration`입니다.

체력 바를 두껍게 하고 보스 그림을 작게:

```css
.hp-track { height: 26px; }
.boss-visual { height: 280px; }
```

막타 알림만 금색으로:

```css
.battle-message.kill { color: gold; }
```

## 잘 안 될 때

- **바꿨는데 그대로예요.** 앱이 켜져 있는지 보세요. 오버레이는 1초마다 앱에 물어봅니다. OBS에서는 브라우저 소스 속성의 **현재 페이지의 캐시 새로고침**을 한 번 눌러 보세요.
- **CSS가 일부만 먹어요.** 중괄호 `{ }` 짝이 안 맞으면 그 뒤가 통째로 무시됩니다. 앱이 짝이 안 맞는다고 알려 주는지 보세요.
- **글꼴이 안 바뀌어요.** 글꼴 이름을 Windows 글꼴 설정에 나오는 그대로 적어야 합니다. OBS를 다른 컴퓨터에서 돌린다면 그 컴퓨터에도 깔려 있어야 합니다.
- **망가뜨렸어요.** CSS 칸을 비우고 **CSS 적용**을 누르면 돌아옵니다. 주소에 `&css=0`을 붙여 잠깐 빼고 볼 수도 있습니다.
