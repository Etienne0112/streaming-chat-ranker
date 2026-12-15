extern alias core;

using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ChatBossBattle.Game;
using StreamingChatRanker.Client;
using CoreAuth = core::StreamingChatRanker.Core.Auth;
using CoreHost = core::StreamingChatRanker.Core.AppHost;
using CorePlatforms = core::StreamingChatRanker.Core.Platforms;

var failures = new List<string>();
var passed = 0;

void Check(bool condition, string name)
{
    if (condition)
    {
        passed++;
    }
    else
    {
        failures.Add(name);
        Console.WriteLine("FAIL: " + name);
    }
}

var root = Path.Combine(Path.GetTempPath(), "cbb-selftest-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    await GameTestsAsync();
    await PauseTestsAsync();
    await SettingsTestsAsync();
    await PersistenceTestsAsync();
    AssetTests();
    await BatcherTestsAsync();
    await MigrationTestsAsync();
    await OverlayServerTestsAsync();
    await OverlayStyleTestsAsync();
    await OverlayStyleServerTestsAsync();
    LinkTrackerTests();
    OptionTests();
    await HubEndToEndTestsAsync();
}
finally
{
    try
    {
        Directory.Delete(root, true);
    }
    catch (IOException)
    {
        // Left for the temp folder cleanup.
    }
}

Console.WriteLine(failures.Count == 0
    ? $"PASS: {passed} checks"
    : $"FAILED: {failures.Count} of {passed + failures.Count} checks");
return failures.Count == 0 ? 0 : 1;

static BossHit Hit(string userKey, string nickname) => new(userKey, nickname);

static List<BossStageConfig> TwoStages() =>
[
    new() { Id = "test-boss-one", Name = "테스트 보스 1", MaxHealth = 20, DamagePerChat = 10 },
    new() { Id = "test-boss-two", Name = "테스트 보스 2", MaxHealth = 50, DamagePerChat = 5 }
];

async Task GameTestsAsync()
{
    var now = new DateTimeOffset(2026, 7, 26, 12, 0, 0, TimeSpan.FromHours(9));
    await using var game = new BossGame(Path.Combine(root, "game"), now);

    var fresh = game.GetState(now);
    Check(fresh.Boss is { StageNumber: 1, Name: "슬라임 킹", CurrentHealth: 100, MaxHealth: 100, IsDefeated: false, Cycle: 0 },
        "처음 실행하면 기본 보스 1스테이지");
    Check(fresh.BossEnabled && game.GetSettings().Stages.Count == 3, "기본 보스 3종");

    game.UpdateSettings(settings =>
    {
        settings.NextStageDelaySeconds = 1;
        settings.Stages = TwoStages();
    }, now);
    var reset = game.ResetBoss(now);
    var sequenceAfterReset = reset.Boss.EventSequence;
    Check(reset.Boss is { StageId: "test-boss-one", CurrentHealth: 20, StageNumber: 1, EventType: "spawn" }, "보스 초기화");

    // Exact kill credit inside one batch: the second chat kills, the third is not applied.
    var kill = game.ApplyBatch([Hit("one", "첫째"), Hit("one", "첫째"), Hit("two", "둘째")], now);
    Check(kill.State.Boss.IsDefeated && kill.State.Boss.CurrentHealth == 0, "보스 처치 상태");
    Check(kill.State.Boss.DefeatedBy == "첫째", "배치 안에서 정확한 처치자");
    Check(kill.AppliedBossHits == 2 && kill.ProcessedMessages == 3, "처치 뒤 남은 채팅은 피해 미적용");
    Check(kill.State.Boss is { LastHitCount: 2, LastDamage: 20, EventType: "defeated", LastAttackerCount: 1 },
        "처치 배치의 공격 횟수와 피해량");
    Check(kill.State.Boss.EventSequence == sequenceAfterReset + 1, "배치 한 번에 이벤트 번호 한 번 증가");
    Check(kill.State.Boss.NextStageAtUnixMilliseconds == now.AddMilliseconds(550).AddSeconds(1).ToUnixTimeMilliseconds(),
        "다음 스테이지 시각 = 피격 연출 + 대기 시간");

    // Hits while the boss lies defeated do nothing.
    var ignored = game.ApplyBatch([Hit("three", "셋째")], now.AddSeconds(1));
    Check(ignored.AppliedBossHits == 0 && ignored.State.Boss.IsDefeated &&
          ignored.State.Boss.EventSequence == kill.State.Boss.EventSequence && ignored.State.Boss.DefeatedBy == "첫째",
        "처치된 보스에게는 피해 미적용");
    Check(game.GetState(now.AddSeconds(1.5)).Boss.StageId == "test-boss-one", "대기 시간 전에는 다음 스테이지로 안 넘어감");
    Check(game.GetState(now.AddSeconds(1.5)).Boss.SecondsUntilNextStage is > 0 and < 0.1, "남은 대기 시간 계산");

    var next = game.GetState(now.AddSeconds(2));
    Check(next.Boss is { Name: "테스트 보스 2", StageNumber: 2, Cycle: 0, StageIndex: 2, StageCount: 2 }, "대기 후 다음 스테이지");
    Check(next.Boss is { CurrentHealth: 50, IsDefeated: false, EventType: "spawn", DefeatedBy: "", LastAttackerCount: 0 } &&
          next.Boss.LastAttackerNames.Count == 0 && next.Boss.NextStageAtUnixMilliseconds is null,
        "다음 보스는 최대 체력으로 등장");
    Check(next.Boss.EventSequence == kill.State.Boss.EventSequence + 1 && next.Revision > kill.State.Revision,
        "등장 시 이벤트 번호와 리비전 증가");

    // Attacker summary: at most two names, plus the head count.
    var summary = game.ApplyBatch(
        [Hit("a", "알파"), Hit("b", "베타"), Hit("c", "감마"), Hit("d", "델타")], now.AddSeconds(3));
    Check(summary.State.Boss.LastAttackerNames.SequenceEqual(new[] { "알파", "베타" }), "공격자 이름은 최대 두 명만 보존");
    Check(summary.State.Boss is { LastAttackerCount: 4, LastHitCount: 4, LastDamage: 20, CurrentHealth: 30, LastAttacker: "델타" },
        "두 명을 넘는 공격자 인원 요약");

    var sameUser = game.ApplyBatch([Hit("a", "알파"), Hit("a", "알파(변경)"), Hit("", "이름만"), Hit("", "이름만"), Hit("e", " ")],
        now.AddSeconds(4));
    Check(sameUser.State.Boss is { LastAttackerCount: 3, LastHitCount: 5, CurrentHealth: 5 } &&
          sameUser.State.Boss.LastAttackerNames.SequenceEqual(new[] { "알파", "이름만" }),
        "같은 시청자는 한 명으로, ID가 없으면 닉네임으로 구분");

    game.UpdateSettings(settings => settings.Stages[1].DamagePerChat = 8, now.AddSeconds(4));
    Check(game.GetState(now.AddSeconds(4)).Boss.CurrentHealth == 5, "피해량만 바꾸면 현재 체력 유지");
    var overkill = game.ApplyBatch([Hit("e", "")], now.AddSeconds(5));
    Check(overkill.State.Boss is { LastDamage: 5, IsDefeated: true, DefeatedBy: "", CurrentHealth: 0 } &&
          overkill.State.Boss.LastAttackerNames.SequenceEqual(new[] { "익명" }),
        "남은 체력보다 큰 피해는 남은 체력만큼만, 빈 닉네임은 익명");

    // Past the last stage the list starts over and the lap is counted.
    var wrapped = game.GetState(now.AddSeconds(7));
    Check(wrapped.Boss is { StageId: "test-boss-one", StageNumber: 3, Cycle: 1, CurrentHealth: 20, StageIndex: 1 },
        "마지막 스테이지 뒤에는 처음으로 돌아가고 바퀴 수 증가");

    // A batch that arrives after the wait is over spawns the next boss first, then hits it.
    game.ApplyBatch([Hit("a", "알파"), Hit("b", "베타")], now.AddSeconds(8));
    var lateBatch = game.ApplyBatch([Hit("a", "알파")], now.AddSeconds(20));
    Check(lateBatch is { AppliedBossHits: 1 } && lateBatch.State.Boss is { StageId: "test-boss-two", StageNumber: 4, CurrentHealth: 42 },
        "대기 시간이 끝난 뒤 온 배치는 새 보스에게 적용");

    game.UpdateSettings(settings => settings.BossEnabled = false, now.AddSeconds(21));
    var disabled = game.ApplyBatch([Hit("a", "알파")], now.AddSeconds(22));
    Check(disabled.AppliedBossHits == 0 && !disabled.State.BossEnabled && disabled.State.Boss.CurrentHealth == 42,
        "보스전을 끄면 피해 미적용, 체력 보존");
    game.UpdateSettings(settings => settings.BossEnabled = true, now.AddSeconds(23));

    var again = game.ResetBoss(now.AddSeconds(24));
    Check(again.Boss is { StageNumber: 1, Cycle: 0, StageId: "test-boss-one", CurrentHealth: 20, IsDefeated: false },
        "초기화하면 스테이지 번호와 바퀴 수도 처음으로");
}

async Task PauseTestsAsync()
{
    var now = new DateTimeOffset(2026, 7, 26, 20, 0, 0, TimeSpan.FromHours(9));
    await using var game = new BossGame(Path.Combine(root, "pause"), now);
    game.UpdateSettings(settings =>
    {
        settings.NextStageDelaySeconds = 1;
        settings.HitAnimationMilliseconds = 5_000;
        settings.Stages =
        [
            new BossStageConfig { Id = "pause-one", Name = "일시정지 보스", MaxHealth = 10, DamagePerChat = 10 },
            new BossStageConfig { Id = "pause-two", Name = "다음 보스", MaxHealth = 20, DamagePerChat = 10 }
        ];
    }, now);
    game.ResetBoss(now);
    game.ApplyBatch([Hit("killer", "처치자")], now);
    Check(game.GetState(now.AddSeconds(2)).Boss.IsDefeated, "피격 연출이 끝나기 전에는 다음 스테이지로 안 넘어감");

    // Switched off two seconds after the kill: four of the six seconds are left.
    game.UpdateSettings(settings => settings.BossEnabled = false, now.AddSeconds(2));
    var paused = game.GetState(now.AddMinutes(1));
    Check(paused.Boss is { StageId: "pause-one", IsDefeated: true, NextStageAtUnixMilliseconds: null },
        "보스전을 끈 동안 다음 스테이지 대기 일시정지");

    game.UpdateSettings(settings => settings.BossEnabled = true, now.AddMinutes(2));
    Check(game.GetState(now.AddMinutes(2).AddSeconds(3)).Boss.StageId == "pause-one", "다시 켜면 남은 시간만큼 더 기다림");
    Check(game.GetState(now.AddMinutes(2).AddSeconds(5)).Boss.StageId == "pause-two", "다시 켠 뒤 남은 대기 시간이 지나면 다음 스테이지");
}

async Task SettingsTestsAsync()
{
    var now = new DateTimeOffset(2026, 7, 27, 9, 0, 0, TimeSpan.FromHours(9));
    await using var game = new BossGame(Path.Combine(root, "settings"), now);

    game.ApplyBatch([Hit("a", "알파")], now);
    Check(game.GetState(now).Boss.CurrentHealth == 95, "채팅 1건당 피해 적용");
    game.UpdateSettings(settings => settings.Stages[0].MaxHealth = 200, now);
    Check(game.GetState(now).Boss is { CurrentHealth: 190, MaxHealth: 200 }, "최대 체력을 바꾸면 현재 체력 비율 보존");

    game.UpdateSettings(settings =>
    {
        settings.BatchUpdateSeconds = 0;
        settings.HitAnimationMilliseconds = 1;
        settings.NextStageDelaySeconds = 999;
    }, now);
    var clamped = game.GetSettings();
    Check(clamped is { BatchUpdateSeconds: 1, HitAnimationMilliseconds: 100, NextStageDelaySeconds: 120 }, "설정 값 하한·상한");
    game.UpdateSettings(settings =>
    {
        settings.BatchUpdateSeconds = 100;
        settings.HitAnimationMilliseconds = 99_999;
        settings.NextStageDelaySeconds = double.NaN;
    }, now);
    clamped = game.GetSettings();
    Check(clamped is { BatchUpdateSeconds: 60, HitAnimationMilliseconds: 5_000, NextStageDelaySeconds: 4 }, "설정 값 상한과 잘못된 숫자");

    game.UpdateSettings(settings => settings.Stages =
    [
        new BossStageConfig { Id = "dup", Name = new string('가', 60), Icon = " ", MaxHealth = 0, DamagePerChat = -3, IdleImageFile = @"..\..\secret.png" },
        new BossStageConfig { Id = "dup", Name = "  ", MaxHealth = int.MaxValue, DamagePerChat = int.MaxValue }
    ], now);
    var stages = game.GetSettings().Stages;
    Check(stages.Count == 2 && stages[0].Id != stages[1].Id, "스테이지 ID 중복 해소");
    Check(stages[0] is { Name.Length: 40, Icon: "👾", MaxHealth: 1, DamagePerChat: 1, IdleImageFile: "secret.png" },
        "스테이지 값 정리 (이름 길이, 아이콘, 체력, 피해, 파일 이름만 남김)");
    Check(stages[1] is { Name: "스테이지 2 보스", MaxHealth: 10_000_000, DamagePerChat: 1_000_000 }, "빈 이름과 너무 큰 값 정리");

    game.UpdateSettings(settings => settings.Stages = [], now);
    Check(game.GetSettings().Stages.Select(stage => stage.Id).SequenceEqual(
        new[] { "default-slime-king", "default-rock-golem", "default-ancient-dragon" }), "스테이지가 없으면 기본 보스 3종");

    game.UpdateSettings(settings => settings.Stages = Enumerable.Range(0, 70)
        .Select(index => new BossStageConfig { Name = "보스 " + index }).ToList(), now);
    Check(game.GetSettings().Stages.Count == 50, "스테이지는 최대 50개");

    // Deleting the boss being fought: the first stage takes over at full health, the stage number stays.
    game.UpdateSettings(settings => settings.Stages = TwoStages(), now);
    game.ResetBoss(now);
    game.ApplyBatch([Hit("a", "알파"), Hit("b", "베타")], now);
    var second = game.GetState(now.AddSeconds(30));
    Check(second.Boss is { StageId: "test-boss-two", StageNumber: 2 }, "두 번째 스테이지 진입");
    game.ApplyBatch([Hit("a", "알파")], now.AddSeconds(31));
    game.UpdateSettings(settings => settings.Stages.RemoveAt(1), now.AddSeconds(32));
    var afterDelete = game.GetState(now.AddSeconds(32));
    Check(afterDelete.Boss is { StageId: "test-boss-one", StageNumber: 2, CurrentHealth: 20, IsDefeated: false, EventType: "spawn" },
        "싸우던 스테이지를 지우면 첫 스테이지 보스가 최대 체력으로 등장");

    // Reordering keeps the fight on the same boss.
    game.UpdateSettings(settings => settings.Stages = TwoStages(), now.AddSeconds(33));
    game.UpdateSettings(settings => settings.Stages.Reverse(), now.AddSeconds(34));
    Check(game.GetState(now.AddSeconds(34)).Boss is { StageId: "test-boss-one", StageIndex: 2, CurrentHealth: 20 },
        "순서를 바꿔도 싸우던 보스 유지");
}

async Task PersistenceTestsAsync()
{
    var directory = Path.Combine(root, "persist");
    var now = new DateTimeOffset(2026, 7, 28, 9, 0, 0, TimeSpan.FromHours(9));
    BossState before;
    await using (var game = new BossGame(directory, now))
    {
        game.UpdateSettings(settings =>
        {
            settings.Stages = TwoStages();
            settings.Stages[1].Icon = "🐉";
            settings.Stages[1].IdleImageFile = "two-idle.png";
            settings.BatchUpdateSeconds = 7;
            settings.HitAnimationMilliseconds = 800;
            settings.NextStageDelaySeconds = 9;
        }, now);
        game.ResetBoss(now);
        game.ApplyBatch([Hit("a", "알파"), Hit("b", "베타")], now);
        game.GetState(now.AddSeconds(30));
        before = game.ApplyBatch([Hit("a", "알파"), Hit("b", "베타"), Hit("c", "감마")], now.AddSeconds(31)).State;
    }

    var file = Path.Combine(directory, BossGame.FileName);
    Check(File.Exists(file) && !File.Exists(file + ".tmp"), "종료 시 boss.json 저장, 임시 파일은 남지 않음");
    Check(File.ReadAllText(file).Contains("테스트 보스 2", StringComparison.Ordinal), "boss.json은 한글을 그대로 저장");

    await using (var reopened = new BossGame(directory, now.AddSeconds(32)))
    {
        var after = reopened.GetState(now.AddSeconds(32));
        Check(reopened.LoadProblem is null, "정상 파일은 문제 없이 읽음");
        Check(after.Boss is { StageId: "test-boss-two", StageNumber: 2, CurrentHealth: 35, LastAttackerCount: 3, LastDamage: 15, Icon: "🐉", IdleImageFile: "two-idle.png" } &&
              after.Boss.LastAttackerNames.SequenceEqual(new[] { "알파", "베타" }) &&
              after.Boss.EventSequence == before.Boss.EventSequence && after.Revision == before.Revision,
            "진행 상황 저장 후 다시 읽기");
        var settings = reopened.GetSettings();
        Check(settings is { BatchUpdateSeconds: 7, HitAnimationMilliseconds: 800, NextStageDelaySeconds: 9, BossEnabled: true } &&
              settings.Stages.Count == 2, "설정 저장 후 다시 읽기");

        // A change is written on its own shortly afterwards, without closing the app.
        reopened.ApplyBatch([Hit("d", "델타")], now.AddSeconds(33));
        var saved = false;
        for (var attempt = 0; attempt < 40 && !saved; attempt++)
        {
            await Task.Delay(100);
            saved = ReadSharedText(file).Contains("\"currentHealth\": 30", StringComparison.Ordinal);
        }

        Check(saved, "변경 후 잠시 뒤 자동 저장");
    }

    // A defeated boss whose wait ran out while the app was closed moves on at the next start.
    var waitingDirectory = Path.Combine(root, "persist-waiting");
    await using (var game = new BossGame(waitingDirectory, now))
    {
        game.UpdateSettings(settings => settings.Stages = TwoStages(), now);
        game.ResetBoss(now);
        game.ApplyBatch([Hit("a", "알파"), Hit("b", "베타")], now);
    }

    await using (var game = new BossGame(waitingDirectory, now.AddHours(1)))
    {
        Check(game.GetState(now.AddHours(1)).Boss is { StageId: "test-boss-two", StageNumber: 2, IsDefeated: false },
            "앱이 꺼진 사이 대기 시간이 지났으면 다시 켤 때 다음 스테이지");
    }

    // Many quick changes followed by closing keep the last value.
    var raceDirectory = Path.Combine(root, "persist-race");
    await using (var game = new BossGame(raceDirectory, now))
    {
        for (var index = 1; index <= 40; index++)
        {
            var value = index;
            game.UpdateSettings(settings => settings.NextStageDelaySeconds = value, now);
        }
    }

    await using (var game = new BossGame(raceDirectory, now))
    {
        Check(Math.Abs(game.GetSettings().NextStageDelaySeconds - 40) < 0.001, "연속 저장과 종료가 겹쳐도 마지막 값 보존");
    }

    // An unreadable file is kept aside instead of being silently replaced.
    var brokenDirectory = Path.Combine(root, "persist-broken");
    Directory.CreateDirectory(brokenDirectory);
    File.WriteAllText(Path.Combine(brokenDirectory, BossGame.FileName), "{ this is not json");
    await using (var game = new BossGame(brokenDirectory, now))
    {
        Check(game.LoadProblem is { Length: > 0 } && game.GetState(now).Boss.Name == "슬라임 킹", "읽을 수 없는 파일이면 기본 보스로 시작하고 알림");
        Check(File.ReadAllText(Path.Combine(brokenDirectory, "boss.unreadable.json")) == "{ this is not json",
            "읽을 수 없던 파일은 따로 보관");
    }
}

void AssetTests()
{
    var directory = Path.Combine(root, "assets");
    var assets = new BossAssetManager(Path.Combine(directory, "boss-assets"));
    var tinyPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");

    string[] safe = ["boss.png", "boss-idle-0123abcd.GIF", "보스 이미지.webp", "a.b.jpeg", "x.jpg"];
    string?[] unsafeNames =
    [
        null, "", " ", "boss.json", "boss.txt", "boss", "boss.png.exe", @"..\boss.png", "../boss.png", @"sub\boss.png",
        "sub/boss.png", @"C:\boss.png", "boss.png:stream", "boss.png ", "boss.png.", ".png", "..", "bo<ss.png",
        "bo|ss.png", "bo\0ss.png", new string('a', 300) + ".png"
    ];
    Check(safe.All(BossAssetManager.IsSafeFileName), "정상 이미지 파일 이름 허용");
    var wronglyAllowed = unsafeNames.Where(BossAssetManager.IsSafeFileName).ToArray();
    Check(wronglyAllowed.Length == 0, "위험하거나 이미지가 아닌 파일 이름 거부");
    Check(unsafeNames.All(name => assets.GetFullPath(name).Length == 0), "거부한 이름은 경로로 바꾸지 않음");
    Check(assets.GetFullPath("boss.png") == Path.Combine(assets.AssetDirectory, "boss.png"), "허용한 이름은 이미지 폴더 안 경로");
    Check(BossAssetManager.ContentTypeFor("a.PNG") == "image/png" && BossAssetManager.ContentTypeFor("a.jpeg") == "image/jpeg" &&
          BossAssetManager.ContentTypeFor("a.gif") == "image/gif" && BossAssetManager.ContentTypeFor("a.webp") == "image/webp" &&
          BossAssetManager.ContentTypeFor("a.svg").Length == 0, "이미지 종류별 콘텐츠 타입");

    var source = Path.Combine(directory, "picked.png");
    File.WriteAllBytes(source, tinyPng);
    assets.Validate(source);
    var imported = assets.Import(source, "default-slime-king", "idle");
    Check(imported.StartsWith("defaultslimeking-idle-", StringComparison.Ordinal) && imported.EndsWith(".png", StringComparison.Ordinal) &&
          BossAssetManager.IsSafeFileName(imported) && File.ReadAllBytes(assets.GetFullPath(imported)).SequenceEqual(tinyPng),
        "이미지 가져오기: 새 이름으로 복사");
    Check(assets.TryResolveExisting(imported, out var resolved) && resolved == assets.GetFullPath(imported) &&
          !assets.TryResolveExisting("missing.png", out _), "있는 이미지만 찾기");
    var oddStage = assets.Import(source, @"..\..\x y/한글", "<kind>");
    Check(oddStage.StartsWith("xy-kind-", StringComparison.Ordinal), "가져올 때 스테이지 ID의 위험 문자는 제거");

    var fake = Path.Combine(directory, "fake.png");
    File.WriteAllText(fake, "<html>not an image</html>");
    Check(Throws<InvalidOperationException>(() => assets.Validate(fake)), "확장자만 위장한 이미지 거부");
    var text = Path.Combine(directory, "note.txt");
    File.WriteAllText(text, "hello");
    Check(Throws<InvalidOperationException>(() => assets.Validate(text)), "이미지가 아닌 확장자 거부");
    var empty = Path.Combine(directory, "empty.gif");
    File.WriteAllBytes(empty, []);
    Check(Throws<InvalidOperationException>(() => assets.Validate(empty)), "빈 파일 거부");
    Check(Throws<FileNotFoundException>(() => assets.Validate(Path.Combine(directory, "nope.png"))), "없는 파일 거부");

    var gif = Path.Combine(directory, "ok.gif");
    File.WriteAllBytes(gif, [.. "GIF89a"u8, 1, 0, 1, 0, 0, 0, 0]);
    var jpg = Path.Combine(directory, "ok.jpg");
    File.WriteAllBytes(jpg, [0xFF, 0xD8, 0xFF, 0xE0, 0, 0]);
    var webp = Path.Combine(directory, "ok.webp");
    File.WriteAllBytes(webp, [.. "RIFF"u8, 4, 0, 0, 0, .. "WEBP"u8]);
    Check(!Throws<Exception>(() =>
    {
        assets.Validate(gif);
        assets.Validate(jpg);
        assets.Validate(webp);
    }), "GIF, JPG, WEBP 형식 확인");
}

async Task BatcherTestsAsync()
{
    var now = DateTimeOffset.UtcNow;
    await using var game = new BossGame(Path.Combine(root, "batcher"), now);
    game.UpdateSettings(settings =>
    {
        settings.BossEnabled = false;
        settings.BatchUpdateSeconds = 60;
    });

    await using (var batcher = new BossBatcher(game))
    {
        Check(!batcher.Enqueue(Hit("off-1", "끈 동안")) && batcher.PendingCount == 0, "보스전을 끈 동안 온 채팅은 버림");
        var enabled = await batcher.FlushThenReconfigureAsync(() => game.UpdateSettings(settings => settings.BossEnabled = true));
        Check(enabled is null && game.GetState().Boss.CurrentHealth == 100, "끈 동안 받은 채팅은 켠 뒤에도 소급 피해 없음");

        Check(batcher.Enqueue(Hit("one", "하나")) && batcher.PendingCount == 1, "켠 뒤 채팅은 대기열에 추가");
        Check(game.GetState().Boss.CurrentHealth == 100, "배치 반영 전에는 체력 그대로");
        var applied = await batcher.FlushAsync();
        Check(applied is { AppliedBossHits: 1 } && applied.State.Boss.CurrentHealth == 95 && batcher.PendingCount == 0,
            "대기 채팅을 한 번에 반영");
        Check(await batcher.FlushAsync() is null, "대기 채팅이 없으면 반영하지 않음");

        // A settings change first applies what was queued under the old settings.
        batcher.Enqueue(Hit("two", "둘"));
        var events = new List<BossBatchResult>();
        batcher.BatchApplied += result =>
        {
            lock (events)
            {
                events.Add(result);
            }
        };
        var reconfigured = await batcher.FlushThenReconfigureAsync(
            () => game.UpdateSettings(settings => settings.Stages[0].MaxHealth = 200));
        Check(reconfigured is { AppliedBossHits: 1 } && reconfigured.State.Boss is { CurrentHealth: 180, MaxHealth: 200 },
            "설정 변경 전 대기 채팅 우선 반영, 그 뒤 체력 비율 보존");
        lock (events)
        {
            Check(events.Count == 1 && events[0].State.Boss.CurrentHealth == 180, "반영 알림은 변경 후 상태로 한 번");
        }

        // Shortening the interval takes effect for the wait already in progress.
        var timed = new TaskCompletionSource<BossBatchResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        batcher.BatchApplied += result => timed.TrySetResult(result);
        await batcher.FlushThenReconfigureAsync(() => game.UpdateSettings(settings => settings.BatchUpdateSeconds = 1));
        batcher.Enqueue(Hit("three", "셋"));
        var completed = await Task.WhenAny(timed.Task, Task.Delay(TimeSpan.FromSeconds(4))) == timed.Task;
        Check(completed && timed.Task.Result.State.Boss.CurrentHealth == 175, "새 반영 주기를 바로 적용해 자동 반영");

        await batcher.FlushThenReconfigureAsync(() => game.UpdateSettings(settings => settings.BatchUpdateSeconds = 60));
        batcher.Enqueue(Hit("four", "넷"));
    }

    Check(game.GetState().Boss.CurrentHealth == 170, "종료 시 대기 채팅 최종 반영");
}

async Task MigrationTestsAsync()
{
    var legacy = Path.Combine(root, "legacy");
    Directory.CreateDirectory(Path.Combine(legacy, "boss-assets", "nested"));
    var tinyPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
    File.WriteAllBytes(Path.Combine(legacy, "boss-assets", "stage-idle-1.png"), tinyPng);
    File.WriteAllBytes(Path.Combine(legacy, "boss-assets", "stage-hit-1.gif"), [.. "GIF89a"u8, 1, 0, 1, 0]);
    File.WriteAllBytes(Path.Combine(legacy, "boss-assets", "unused-old.png"), tinyPng);
    File.WriteAllText(Path.Combine(legacy, "boss-assets", "notes.txt"), "not an image");
    File.WriteAllBytes(Path.Combine(legacy, "boss-assets", "nested", "deep.png"), tinyPng);
    // The shape CHZZK Chat Ranker 1.2 wrote, including the ranking parts this app must ignore.
    const string legacyJson = """
        {
          "version": 2,
          "config": {
            "channelInput": "https://chzzk.naver.com/live/0123456789abcdef0123456789abcdef",
            "autoConnect": true,
            "rankingEnabled": true,
            "bossEnabled": false,
            "spamProtectionEnabled": true,
            "spamCooldownSeconds": 2,
            "batchUpdateSeconds": 5,
            "hitAnimationMilliseconds": 700,
            "nextStageDelaySeconds": 6.5,
            "bossStages": [
              { "id": "legacy-a", "name": "옛 보스 A", "icon": "🟢", "maxHealth": 300, "damagePerChat": 3,
                "idleImageFile": "stage-idle-1.png", "hitImageFile": "stage-hit-1.gif", "defeatedImageFile": "" },
              { "id": "legacy-b", "name": "옛 보스 B", "icon": "🐉", "maxHealth": 900, "damagePerChat": 7,
                "idleImageFile": "", "hitImageFile": "", "defeatedImageFile": "" }
            ]
          },
          "days": {
            "2026-07-26": { "totalMessages": 3, "users": { "u1": { "nickname": "랭킹 전용", "userRoleCode": "common_user", "count": 3, "lastChatAt": "2026-07-26T12:00:00+09:00" } } }
          },
          "bossProgress": {
            "currentStageId": "legacy-b",
            "stageNumber": 188,
            "currentHealth": 412,
            "cycle": 93,
            "isDefeated": false,
            "defeatedAt": null,
            "nextStageAt": null,
            "pausedNextStageSeconds": null,
            "defeatedBy": "",
            "eventSequence": 1701,
            "lastEventType": "hit",
            "lastAttacker": "시청자3",
            "lastAttackerNames": ["시청자1", "시청자2"],
            "lastAttackerCount": 3,
            "lastDamage": 21,
            "lastHitCount": 3,
            "lastEventAt": "2026-07-26T12:00:05+09:00"
          },
          "stateRevision": 1942
        }
        """;
    File.WriteAllText(Path.Combine(legacy, "chat-stats.json"), legacyJson, new UTF8Encoding(false));
    var legacyBefore = FolderFingerprint(legacy);

    Check(LegacyBossImport.TryImport(Path.Combine(root, "no-such-legacy"), Path.Combine(root, "migrate-none")) is null &&
          !File.Exists(Path.Combine(root, "migrate-none", BossGame.FileName)), "예전 파일이 없으면 가져오지 않음");

    var data = Path.Combine(root, "migrated");
    var now = new DateTimeOffset(2026, 12, 15, 21, 0, 0, TimeSpan.FromHours(9));
    var note = LegacyBossImport.TryImport(legacy, data, now);
    Check(note is { Problem: "", StageCount: 2, StageNumber: 188, BossName: "옛 보스 B", ImageCount: 3, FailedImageCount: 0, Acknowledged: false },
        "예전 보스 설정 가져오기 결과");
    Check(File.Exists(Path.Combine(data, "boss-assets", "stage-idle-1.png")) &&
          File.Exists(Path.Combine(data, "boss-assets", "stage-hit-1.gif")) &&
          File.Exists(Path.Combine(data, "boss-assets", "unused-old.png")) &&
          !File.Exists(Path.Combine(data, "boss-assets", "notes.txt")) &&
          !Directory.Exists(Path.Combine(data, "boss-assets", "nested")), "보스 이미지 복사 (이미지 파일만)");
    Check(!File.ReadAllText(Path.Combine(data, BossGame.FileName)).Contains("랭킹 전용", StringComparison.Ordinal) &&
          !File.ReadAllText(Path.Combine(data, BossGame.FileName)).Contains("channelInput", StringComparison.Ordinal),
        "랭킹 기록과 채널 설정은 가져오지 않음");

    await using (var game = new BossGame(data, now))
    {
        var settings = game.GetSettings();
        Check(settings is { BossEnabled: false, BatchUpdateSeconds: 5, HitAnimationMilliseconds: 700, NextStageDelaySeconds: 6.5 },
            "가져온 설정 값");
        Check(settings.Stages.Count == 2 &&
              settings.Stages[0] is { Id: "legacy-a", Name: "옛 보스 A", Icon: "🟢", MaxHealth: 300, DamagePerChat: 3, IdleImageFile: "stage-idle-1.png", HitImageFile: "stage-hit-1.gif", DefeatedImageFile: "" } &&
              settings.Stages[1] is { Id: "legacy-b", Name: "옛 보스 B", Icon: "🐉", MaxHealth: 900, DamagePerChat: 7 },
            "가져온 스테이지");
        var state = game.GetState(now);
        Check(state.Boss is { StageId: "legacy-b", StageNumber: 188, CurrentHealth: 412, MaxHealth: 900, Cycle: 93, IsDefeated: false, EventSequence: 1701, EventType: "hit", LastAttacker: "시청자3", LastAttackerCount: 3, LastDamage: 21, LastHitCount: 3 } &&
              state.Boss.LastAttackerNames.SequenceEqual(new[] { "시청자1", "시청자2" }),
            "가져온 진행 상황 (스테이지 번호, 체력, 바퀴 수, 마지막 공격자)");
        Check(game.GetLegacyImportNote() is { Acknowledged: false, StageNumber: 188 }, "가져오기 안내는 확인 전까지 보관");
        game.AcknowledgeLegacyImport();
    }

    await using (var game = new BossGame(data, now))
    {
        Check(game.GetLegacyImportNote() is { Acknowledged: true }, "가져오기 안내 확인 여부 저장");
    }

    Check(LegacyBossImport.TryImport(legacy, data, now) is null, "boss.json이 있으면 다시 가져오지 않음");
    Check(FolderFingerprint(legacy) == legacyBefore, "예전 폴더는 파일 내용·목록·수정 시각 모두 그대로");

    // Through the app host, as a real first start does it.
    var hostData = Path.Combine(root, "migrated-host");
    await using (var host = new BossHost(hostData, legacy))
    {
        Check(host.Game.GetState().Boss is { StageNumber: 188, Name: "옛 보스 B", CurrentHealth: 412 } &&
              host.Game.GetLegacyImportNote() is { Problem: "", ImageCount: 3 }, "첫 실행 시 자동으로 가져오기");
        Check(!host.Batcher.Enqueue(Hit("a", "알파")), "가져온 설정에서 보스전이 꺼져 있으면 그대로 꺼진 상태");
    }

    Check(FolderFingerprint(legacy) == legacyBefore, "앱을 실행하고 종료해도 예전 폴더는 그대로");

    // A file the old app could not have written: start with the default bosses and say why.
    var brokenLegacy = Path.Combine(root, "legacy-broken");
    Directory.CreateDirectory(brokenLegacy);
    File.WriteAllText(Path.Combine(brokenLegacy, "chat-stats.json"), "{ \"config\": ");
    var brokenNote = LegacyBossImport.TryImport(brokenLegacy, Path.Combine(root, "migrated-broken"), now);
    Check(brokenNote is { Problem.Length: > 0, StageCount: 3, StageNumber: 1, BossName: "슬라임 킹" } &&
          File.ReadAllText(Path.Combine(brokenLegacy, "chat-stats.json")) == "{ \"config\": ", "읽을 수 없는 예전 파일은 기본 보스로 시작하고 알림");

    // Missing parts fall back to defaults; odd values are clamped like any other settings.
    var partialLegacy = Path.Combine(root, "legacy-partial");
    Directory.CreateDirectory(partialLegacy);
    File.WriteAllText(Path.Combine(partialLegacy, "chat-stats.json"),
        "{\"config\":{\"batchUpdateSeconds\":500,\"bossStages\":[{\"id\":\"only\",\"name\":\"혼자\",\"maxHealth\":30,\"damagePerChat\":1}]}," +
        "\"bossProgress\":{\"currentStageId\":\"gone\",\"stageNumber\":210,\"currentHealth\":7,\"cycle\":208}}");
    var partialData = Path.Combine(root, "migrated-partial");
    var partialNote = LegacyBossImport.TryImport(partialLegacy, partialData, now);
    await using (var game = new BossGame(partialData, now))
    {
        Check(partialNote is { Problem: "", StageCount: 1, StageNumber: 210, BossName: "혼자", ImageCount: 0 } &&
              game.GetSettings() is { BatchUpdateSeconds: 60, BossEnabled: true, HitAnimationMilliseconds: 550 } &&
              game.GetState(now).Boss is { StageId: "only", StageNumber: 210, CurrentHealth: 30, Cycle: 208 },
            "일부만 있는 예전 파일: 없는 값은 기본값, 사라진 스테이지는 첫 보스로");
    }
}

async Task OverlayServerTestsAsync()
{
    var directory = Path.Combine(root, "overlay");
    await using var host = new BossHost(directory);
    host.Game.UpdateSettings(settings =>
    {
        settings.Stages = TwoStages();
        // Long enough that the defeated boss is still there when the state is fetched below.
        settings.NextStageDelaySeconds = 120;
    });
    host.Game.ResetBoss();
    host.Game.ApplyBatch([Hit("a", "알파"), Hit("b", "베타")]);
    var tinyPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
    File.WriteAllBytes(Path.Combine(host.Game.AssetDirectory, "test.png"), tinyPng);
    File.WriteAllBytes(Path.Combine(host.Game.AssetDirectory, "보스 그림.gif"), [.. "GIF89a"u8, 1, 0, 1, 0]);
    File.WriteAllText(Path.Combine(host.Game.AssetDirectory, "secret.txt"), "not served");
    await host.Game.SaveNowAsync();

    host.StartOverlay(27895);
    Check(host.Overlay.Port >= 27895 && host.Overlay.OverlayUrl == $"http://127.0.0.1:{host.Overlay.Port}/overlay", "오버레이 주소");
    using var http = new HttpClient { BaseAddress = new Uri(host.Overlay.BaseUrl), Timeout = TimeSpan.FromSeconds(10) };

    Check(await http.GetStringAsync("health") == "ok", "오버레이 서버 응답");
    var page = await http.GetAsync("overlay");
    var html = await page.Content.ReadAsStringAsync();
    Check(page.IsSuccessStatusCode && page.Content.Headers.ContentType?.MediaType == "text/html" &&
          html.Contains("id=\"bossBoard\"", StringComparison.Ordinal), "보스 오버레이 페이지");
    Check(await http.GetStringAsync("") == html && await http.GetStringAsync("overlay/") == html, "/ 와 /overlay/ 도 같은 페이지");
    Check(html.Contains("background: transparent", StringComparison.Ordinal) &&
          !html.Contains("ranking", StringComparison.OrdinalIgnoreCase) && !html.Contains("랭킹", StringComparison.Ordinal),
        "투명 배경, 랭킹 부분 없음");
    Check(html.Contains("@keyframes bossHit", StringComparison.Ordinal) && html.Contains("@keyframes bossSpawn", StringComparison.Ordinal) &&
          html.Contains("@keyframes bossDefeated", StringComparison.Ordinal) && html.Contains("--hit-duration", StringComparison.Ordinal),
        "피격·등장·처치 애니메이션 유지");
    Check(html.Contains("hasPreviousAttacker", StringComparison.Ordinal), "다시 불러올 때 마지막 공격자 복원");
    Check(html.Contains("boss.defeatedBy || fallbackName || '누군가'", StringComparison.Ordinal) &&
          !html.Contains("다음 보스까지", StringComparison.Ordinal), "실제 처치자 표시, 다음 스테이지 카운트다운 문구 없음");
    Check(html.Contains("`/assets/${encodeURIComponent(fileName)}`", StringComparison.Ordinal) &&
          html.Contains("fetch('/api/state'", StringComparison.Ordinal), "오버레이가 쓰는 주소");

    var stateResponse = await http.GetAsync("api/state");
    using var state = JsonDocument.Parse(await stateResponse.Content.ReadAsStringAsync());
    var boss = state.RootElement.GetProperty("boss");
    Check(stateResponse.Content.Headers.ContentType?.MediaType == "application/json" &&
          state.RootElement.GetProperty("bossEnabled").GetBoolean() &&
          state.RootElement.GetProperty("revision").GetInt64() > 0, "상태 JSON");
    Check(boss.GetProperty("stageNumber").GetInt32() == 1 && boss.GetProperty("stageId").GetString() == "test-boss-one" &&
          boss.GetProperty("name").GetString() == "테스트 보스 1" && boss.GetProperty("isDefeated").GetBoolean() &&
          boss.GetProperty("currentHealth").GetInt32() == 0 && boss.GetProperty("maxHealth").GetInt32() == 20 &&
          boss.GetProperty("healthRatio").GetDouble() == 0 && boss.GetProperty("defeatedBy").GetString() == "베타" &&
          boss.GetProperty("eventType").GetString() == "defeated" && boss.GetProperty("eventSequence").GetInt64() > 0 &&
          boss.GetProperty("lastAttackerNames").GetArrayLength() == 2 && boss.GetProperty("lastAttackerCount").GetInt32() == 2 &&
          boss.GetProperty("lastDamage").GetInt32() == 20 && boss.GetProperty("hitAnimationMilliseconds").GetInt32() == 550 &&
          boss.GetProperty("nextStageAtUnixMilliseconds").GetInt64() > 0 && boss.GetProperty("icon").GetString() == "👾" &&
          boss.TryGetProperty("idleImageFile", out _) && boss.TryGetProperty("hitImageFile", out _) &&
          boss.TryGetProperty("defeatedImageFile", out _) && boss.TryGetProperty("secondsUntilNextStage", out _) &&
          boss.TryGetProperty("damagePerChat", out _) && boss.TryGetProperty("lastAttacker", out _) &&
          boss.TryGetProperty("lastHitCount", out _), "상태 JSON의 보스 항목 (오버레이가 읽는 이름 그대로)");

    var image = await http.GetAsync("assets/test.png");
    Check(image.IsSuccessStatusCode && image.Content.Headers.ContentType?.MediaType == "image/png" &&
          (await image.Content.ReadAsByteArrayAsync()).SequenceEqual(tinyPng), "보스 이미지 제공");
    Check(image.Headers.TryGetValues("X-Content-Type-Options", out var nosniff) && nosniff.Contains("nosniff"), "이미지 MIME 스니핑 차단");
    var korean = await http.GetAsync("assets/" + Uri.EscapeDataString("보스 그림.gif"));
    Check(korean.IsSuccessStatusCode && korean.Content.Headers.ContentType?.MediaType == "image/gif", "한글 이름 이미지 제공");

    string[] refused =
    [
        "assets/%2e%2e%2fboss.json", "assets/..%5cboss.json", "assets/%2e%2e%5c%2e%2e%5cboss.json", "assets/boss.json",
        "assets/secret.txt", "assets/missing.png", "assets/", "assets/test.png%00.txt", "assets/%ZZ", "assets/sub%2ftest.png",
        "assets/test.png%3a%3a%24DATA", "nope"
    ];
    var served = new List<string>();
    foreach (var path in refused)
    {
        if (await RawStatusAsync(host.Overlay.Port, "/" + path) != 404)
        {
            served.Add(path);
        }
    }

    Check(served.Count == 0, "이미지 폴더 밖이나 이미지가 아닌 파일은 404" + (served.Count > 0 ? ": " + string.Join(", ", served) : string.Empty));
    Check(await RawStatusAsync(host.Overlay.Port, "/assets/../boss.json") == 404, "경로 탐색 차단");

    // A second copy finds the port taken and moves to the next one.
    await using var second = new BossHost(Path.Combine(root, "overlay-second"));
    second.StartOverlay(host.Overlay.Port);
    Check(second.Overlay.Port == host.Overlay.Port + 1 && second.Overlay.PreferredPort == host.Overlay.Port, "포트가 쓰이고 있으면 다음 포트");
}

async Task OverlayStyleTestsAsync()
{
    // The defaults draw the overlay as it looked before it could be styled.
    var fresh = new BossOverlayStyle();
    Check(fresh is { Theme: "classic", AccentColor: "#00FFA3", TextColor: "#FFFFFF", BackgroundColor: "#0C0F14", BackgroundOpacity: 0, FontFamily: "", Scale: 100, CornerRadius: 18, CustomCss: "" },
        "오버레이 모양 기본값 (색, 배경 없음, 크기 100%)");
    Check(fresh is { ShowBoss: true, ShowName: false, ShowStage: false, ShowMessage: true, ShowHpLabel: true, ShowHpNumbers: true, ShowHpBar: true, TextShadow: true, HitAnimation: true },
        "오버레이 기본값은 예전 화면 그대로 (이름·스테이지 번호는 꺼짐)");

    var low = new BossOverlayStyle { BackgroundOpacity = -5, Scale = 5, CornerRadius = -1, Theme = "  " };
    low.Normalize();
    var high = new BossOverlayStyle { BackgroundOpacity = 400, Scale = 999, CornerRadius = 99, Theme = " neon ", CustomCss = new string('a', 30_000) };
    high.Normalize();
    Check(low is { BackgroundOpacity: 0, Scale: 50, CornerRadius: 0, Theme: "custom" }, "오버레이 모양 하한 (진하기 0, 크기 50, 둥글기 0, 빈 테마는 custom)");
    Check(high is { BackgroundOpacity: 100, Scale: 200, CornerRadius: 40, Theme: "neon", CustomCss.Length: BossOverlayStyle.MaximumCustomCssLength },
        "오버레이 모양 상한 (진하기 100, 크기 200, 둥글기 40, CSS 20,000자)");

    var nulls = new BossOverlayStyle { Theme = null!, AccentColor = null!, TextColor = null!, BackgroundColor = null!, FontFamily = null!, CustomCss = null! };
    nulls.Normalize();
    Check(nulls is { Theme: "custom", AccentColor: "#00FFA3", TextColor: "#FFFFFF", BackgroundColor: "#0C0F14", FontFamily: "", CustomCss: "" },
        "비어 있는(null) 값은 기본값으로");

    string[] badColors =
    [
        "", " ", "red", "#12", "#1234", "#12345", "#1234567", "#GGGGGG", "rgb(1,2,3)", "url(x)", "#FFF;}", "#FFFFFF;color:red",
        "+12345", "-12345", "0x1234", "12 345", "#ＦＦＦＦＦＦ", "javascript:alert(1)"
    ];
    var acceptedBadColors = badColors.Where(color => BossOverlayStyle.TryParseColor(color, out _, out _, out _)).ToArray();
    Check(acceptedBadColors.Length == 0, "색이 아닌 글자는 색으로 받지 않음" + (acceptedBadColors.Length > 0 ? ": " + string.Join(" | ", acceptedBadColors) : string.Empty));
    Check(BossOverlayStyle.NormalizeColor("fff", "#000000") == "#FFFFFF" && BossOverlayStyle.NormalizeColor("#abc", "#000000") == "#AABBCC" &&
          BossOverlayStyle.NormalizeColor(" 00ffa3 ", "#000000") == "#00FFA3" && BossOverlayStyle.NormalizeColor("#1a2B3c", "#000000") == "#1A2B3C",
        "색은 #RRGGBB 대문자로 정리 (세 자리, # 없는 것도 받음)");
    Check(BossOverlayStyle.TryParseColor("#102030", out var red, out var green, out var blue) && red == 0x10 && green == 0x20 && blue == 0x30,
        "색을 빨강·초록·파랑으로 읽기");
    var badStyle = new BossOverlayStyle { AccentColor = "red;}body{display:none", TextColor = "#12", BackgroundColor = "url(http://x)" };
    badStyle.Normalize();
    Check(badStyle is { AccentColor: "#00FFA3", TextColor: "#FFFFFF", BackgroundColor: "#0C0F14" }, "잘못된 색은 기본 색으로");

    var font = BossOverlayStyle.CleanFontFamily("  Arial\"; } body { display: none } <b>'\\\r\n\t ");
    Check(font == "Arial  body  display: none  b" && !font.Any(letter => letter is ';' or '{' or '}' or '<' or '>' or '"' or '\'' or '\\' || char.IsControl(letter)),
        "글꼴 이름에서 CSS를 끝낼 수 있는 글자 제거");
    Check(BossOverlayStyle.CleanFontFamily(new string('가', 200)).Length == 80 && BossOverlayStyle.CleanFontFamily("  나눔고딕 ExtraBold ") == "나눔고딕 ExtraBold" &&
          BossOverlayStyle.CleanFontFamily(null) == "", "글꼴 이름은 80자까지, 앞뒤 공백 제거");

    // Presets
    var presets = BossOverlayPreset.All;
    Check(presets.Count is >= 4 and <= 5 && presets.Select(preset => preset.Id).Distinct().Count() == presets.Count &&
          presets.All(preset => preset.Name.Length > 0) && presets[0].Id == "classic", "바탕 모양 4~5개, ID 중복 없음, 첫 번째가 기본");
    Check(presets.All(preset =>
            BossOverlayStyle.NormalizeColor(preset.AccentColor, "") == preset.AccentColor &&
            BossOverlayStyle.NormalizeColor(preset.TextColor, "") == preset.TextColor &&
            BossOverlayStyle.NormalizeColor(preset.BackgroundColor, "") == preset.BackgroundColor &&
            preset.BackgroundOpacity is >= 0 and <= 100 && preset.CornerRadius is >= 0 and <= 40),
        "바탕 모양의 값은 모두 정리된 상태");
    var classic = presets[0];
    Check(classic.AccentColor == fresh.AccentColor && classic.TextColor == fresh.TextColor && classic.BackgroundColor == fresh.BackgroundColor &&
          classic.BackgroundOpacity == fresh.BackgroundOpacity && classic.CornerRadius == fresh.CornerRadius && classic.TextShadow == fresh.TextShadow,
        "첫 번째 바탕 모양은 기본값과 같음");

    var neon = presets.First(preset => preset.Id == "neon");
    var styled = new BossOverlayStyle
    {
        FontFamily = "나눔고딕", Scale = 150, ShowName = true, ShowStage = true, ShowMessage = false, HitAnimation = false,
        CustomCss = ".boss-name { color: gold; }"
    };
    styled.ApplyPreset(neon);
    Check(styled.Theme == "neon" && styled.AccentColor == neon.AccentColor && styled.TextColor == neon.TextColor &&
          styled.BackgroundColor == neon.BackgroundColor && styled.BackgroundOpacity == neon.BackgroundOpacity &&
          styled.CornerRadius == neon.CornerRadius && styled.TextShadow == neon.TextShadow, "바탕 모양 적용: 색, 진하기, 둥글기, 그림자");
    Check(styled is { FontFamily: "나눔고딕", Scale: 150, ShowName: true, ShowStage: true, ShowMessage: false, HitAnimation: false, CustomCss: ".boss-name { color: gold; }" },
        "바탕 모양을 바꿔도 글꼴, 크기, 보여줄 것, CSS는 유지");
    Check(Throws<ArgumentNullException>(() => styled.ApplyPreset(null!)), "없는 바탕 모양은 거부");

    // Clones do not share anything.
    var copy = styled.Clone();
    copy.AccentColor = "#000000";
    copy.ShowBoss = false;
    copy.CustomCss = "changed";
    Check(styled.AccentColor == neon.AccentColor && styled.ShowBoss && styled.CustomCss == ".boss-name { color: gold; }" &&
          copy is { Theme: "neon", FontFamily: "나눔고딕", Scale: 150 }, "복사본을 바꿔도 원본은 그대로");

    var now = new DateTimeOffset(2026, 12, 15, 9, 0, 0, TimeSpan.FromHours(9));
    var directory = Path.Combine(root, "style");
    await using (var game = new BossGame(directory, now))
    {
        Check(game.GetOverlayStyle() is { Theme: "classic", BackgroundOpacity: 0, ShowName: false }, "처음 실행한 게임의 오버레이 모양은 기본값");

        var handedOut = game.GetSettings();
        handedOut.OverlayStyle.AccentColor = "#123456";
        var handedOutStyle = game.GetOverlayStyle();
        handedOutStyle.Scale = 180;
        Check(game.GetSettings().OverlayStyle.AccentColor == "#00FFA3" && game.GetOverlayStyle().Scale == 100, "꺼내 준 설정을 바꿔도 저장된 모양은 그대로");

        var mine = styled.Clone();
        game.SaveOverlayStyle(mine);
        mine.AccentColor = "#654321";
        Check(game.GetOverlayStyle().AccentColor == neon.AccentColor, "저장한 뒤 넘겨준 객체를 바꿔도 저장된 모양은 그대로");

        // Saving the look leaves the fight alone.
        game.ApplyBatch([Hit("a", "알파")], now);
        var before = game.GetState(now);
        game.SaveOverlayStyle(new BossOverlayStyle { Scale = 120 });
        var after = game.GetState(now);
        Check(after.Boss.CurrentHealth == before.Boss.CurrentHealth && after.Boss.EventSequence == before.Boss.EventSequence &&
              after.Boss.StageId == before.Boss.StageId && after.Revision > before.Revision && after.StyleRevision > before.StyleRevision,
            "모양만 저장하면 보스 진행은 그대로, 리비전은 증가");

        game.UpdateSettings(settings => settings.OverlayStyle = new BossOverlayStyle
        {
            AccentColor = "pink", TextColor = "#abc", BackgroundOpacity = 1_000, Scale = 1, CornerRadius = 500,
            FontFamily = "Arial\"; }", CustomCss = new string('x', 25_000), Theme = ""
        }, now);
        Check(game.GetSettings().OverlayStyle is { AccentColor: "#00FFA3", TextColor: "#AABBCC", BackgroundOpacity: 100, Scale: 50, CornerRadius: 40, FontFamily: "Arial", Theme: "custom", CustomCss.Length: 20_000 },
            "설정으로 저장할 때도 범위 밖 값과 잘못된 색 정리");
        game.UpdateSettings(settings => settings.OverlayStyle = null!, now);
        Check(game.GetSettings().OverlayStyle is { Theme: "classic", AccentColor: "#00FFA3", Scale: 100 }, "모양이 비어 있으면 기본값");

        // Other settings changes carry the look along untouched.
        game.SaveOverlayStyle(styled);
        game.UpdateSettings(settings => settings.NextStageDelaySeconds = 9, now);
        Check(game.GetOverlayStyle() is { Theme: "neon", Scale: 150, ShowName: true, FontFamily: "나눔고딕" }, "다른 설정을 바꿔도 모양은 유지");
        Check(Throws<ArgumentNullException>(() => game.SaveOverlayStyle(null!)), "빈 모양 저장은 거부");
    }

    var file = Path.Combine(directory, BossGame.FileName);
    Check(File.ReadAllText(file).Contains("\"overlayStyle\"", StringComparison.Ordinal) &&
          File.ReadAllText(file).Contains("\"accentColor\": \"#F472B6\"", StringComparison.Ordinal), "boss.json에 오버레이 모양 저장");
    await using (var reopened = new BossGame(directory, now))
    {
        Check(reopened.LoadProblem is null && reopened.GetOverlayStyle() is
        {
            Theme: "neon", AccentColor: "#F472B6", TextColor: "#FDF4FF", BackgroundColor: "#1A0B2E", BackgroundOpacity: 86, CornerRadius: 10,
            FontFamily: "나눔고딕", Scale: 150, ShowName: true, ShowStage: true, ShowMessage: false, TextShadow: false, HitAnimation: false,
            CustomCss: ".boss-name { color: gold; }"
        }, "저장한 모양을 다시 읽기");
    }

    // boss.json exactly as 2.0 wrote it: no overlay style anywhere.
    var oldDirectory = Path.Combine(root, "style-old-file");
    Directory.CreateDirectory(oldDirectory);
    const string oldJson = """
        {
          "version": 1,
          "settings": {
            "bossEnabled": false,
            "batchUpdateSeconds": 3,
            "hitAnimationMilliseconds": 700,
            "nextStageDelaySeconds": 6,
            "stages": [
              { "id": "old-one", "name": "예전 보스", "icon": "🐉", "maxHealth": 300, "damagePerChat": 3,
                "idleImageFile": "", "hitImageFile": "", "defeatedImageFile": "" }
            ]
          },
          "progress": { "currentStageId": "old-one", "stageNumber": 7, "currentHealth": 120, "cycle": 6 },
          "revision": 41
        }
        """;
    File.WriteAllText(Path.Combine(oldDirectory, BossGame.FileName), oldJson, new UTF8Encoding(false));
    await using (var old = new BossGame(oldDirectory, now))
    {
        Check(old.LoadProblem is null && old.GetSettings() is { BossEnabled: false, BatchUpdateSeconds: 3, HitAnimationMilliseconds: 700, NextStageDelaySeconds: 6 } &&
              old.GetState(now).Boss is { StageId: "old-one", Name: "예전 보스", StageNumber: 7, CurrentHealth: 120, Cycle: 6 },
            "모양이 없는 예전 설정 파일도 그대로 읽음");
        Check(old.GetOverlayStyle() is { Theme: "classic", AccentColor: "#00FFA3", BackgroundOpacity: 0, Scale: 100, ShowBoss: true, ShowName: false, TextShadow: true, CustomCss: "" },
            "예전 설정 파일의 오버레이 모양은 기본값");
    }

    var nullDirectory = Path.Combine(root, "style-null");
    Directory.CreateDirectory(nullDirectory);
    File.WriteAllText(Path.Combine(nullDirectory, BossGame.FileName),
        "{\"settings\":{\"overlayStyle\":null,\"stages\":[{\"id\":\"n\",\"name\":\"빈 모양\",\"maxHealth\":10,\"damagePerChat\":1}]}}");
    await using (var empty = new BossGame(nullDirectory, now))
    {
        Check(empty.LoadProblem is null && empty.GetOverlayStyle() is { Theme: "classic", Scale: 100 } && empty.GetState(now).Boss.Name == "빈 모양",
            "모양이 null인 파일도 기본값으로 읽음");
    }

    var oddDirectory = Path.Combine(root, "style-odd");
    Directory.CreateDirectory(oddDirectory);
    File.WriteAllText(Path.Combine(oddDirectory, BossGame.FileName),
        "{\"settings\":{\"overlayStyle\":{\"accentColor\":\"</style><script>\",\"scale\":100000,\"backgroundOpacity\":-3,\"fontFamily\":\"x';}\",\"showBoss\":false}}}");
    await using (var odd = new BossGame(oddDirectory, now))
    {
        Check(odd.GetOverlayStyle() is { AccentColor: "#00FFA3", Scale: 200, BackgroundOpacity: 0, FontFamily: "x", ShowBoss: false, ShowMessage: true },
            "손으로 고친 파일의 이상한 값도 읽을 때 정리");
    }
}

async Task OverlayStyleServerTestsAsync()
{
    await using var host = new BossHost(Path.Combine(root, "style-server"));
    host.StartOverlay(27915);
    using var http = new HttpClient { BaseAddress = new Uri(host.Overlay.BaseUrl), Timeout = TimeSpan.FromSeconds(10) };

    async Task<JsonElement> GetJsonAsync(string path)
    {
        using var document = JsonDocument.Parse(await http.GetStringAsync(path));
        return document.RootElement.Clone();
    }

    var html = await http.GetStringAsync("overlay");
    // The name this class had before, put together here so the word itself appears nowhere in the repository.
    var formerName = string.Concat("are", "na");
    Check(html.Contains(".boss-stage {", StringComparison.Ordinal) && html.Contains("class=\"boss-stage\"", StringComparison.Ordinal) &&
          !html.Contains(formerName, StringComparison.OrdinalIgnoreCase), "보스가 서는 자리의 클래스 이름은 boss-stage");
    string[] documentedClasses =
    [
        ".boss-panel", ".boss-head", ".stage-label", ".boss-name", ".boss-stage", ".boss-visual", ".boss-image", ".boss-fallback",
        ".battle-message", ".hp-row", ".hp-label", ".hp-value", ".hp-track", ".hp-fill"
    ];
    var comment = html[html.IndexOf("<style>", StringComparison.Ordinal)..html.IndexOf("*/", StringComparison.Ordinal)];
    var undocumented = documentedClasses.Where(name => !comment.Contains(name, StringComparison.Ordinal)).ToArray();
    var unused = documentedClasses.Where(name => !html.Contains($"class=\"{name[1..]}\"", StringComparison.Ordinal)).ToArray();
    Check(undocumented.Length == 0 && unused.Length == 0,
        "오버레이 부분의 클래스 이름: 스타일 맨 위 주석에 적혀 있고 실제로 쓰임" + string.Join(" ", undocumented.Concat(unused)));
    Check(html.Contains("<style id=\"custom-css\"></style>", StringComparison.Ordinal) &&
          html.Contains("customCss.textContent =", StringComparison.Ordinal) && !html.Contains("innerHTML", StringComparison.Ordinal) &&
          !html.Contains("insertAdjacentHTML", StringComparison.Ordinal) && !html.Contains("document.write", StringComparison.Ordinal),
        "사용자 CSS는 style 요소의 글자로만 들어감");
    Check(html.Contains("fetch('/api/style'", StringComparison.Ordinal) && html.Contains("state.styleRevision !== styleRevision", StringComparison.Ordinal),
        "모양 리비전이 바뀌면 새로 고침 없이 다시 읽음");

    var firstState = await GetJsonAsync("api/state");
    var firstRevision = firstState.GetProperty("styleRevision").GetInt64();
    var firstStyleResponse = await http.GetAsync("api/style");
    var first = await GetJsonAsync("api/style");
    Check(firstRevision > 0 && firstStyleResponse.Content.Headers.ContentType?.MediaType == "application/json" &&
          first.GetProperty("revision").GetInt64() == firstRevision, "상태와 모양의 리비전이 같음");
    Check(first.GetProperty("theme").GetString() == "classic" && first.GetProperty("accent").GetString() == "#00FFA3" &&
          first.GetProperty("text").GetString() == "#FFFFFF" && first.GetProperty("background").GetString() == "#0C0F14" &&
          first.GetProperty("opacity").GetInt32() == 0 && first.GetProperty("font").GetString() == "" &&
          first.GetProperty("scale").GetInt32() == 100 && first.GetProperty("radius").GetInt32() == 18 &&
          first.GetProperty("showBoss").GetBoolean() && !first.GetProperty("showName").GetBoolean() &&
          !first.GetProperty("showStage").GetBoolean() && first.GetProperty("showMessage").GetBoolean() &&
          first.GetProperty("showHpLabel").GetBoolean() && first.GetProperty("showHpNumbers").GetBoolean() &&
          first.GetProperty("showHpBar").GetBoolean() && first.GetProperty("shadow").GetBoolean() &&
          first.GetProperty("hitAnimation").GetBoolean() && first.GetProperty("css").GetString() == "", "/api/style 기본값");

    // A chat batch changes the fight, not the look.
    host.Game.ApplyBatch([Hit("a", "알파")]);
    var afterHit = await GetJsonAsync("api/state");
    Check(afterHit.GetProperty("styleRevision").GetInt64() == firstRevision &&
          afterHit.GetProperty("revision").GetInt64() > firstState.GetProperty("revision").GetInt64(), "채팅 공격으로는 모양 리비전이 안 바뀜");

    host.Game.SaveOverlayStyle(new BossOverlayStyle
    {
        Theme = "custom", AccentColor = "ff8800", TextColor = "#abc", BackgroundColor = "#101820", BackgroundOpacity = 70,
        FontFamily = "나눔스퀘어 Bold", Scale = 125, CornerRadius = 6, ShowBoss = false, ShowName = true, ShowStage = true,
        ShowMessage = false, ShowHpLabel = false, ShowHpNumbers = false, ShowHpBar = true, TextShadow = false, HitAnimation = false,
        CustomCss = ".hp-fill { background: gold; } </style><script>alert(1)</script>"
    });
    var savedState = await GetJsonAsync("api/state");
    var savedRevision = savedState.GetProperty("styleRevision").GetInt64();
    var saved = await GetJsonAsync("api/style");
    Check(savedRevision > firstRevision && saved.GetProperty("revision").GetInt64() == savedRevision, "모양을 저장하면 styleRevision 증가");
    Check(saved.GetProperty("theme").GetString() == "custom" && saved.GetProperty("accent").GetString() == "#FF8800" &&
          saved.GetProperty("text").GetString() == "#AABBCC" && saved.GetProperty("background").GetString() == "#101820" &&
          saved.GetProperty("opacity").GetInt32() == 70 && saved.GetProperty("font").GetString() == "나눔스퀘어 Bold" &&
          saved.GetProperty("scale").GetInt32() == 125 && saved.GetProperty("radius").GetInt32() == 6 &&
          !saved.GetProperty("showBoss").GetBoolean() && saved.GetProperty("showName").GetBoolean() &&
          saved.GetProperty("showStage").GetBoolean() && !saved.GetProperty("showMessage").GetBoolean() &&
          !saved.GetProperty("showHpLabel").GetBoolean() && !saved.GetProperty("showHpNumbers").GetBoolean() &&
          saved.GetProperty("showHpBar").GetBoolean() && !saved.GetProperty("shadow").GetBoolean() &&
          !saved.GetProperty("hitAnimation").GetBoolean(), "/api/style이 저장한 값을 그대로 전달");
    Check(saved.GetProperty("css").GetString() == ".hp-fill { background: gold; } </style><script>alert(1)</script>",
        "사용자 CSS는 글자 그대로 전달 (페이지가 textContent로 넣음)");

    host.Game.SaveOverlayStyle(new BossOverlayStyle
    {
        AccentColor = "red; } body { display: none", TextColor = "expression(1)", BackgroundColor = "</style>", BackgroundOpacity = 999,
        Scale = -40, CornerRadius = 4_000, FontFamily = "x\"; } * { color: red; } \"<script>"
    });
    var cleaned = await GetJsonAsync("api/style");
    var cleanedFont = cleaned.GetProperty("font").GetString() ?? "!";
    Check(cleaned.GetProperty("accent").GetString() == "#00FFA3" && cleaned.GetProperty("text").GetString() == "#FFFFFF" &&
          cleaned.GetProperty("background").GetString() == "#0C0F14" && cleaned.GetProperty("opacity").GetInt32() == 100 &&
          cleaned.GetProperty("scale").GetInt32() == 50 && cleaned.GetProperty("radius").GetInt32() == 40 &&
          !cleanedFont.Any(letter => letter is ';' or '{' or '}' or '<' or '>' or '"' or '\'' or '\\'),
        "/api/style은 정리된 값만 내보냄 (색은 #RRGGBB, 숫자는 범위 안, 글꼴 이름은 안전한 글자만)");
    Check(cleaned.GetProperty("revision").GetInt64() > savedRevision, "저장할 때마다 styleRevision 증가");

    // Any settings change moves it too, so the page also picks up changes it cannot see otherwise.
    var beforeSetting = (await GetJsonAsync("api/state")).GetProperty("styleRevision").GetInt64();
    host.Game.UpdateSettings(settings => settings.OverlayStyle.ShowName = true);
    var afterSetting = await GetJsonAsync("api/state");
    Check(afterSetting.GetProperty("styleRevision").GetInt64() > beforeSetting &&
          (await GetJsonAsync("api/style")).GetProperty("showName").GetBoolean(), "설정 저장으로 바꾼 모양도 전달");
    Check(host.Game.StyleRevision == afterSetting.GetProperty("styleRevision").GetInt64(), "게임의 StyleRevision과 상태 JSON이 같음");

    // A restarted app must look like a change to a page that stayed open in OBS.
    await Task.Delay(5);
    await using var restarted = new BossGame(Path.Combine(root, "style-server-restart"));
    Check(restarted.StyleRevision != firstRevision, "앱을 다시 켜면 모양 리비전이 달라져 열려 있던 오버레이가 다시 읽음");
}

void LinkTrackerTests()
{
    var tracker = new HubLinkTracker();
    Check(tracker.Status == HubLinkStatus.Idle, "연결 시작 전 상태");
    Check(tracker.Apply(HubClientState.Connecting) == HubLinkStatus.Searching, "찾는 중");
    Check(tracker.Apply(HubClientState.Disconnected) == HubLinkStatus.NotRunning, "못 찾으면 실행 중이 아님");
    Check(tracker.Apply(HubClientState.Connecting) == HubLinkStatus.NotRunning, "다시 찾는 동안에도 실행 중이 아님으로 유지");
    Check(tracker.Apply(HubClientState.WaitingForApproval) == HubLinkStatus.WaitingForApproval, "허용 대기");
    Check(tracker.Apply(HubClientState.Connected) == HubLinkStatus.Connected, "연결됨");
    Check(tracker.Apply(HubClientState.Disconnected) == HubLinkStatus.Lost, "연결 뒤 끊김");
    Check(tracker.Apply(HubClientState.Connecting) == HubLinkStatus.Searching, "끊긴 뒤 다시 찾는 중");
    Check(tracker.Apply(HubClientState.Connected) == HubLinkStatus.Connected, "저장된 토큰으로 바로 연결");

    var declined = new HubLinkTracker();
    declined.Apply(HubClientState.Connecting);
    declined.Apply(HubClientState.WaitingForApproval);
    Check(declined.Apply(HubClientState.Disconnected) == HubLinkStatus.Declined, "허용 대기 중 끊기면 거절로 처리");
    Check(declined.Apply(HubClientState.Disconnected) == HubLinkStatus.Declined, "같은 상태가 반복돼도 유지");

    // The quick look at all ports may report "not running" before the client does.
    var early = new HubLinkTracker();
    Check(!early.MarkNotRunning() && early.Status == HubLinkStatus.Idle, "찾기 시작 전에는 미리 표시하지 않음");
    early.Apply(HubClientState.Connecting);
    Check(early.MarkNotRunning() && early.Status == HubLinkStatus.NotRunning, "찾는 중에 열린 포트가 없으면 실행 중이 아님");
    Check(early.Apply(HubClientState.Disconnected) == HubLinkStatus.NotRunning &&
          early.Apply(HubClientState.Connecting) == HubLinkStatus.NotRunning, "그 뒤 클라이언트의 보고와도 일치");
    early.Apply(HubClientState.WaitingForApproval);
    Check(!early.MarkNotRunning() && early.Status == HubLinkStatus.WaitingForApproval, "이미 찾았으면 바꾸지 않음");
}

void OptionTests()
{
    var defaults = BossStartOptions.Parse([]);
    Check(defaults is { DataDirectory: null, LegacyDirectory: null, Port: null, HubPort: null, ScreenshotDirectory: null }, "옵션 없이 시작");
    Check(BossStartOptions.DefaultDataDirectory.EndsWith("ChatBossBattle", StringComparison.Ordinal) &&
          LegacyBossImport.DefaultLegacyDirectory.EndsWith("ChzzkChatRanker", StringComparison.Ordinal), "기본 폴더 이름");

    var data = Path.Combine(root, "opt-data");
    var parsed = BossStartOptions.Parse(
        ["--data-dir", data, "--legacy-dir", Path.Combine(root, "opt-legacy"), "--port", "27895", "--hub-port", "27990", "--screenshot", Path.Combine(root, "shots")],
        Path.Combine(root, "from-env"));
    Check(parsed.DataDirectory == data && parsed.LegacyDirectory == Path.Combine(root, "opt-legacy") &&
          parsed is { Port: 27895, HubPort: 27990 } && parsed.ScreenshotDirectory == Path.Combine(root, "shots"), "명령줄 옵션 해석");
    Check(BossStartOptions.Parse([], Path.Combine(root, "from-env")).DataDirectory == Path.Combine(root, "from-env"),
        "환경 변수의 데이터 폴더");
    Check(BossStartOptions.Parse(["--port", "abc", "--hub-port", "0", "--data-dir"]) is { Port: null, HubPort: null, DataDirectory: null },
        "잘못된 옵션 값은 무시");
}

async Task HubEndToEndTestsAsync()
{
    // A real Streaming Chat Ranker host in this process, on a test port with its own data folder.
    var mainDirectory = Path.Combine(root, "main-app");
    await using var main = new CoreHost(mainDirectory, new PlainProtector(), "2.0.0-test");
    main.Store.UpdateSettings(settings => settings.SpamProtectionEnabled = false);
    main.Start(27990);

    var approvals = 0;
    var approve = true;
    main.Hub.ApprovalRequested += (_, request) =>
    {
        Interlocked.Increment(ref approvals);
        if (approve)
        {
            request.Approve();
        }
        else
        {
            request.Deny();
        }
    };

    var bossDirectory = Path.Combine(root, "boss-app");
    await using (var boss = new BossHost(bossDirectory))
    {
        boss.Game.UpdateSettings(settings =>
        {
            settings.BatchUpdateSeconds = 60;
            settings.Stages = [new BossStageConfig { Id = "e2e", Name = "연동 보스", MaxHealth = 100, DamagePerChat = 5 }];
        });
        boss.Game.ResetBoss();
        var statuses = new List<HubLinkStatus>();
        boss.LinkChanged += (status, _) =>
        {
            lock (statuses)
            {
                statuses.Add(status);
            }
        };
        boss.ConnectHub(main.Server.Port, 1);
        Check(await Until(() => boss.LinkStatus == HubLinkStatus.Connected), "허브 연결과 첫 승인");
        Check(approvals == 1 && File.Exists(boss.TokenFile) && Path.GetFileName(boss.TokenFile) == "hub-token.txt",
            "승인 한 번, 토큰은 데이터 폴더의 hub-token.txt");
        lock (statuses)
        {
            Check(statuses.SequenceEqual(new[] { HubLinkStatus.Searching, HubLinkStatus.WaitingForApproval, HubLinkStatus.Connected }),
                "연결 상태 순서: 찾는 중 → 허용 대기 → 연결됨");
        }

        var apps = main.Hub.GetApps();
        Check(apps.Count == 1 && apps[0] is { Name: "Chat Boss Battle", Developer: "Etienne0112", Connections: 1, Website: "https://github.com/Etienne0112/streaming-chat-ranker" } &&
              apps[0].Description == "시청자 채팅으로 보스를 공격하는 OBS 오버레이" && apps[0].Subscriptions.SequenceEqual(new[] { "chat" }),
            "Streaming Chat Ranker에 보이는 앱 정보와 받는 정보(채팅만)");

        // Three counted chats, with a streamer chat and a hidden chat in between that must not count.
        var time = DateTimeOffset.Now;
        var first = main.Pipeline.Accept(new CorePlatforms.ChatEvent(CorePlatforms.StreamPlatform.Twitch, "v1", "Viewer", "hello", time));
        var streamer = main.Pipeline.Accept(new CorePlatforms.ChatEvent(CorePlatforms.StreamPlatform.Twitch, "me", "스트리머", "어서 와요", time, IsStreamer: true));
        var hidden = main.Pipeline.Accept(new CorePlatforms.ChatEvent(CorePlatforms.StreamPlatform.Soop, "v9", "숨김", "secret", time, IsHidden: true));
        main.Pipeline.Accept(new CorePlatforms.ChatEvent(CorePlatforms.StreamPlatform.Chzzk, "v2", "시청자", "안녕하세요", time));
        main.Pipeline.Accept(new CorePlatforms.ChatEvent(CorePlatforms.StreamPlatform.Twitch, "v1", "Viewer", "again", time));
        await main.Pipeline.FlushAsync();
        Check(first.Counted && !streamer.Counted && !hidden.Counted, "본 앱의 집계 판정: 시청자만 집계, 스트리머·숨김 제외");

        Check(await Until(() => boss.Batcher.PendingCount == 3), "집계된 채팅 3건만 보스 공격 대기열에 도착");
        await Task.Delay(300);
        Check(boss.Batcher.PendingCount == 3 && boss.Game.GetState().Boss.CurrentHealth == 100, "집계되지 않은 채팅은 대기열에 없음, 반영 전 체력 그대로");
        var applied = await boss.Batcher.FlushAsync();
        Check(applied is { AppliedBossHits: 3 } && applied.State.Boss is { CurrentHealth: 85, LastDamage: 15, LastAttackerCount: 2, LastAttacker: "Viewer" } &&
              applied.State.Boss.LastAttackerNames.SequenceEqual(new[] { "Viewer", "시청자" }),
            "허브로 받은 채팅이 보스에게 피해 (UserKey로 같은 시청자 구분)");

        // The streamer alone: nothing reaches the boss.
        main.Pipeline.Accept(new CorePlatforms.ChatEvent(CorePlatforms.StreamPlatform.Chzzk, "me", "스트리머", "혼잣말", DateTimeOffset.Now, IsStreamer: true));
        main.Pipeline.Accept(new CorePlatforms.ChatEvent(CorePlatforms.StreamPlatform.Chzzk, "v3", "마지막", "막타", DateTimeOffset.Now));
        await main.Pipeline.FlushAsync();
        Check(await Until(() => boss.Batcher.PendingCount == 1), "스트리머 채팅 뒤의 시청자 채팅만 도착");
        await boss.Batcher.FlushAsync();
        Check(boss.Game.GetState().Boss is { CurrentHealth: 80, LastAttackerCount: 1, LastAttacker: "마지막" }, "스트리머 채팅은 피해 없음");

        // The overlay shows what the hub delivered.
        boss.StartOverlay(27905);
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        using var state = JsonDocument.Parse(await http.GetStringAsync(boss.Overlay.BaseUrl + "api/state"));
        Check(state.RootElement.GetProperty("boss").GetProperty("currentHealth").GetInt32() == 80 &&
              state.RootElement.GetProperty("boss").GetProperty("name").GetString() == "연동 보스", "오버레이 상태에 허브로 받은 피해 반영");

        // With the timer doing the flushing, as in normal use.
        await boss.Batcher.FlushThenReconfigureAsync(() => boss.Game.UpdateSettings(settings => settings.BatchUpdateSeconds = 1));
        main.Pipeline.Accept(new CorePlatforms.ChatEvent(CorePlatforms.StreamPlatform.YouTube, "v4", "자동", "auto", DateTimeOffset.Now));
        await main.Pipeline.FlushAsync();
        Check(await Until(() => boss.Game.GetState().Boss.CurrentHealth == 75), "반영 주기마다 자동으로 피해 적용");
    }

    Check((await ReadBossFileAsync(bossDirectory)).Contains("\"currentHealth\": 75", StringComparison.Ordinal), "종료 시 진행 상황 저장");

    // Second start: the saved token signs in without asking again, and progress is still there.
    await using (var boss = new BossHost(bossDirectory))
    {
        boss.ConnectHub(main.Server.Port, 1);
        Check(await Until(() => boss.LinkStatus == HubLinkStatus.Connected) && approvals == 1, "다시 실행하면 저장된 토큰으로 승인 없이 연결");
        Check(boss.Game.GetState().Boss is { CurrentHealth: 75, Name: "연동 보스" }, "다시 실행해도 보스 진행 유지");
    }

    // Refused: the app stops asking instead of reopening the approval window every few seconds.
    approve = false;
    await using (var refused = new BossHost(Path.Combine(root, "boss-app-refused")))
    {
        refused.ConnectHub(main.Server.Port, 1);
        Check(await Until(() => refused.LinkStatus == HubLinkStatus.Declined) && approvals == 2, "거절하면 거절 상태로 멈춤");
        await Task.Delay(TimeSpan.FromSeconds(4.5));
        Check(approvals == 2 && refused.LinkStatus == HubLinkStatus.Declined, "거절 뒤에는 승인 창을 다시 띄우지 않음");

        approve = true;
        refused.RetryHub();
        Check(await Until(() => refused.LinkStatus == HubLinkStatus.Connected) && approvals == 3, "다시 요청해서 허용하면 연결");
    }

    // Streaming Chat Ranker not running: says so, and closing does not hang.
    var alone = new BossHost(Path.Combine(root, "boss-app-alone"));
    alone.ConnectHub(27999, 1);
    Check(await Until(() => alone.LinkStatus == HubLinkStatus.NotRunning), "Streaming Chat Ranker가 없으면 실행 중이 아님으로 표시");
    alone.Batcher.Enqueue(Hit("offline", "오프라인"));
    var closing = System.Diagnostics.Stopwatch.StartNew();
    await alone.DisposeAsync();
    Check(closing.Elapsed < TimeSpan.FromSeconds(6), $"허브에 연결하지 못한 상태에서도 바로 종료 ({closing.Elapsed.TotalSeconds:0.0}초)");
    Check((await ReadBossFileAsync(alone.DataDirectory)).Contains("\"currentHealth\": 95", StringComparison.Ordinal), "연결 없이 종료해도 상태 저장");

    // The same with the ten ports the app really scans: how long until the user is told.
    var scanning = new BossHost(Path.Combine(root, "boss-app-scan"));
    var scan = System.Diagnostics.Stopwatch.StartNew();
    scanning.ConnectHub(28000, 10);
    var told = await Until(() => scanning.LinkStatus == HubLinkStatus.NotRunning, 40);
    scan.Stop();
    Console.WriteLine($"INFO: ten closed hub ports reported as not running after {scan.Elapsed.TotalSeconds:0.0}s");
    Check(told && scan.Elapsed < TimeSpan.FromSeconds(5), $"포트 10개가 모두 닫혀 있으면 5초 안에 실행 중이 아님으로 표시 ({scan.Elapsed.TotalSeconds:0.0}초)");
    // The hub client is still working through the ports; the status must not flicker back.
    await Task.Delay(TimeSpan.FromSeconds(3));
    Check(scanning.LinkStatus == HubLinkStatus.NotRunning, "계속 찾는 동안에도 실행 중이 아님 표시 유지");
    await scanning.DisposeAsync();
}

static async Task<bool> Until(Func<bool> condition, double seconds = 10)
{
    var deadline = DateTime.UtcNow.AddSeconds(seconds);
    while (DateTime.UtcNow < deadline)
    {
        if (condition())
        {
            return true;
        }

        await Task.Delay(25);
    }

    return condition();
}

static bool Throws<TException>(Action action)
    where TException : Exception
{
    try
    {
        action();
        return false;
    }
    catch (TException)
    {
        return true;
    }
}

static string ReadSharedText(string path)
{
    try
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }
    catch (IOException)
    {
        return string.Empty;
    }
}

static Task<string> ReadBossFileAsync(string directory) =>
    File.ReadAllTextAsync(Path.Combine(directory, BossGame.FileName));

/// <summary>Every file's path, size, write time and content hash, plus every folder, as one string.</summary>
static string FolderFingerprint(string directory)
{
    var builder = new StringBuilder();
    foreach (var folder in Directory.GetDirectories(directory, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
    {
        builder.Append("D ").AppendLine(Path.GetRelativePath(directory, folder));
    }

    foreach (var file in Directory.GetFiles(directory, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
    {
        var info = new FileInfo(file);
        builder.Append("F ").Append(Path.GetRelativePath(directory, file)).Append(' ')
            .Append(info.Length).Append(' ')
            .Append(info.LastWriteTimeUtc.Ticks).Append(' ')
            .AppendLine(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))));
    }

    return builder.ToString();
}

/// <summary>Sends the request line exactly as given, so "../" is not tidied away by HttpClient.</summary>
static async Task<int> RawStatusAsync(int port, string target)
{
    using var client = new System.Net.Sockets.TcpClient();
    await client.ConnectAsync(IPAddress.Loopback, port);
    await using var stream = client.GetStream();
    await stream.WriteAsync(Encoding.ASCII.GetBytes($"GET {target} HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\n\r\n"));
    using var reader = new StreamReader(stream, Encoding.ASCII);
    var line = await reader.ReadLineAsync() ?? string.Empty;
    var parts = line.Split(' ');
    return parts.Length > 1 && int.TryParse(parts[1], out var status) ? status : 0;
}

/// <summary>Stands in for Windows DPAPI in tests: reversible, and not plain text on disk.</summary>
internal sealed class PlainProtector : CoreAuth.ISecretProtector
{
    public byte[] Protect(byte[] plain) => plain.Select(value => (byte)(value ^ 0x5a)).ToArray();
    public byte[] Unprotect(byte[] encrypted) => encrypted.Select(value => (byte)(value ^ 0x5a)).ToArray();
}
