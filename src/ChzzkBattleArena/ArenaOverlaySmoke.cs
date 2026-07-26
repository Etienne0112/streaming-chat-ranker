using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using ChzzkBattleArena.Core;
using ChzzkBattleArena.Core.Models;

namespace ChzzkBattleArena;

internal static class ArenaOverlaySmoke
{
    public static async Task RunAsync(string dataDirectory)
    {
        var assetDirectory = Path.Combine(dataDirectory, "assets");
        Directory.CreateDirectory(assetDirectory);
        JsonElement? submittedResult = null;
        JsonElement? submittedProgress = null;
        var progressTracker = new ArenaOverlayProgressTracker();
        var progressNow = new DateTimeOffset(2026, 7, 26, 12, 0, 0, TimeSpan.Zero);
        await using var server = new ArenaOverlayServer(
            () => new
            {
                revision = 1,
                phase = "running",
                battleId = "smoke-battle",
                mode = "ffa",
                teamCount = 0,
                seed = 1234,
                reserve = new { x = 1620, y = 780, width = 300, height = 300 },
                config = new
                {
                    canvasWidth = 1920,
                    canvasHeight = 1080,
                    maxHealth = 100,
                    damageMin = 5,
                    damageMax = 10,
                    moveSpeed = 140,
                    gravity = 1900,
                    fighterWidth = 48,
                    fighterHeight = 64,
                    platformCount = 4,
                    platformWidth = 280,
                    platformHeight = 32,
                    chatMaxLength = 24,
                    avatarUrl = string.Empty,
                    tileUrl = string.Empty,
                    backgroundUrl = string.Empty
                },
                participants = new[]
                {
                    new
                    {
                        id = "smoke-a",
                        nickname = "테스트A",
                        team = string.Empty,
                        teamColor = string.Empty,
                        lastChat = "준비!",
                        equipment = Array.Empty<object>()
                    },
                    new
                    {
                        id = "smoke-b",
                        nickname = "테스트B",
                        team = string.Empty,
                        teamColor = string.Empty,
                        lastChat = "가자!",
                        equipment = Array.Empty<object>()
                    }
                },
                chatEvents = Array.Empty<object>()
            },
            payload =>
            {
                submittedResult = payload;
                return new { ok = true };
            },
            payload =>
            {
                var progress = ArenaOverlayProgress.Parse(payload);
                var receipt = progressTracker.Accept(
                    progress,
                    "smoke-battle",
                    progressNow);
                submittedProgress = payload;
                return new
                {
                    ok = true,
                    advanced = receipt.Advanced
                };
            },
            assetDirectory);
        server.Start(17992);

        using var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        var overlayHtml = await httpClient.GetStringAsync(server.OverlayUrl);
        if (!overlayHtml.Contains("<canvas", StringComparison.OrdinalIgnoreCase) ||
            !overlayHtml.Contains("/api/result", StringComparison.Ordinal) ||
            !overlayHtml.Contains("/api/progress", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("아레나 오버레이 HTML 스모크 검증에 실패했습니다.");
        }

        using var state = await httpClient.GetFromJsonAsync<JsonDocument>(server.BaseUrl + "api/state")
                          ?? throw new InvalidOperationException("아레나 상태 API 응답이 없습니다.");
        if (state.RootElement.GetProperty("battleId").GetString() != "smoke-battle")
        {
            throw new InvalidOperationException("아레나 상태 API 전투 ID가 일치하지 않습니다.");
        }

        using var resultResponse = await httpClient.PostAsJsonAsync(server.BaseUrl + "api/result", new
        {
            battleId = "smoke-battle",
            winnerUserId = "smoke-a"
        });
        if (!resultResponse.IsSuccessStatusCode)
        {
            var errorBody = await resultResponse.Content.ReadAsStringAsync();
            throw new InvalidOperationException(
                $"아레나 결과 API가 {(int)resultResponse.StatusCode}을 반환했습니다: {errorBody}");
        }
        if (submittedResult is null ||
            submittedResult.Value.GetProperty("winnerUserId").GetString() != "smoke-a")
        {
            throw new InvalidOperationException("아레나 결과 API 스모크 검증에 실패했습니다.");
        }

        using var progressResponse = await httpClient.PostAsJsonAsync(server.BaseUrl + "api/progress", new
        {
            battleId = "smoke-battle",
            tick = 10
        });
        if (!progressResponse.IsSuccessStatusCode ||
            submittedProgress is null ||
            submittedProgress.Value.GetProperty("tick").GetInt64() != 10)
        {
            throw new InvalidOperationException("아레나 진행 하트비트 API 스모크 검증에 실패했습니다.");
        }

        progressNow = progressNow.AddSeconds(20);
        var duplicateReceipt = progressTracker.Accept(
            new ArenaOverlayProgress("smoke-battle", 10),
            "smoke-battle",
            progressNow);
        if (duplicateReceipt.Advanced ||
            progressTracker.HasAdvancedRecently(
                "smoke-battle",
                progressNow,
                TimeSpan.FromSeconds(12)))
        {
            throw new InvalidOperationException("중복 진행 틱이 감시 유예 시간을 갱신했습니다.");
        }

        var advancedAt = progressNow.AddSeconds(1);
        var advancedReceipt = progressTracker.Accept(
            new ArenaOverlayProgress("smoke-battle", 11),
            "smoke-battle",
            advancedAt);
        if (!advancedReceipt.Advanced ||
            !progressTracker.HasAdvancedRecently(
                "smoke-battle",
                advancedAt.AddSeconds(11),
                TimeSpan.FromSeconds(12)) ||
            progressTracker.HasAdvancedRecently(
                "smoke-battle",
                advancedAt.AddSeconds(13),
                TimeSpan.FromSeconds(12)))
        {
            throw new InvalidOperationException("진행 틱 기반 감시 유예 시간이 올바르지 않습니다.");
        }

        using var invalidProgressResponse = await httpClient.PostAsJsonAsync(
            server.BaseUrl + "api/progress",
            new
            {
                battleId = "smoke-battle",
                tick = -1
            });
        if ((int)invalidProgressResponse.StatusCode != 400)
        {
            throw new InvalidOperationException("잘못된 진행 하트비트가 거부되지 않았습니다.");
        }

        using var staleProgressResponse = await httpClient.PostAsJsonAsync(
            server.BaseUrl + "api/progress",
            new
            {
                battleId = "another-battle",
                tick = 12
            });
        if ((int)staleProgressResponse.StatusCode != 409)
        {
            throw new InvalidOperationException("다른 전투의 진행 하트비트가 거부되지 않았습니다.");
        }

        progressTracker.Reset();
        if (progressTracker.HasAdvancedRecently(
                "smoke-battle",
                advancedAt,
                TimeSpan.FromSeconds(12)))
        {
            throw new InvalidOperationException("전투 변경 시 진행 하트비트 상태가 초기화되지 않았습니다.");
        }

        using var teamPayload = JsonDocument.Parse(
            """
            {
              "battleId": "smoke-team",
              "winnerUserIds": ["smoke-a", "smoke-b"],
              "winnerTeam": "team-1",
              "winnerUserId": null,
              "winningTeamId": "team-1"
            }
            """);
        var teamSubmission = MainWindow.ParseOverlayResult(teamPayload.RootElement);
        if (teamSubmission.WinnerUserId is not null ||
            teamSubmission.WinningTeamId != "team-1")
        {
            throw new InvalidOperationException("팀전 결과 브리지 스모크 검증에 실패했습니다.");
        }

        VerifyWatchdogSubmissions(dataDirectory);

        var health = await httpClient.GetStringAsync(server.BaseUrl + "health");
        if (!string.Equals(health, "ok", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("아레나 로컬 서버 상태 확인에 실패했습니다.");
        }
    }

    private static void VerifyWatchdogSubmissions(string dataDirectory)
    {
        var store = new ArenaStore(Path.Combine(dataDirectory, "watchdog"));
        store.StartCollection();
        store.HandleChat(new ArenaChatInput("watchdog-a", "감시A", "참가", DateTimeOffset.UtcNow));
        store.HandleChat(new ArenaChatInput("watchdog-b", "감시B", "참가", DateTimeOffset.UtcNow));
        store.StopCollection();
        var freeForAll = store.StartBattle(new BattleStartRequest(
            BattleMode.FreeForAll,
            Seed: 7301));
        var firstFreeForAllResult = MainWindow.BuildWatchdogSubmission(freeForAll);
        var secondFreeForAllResult = MainWindow.BuildWatchdogSubmission(freeForAll);
        if (firstFreeForAllResult != secondFreeForAllResult ||
            firstFreeForAllResult.WinningTeamId is not null ||
            !freeForAll.Fighters.Any(fighter =>
                string.Equals(
                    fighter.UserId,
                    firstFreeForAllResult.WinnerUserId,
                    StringComparison.Ordinal)))
        {
            throw new InvalidOperationException("FFA 자동 종료 승자 선택이 결정론적이지 않습니다.");
        }

        store.ResetSession(allowRunning: true);
        store.StartCollection();
        store.HandleChat(new ArenaChatInput("watchdog-a", "감시A", "참가", DateTimeOffset.UtcNow));
        store.HandleChat(new ArenaChatInput("watchdog-b", "감시B", "참가", DateTimeOffset.UtcNow));
        store.HandleChat(new ArenaChatInput("watchdog-c", "감시C", "참가", DateTimeOffset.UtcNow));
        store.StopCollection();
        var teamBattle = store.StartBattle(new BattleStartRequest(
            BattleMode.Teams,
            TeamCount: 2,
            Seed: 7301));
        var firstTeamResult = MainWindow.BuildWatchdogSubmission(teamBattle);
        var secondTeamResult = MainWindow.BuildWatchdogSubmission(teamBattle);
        if (firstTeamResult != secondTeamResult ||
            firstTeamResult.WinnerUserId is not null ||
            !teamBattle.Teams.Any(team =>
                string.Equals(
                    team.TeamId,
                    firstTeamResult.WinningTeamId,
                    StringComparison.Ordinal)))
        {
            throw new InvalidOperationException("팀전 자동 종료 승리 팀 선택이 결정론적이지 않습니다.");
        }

        MainWindow.ValidateRunningResetTarget(store.GetSnapshot(), teamBattle.BattleId);
        store.SubmitResult(firstTeamResult);
        var completedBattleResetRejected = false;
        try
        {
            MainWindow.ValidateRunningResetTarget(store.GetSnapshot(), teamBattle.BattleId);
        }
        catch (InvalidOperationException)
        {
            completedBattleResetRejected = true;
        }
        if (!completedBattleResetRejected)
        {
            throw new InvalidOperationException(
                "결과 확정과 겹친 로비 초기화가 보상 상태를 덮어쓸 수 있습니다.");
        }
    }
}
