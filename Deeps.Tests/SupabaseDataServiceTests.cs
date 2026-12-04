using System.Net;
using System.Text.Json;
using Deeps.Models;
using Deeps.Services;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Deeps.Tests;

public class SupabaseDataServiceTests
{
    [Fact]
    public async Task ProgressSync_PreservesRepeatedSplitsAndTheirOrder()
    {
        var gameId = Guid.NewGuid();
        var categoryId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var segmentId = Guid.NewGuid();
        string? submittedProgress = null;
        var js = new InMemoryJsRuntime();
        var handler = new StubHttpMessageHandler(async (request, cancellationToken) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/auth/v1/token", StringComparison.Ordinal))
            {
                return StubHttpMessageHandler.JsonResponse(
                    """{"access_token":"access-token","refresh_token":"refresh-token","expires_in":3600,"user":{"id":"d4bb07ea-4fc6-4b9e-9302-fb98205e30d6","email":"runner@example.com"}}""");
            }

            if (path.EndsWith("/rest/v1/rpc/replace_user_progress", StringComparison.Ordinal))
            {
                submittedProgress = await request.Content!.ReadAsStringAsync(cancellationToken);
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            var json = path switch
            {
                var p when p.EndsWith("/rest/v1/games", StringComparison.Ordinal) =>
                    $$"""[{"id":"{{gameId}}","name":"Bookworm Adventures","sort_order":0}]""",
                var p when p.EndsWith("/rest/v1/categories", StringComparison.Ordinal) =>
                    $$"""[{"id":"{{categoryId}}","game_id":"{{gameId}}","name":"Any%","goal_time_ms":null,"attempt_count":1,"sort_order":0}]""",
                var p when p.EndsWith("/rest/v1/segments", StringComparison.Ordinal) =>
                    $$"""[{"id":"{{segmentId}}","category_id":"{{categoryId}}","parent_id":null,"name":"Chapter 1","icon_emoji":null,"notes":"","sort_order":0,"goal_time_ms":null}]""",
                var p when p.EndsWith("/rest/v1/runs", StringComparison.Ordinal) =>
                    $$"""[{"id":"{{runId}}","category_id":"{{categoryId}}","started_at":"2026-12-05T00:00:00Z","completed":false,"reset_at_segment_index":0,"notes":"","timing_method":"real_time"}]""",
                var p when p.EndsWith("/rest/v1/run_splits", StringComparison.Ordinal) =>
                    $$"""[{"category_id":"{{categoryId}}","run_id":"{{runId}}","segment_id":"{{segmentId}}","duration_ms":2000,"is_gold":false,"sort_order":1},{"category_id":"{{categoryId}}","run_id":"{{runId}}","segment_id":"{{segmentId}}","duration_ms":1000,"is_gold":true,"sort_order":0}]""",
                var p when p.EndsWith("/rest/v1/run_mistakes", StringComparison.Ordinal) => "[]",
                var p when p.EndsWith("/rest/v1/strategies", StringComparison.Ordinal) => "[]",
                _ => throw new InvalidOperationException($"Unexpected request: {request.RequestUri}")
            };
            return StubHttpMessageHandler.JsonResponse(json);
        });

        using var http = new HttpClient(handler);
        var configuration = CreateConfiguration();
        var auth = new SupabaseAuthService(http, js, configuration);
        await auth.SignInAsync("runner@example.com", "example-password");
        var service = new SupabaseDataService(http, auth, configuration);

        var game = new Game
        {
            Id = gameId,
            Name = "Bookworm Adventures",
            Categories =
            {
                new Category
                {
                    Id = categoryId,
                    Name = "Any%",
                    Segments = { new Segment { Id = segmentId, Name = "Chapter 1", Order = 0 } },
                    Runs =
                    {
                        new Run
                        {
                            Id = runId,
                            Splits =
                            {
                                new SplitTime { SegmentId = segmentId, Duration = TimeSpan.FromSeconds(1) },
                                new SplitTime { SegmentId = segmentId, Duration = TimeSpan.FromSeconds(2) }
                            }
                        }
                    }
                }
            }
        };

        await service.ReplaceGamesAsync(new[] { game });
        Assert.NotNull(submittedProgress);
        using (var document = JsonDocument.Parse(submittedProgress!))
        {
            var cloudSplits = document.RootElement
                .GetProperty("p_games")[0]
                .GetProperty("categories")[0]
                .GetProperty("runs")[0]
                .GetProperty("splits");
            Assert.Equal(2, cloudSplits.GetArrayLength());
            Assert.Equal(0, cloudSplits[0].GetProperty("sortOrder").GetInt32());
            Assert.Equal(1, cloudSplits[1].GetProperty("sortOrder").GetInt32());
            Assert.Equal(segmentId, cloudSplits[0].GetProperty("segmentId").GetGuid());
            Assert.Equal(segmentId, cloudSplits[1].GetProperty("segmentId").GetGuid());
        }

        var loaded = await service.LoadGamesAsync();
        var loadedSplits = Assert.Single(Assert.Single(Assert.Single(loaded).Categories).Runs).Splits;
        Assert.Equal(2, loadedSplits.Count);
        Assert.Equal(TimeSpan.FromSeconds(1), loadedSplits[0].Duration);
        Assert.Equal(TimeSpan.FromSeconds(2), loadedSplits[1].Duration);
    }

    [Fact]
    public async Task AccessToken_IsRefreshedWhenNearExpiration()
    {
        var refreshCalled = false;
        var js = new InMemoryJsRuntime();
        var handler = new StubHttpMessageHandler((request, _) =>
        {
            if (request.RequestUri!.Query.Contains("grant_type=password", StringComparison.Ordinal))
            {
                return Task.FromResult(StubHttpMessageHandler.JsonResponse(
                    """{"access_token":"expired-token","refresh_token":"refresh-token","expires_in":0,"user":{"id":"d4bb07ea-4fc6-4b9e-9302-fb98205e30d6","email":"runner@example.com"}}"""));
            }

            if (request.RequestUri.Query.Contains("grant_type=refresh_token", StringComparison.Ordinal))
            {
                refreshCalled = true;
                return Task.FromResult(StubHttpMessageHandler.JsonResponse(
                    """{"access_token":"fresh-token","refresh_token":"next-refresh-token","expires_in":3600,"user":{"id":"d4bb07ea-4fc6-4b9e-9302-fb98205e30d6","email":"runner@example.com"}}"""));
            }

            throw new InvalidOperationException($"Unexpected request: {request.RequestUri}");
        });

        using var http = new HttpClient(handler);
        var auth = new SupabaseAuthService(http, js, CreateConfiguration());
        await auth.SignInAsync("runner@example.com", "example-password");

        var token = await auth.GetValidAccessTokenAsync();

        Assert.True(refreshCalled);
        Assert.Equal("fresh-token", token);
    }

    private static IConfiguration CreateConfiguration() =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Supabase:Url"] = "https://example.supabase.co",
            ["Supabase:AnonKey"] = "test-anon-key"
        }).Build();
}
