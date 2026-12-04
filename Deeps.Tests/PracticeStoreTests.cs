using System.Net;
using Deeps.Models;
using Deeps.Services;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Deeps.Tests;

public class PracticeStoreTests
{
    [Fact]
    public async Task GameProgress_IsRestoredFromLocalStorage()
    {
        var js = new InMemoryJsRuntime();
        using var http = new HttpClient(new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))));
        var configuration = CreateConfiguration();
        var auth = new SupabaseAuthService(http, js, configuration);
        var store = new PracticeStore(js, new SupabaseDataService(http, auth, configuration));

        await store.InitAsync();
        var game = await store.AddGameAsync("Bookworm Adventures");
        var category = await store.AddCategoryAsync(game, "Any%");
        await store.AddSegmentAsync(category, "Chapter 1");
        var segment = Assert.Single(category.Segments);
        await store.SaveRunAsync(category, new Run
        {
            Completed = true,
            Splits = new()
            {
                new() { SegmentId = segment.Id, Duration = TimeSpan.FromSeconds(42) }
            }
        });

        var restored = new PracticeStore(js, new SupabaseDataService(http, auth, configuration));
        await restored.InitAsync();

        var restoredGame = Assert.Single(restored.Games.Where(item => item.Id == game.Id));
        var restoredCategory = Assert.Single(restoredGame.Categories);
        var restoredRun = Assert.Single(restoredCategory.Runs);
        Assert.Equal("Bookworm Adventures", restoredGame.Name);
        Assert.Equal("Any%", restoredCategory.Name);
        Assert.Equal("Chapter 1", Assert.Single(restoredCategory.Segments).Name);
        Assert.Equal(TimeSpan.FromSeconds(42), Assert.Single(restoredRun.Splits).Duration);
    }

    private static IConfiguration CreateConfiguration() =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Supabase:Url"] = "https://example.supabase.co",
            ["Supabase:AnonKey"] = "test-anon-key"
        }).Build();
}
