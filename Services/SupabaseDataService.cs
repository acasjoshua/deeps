using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Deeps.Models;

namespace Deeps.Services;

public sealed class SupabaseDataService
{
    private const string AvatarBucket = "avatars";
    private static readonly JsonSerializerOptions RequestJsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly JsonSerializerOptions ResponseJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _http;
    private readonly SupabaseAuthService _auth;
    private readonly string _projectUrl;
    private readonly string _anonKey;

    public ProfileData? CachedProfile { get; private set; }
    public event Action? ProfileChanged;

    public SupabaseDataService(
        HttpClient http,
        SupabaseAuthService auth,
        IConfiguration configuration)
    {
        _http = http;
        _auth = auth;
        _projectUrl = configuration["Supabase:Url"]?.Trim().TrimEnd('/') ?? "";
        _anonKey = configuration["Supabase:AnonKey"]?.Trim() ?? "";
        _auth.Changed += OnAuthChanged;
    }

    private void OnAuthChanged()
    {
        if (!_auth.IsAuthenticated)
        {
            CachedProfile = null;
            ProfileChanged?.Invoke();
        }
    }

    public async Task<List<Game>> MergeAndSyncAsync(IEnumerable<Game> localGames)
    {
        var remoteGames = await LoadGamesAsync();
        var merged = remoteGames.ToDictionary(game => game.Id);
        foreach (var localGame in localGames)
            merged[localGame.Id] = localGame;

        var result = merged.Values.ToList();
        await ReplaceGamesAsync(result);
        return result;
    }

    public string? CurrentUserId => _auth.UserId;

    public async Task ReplaceGamesAsync(IReadOnlyCollection<Game> games)
    {
        await SendAsync(
            HttpMethod.Post,
            "rest/v1/rpc/replace_user_progress",
            new { p_games = games.Select((game, index) => ToCloudGame(game, index)).ToList() });
    }

    public async Task<List<Game>> LoadGamesAsync()
    {
        var gameRows = await GetRowsAsync<GameRow>("games?select=id,name,sort_order&order=sort_order.asc");
        var categoryRows = await GetRowsAsync<CategoryRow>(
            "categories?select=id,game_id,name,goal_time_ms,attempt_count,sort_order&order=sort_order.asc");
        var segmentRows = await GetRowsAsync<SegmentRow>(
            "segments?select=id,category_id,parent_id,name,icon_emoji,notes,sort_order,goal_time_ms&order=sort_order.asc");
        var runRows = await GetRowsAsync<RunRow>(
            "runs?select=id,category_id,started_at,completed,reset_at_segment_index,notes,timing_method&order=started_at.asc");
        var splitRows = await GetRowsAsync<SplitRow>(
            "run_splits?select=category_id,run_id,segment_id,duration_ms,is_gold,sort_order&order=sort_order.asc");
        var mistakeRows = await GetRowsAsync<MistakeRow>(
            "run_mistakes?select=category_id,run_id,segment_id,note,category,tags,seconds_lost,sort_order&order=sort_order.asc");
        var strategyRows = await GetRowsAsync<StrategyRow>(
            "strategies?select=id,category_id,segment_id,title,notes,is_active,sort_order&order=sort_order.asc");

        var categoriesByGame = categoryRows.GroupBy(row => row.GameId)
            .ToDictionary(group => group.Key, group => group.ToList());
        var segmentsByCategory = segmentRows.GroupBy(row => row.CategoryId)
            .ToDictionary(group => group.Key, group => group.ToList());
        var runsByCategory = runRows.GroupBy(row => row.CategoryId)
            .ToDictionary(group => group.Key, group => group.ToList());

        return gameRows.Select(game => new Game
        {
            Id = game.Id,
            Name = game.Name,
            Categories = categoriesByGame.GetValueOrDefault(game.Id, new List<CategoryRow>())
                .Select(category => new Category
                {
                    Id = category.Id,
                    GameId = game.Id,
                    Name = category.Name,
                    GoalTime = FromMilliseconds(category.GoalTimeMs),
                    AttemptCount = category.AttemptCount,
                    Segments = segmentsByCategory.GetValueOrDefault(category.Id, new List<SegmentRow>())
                        .Select(segment => new Segment
                        {
                            Id = segment.Id,
                            Name = segment.Name,
                            IconEmoji = segment.IconEmoji,
                            Notes = segment.Notes,
                            Order = segment.SortOrder,
                            ParentId = segment.ParentId,
                            GoalTime = FromMilliseconds(segment.GoalTimeMs)
                        }).ToList(),
                    Runs = runsByCategory.GetValueOrDefault(category.Id, new List<RunRow>())
                        .Select(run => new Run
                        {
                            Id = run.Id,
                            StartedAt = run.StartedAt.UtcDateTime,
                            Completed = run.Completed,
                            ResetAtSegmentIndex = run.ResetAtSegmentIndex,
                            Notes = run.Notes,
                            TimingMethod = run.TimingMethod == "game_time"
                                ? TimingMethod.GameTime
                                : TimingMethod.RealTime,
                            Splits = splitRows.Where(split => split.RunId == run.Id).OrderBy(split => split.SortOrder)
                                .Select(split => new SplitTime
                                {
                                    SegmentId = split.SegmentId,
                                    Duration = TimeSpan.FromMilliseconds(split.DurationMs),
                                    IsGold = split.IsGold
                                }).ToList(),
                            Mistakes = mistakeRows.Where(mistake => mistake.RunId == run.Id).OrderBy(mistake => mistake.SortOrder)
                                .Select(mistake => new Mistake
                                {
                                    SegmentId = mistake.SegmentId,
                                    Note = mistake.Note,
                                    Category = mistake.Category,
                                    Tags = mistake.Tags,
                                    SecondsLost = mistake.SecondsLost
                                }).ToList()
                        }).ToList(),
                    Strategies = strategyRows.Where(strategy => strategy.CategoryId == category.Id).OrderBy(strategy => strategy.SortOrder)
                        .Select(strategy => new Strategy
                        {
                            Id = strategy.Id,
                            SegmentId = strategy.SegmentId,
                            Title = strategy.Title,
                            Notes = strategy.Notes,
                            IsActive = strategy.IsActive
                        }).ToList()
                }).ToList()
        }).ToList();
    }

    public async Task<ProfileData> LoadProfileAsync()
    {
        var userId = RequireUserId();
        var profiles = await GetRowsAsync<ProfileRow>(
            $"profiles?select=display_name,avatar_path&id=eq.{Uri.EscapeDataString(userId)}");
        var profile = profiles.FirstOrDefault();
        var result = new ProfileData
        {
            DisplayName = profile?.DisplayName ?? "",
            AvatarPath = profile?.AvatarPath,
            AvatarUrl = profile?.AvatarPath is null ? null : BuildAvatarUrl(profile.AvatarPath)
        };
        CachedProfile = result;
        ProfileChanged?.Invoke();
        return result;
    }

    public async Task UpdateDisplayNameAsync(string displayName)
    {
        var userId = RequireUserId();
        await SendAsync(
            new HttpMethod("PATCH"),
            $"rest/v1/profiles?id=eq.{Uri.EscapeDataString(userId)}",
            new { display_name = displayName });
        CachedProfile = new ProfileData
        {
            DisplayName = displayName,
            AvatarPath = CachedProfile?.AvatarPath,
            AvatarUrl = CachedProfile?.AvatarUrl
        };
        ProfileChanged?.Invoke();
    }

    public async Task<ProfileData> UploadAvatarAsync(byte[] image, string contentType, string extension)
    {
        var userId = RequireUserId();
        var path = $"{userId}/{Guid.NewGuid():N}.{extension}";
        using var content = new ByteArrayContent(image);
        content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        await SendAsync(
            HttpMethod.Post,
            $"storage/v1/object/{AvatarBucket}/{Uri.EscapeDataString(userId)}/{Uri.EscapeDataString(Path.GetFileName(path))}",
            content,
            "storage");
        await SendAsync(
            new HttpMethod("PATCH"),
            $"rest/v1/profiles?id=eq.{Uri.EscapeDataString(userId)}",
            new { avatar_path = path });

        var result = new ProfileData
        {
            DisplayName = CachedProfile?.DisplayName ?? "",
            AvatarPath = path,
            AvatarUrl = BuildAvatarUrl(path)
        };
        CachedProfile = result;
        ProfileChanged?.Invoke();
        return result;
    }

    private async Task<List<T>> GetRowsAsync<T>(string endpoint)
    {
        using var response = await SendAsync(HttpMethod.Get, $"rest/v1/{endpoint}", body: null);
        try
        {
            return await response.Content.ReadFromJsonAsync<List<T>>(ResponseJsonOptions) ?? new List<T>();
        }
        catch (JsonException ex)
        {
            throw new SupabaseDataException("Supabase returned invalid progress data.", ex);
        }
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method,
        string endpoint,
        object? body,
        string apiPath = "rest")
    {
        if (!_auth.IsAuthenticated)
            throw new SupabaseDataException("Sign in before syncing profile or game progress.");

        using var request = new HttpRequestMessage(method, $"{_projectUrl}/{endpoint}");
        request.Headers.Add("apikey", _anonKey);
        request.Headers.Authorization =
            new AuthenticationHeaderValue("Bearer", await _auth.GetValidAccessTokenAsync());

        if (body is HttpContent content)
            request.Content = content;
        else if (body is not null)
            request.Content = JsonContent.Create(body, options: RequestJsonOptions);

        if (apiPath == "storage")
        {
            request.Headers.Add("x-upsert", "false");
        }
        else
        {
            request.Headers.TryAddWithoutValidation("Prefer", "return=minimal");
        }

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request);
        }
        catch (HttpRequestException ex)
        {
            throw new SupabaseDataException("Could not reach Supabase. Your changes remain saved in this browser.", ex);
        }

        if (!response.IsSuccessStatusCode)
        {
            var message = await response.Content.ReadAsStringAsync();
            var statusCode = response.StatusCode;
            response.Dispose();
            throw new SupabaseDataException(
                $"Supabase request failed (HTTP {(int)statusCode}). Check that the database migrations are applied and try again. {message}");
        }

        return response;
    }

    private string BuildAvatarUrl(string path) =>
        $"{_projectUrl}/storage/v1/object/public/{AvatarBucket}/{string.Join("/", path.Split('/').Select(Uri.EscapeDataString))}";

    private string RequireUserId() =>
        _auth.UserId ?? throw new SupabaseDataException("Sign in before updating your profile.");

    private static long? ToMilliseconds(TimeSpan? value) =>
        value is null ? null : (long)Math.Round(value.Value.TotalMilliseconds, MidpointRounding.AwayFromZero);

    private static TimeSpan? FromMilliseconds(long? value) =>
        value is null ? null : TimeSpan.FromMilliseconds(value.Value);

    private static CloudGame ToCloudGame(Game game, int sortOrder) => new()
    {
        Id = game.Id,
        Name = game.Name,
        SortOrder = sortOrder,
        Categories = game.Categories.Select((category, index) => new CloudCategory
        {
            Id = category.Id,
            Name = category.Name,
            GoalTimeMs = ToMilliseconds(category.GoalTime),
            AttemptCount = category.AttemptCount,
            SortOrder = index,
            Segments = category.Segments.Select(segment => new CloudSegment
            {
                Id = segment.Id,
                ParentId = segment.ParentId,
                Name = segment.Name,
                IconEmoji = segment.IconEmoji,
                Notes = segment.Notes,
                SortOrder = segment.Order,
                GoalTimeMs = ToMilliseconds(segment.GoalTime)
            }).ToList(),
            Runs = category.Runs.Select(run => new CloudRun
            {
                Id = run.Id,
                StartedAt = run.StartedAt.ToUniversalTime(),
                Completed = run.Completed,
                ResetAtSegmentIndex = run.ResetAtSegmentIndex,
                Notes = run.Notes,
                TimingMethod = run.TimingMethod == TimingMethod.GameTime ? "game_time" : "real_time",
                Splits = run.Splits.Select((split, index) => new CloudSplit
                {
                    SegmentId = split.SegmentId,
                    DurationMs = (long)Math.Round(split.Duration.TotalMilliseconds, MidpointRounding.AwayFromZero),
                    IsGold = split.IsGold,
                    SortOrder = index
                }).ToList(),
                Mistakes = run.Mistakes.Select((mistake, index) => new CloudMistake
                {
                    SegmentId = mistake.SegmentId,
                    Note = mistake.Note,
                    Category = mistake.Category,
                    Tags = mistake.Tags,
                    SecondsLost = mistake.SecondsLost,
                    SortOrder = index
                }).ToList()
            }).ToList(),
            Strategies = category.Strategies.Select((strategy, index) => new CloudStrategy
            {
                Id = strategy.Id,
                SegmentId = strategy.SegmentId,
                Title = strategy.Title,
                Notes = strategy.Notes,
                IsActive = strategy.IsActive,
                SortOrder = index
            }).ToList()
        }).ToList()
    };

    public sealed class ProfileData
    {
        public string DisplayName { get; set; } = "";
        public string? AvatarPath { get; set; }
        public string? AvatarUrl { get; set; }
    }

    private sealed class GameRow
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = "";
        public int SortOrder { get; set; }
    }

    private sealed class CategoryRow
    {
        public Guid Id { get; set; }
        public Guid GameId { get; set; }
        public string Name { get; set; } = "";
        public long? GoalTimeMs { get; set; }
        public int AttemptCount { get; set; }
        public int SortOrder { get; set; }
    }

    private sealed class SegmentRow
    {
        public Guid Id { get; set; }
        public Guid CategoryId { get; set; }
        public Guid? ParentId { get; set; }
        public string Name { get; set; } = "";
        public string? IconEmoji { get; set; }
        public string Notes { get; set; } = "";
        public int SortOrder { get; set; }
        public long? GoalTimeMs { get; set; }
    }

    private sealed class RunRow
    {
        public Guid Id { get; set; }
        public Guid CategoryId { get; set; }
        public DateTimeOffset StartedAt { get; set; }
        public bool Completed { get; set; }
        public int ResetAtSegmentIndex { get; set; }
        public string Notes { get; set; } = "";
        public string TimingMethod { get; set; } = "real_time";
    }

    private sealed class SplitRow
    {
        public Guid RunId { get; set; }
        public Guid SegmentId { get; set; }
        public long DurationMs { get; set; }
        public bool IsGold { get; set; }
        public int SortOrder { get; set; }
    }

    private sealed class MistakeRow
    {
        public Guid RunId { get; set; }
        public Guid SegmentId { get; set; }
        public string Note { get; set; } = "";
        public string Category { get; set; } = "";
        public string[] Tags { get; set; } = Array.Empty<string>();
        public double SecondsLost { get; set; }
        public int SortOrder { get; set; }
    }

    private sealed class StrategyRow
    {
        public Guid Id { get; set; }
        public Guid CategoryId { get; set; }
        public Guid? SegmentId { get; set; }
        public string Title { get; set; } = "";
        public string Notes { get; set; } = "";
        public bool IsActive { get; set; }
        public int SortOrder { get; set; }
    }

    private sealed class ProfileRow
    {
        public string? DisplayName { get; set; }
        public string? AvatarPath { get; set; }
    }

    private sealed class CloudGame
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = "";
        public int SortOrder { get; set; }
        public List<CloudCategory> Categories { get; set; } = new();
    }

    private sealed class CloudCategory
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = "";
        public long? GoalTimeMs { get; set; }
        public int AttemptCount { get; set; }
        public int SortOrder { get; set; }
        public List<CloudSegment> Segments { get; set; } = new();
        public List<CloudRun> Runs { get; set; } = new();
        public List<CloudStrategy> Strategies { get; set; } = new();
    }

    private sealed class CloudSegment
    {
        public Guid Id { get; set; }
        public Guid? ParentId { get; set; }
        public string Name { get; set; } = "";
        public string? IconEmoji { get; set; }
        public string Notes { get; set; } = "";
        public int SortOrder { get; set; }
        public long? GoalTimeMs { get; set; }
    }

    private sealed class CloudRun
    {
        public Guid Id { get; set; }
        public DateTime StartedAt { get; set; }
        public bool Completed { get; set; }
        public int ResetAtSegmentIndex { get; set; }
        public string Notes { get; set; } = "";
        public string TimingMethod { get; set; } = "real_time";
        public List<CloudSplit> Splits { get; set; } = new();
        public List<CloudMistake> Mistakes { get; set; } = new();
    }

    private sealed class CloudSplit
    {
        public Guid SegmentId { get; set; }
        public long DurationMs { get; set; }
        public bool IsGold { get; set; }
        public int SortOrder { get; set; }
    }

    private sealed class CloudMistake
    {
        public Guid SegmentId { get; set; }
        public string Note { get; set; } = "";
        public string Category { get; set; } = "";
        public string[] Tags { get; set; } = Array.Empty<string>();
        public double SecondsLost { get; set; }
        public int SortOrder { get; set; }
    }

    private sealed class CloudStrategy
    {
        public Guid Id { get; set; }
        public Guid? SegmentId { get; set; }
        public string Title { get; set; } = "";
        public string Notes { get; set; } = "";
        public bool IsActive { get; set; }
        public int SortOrder { get; set; }
    }
}

public sealed class SupabaseDataException : Exception
{
    public SupabaseDataException(string message) : base(message) { }
    public SupabaseDataException(string message, Exception innerException) : base(message, innerException) { }
}
