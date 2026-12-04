using System.Net;
using Microsoft.JSInterop;

namespace Deeps.Tests;

internal sealed class InMemoryJsRuntime : IJSRuntime
{
    private readonly Dictionary<string, string> _storage = new(StringComparer.Ordinal);

    public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
        InvokeAsync<TValue>(identifier, CancellationToken.None, args);

    public ValueTask<TValue> InvokeAsync<TValue>(
        string identifier,
        CancellationToken cancellationToken,
        object?[]? args)
    {
        cancellationToken.ThrowIfCancellationRequested();
        args ??= Array.Empty<object?>();

        object? result = identifier switch
        {
            "localStorage.getItem" => _storage.TryGetValue((string)args[0]!, out var value) ? value : null,
            "localStorage.setItem" => SetItem(args),
            "localStorage.removeItem" => RemoveItem(args),
            _ => throw new InvalidOperationException($"Unexpected JS interop call: {identifier}")
        };

        return ValueTask.FromResult(result is null ? default! : (TValue)result);
    }

    public string? GetStoredValue(string key) =>
        _storage.TryGetValue(key, out var value) ? value : null;

    private object? SetItem(object?[] args)
    {
        _storage[(string)args[0]!] = (string)args[1]!;
        return null;
    }

    private object? RemoveItem(object?[] args)
    {
        _storage.Remove((string)args[0]!);
        return null;
    }
}

internal sealed class StubHttpMessageHandler(
    Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken) =>
        send(request, cancellationToken);

    public static HttpResponseMessage JsonResponse(string json, HttpStatusCode statusCode = HttpStatusCode.OK) =>
        new(statusCode)
        {
            Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
        };
}
