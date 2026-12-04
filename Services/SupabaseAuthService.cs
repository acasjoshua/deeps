using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.JSInterop;

namespace Deeps.Services;

public sealed class SupabaseAuthService
{
    private const string SessionStorageKey = "deeps_supabase_session";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _http;
    private readonly IJSRuntime _js;
    private readonly string _projectUrl;
    private readonly string _anonKey;
    private AuthSession? _session;

    public SupabaseAuthService(HttpClient http, IJSRuntime js, IConfiguration configuration)
    {
        _http = http;
        _js = js;
        _projectUrl = configuration["Supabase:Url"]?.Trim().TrimEnd('/') ?? "";
        _anonKey = configuration["Supabase:AnonKey"]?.Trim() ?? "";
    }

    public bool IsConfigured =>
        Uri.TryCreate(_projectUrl, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttps || uri.IsLoopback && uri.Scheme == Uri.UriSchemeHttp) &&
        !string.IsNullOrWhiteSpace(_anonKey);

    public bool IsAuthenticated => _session is not null;
    public string? Email => _session?.Email;
    public string? AccessToken => _session?.AccessToken;
    public string? UserId => _session?.UserId;
    public event Action? Changed;

    public async Task<string> GetValidAccessTokenAsync()
    {
        if (_session is null)
            throw new SupabaseAuthException("Sign in to your DEEPS account first.");

        if (_session.ExpiresAtUtc <= DateTimeOffset.UtcNow.AddMinutes(1))
            await RefreshSessionAsync(_session.RefreshToken);

        return _session?.AccessToken
            ?? throw new SupabaseAuthException("Your session expired. Please sign in again.");
    }

    public async Task<string?> InitializeAsync()
    {
        var storedJson = await _js.InvokeAsync<string?>("localStorage.getItem", SessionStorageKey);
        if (string.IsNullOrWhiteSpace(storedJson))
            return null;

        AuthSession? storedSession;
        try
        {
            storedSession = JsonSerializer.Deserialize<AuthSession>(storedJson, JsonOptions);
        }
        catch (JsonException)
        {
            await ClearSessionAsync();
            return "The saved sign-in session could not be read. Please sign in again.";
        }

        if (storedSession is null || string.IsNullOrWhiteSpace(storedSession.RefreshToken))
        {
            await ClearSessionAsync();
            return "The saved sign-in session was invalid. Please sign in again.";
        }

        _session = storedSession;
        if (storedSession.ExpiresAtUtc > DateTimeOffset.UtcNow.AddMinutes(1))
            return null;

        try
        {
            await RefreshSessionAsync(storedSession.RefreshToken);
            return null;
        }
        catch (SupabaseAuthException)
        {
            await ClearSessionAsync();
            return "Your sign-in session expired. Please sign in again.";
        }
    }

    public async Task<bool> SignUpAsync(string email, string password, string? displayName = null)
    {
        EnsureConfigured();
        object body = string.IsNullOrWhiteSpace(displayName)
            ? new { email, password }
            : new { email, password, data = new { display_name = displayName.Trim() } };
        var response = await SendAsync("signup", body);
        if (!TrySetSession(response))
            return false;

        await PersistSessionAsync();
        Changed?.Invoke();
        return true;
    }

    public async Task SignInAsync(string email, string password)
    {
        EnsureConfigured();
        var response = await SendAsync("token?grant_type=password", new { email, password });
        if (!TrySetSession(response))
            throw new SupabaseAuthException("Supabase did not return a sign-in session.");

        await PersistSessionAsync();
        Changed?.Invoke();
    }

    public async Task SignOutAsync()
    {
        var session = _session;
        await ClearSessionAsync();
        Changed?.Invoke();

        if (session is not null)
            await SendAsync("logout", body: null, accessToken: session.AccessToken);
    }

    private async Task RefreshSessionAsync(string refreshToken)
    {
        var response = await SendAsync("token?grant_type=refresh_token", new { refresh_token = refreshToken });
        if (!TrySetSession(response))
            throw new SupabaseAuthException("Supabase could not refresh the sign-in session.");

        await PersistSessionAsync();
        Changed?.Invoke();
    }

    private async Task<AuthResponse> SendAsync(string endpoint, object? body, string? accessToken = null)
    {
        EnsureConfigured();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{_projectUrl}/auth/v1/{endpoint}");
        request.Headers.Add("apikey", _anonKey);
        if (!string.IsNullOrWhiteSpace(accessToken))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        if (body is not null)
            request.Content = JsonContent.Create(body);

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request);
        }
        catch (HttpRequestException ex)
        {
            throw new SupabaseAuthException("Could not reach Supabase. Check your connection and project URL.", ex);
        }

        using (response)
        {
            var responseJson = await response.Content.ReadAsStringAsync();
            if (!response.IsSuccessStatusCode)
                throw new SupabaseAuthException(ReadErrorMessage(responseJson, response.StatusCode));

            if (string.IsNullOrWhiteSpace(responseJson))
                return new AuthResponse();

            try
            {
                return JsonSerializer.Deserialize<AuthResponse>(responseJson, JsonOptions)
                    ?? throw new SupabaseAuthException("Supabase returned an empty authentication response.");
            }
            catch (JsonException ex)
            {
                throw new SupabaseAuthException("Supabase returned an invalid authentication response.", ex);
            }
        }
    }

    private bool TrySetSession(AuthResponse response)
    {
        if (string.IsNullOrWhiteSpace(response.AccessToken) ||
            string.IsNullOrWhiteSpace(response.RefreshToken) ||
            response.User is null)
        {
            _session = null;
            return false;
        }

        _session = new AuthSession
        {
            AccessToken = response.AccessToken,
            RefreshToken = response.RefreshToken,
            ExpiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(response.ExpiresIn ?? 3600),
            UserId = response.User.Id,
            Email = response.User.Email
        };
        return true;
    }

    private async Task PersistSessionAsync()
    {
        if (_session is null)
            return;

        await _js.InvokeVoidAsync(
            "localStorage.setItem",
            SessionStorageKey,
            JsonSerializer.Serialize(_session, JsonOptions));
    }

    private async Task ClearSessionAsync()
    {
        _session = null;
        await _js.InvokeVoidAsync("localStorage.removeItem", SessionStorageKey);
    }

    private void EnsureConfigured()
    {
        if (!IsConfigured)
            throw new SupabaseAuthException("Supabase is not configured. Add the project URL and anon/publishable key to wwwroot/appsettings.json.");
    }

    private static string ReadErrorMessage(string responseJson, System.Net.HttpStatusCode statusCode)
    {
        try
        {
            using var document = JsonDocument.Parse(responseJson);
            foreach (var name in new[] { "msg", "message", "error_description", "error" })
            {
                if (document.RootElement.TryGetProperty(name, out var value) &&
                    value.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(value.GetString()))
                    return value.GetString()!;
            }
        }
        catch (JsonException)
        {
        }

        return $"Supabase sign-in failed (HTTP {(int)statusCode}).";
    }

    private sealed class AuthSession
    {
        public string AccessToken { get; set; } = "";
        public string RefreshToken { get; set; } = "";
        public DateTimeOffset ExpiresAtUtc { get; set; }
        public string UserId { get; set; } = "";
        public string? Email { get; set; }
    }

    private sealed class AuthResponse
    {
        [JsonPropertyName("access_token")]
        public string? AccessToken { get; set; }

        [JsonPropertyName("refresh_token")]
        public string? RefreshToken { get; set; }

        [JsonPropertyName("expires_in")]
        public int? ExpiresIn { get; set; }

        [JsonPropertyName("user")]
        public AuthUser? User { get; set; }
    }

    private sealed class AuthUser
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = "";

        [JsonPropertyName("email")]
        public string? Email { get; set; }
    }
}

public sealed class SupabaseAuthException : Exception
{
    public SupabaseAuthException(string message) : base(message) { }
    public SupabaseAuthException(string message, Exception innerException) : base(message, innerException) { }
}
