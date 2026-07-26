using ChzzkChatRanker.Core;
using ChzzkChatRanker.Core.Models;

var failures = new List<string>();

Check(ChannelInputParser.TryParse(
        "https://chzzk.naver.com/live/34ec0b2ab47576ed454c9cc3817e80b8", out var parsedId) &&
      parsedId == "34ec0b2ab47576ed454c9cc3817e80b8", "채널 URL 파싱");
Check(!ChannelInputParser.TryParse("https://chzzk.naver.com/invalid", out _), "잘못된 채널 URL 거부");

const string chatPayload =
    "{\"cmd\":93101,\"bdy\":[{\"profile\":\"{\\\"userIdHash\\\":\\\"user-1\\\",\\\"nickname\\\":\\\"테스터\\\",\\\"userRoleCode\\\":\\\"common_user\\\"}\",\"msgTypeCode\":1,\"msg\":\"안녕하세요\",\"msgTime\":1720000000000}]}";
var parsedChat = ChatProtocolParser.Parse(chatPayload);
Check(parsedChat.Chats.Count == 1, "채팅 배치 파싱");
Check(parsedChat.Chats.FirstOrDefault()?.Nickname == "테스터", "프로필 파싱");
Check(parsedChat.Chats.FirstOrDefault()?.Message == "안녕하세요", "메시지 파싱");
Check(ChatProtocolParser.Parse("{\"cmd\":0,\"ver\":\"2\"}").IsPing, "PING 파싱");

var cooldownGate = new ChatCooldownGate();
var cooldownMessage = new ChatMessage("cooldown-user", "쿨다운", "common_user", "a", 1);
var cooldownStart = new DateTimeOffset(2026, 7, 26, 12, 0, 0, TimeSpan.FromHours(9));
Check(cooldownGate.TryAccept(cooldownMessage, true, 2, cooldownStart), "쿨다운 첫 채팅 인정");
Check(!cooldownGate.TryAccept(cooldownMessage, true, 2, cooldownStart.AddSeconds(1)), "쿨다운 빠른 채팅 제외");
Check(cooldownGate.TryAccept(cooldownMessage, true, 2, cooldownStart.AddSeconds(2)), "쿨다운 경계 채팅 인정");

var testDirectory = Path.Combine(Path.GetTempPath(), "chzzk-ranker-selftest-" + Guid.NewGuid().ToString("N"));
try
{
    await using (var store = new StatsStore(testDirectory))
    {
        var config = store.GetConfig();
        config.BatchUpdateSeconds = 1;
        config.NextStageDelaySeconds = 1;
        config.BossStages =
        [
            new BossStageConfig
            {
                Id = "test-boss-one",
                Name = "테스트 보스 1",
                MaxHealth = 20,
                DamagePerChat = 10
            },
            new BossStageConfig
            {
                Id = "test-boss-two",
                Name = "테스트 보스 2",
                MaxHealth = 50,
                DamagePerChat = 5
            }
        ];
        store.SaveConfig(config);
        var storeNow = DateTimeOffset.UtcNow;
        store.ResetBoss(storeNow);

        var batch = new[]
        {
            new ChatMessage("one", "첫째", "common_user", "a", 1),
            new ChatMessage("one", "첫째", "common_user", "b", 2),
            new ChatMessage("two", "둘째", "common_user", "c", 3)
        };
        var batchResult = store.ApplyBatch(batch, storeNow);
        var snapshot = batchResult.Snapshot;
        Check(snapshot.TotalMessages == 3, "일별 총 채팅 집계");
        Check(snapshot.ParticipantCount == 2, "참여자 집계");
        Check(snapshot.Rankings[0].Nickname == "첫째" && snapshot.Rankings[0].Count == 2, "순위 정렬");
        Check(snapshot.Boss.IsDefeated, "보스 처치 상태");
        Check(snapshot.Boss.DefeatedBy == "첫째", "배치 내 정확한 처치자");
        Check(batchResult.AppliedBossHits == 2, "처치 후 남은 채팅 피해 미적용");
        Check(snapshot.Boss.LastHitCount == 2, "배치 연합 공격 횟수");
        Check(snapshot.Revision > 0, "통합 상태 리비전");

        var nextStage = store.GetOverlaySnapshot(storeNow.AddSeconds(2));
        Check(nextStage.Boss.Name == "테스트 보스 2", "지연 후 다음 스테이지");
        Check(nextStage.Boss.CurrentHealth == 50 && !nextStage.Boss.IsDefeated, "다음 보스 최대 체력");

        var attackerSummary = store.ApplyBatch(
        [
            new ChatMessage("attacker-a", "알파", "common_user", "a", 10),
            new ChatMessage("attacker-b", "베타", "common_user", "b", 11),
            new ChatMessage("attacker-c", "감마", "common_user", "c", 12),
            new ChatMessage("attacker-d", "델타", "common_user", "d", 13)
        ], storeNow.AddSeconds(3));
        Check(attackerSummary.Snapshot.Boss.LastAttackerNames.SequenceEqual(
                new[] { "알파", "베타" }),
            "보스 공격자 이름은 최대 두 명만 보존");
        Check(attackerSummary.Snapshot.Boss.LastAttackerCount == 4,
            "두 명을 넘는 공격자 인원 요약");

        var tinyPng = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
        var assetPath = Path.Combine(store.BossAssetDirectory, "test.png");
        await File.WriteAllBytesAsync(assetPath, tinyPng);
        var assetManager = new BossAssetManager(store.BossAssetDirectory);
        assetManager.Validate(assetPath);
        var fakeImagePath = Path.Combine(store.BossAssetDirectory, "fake.png");
        await File.WriteAllTextAsync(fakeImagePath, "<html>not an image</html>");
        var fakeImageRejected = false;
        try
        {
            assetManager.Validate(fakeImagePath);
        }
        catch (InvalidOperationException)
        {
            fakeImageRejected = true;
        }
        Check(fakeImageRejected, "확장자만 위장한 보스 이미지 거부");

        await using var overlay = new OverlayServer(
            () => store.GetOverlaySnapshot(),
            store.BossAssetDirectory);
        overlay.Start(18191);
        using var http = new HttpClient();
        var stateJson = await http.GetStringAsync(overlay.BaseUrl + "api/state");
        var overlayHtml = await http.GetStringAsync(overlay.OverlayUrl);
        var rankingOverlayHtml = await http.GetStringAsync(overlay.RankingOverlayUrl);
        var bossOverlayHtml = await http.GetStringAsync(overlay.BossOverlayUrl);
        Check(stateJson.Contains("\"totalMessages\":7", StringComparison.Ordinal), "오버레이 상태 API");
        Check(overlayHtml.Contains("오늘의 채팅 랭킹", StringComparison.Ordinal), "오버레이 HTML");
        Check(overlayHtml.Contains("boss-panel", StringComparison.Ordinal), "보스 오버레이 HTML");
        Check(rankingOverlayHtml.Contains("viewMode", StringComparison.Ordinal),
            "랭킹 전용 오버레이 경로");
        Check(bossOverlayHtml.Contains("viewMode", StringComparison.Ordinal),
            "보스 전용 오버레이 경로");
        Check(bossOverlayHtml.Contains("html[data-view=\"boss\"] .boss-panel", StringComparison.Ordinal) &&
              bossOverlayHtml.Contains("background: transparent", StringComparison.Ordinal),
            "보스 전용 오버레이 투명 배경");
        Check(bossOverlayHtml.Contains("html[data-view=\"boss\"] .ranking-panel", StringComparison.Ordinal),
            "보스 전용 오버레이 최초 로드부터 랭킹 숨김");
        Check(bossOverlayHtml.Contains("viewMode !== 'boss' &&", StringComparison.Ordinal),
            "보스 전용 오버레이 처치/다음 스테이지 문구 숨김");
        Check(bossOverlayHtml.Contains("hasPreviousAttacker", StringComparison.Ordinal),
            "보스 전용 오버레이 재접속 시 마지막 공격자 복원");
        Check(bossOverlayHtml.Contains(
                "boss.defeatedBy || boss.lastAttacker || '누군가'",
                StringComparison.Ordinal),
            "보스 전용 오버레이 실제 처치자 표시");
        var assetResponse = await http.GetAsync(overlay.BaseUrl + "boss-assets/test.png");
        Check(assetResponse.IsSuccessStatusCode &&
              assetResponse.Content.Headers.ContentType?.MediaType == "image/png", "보스 이미지 안전 서빙");
        Check(assetResponse.Headers.TryGetValues("X-Content-Type-Options", out var nosniff) &&
              nosniff.Contains("nosniff"), "보스 이미지 MIME 스니핑 차단");
        var traversalResponse = await http.GetAsync(overlay.BaseUrl + "boss-assets/%2e%2e%2fchat-stats.json");
        Check(!traversalResponse.IsSuccessStatusCode, "보스 이미지 경로 탐색 차단");

        var batchDirectory = Path.Combine(testDirectory, "batch-processor");
        await using var batchStore = new StatsStore(batchDirectory);
        var batchConfig = batchStore.GetConfig();
        batchConfig.BossEnabled = false;
        batchConfig.SpamProtectionEnabled = true;
        batchConfig.SpamCooldownSeconds = 2;
        batchConfig.BatchUpdateSeconds = 60;
        batchStore.SaveConfig(batchConfig);

        await using (var processor = new ChatBatchProcessor(batchStore))
        {
            Check(processor.Enqueue(
                    new ChatMessage("batch-one", "배치 1", "common_user", "a", 1),
                    storeNow) == ChatQueueResult.Accepted,
                "배치 첫 채팅 대기열 추가");
            Check(processor.Enqueue(
                    new ChatMessage("batch-one", "배치 1", "common_user", "b", 2),
                    storeNow.AddSeconds(1)) == ChatQueueResult.RejectedByCooldown,
                "배치 도배 채팅 제외");
            Check(processor.Enqueue(
                    new ChatMessage("batch-two", "배치 2", "common_user", "c", 3),
                    storeNow.AddSeconds(1)) == ChatQueueResult.Accepted,
                "배치 다른 사용자 채팅 추가");

            var reconfigured = await processor.FlushThenReconfigureAsync(() =>
            {
                var enabledConfig = batchStore.GetConfig();
                enabledConfig.BossEnabled = true;
                batchStore.SaveConfig(enabledConfig);
            });
            Check(reconfigured?.Snapshot.TotalMessages == 2, "설정 변경 전 대기 채팅 우선 반영");
            Check(reconfigured?.Snapshot.Boss.CurrentHealth == reconfigured?.Snapshot.Boss.MaxHealth,
                "보스 OFF 중 받은 채팅은 활성화 후 소급 피해 없음");

            Check(processor.Enqueue(
                    new ChatMessage("batch-three", "배치 3", "common_user", "d", 4),
                    storeNow.AddSeconds(3)) == ChatQueueResult.Accepted,
                "보스 활성화 후 채팅 추가");
            var enabledBatch = await processor.FlushAsync(storeNow.AddSeconds(3));
            Check(enabledBatch?.Snapshot.Boss.CurrentHealth ==
                  enabledBatch?.Snapshot.Boss.MaxHealth - enabledBatch?.Snapshot.Boss.DamagePerChat,
                "활성화 이후 채팅만 보스 피해 반영");

            await processor.FlushThenReconfigureAsync(() =>
            {
                var healthConfig = batchStore.GetConfig();
                healthConfig.BossStages[0].MaxHealth = 200;
                batchStore.SaveConfig(healthConfig);
            });
            Check(batchStore.GetOverlaySnapshot(storeNow.AddSeconds(3)).Boss.CurrentHealth == 190,
                "최대 체력 변경 시 현재 체력 비율 보존");

            Check(processor.Enqueue(
                    new ChatMessage("batch-four", "배치 4", "common_user", "e", 5),
                    storeNow.AddSeconds(4)) == ChatQueueResult.Accepted,
                "종료 전 마지막 대기 채팅 추가");
        }

        var flushedSnapshot = batchStore.GetTodaySnapshot(storeNow);
        Check(flushedSnapshot.TotalMessages == 4, "종료 시 대기 채팅 최종 반영");

        var midnightDirectory = Path.Combine(testDirectory, "midnight");
        await using var midnightStore = new StatsStore(midnightDirectory);
        var midnightConfig = midnightStore.GetConfig();
        midnightConfig.BossEnabled = false;
        midnightConfig.BatchUpdateSeconds = 60;
        midnightStore.SaveConfig(midnightConfig);
        var beforeMidnight = new DateTimeOffset(
            2026, 7, 26, 23, 59, 59, TimeSpan.FromHours(9)).AddMilliseconds(800);
        var afterMidnight = beforeMidnight.AddSeconds(1);
        await using (var midnightProcessor = new ChatBatchProcessor(midnightStore))
        {
            midnightProcessor.Enqueue(
                new ChatMessage("midnight", "자정", "common_user", "자정 전", 6),
                beforeMidnight);
            await midnightProcessor.FlushAsync(afterMidnight);
        }

        Check(midnightStore.GetTodaySnapshot(beforeMidnight).TotalMessages == 1,
            "자정 전 수신 채팅은 이전 날짜에 집계");
        Check(midnightStore.GetTodaySnapshot(afterMidnight).TotalMessages == 0,
            "배치 반영 시각으로 다음 날짜에 잘못 넘어가지 않음");

        var intervalDirectory = Path.Combine(testDirectory, "interval-change");
        await using var intervalStore = new StatsStore(intervalDirectory);
        var intervalConfig = intervalStore.GetConfig();
        intervalConfig.BossEnabled = false;
        intervalConfig.BatchUpdateSeconds = 60;
        intervalStore.SaveConfig(intervalConfig);
        await using (var intervalProcessor = new ChatBatchProcessor(intervalStore))
        {
            var applied = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            intervalProcessor.BatchApplied += (_, _) => applied.TrySetResult(true);
            await Task.Delay(50);
            await intervalProcessor.FlushThenReconfigureAsync(() =>
            {
                var fasterConfig = intervalStore.GetConfig();
                fasterConfig.BatchUpdateSeconds = 1;
                intervalStore.SaveConfig(fasterConfig);
            });
            intervalProcessor.Enqueue(
                new ChatMessage("interval", "주기", "common_user", "빠른 반영", 8),
                DateTimeOffset.UtcNow);
            var completed = await Task.WhenAny(applied.Task, Task.Delay(TimeSpan.FromSeconds(3)));
            Check(completed == applied.Task && applied.Task.Result,
                "설정한 새 배치 주기를 현재 대기부터 즉시 적용");
        }

        var pauseDirectory = Path.Combine(testDirectory, "boss-pause");
        await using var pauseStore = new StatsStore(pauseDirectory);
        var pauseConfig = pauseStore.GetConfig();
        pauseConfig.NextStageDelaySeconds = 1;
        pauseConfig.HitAnimationMilliseconds = 5_000;
        pauseConfig.BossStages =
        [
            new BossStageConfig
            {
                Id = "pause-one",
                Name = "일시정지 보스",
                MaxHealth = 10,
                DamagePerChat = 10
            },
            new BossStageConfig
            {
                Id = "pause-two",
                Name = "다음 보스",
                MaxHealth = 20,
                DamagePerChat = 10
            }
        ];
        pauseStore.SaveConfig(pauseConfig);
        var pauseNow = DateTimeOffset.UtcNow;
        pauseStore.ResetBoss(pauseNow);
        pauseStore.ApplyBatch(
            [new ChatMessage("killer", "처치자", "common_user", "공격", 7)],
            pauseNow);
        Check(pauseStore.GetOverlaySnapshot(pauseNow.AddSeconds(2)).Boss.IsDefeated,
            "피격 모션이 끝나기 전 다음 스테이지로 넘어가지 않음");

        pauseConfig = pauseStore.GetConfig();
        pauseConfig.BossEnabled = false;
        pauseStore.SaveConfig(pauseConfig);
        Check(pauseStore.GetOverlaySnapshot(pauseNow.AddMinutes(1)).Boss.StageId == "pause-one",
            "보스 기능 OFF 동안 다음 스테이지 대기 일시정지");

        pauseConfig.BossEnabled = true;
        pauseStore.SaveConfig(pauseConfig);
        Check(pauseStore.GetOverlaySnapshot(DateTimeOffset.UtcNow.AddSeconds(7)).Boss.StageId == "pause-two",
            "보스 기능 재활성화 후 남은 대기시간 이어서 진행");

        var saveRaceDirectory = Path.Combine(testDirectory, "save-race");
        await using (var saveRaceStore = new StatsStore(saveRaceDirectory))
        {
            for (var index = 0; index < 40; index++)
            {
                var rapidlyChangingConfig = saveRaceStore.GetConfig();
                rapidlyChangingConfig.SpamCooldownSeconds = index;
                saveRaceStore.SaveConfig(rapidlyChangingConfig);
            }
        }

        await using (var reopenedStore = new StatsStore(saveRaceDirectory))
        {
            Check(Math.Abs(reopenedStore.GetConfig().SpamCooldownSeconds - 39) < 0.001,
                "연속 설정 저장과 종료가 겹쳐도 마지막 값 보존");
        }

        var disposeRaceDirectory = Path.Combine(testDirectory, "dispose-race");
        await using var disposeRaceStore = new StatsStore(disposeRaceDirectory);
        var disposeRaceConfig = disposeRaceStore.GetConfig();
        disposeRaceConfig.BossEnabled = false;
        disposeRaceConfig.SpamProtectionEnabled = false;
        disposeRaceConfig.BatchUpdateSeconds = 60;
        disposeRaceStore.SaveConfig(disposeRaceConfig);
        var disposeRaceProcessor = new ChatBatchProcessor(disposeRaceStore);
        var acceptedDuringRace = 0;
        var producer = Task.Run(() =>
        {
            for (var index = 0; index < 5_000; index++)
            {
                try
                {
                    if (disposeRaceProcessor.Enqueue(
                            new ChatMessage($"race-{index}", $"경합 {index}", "common_user", "x", index)) ==
                        ChatQueueResult.Accepted)
                    {
                        Interlocked.Increment(ref acceptedDuringRace);
                    }
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
            }
        });
        await Task.Delay(1);
        await disposeRaceProcessor.DisposeAsync();
        await producer;
        Check(disposeRaceStore.GetTodaySnapshot().TotalMessages == acceptedDuringRace,
            "종료와 채팅 수신이 겹쳐도 Accepted 채팅 누락 없음");
    }
}
finally
{
    if (Directory.Exists(testDirectory) &&
        Path.GetFileName(testDirectory).StartsWith("chzzk-ranker-selftest-", StringComparison.Ordinal))
    {
        Directory.Delete(testDirectory, true);
    }
}

var liveIndex = Array.IndexOf(args, "--live");
if (liveIndex >= 0 && liveIndex + 1 < args.Length)
{
    var connected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    var liveChatCount = 0;
    await using var liveClient = new ChzzkChatClient();
    liveClient.StatusChanged += (_, status) =>
    {
        Console.WriteLine($"LIVE PROBE: {status.Summary} - {status.Detail}");
        if (status.State == ConnectionState.Connected)
        {
            connected.TrySetResult(true);
        }
    };
    liveClient.ChatReceived += (_, chat) =>
    {
        Interlocked.Increment(ref liveChatCount);
        Console.WriteLine($"CHAT: {chat.Nickname}: {chat.Message}");
    };

    await liveClient.StartAsync(args[liveIndex + 1]);
    try
    {
        await connected.Task.WaitAsync(TimeSpan.FromSeconds(20));
        await Task.Delay(TimeSpan.FromSeconds(3));
        Check(liveChatCount > 0, "실시간 채팅 수신");
    }
    catch (TimeoutException)
    {
        failures.Add("실시간 채팅 서버 연결");
    }
    finally
    {
        await liveClient.StopAsync();
    }
}

if (failures.Count > 0)
{
    Console.Error.WriteLine("SELF TEST FAILED");
    foreach (var failure in failures)
    {
        Console.Error.WriteLine("- " + failure);
    }

    return 1;
}

Console.WriteLine("SELF TEST PASSED");
return 0;

void Check(bool condition, string name)
{
    if (!condition)
    {
        failures.Add(name);
    }
}
