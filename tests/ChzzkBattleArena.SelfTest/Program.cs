using System.Text.Json;
using System.Text.Json.Nodes;
using ChzzkBattleArena.Core;
using ChzzkBattleArena.Core.Models;

var failures = new List<string>();
var testDirectory = Path.Combine(
    Path.GetTempPath(),
    "chzzk-battle-arena-selftest-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(testDirectory);

try
{
    var now = new DateTimeOffset(2026, 7, 26, 12, 0, 0, TimeSpan.Zero);
    var store = new ArenaStore(testDirectory, utcNow: () => now);
    Check(store.LoadStatus == PersistenceLoadStatus.CreatedNew, "새 저장소 생성");
    var defaultConfig = store.GetConfig();
    Check(defaultConfig.Layout.Width == 1920 &&
          defaultConfig.Layout.Height == 1080, "기본 1920x1080 캔버스");
    Check(defaultConfig.Layout.ReservedArea.X == 1620 &&
          defaultConfig.Layout.ReservedArea.Y == 780 &&
          defaultConfig.Layout.ReservedArea.Width == 300 &&
          defaultConfig.Layout.ReservedArea.Height == 300,
        "우측 하단 300x300 예약 영역");
    Check(Enum.GetValues<CosmeticSlot>().Length == 8, "여덟 개 장착 슬롯");

    var config = store.GetConfig();
    config.Avatar.MaximumHealth = 150;
    config.Avatar.MaximumChatCharacters = 8;
    config.Assets.BackgroundImageFile = "arena-background.png";
    config.Assets.AvatarBaseImageFile = "fighter.png";
    config.Assets.TileImageFile = "stone-tile.png";
    config.Rewards =
    [
        new CosmeticRewardDefinition
        {
            Id = "shirt-one",
            DisplayName = "첫 번째 승리 셔츠",
            Slot = CosmeticSlot.Shirt,
            ImageFile = "shirt-one.png",
            Enabled = true
        },
        new CosmeticRewardDefinition
        {
            Id = "shirt-two",
            DisplayName = "두 번째 승리 셔츠",
            Slot = CosmeticSlot.Shirt,
            ImageFile = "shirt-two.png",
            Enabled = true
        }
    ];
    config.ActiveRewardId = "shirt-one";
    store.SaveConfig(config);
    Check(store.GetConfig().Assets.AvatarBaseImageFile == "fighter.png",
        "아바타 이미지 파일 설정");

    var outside = store.HandleChat(new ArenaChatInput("outside", "외부", "대기"));
    Check(outside.Disposition == ChatDisposition.IgnoredOutsideSession,
        "집계 시작 전 채팅 미집계");

    var collecting = store.StartCollection();
    Check(store.StartCollection().CollectionId == collecting.CollectionId,
        "집계 시작 중복 호출 멱등");
    for (var index = 1; index <= 6; index++)
    {
        var outcome = store.HandleChat(new ArenaChatInput(
            $"user-{index}",
            $"참가자 {index}",
            $"첫 채팅 {index}",
            now.AddSeconds(index)));
        Check(outcome.Disposition == ChatDisposition.AddedToRoster,
            $"참가자 {index} 최초 등록");
    }

    var duplicate = store.HandleChat(new ArenaChatInput(
        "user-1",
        "참가자 1",
        "1234567890",
        now.AddSeconds(20)));
    Check(duplicate.Disposition == ChatDisposition.UpdatedCollectedParticipant &&
          !duplicate.RosterChanged &&
          duplicate.ParticipantCount == 6, "집계 중 참가자 중복 제거");
    var ready = store.StopCollection();
    Check(ready.Phase == ArenaPhase.Ready && ready.Participants.Count == 6,
        "수동 집계 종료");
    Check(ready.Participants.Single(item => item.UserId == "user-1").LastChat == "12345678",
        "채팅 표시 길이 제한");
    ExpectThrows<InvalidOperationException>(
        () => store.StartCollection(),
        "준비 상태 참가자 명단 덮어쓰기 거부");
    Check(store.GetSnapshot().Session.Collection?.CollectionId == ready.CollectionId &&
          store.GetSnapshot().Session.Collection?.Participants.Count == 6,
        "거부 후 준비된 참가자 명단 보존");

    var battle = store.StartBattle(new BattleStartRequest(
        BattleMode.Teams,
        TeamCount: 3,
        Seed: 424242));
    Check(battle.Seed == 424242, "전투 결정론 시드 노출");
    Check(battle.Mode == BattleMode.Teams &&
          battle.Teams.Count == 3 &&
          battle.Teams.All(team => team.MemberUserIds.Count == 2),
        "랜덤 3팀 균등 배정");
    Check(battle.Config.Layout.ReservedArea.Width == 300 &&
          battle.Config.Assets.BackgroundImageFile == "arena-background.png",
        "전투 시작 설정 스냅샷");
    Check(battle.Fighters.All(fighter =>
            fighter.MaximumHealth == 150 &&
            fighter.CurrentHealth == 150 &&
            fighter.InitialDirection is -1 or 1 &&
            fighter.SpawnX >= 0 &&
            fighter.SpawnX <= 1920 - config.Avatar.Width),
        "전투원 초기 체력·위치·방향");
    ExpectThrows<InvalidOperationException>(
        () => store.ResetSession(),
        "진행 중 전투 기본 초기화 거부");

    var outsiderDuringBattle = store.HandleChat(
        new ArenaChatInput("late-user", "늦은 사람", "참가할래"));
    Check(outsiderDuringBattle.Disposition ==
          ChatDisposition.IgnoredNotInRunningRoster,
        "전투 중 명단 밖 채팅 제외");
    var rosterChat = store.HandleChat(
        new ArenaChatInput("user-2", "참가자 2", "전투 중 새 채팅"));
    Check(rosterChat.Disposition == ChatDisposition.UpdatedRunningParticipant &&
          store.GetSnapshot().Session.Battle!.Fighters
              .Single(item => item.UserId == "user-2").LastChat == "전투 중 새 채",
        "전투 중 명단 참가자 채팅만 갱신");

    ExpectThrows<InvalidOperationException>(
        () => store.SubmitResult(new BattleResultSubmission(
            "wrong-battle",
            WinningTeamId: battle.Teams[0].TeamId)),
        "다른 전투 ID 결과 거부");
    ExpectThrows<ArgumentException>(
        () => store.SubmitResult(new BattleResultSubmission(
            battle.BattleId,
            WinningTeamId: "not-a-team")),
        "명단에 없는 승리 팀 거부");

    var winningTeam = battle.Teams[0];
    now = now.AddMinutes(1);
    var completion = store.SubmitResult(new BattleResultSubmission(
        battle.BattleId,
        WinningTeamId: winningTeam.TeamId));
    Check(!completion.IsIdempotent &&
          completion.RewardGrants.Count == winningTeam.MemberUserIds.Count,
        "승리 팀 전원 보상");
    Check(winningTeam.MemberUserIds.All(userId =>
            store.GetProfile(userId)!.Equipment[CosmeticSlot.Shirt].ItemId ==
            "shirt-one"),
        "첫 보상 자동 장착");

    var retry = store.SubmitResult(new BattleResultSubmission(
        battle.BattleId,
        WinningTeamId: winningTeam.TeamId));
    Check(retry.IsIdempotent &&
          winningTeam.MemberUserIds.All(userId =>
              store.GetProfile(userId)!.AwardHistory.Count == 1),
        "동일 결과 재전송 멱등");
    var conflictingTeam = battle.Teams.First(team => team.TeamId != winningTeam.TeamId);
    ExpectThrows<InvalidOperationException>(
        () => store.SubmitResult(new BattleResultSubmission(
            battle.BattleId,
            WinningTeamId: conflictingTeam.TeamId)),
        "완료된 전투 결과 변경 거부");

    var repeatWinner = winningTeam.MemberUserIds[0];
    now = now.AddMinutes(1);
    store.StartCollection();
    store.HandleChat(new ArenaChatInput(
        repeatWinner,
        "연승 참가자",
        "다시 참가",
        now));
    store.HandleChat(new ArenaChatInput(
        "user-new",
        "새 참가자",
        "첫 참가",
        now.AddSeconds(1)));
    store.StopCollection();
    var secondConfig = store.GetConfig();
    secondConfig.ActiveRewardId = "shirt-two";
    store.SaveConfig(secondConfig);
    var secondBattle = store.StartBattle(new BattleStartRequest(
        BattleMode.FreeForAll,
        Seed: 7));
    var secondCompletion = store.SubmitResult(new BattleResultSubmission(
        secondBattle.BattleId,
        WinnerUserId: repeatWinner));
    var repeatProfile = store.GetProfile(repeatWinner)!;
    Check(secondCompletion.RewardGrants.Count == 1 &&
          repeatProfile.AwardHistory.Count == 2 &&
          repeatProfile.Equipment[CosmeticSlot.Shirt].ItemId == "shirt-two",
        "같은 슬롯은 나중에 얻은 보상을 우선 장착");

    var edited = store.SetEquipment(new EquipmentAdminEdit(
        repeatWinner,
        CosmeticSlot.Shirt,
        "admin-shirt",
        "관리자 셔츠",
        "admin-shirt.png"));
    Check(edited.Equipment[CosmeticSlot.Shirt].ItemId == "admin-shirt" &&
          edited.Equipment[CosmeticSlot.Shirt].Source == "admin",
        "관리자 장비 편집");
    Check(store.RemoveEquipment(repeatWinner, CosmeticSlot.Shirt) &&
          !store.GetProfile(repeatWinner)!.Equipment.ContainsKey(CosmeticSlot.Shirt),
        "관리자 장비 제거");

    var unsafeConfig = store.GetConfig();
    unsafeConfig.Assets.AvatarBaseImageFile = "../escape.png";
    ExpectThrows<ArgumentException>(
        () => store.SaveConfig(unsafeConfig),
        "위험한 에셋 경로 거부");
    Check(!Directory.EnumerateFiles(
            testDirectory,
            "battle-arena.json.tmp-*",
            SearchOption.TopDirectoryOnly).Any(),
        "원자 저장 임시 파일 정리");

    var reloaded = new ArenaStore(testDirectory, utcNow: () => now);
    Check(reloaded.LoadStatus == PersistenceLoadStatus.LoadedPrimary,
        "저장 문서 재로드");
    Check(reloaded.GetConfig().ActiveRewardId == "shirt-two" &&
          reloaded.GetProfile(repeatWinner)!.AwardHistory.Count == 2,
        "설정·보상 이력 영구 저장");
    var reloadedCompletion = reloaded.SubmitResult(new BattleResultSubmission(
        secondBattle.BattleId,
        WinnerUserId: repeatWinner));
    Check(reloadedCompletion.IsIdempotent, "재시작 후 결과 멱등");

    await TestDeterministicBattle(config, battle, now);
    await TestConcurrentCollection(now);
    await TestDeferredChatPersistence(now);
    await TestParticipantCapacity(now);
    await TestForcedSessionReset(now);
    await TestMigrationAndRecovery(now);
}
finally
{
    try
    {
        Directory.Delete(testDirectory, recursive: true);
    }
    catch (IOException)
    {
        // The test result remains valid even if antivirus briefly holds a temp file.
    }
    catch (UnauthorizedAccessException)
    {
        // The test result remains valid even if antivirus briefly holds a temp file.
    }
}

if (failures.Count == 0)
{
    Console.WriteLine("ChzzkBattleArena self-test passed.");
    return 0;
}

Console.Error.WriteLine("ChzzkBattleArena self-test failed:");
foreach (var failure in failures)
{
    Console.Error.WriteLine("- " + failure);
}

return 1;

async Task TestDeterministicBattle(
    ArenaConfig sourceConfig,
    BattleSnapshot expected,
    DateTimeOffset fixedNow)
{
    var directory = Path.Combine(
        Path.GetTempPath(),
        "chzzk-arena-determinism-" + Guid.NewGuid().ToString("N"));
    try
    {
        var deterministicStore = new ArenaStore(directory, utcNow: () => fixedNow);
        deterministicStore.SaveConfig(sourceConfig);
        deterministicStore.StartCollection();
        for (var index = 6; index >= 1; index--)
        {
            deterministicStore.HandleChat(new ArenaChatInput(
                $"user-{index}",
                $"참가자 {index}",
                index == 1 ? "1234567890" : $"첫 채팅 {index}",
                fixedNow));
        }

        deterministicStore.StopCollection();
        var actual = deterministicStore.StartBattle(new BattleStartRequest(
            BattleMode.Teams,
            TeamCount: 3,
            Seed: 424242));
        var expectedSignature = Signature(expected);
        var actualSignature = Signature(actual);
        Check(expectedSignature.SequenceEqual(actualSignature),
            "동일 시드 전투 배정·스폰 재현");
    }
    finally
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch
        {
            // Temp cleanup does not affect the assertion.
        }
    }

    await Task.CompletedTask;

    static string[] Signature(BattleSnapshot snapshot) =>
        snapshot.Fighters
            .OrderBy(item => item.UserId, StringComparer.Ordinal)
            .Select(item =>
                $"{item.UserId}|{item.TeamId}|{item.SpawnX}|{item.SpawnY}|{item.InitialDirection}")
            .ToArray();
}

async Task TestConcurrentCollection(DateTimeOffset fixedNow)
{
    var directory = Path.Combine(
        Path.GetTempPath(),
        "chzzk-arena-concurrency-" + Guid.NewGuid().ToString("N"));
    try
    {
        var concurrentStore = new ArenaStore(directory, utcNow: () => fixedNow);
        concurrentStore.StartCollection();
        Parallel.For(0, 80, index =>
        {
            var userIndex = index % 20;
            concurrentStore.HandleChat(new ArenaChatInput(
                $"concurrent-{userIndex}",
                $"동시 {userIndex}",
                $"채팅 {index}",
                fixedNow.AddMilliseconds(index)));
        });
        var collection = concurrentStore.StopCollection();
        Check(collection.Participants.Count == 20, "동시 채팅 스레드 안전 중복 제거");
    }
    finally
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch
        {
            // Temp cleanup does not affect the assertion.
        }
    }

    await Task.CompletedTask;
}

async Task TestForcedSessionReset(DateTimeOffset fixedNow)
{
    var directory = Path.Combine(
        Path.GetTempPath(),
        "chzzk-arena-reset-" + Guid.NewGuid().ToString("N"));
    try
    {
        var resetStore = new ArenaStore(directory, utcNow: () => fixedNow);
        resetStore.StartCollection();
        resetStore.HandleChat(new ArenaChatInput("reset-user", "초기화", "참가"));
        resetStore.StopCollection();
        resetStore.StartBattle(new BattleStartRequest(
            BattleMode.FreeForAll,
            Seed: 1));
        var reset = resetStore.ResetSession(allowRunning: true);
        Check(reset.Session.Phase == ArenaPhase.Idle &&
              reset.Session.Collection is null &&
              reset.Session.Battle is null &&
              reset.Profiles.Any(profile => profile.UserId == "reset-user"),
            "강제 로비 초기화 후 영구 프로필 보존");
    }
    finally
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch
        {
            // Temp cleanup does not affect the assertion.
        }
    }

    await Task.CompletedTask;
}

async Task TestDeferredChatPersistence(DateTimeOffset fixedNow)
{
    var directory = Path.Combine(
        Path.GetTempPath(),
        "chzzk-arena-deferred-save-" + Guid.NewGuid().ToString("N"));
    try
    {
        var currentTime = fixedNow;
        var deferredStore = new ArenaStore(directory, utcNow: () => currentTime);
        deferredStore.StartCollection();
        var revisionAfterStart = ReadPersistedRevision(deferredStore.DataFilePath);

        deferredStore.HandleChat(new ArenaChatInput(
            "deferred-a",
            "묶음 저장 A",
            "첫 채팅",
            currentTime));
        var revisionAfterChat = deferredStore.GetSnapshot().Revision;
        Check(revisionAfterChat == revisionAfterStart + 1 &&
              ReadPersistedRevision(deferredStore.DataFilePath) == revisionAfterStart,
            "채팅 변경은 즉시 메모리에 반영하고 저장은 지연");
        Check(!deferredStore.FlushIfDue(), "1초 전 묶음 저장 보류");

        currentTime = currentTime
            .Add(ArenaStore.ChatPersistenceInterval)
            .AddMilliseconds(-1);
        Check(!deferredStore.FlushIfDue(), "묶음 저장 만료 직전 보류");
        currentTime = currentTime.AddMilliseconds(1);
        Check(deferredStore.FlushIfDue() &&
              ReadPersistedRevision(deferredStore.DataFilePath) == revisionAfterChat,
            "1초 후 묶음 저장 실행");

        deferredStore.HandleChat(new ArenaChatInput(
            "deferred-a",
            "묶음 저장 A",
            "두 번째 채팅",
            currentTime));
        deferredStore.HandleChat(new ArenaChatInput(
            "deferred-b",
            "묶음 저장 B",
            "첫 참가",
            currentTime));
        var batchedRevision = deferredStore.GetSnapshot().Revision;
        Check(ReadPersistedRevision(deferredStore.DataFilePath) == revisionAfterChat,
            "여러 채팅을 한 저장 구간으로 병합");
        Check(deferredStore.Flush() &&
              !deferredStore.Flush() &&
              ReadPersistedRevision(deferredStore.DataFilePath) == batchedRevision,
            "명시적 Flush 저장 및 멱등");

        deferredStore.HandleChat(new ArenaChatInput(
            "deferred-a",
            "묶음 저장 A",
            "집계 종료 직전",
            currentTime));
        var stopped = deferredStore.StopCollection();
        Check(ReadPersistedRevision(deferredStore.DataFilePath) ==
              deferredStore.GetSnapshot().Revision &&
              stopped.Participants.Count == 2,
            "상태 전환이 대기 중 채팅까지 즉시 저장");

        var reloaded = new ArenaStore(directory, utcNow: () => currentTime);
        Check(reloaded.GetSnapshot().Session.Collection?.Participants.Count == 2 &&
              reloaded.GetSnapshot().Session.Collection?.Participants
                  .Single(participant => participant.UserId == "deferred-a")
                  .LastChat == "집계 종료 직전",
            "묶음 저장 후 재시작 데이터 유지");
    }
    finally
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch
        {
            // Temp cleanup does not affect the assertion.
        }
    }

    await Task.CompletedTask;
}

async Task TestParticipantCapacity(DateTimeOffset fixedNow)
{
    var directory = Path.Combine(
        Path.GetTempPath(),
        "chzzk-arena-capacity-" + Guid.NewGuid().ToString("N"));
    try
    {
        Check(ArenaStore.MaximumBattleParticipants == 500, "전투 참가자 하드 캡 500명");

        var capacityStore = new ArenaStore(directory, utcNow: () => fixedNow);
        capacityStore.StartCollection();
        for (var index = 0; index < ArenaStore.MaximumBattleParticipants; index++)
        {
            var outcome = capacityStore.HandleChat(new ArenaChatInput(
                $"capacity-{index}",
                $"참가자 {index}",
                $"채팅 {index}",
                fixedNow.AddMilliseconds(index)));
            Check(outcome.Disposition == ChatDisposition.AddedToRoster,
                $"정원 내 참가자 {index + 1} 등록");
        }

        var rejected = capacityStore.HandleChat(new ArenaChatInput(
            "capacity-overflow",
            "정원 초과",
            "참가 시도",
            fixedNow.AddSeconds(1)));
        Check(rejected.Disposition == ChatDisposition.RejectedCapacity &&
              !rejected.RosterChanged &&
              rejected.ParticipantCount == ArenaStore.MaximumBattleParticipants &&
              capacityStore.GetProfile("capacity-overflow") is null,
            "정원 초과 신규 참가자 거부");

        var existing = capacityStore.HandleChat(new ArenaChatInput(
            "capacity-0",
            "기존 참가자 갱신",
            "정원 이후 채팅",
            fixedNow.AddSeconds(2)));
        var ready = capacityStore.StopCollection();
        Check(existing.Disposition == ChatDisposition.UpdatedCollectedParticipant &&
              !existing.RosterChanged &&
              existing.ParticipantCount == ArenaStore.MaximumBattleParticipants &&
              ready.Participants.Count == ArenaStore.MaximumBattleParticipants &&
              ready.Participants.Single(item => item.UserId == "capacity-0").Nickname ==
              "기존 참가자 갱신" &&
              ready.Participants.Single(item => item.UserId == "capacity-0").LastChat ==
              "정원 이후 채팅",
            "정원 도달 후 기존 참가자 채팅 갱신");

        var persistedDocument = JsonNode.Parse(
            await File.ReadAllTextAsync(capacityStore.DataFilePath))!.AsObject();
        var persistedParticipants = persistedDocument["session"]!["collection"]!["participants"]!
            .AsObject();
        persistedParticipants["capacity-loaded-overflow"] = new JsonObject
        {
            ["userId"] = "capacity-loaded-overflow",
            ["nickname"] = "로드 초과 참가자",
            ["lastChat"] = "초과",
            ["joinedAt"] = fixedNow.AddDays(1),
            ["lastChatAt"] = fixedNow.AddDays(1)
        };
        await File.WriteAllTextAsync(
            capacityStore.DataFilePath,
            persistedDocument.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

        var reloadedCapacityStore = new ArenaStore(directory, utcNow: () => fixedNow);
        var normalizedCollection = reloadedCapacityStore.GetSnapshot().Session.Collection;
        Check(normalizedCollection?.Participants.Count == ArenaStore.MaximumBattleParticipants &&
              normalizedCollection.Participants.All(participant =>
                  participant.UserId != "capacity-loaded-overflow"),
            "로드 시 참가자 명단 500명 상한 정규화");

        var battle = reloadedCapacityStore.StartBattle(new BattleStartRequest(
            BattleMode.Teams,
            TeamCount: 2,
            Seed: 500));
        Check(battle.Fighters.Count == ArenaStore.MaximumBattleParticipants,
            "전투 참가자는 최대 500명");

        var persistedBattleDocument = JsonNode.Parse(
            await File.ReadAllTextAsync(reloadedCapacityStore.DataFilePath))!.AsObject();
        var persistedFighters = persistedBattleDocument["session"]!["battle"]!["fighters"]!
            .AsArray();
        var overflowFighter = persistedFighters[0]!.DeepClone().AsObject();
        overflowFighter["userId"] = "battle-loaded-overflow";
        overflowFighter["nickname"] = "로드 초과 전투원";
        overflowFighter["teamId"] = "team-overflow";
        overflowFighter["teamColor"] = "#123456";
        persistedFighters.Add(overflowFighter);
        persistedBattleDocument["session"]!["battle"]!["teams"]!.AsArray().Add(
            new JsonObject
            {
                ["teamId"] = "team-overflow",
                ["displayName"] = "초과 팀",
                ["color"] = "#123456",
                ["memberUserIds"] = new JsonArray(
                    JsonValue.Create("battle-loaded-overflow"))
            });
        await File.WriteAllTextAsync(
            reloadedCapacityStore.DataFilePath,
            persistedBattleDocument.ToJsonString(
                new JsonSerializerOptions { WriteIndented = true }));

        var reloadedBattleStore = new ArenaStore(directory, utcNow: () => fixedNow);
        var normalizedBattle = reloadedBattleStore.GetSnapshot().Session.Battle;
        Check(normalizedBattle?.Fighters.Count == ArenaStore.MaximumBattleParticipants &&
              normalizedBattle.Teams.Count == 2 &&
              normalizedBattle.Teams.All(team => team.TeamId != "team-overflow") &&
              normalizedBattle.Fighters.All(fighter =>
                  fighter.UserId != "battle-loaded-overflow"),
            "로드 시 진행 전투 500명 상한 및 빈 팀 정규화");
    }
    finally
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch
        {
            // Temp cleanup does not affect the assertion.
        }
    }

    await Task.CompletedTask;
}

async Task TestMigrationAndRecovery(DateTimeOffset fixedNow)
{
    var migrationDirectory = Path.Combine(
        Path.GetTempPath(),
        "chzzk-arena-migration-" + Guid.NewGuid().ToString("N"));
    try
    {
        Directory.CreateDirectory(migrationDirectory);
        var dataFile = Path.Combine(migrationDirectory, "battle-arena.json");
        await File.WriteAllTextAsync(
            dataFile,
            """
            {
              "version": 1,
              "revision": -4,
              "config": {
                "layout": {
                  "width": 10,
                  "height": 10,
                  "reservedArea": {
                    "x": -20,
                    "y": -20,
                    "width": 99999,
                    "height": 99999
                  }
                },
                "assets": {
                  "avatarBaseImageFile": "../unsafe.png"
                },
                "teamColors": []
              },
              "profiles": null,
              "session": {
                "phase": "Idle"
              }
            }
            """);
        var migrated = new ArenaStore(migrationDirectory, utcNow: () => fixedNow);
        var migratedSnapshot = migrated.GetSnapshot();
        Check(migratedSnapshot.Config.Layout.Width == 320 &&
              migratedSnapshot.Config.Layout.Height == 180 &&
              migratedSnapshot.Config.Assets.AvatarBaseImageFile == string.Empty &&
              migratedSnapshot.Config.TeamColors.Count > 0 &&
              migratedSnapshot.Revision == 0,
            "구버전·누락·비정상 JSON 정규화");
        migrated.SaveConfig(migrated.GetConfig());
        var savedJson = await File.ReadAllTextAsync(dataFile);
        using var parsed = JsonDocument.Parse(savedJson);
        Check(parsed.RootElement.GetProperty("version").GetInt32() ==
              ArenaStore.CurrentDocumentVersion,
            "문서 버전 마이그레이션 저장");

        migrated.StartCollection();
        migrated.HandleChat(new ArenaChatInput("backup-user", "백업", "채팅"));
        migrated.StopCollection();
        Check(File.Exists(Path.Combine(
                migrationDirectory,
                "battle-arena.backup.json")),
            "원자 교체 백업 생성");
        await File.WriteAllTextAsync(dataFile, "{ invalid json");
        var recovered = new ArenaStore(migrationDirectory, utcNow: () => fixedNow);
        Check(recovered.LoadStatus == PersistenceLoadStatus.RecoveredFromBackup,
            "손상된 주 문서에서 백업 복구");
    }
    finally
    {
        try
        {
            Directory.Delete(migrationDirectory, recursive: true);
        }
        catch
        {
            // Temp cleanup does not affect the assertion.
        }
    }
}

void Check(bool condition, string name)
{
    if (!condition)
    {
        failures.Add(name);
    }
}

long ReadPersistedRevision(string filePath)
{
    using var document = JsonDocument.Parse(File.ReadAllText(filePath));
    return document.RootElement.GetProperty("revision").GetInt64();
}

void ExpectThrows<TException>(Action action, string name)
    where TException : Exception
{
    try
    {
        action();
        failures.Add(name);
    }
    catch (TException)
    {
        // Expected.
    }
}
