using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

if (!OperatingSystem.IsWindows())
{
    Console.Error.WriteLine("The DEEPS global hotkey helper currently supports Windows only.");
    return 1;
}

var parentProcessId = GetParentProcessId(args);
using var shutdown = new CancellationTokenSource();
var bridge = new LocalHotkeyBridge();
var bridgeTask = bridge.RunAsync(shutdown.Token);
using var keyboardHook = new GlobalKeyboardHook();
keyboardHook.KeyPressed += bridge.OnKeyPressed;
keyboardHook.Install();

var hookThreadId = NativeMethods.GetCurrentThreadId();
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    NativeMethods.PostThreadMessage(hookThreadId, NativeMethods.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
};

Console.WriteLine("DEEPS global hotkey helper is running on 127.0.0.1:17321.");
Console.WriteLine("Open the Practice page in the local DEEPS app.");

var parentMonitor = parentProcessId > 0
    ? MonitorParentProcessAsync(parentProcessId, shutdown, hookThreadId)
    : Task.CompletedTask;

try
{
    keyboardHook.RunMessageLoop();
}
finally
{
    shutdown.Cancel();
    bridge.Stop();
}

try
{
    await bridgeTask;
}
catch (OperationCanceledException)
{
}

await parentMonitor;
return 0;

static int GetParentProcessId(string[] arguments)
{
    for (var index = 0; index < arguments.Length - 1; index++)
    {
        if (arguments[index] == "--parent-process-id" &&
            int.TryParse(arguments[index + 1], out var processId))
            return processId;
    }

    return 0;
}

static async Task MonitorParentProcessAsync(
    int parentProcessId,
    CancellationTokenSource shutdown,
    uint hookThreadId)
{
    try
    {
        using var parent = Process.GetProcessById(parentProcessId);
        await parent.WaitForExitAsync(shutdown.Token);
        if (!shutdown.IsCancellationRequested)
        {
            shutdown.Cancel();
            NativeMethods.PostThreadMessage(hookThreadId, NativeMethods.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        }
    }
    catch (ArgumentException)
    {
        shutdown.Cancel();
        NativeMethods.PostThreadMessage(hookThreadId, NativeMethods.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
    }
    catch (OperationCanceledException)
    {
    }
}

internal sealed class LocalHotkeyBridge
{
    private const int MaxMessageBytes = 16 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly HttpListener _listener = new();
    private readonly ConcurrentDictionary<uint, string> _actionsByKey = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private WebSocket? _activeSocket;

    public LocalHotkeyBridge() =>
        _listener.Prefixes.Add("http://127.0.0.1:17321/");

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        _listener.Start();
        while (!cancellationToken.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync().WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (HttpListenerException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            if (context.Request.Url?.AbsolutePath != "/ws" ||
                !IsAllowedOrigin(context.Request.Headers["Origin"]) ||
                !context.Request.IsWebSocketRequest)
            {
                context.Response.StatusCode = (int)HttpStatusCode.Forbidden;
                context.Response.Close();
                continue;
            }

            _ = HandleClientAsync(context, cancellationToken);
        }
    }

    public void OnKeyPressed(uint virtualKey)
    {
        if (_actionsByKey.TryGetValue(virtualKey, out var action))
            _ = SendActionAsync(action);
    }

    public void Stop()
    {
        _listener.Stop();
        Interlocked.Exchange(ref _activeSocket, null)?.Abort();
    }

    private async Task HandleClientAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        WebSocket? socket = null;
        try
        {
            socket = (await context.AcceptWebSocketAsync(null)).WebSocket;
            Interlocked.Exchange(ref _activeSocket, socket)?.Abort();
            Console.WriteLine("DEEPS Practice page connected.");
            await ReceiveMessagesAsync(socket, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpListenerException or WebSocketException or OperationCanceledException)
        {
            if (!cancellationToken.IsCancellationRequested)
                Console.Error.WriteLine($"Local hotkey connection ended: {ex.Message}");
        }
        finally
        {
            if (socket is not null &&
                ReferenceEquals(Interlocked.CompareExchange(ref _activeSocket, null, socket), socket))
            {
                _actionsByKey.Clear();
                Console.WriteLine("DEEPS Practice page disconnected.");
            }

            socket?.Abort();
        }
    }

    private async Task ReceiveMessagesAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[4096];
        using var message = new MemoryStream();

        while (socket.State == WebSocketState.Open)
        {
            var result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken);
            if (result.MessageType == WebSocketMessageType.Close)
                break;

            if (message.Length + result.Count > MaxMessageBytes)
                throw new WebSocketException("Hotkey configuration message was too large.");

            message.Write(buffer, 0, result.Count);
            if (!result.EndOfMessage)
                continue;

            if (result.MessageType == WebSocketMessageType.Text)
            {
                var command = JsonSerializer.Deserialize<BridgeCommand>(message.ToArray(), JsonOptions);
                if (command?.Type == "configure" && command.Bindings is not null)
                    ConfigureBindings(command.Bindings);
            }

            message.SetLength(0);
        }
    }

    private void ConfigureBindings(Dictionary<string, string> bindings)
    {
        _actionsByKey.Clear();
        foreach (var action in new[] { "startOrSplit", "pause", "undo", "skip", "reset" })
        {
            if (bindings.TryGetValue(action, out var key) &&
                TryGetVirtualKey(key, out var virtualKey))
                _actionsByKey.TryAdd(virtualKey, action);
            else if (bindings.ContainsKey(action))
                Console.WriteLine($"Ignoring unsupported {action} key: {bindings[action]}");
        }

        Console.WriteLine($"Configured {_actionsByKey.Count} global key(s).");
    }

    private async Task SendActionAsync(string action)
    {
        var socket = Volatile.Read(ref _activeSocket);
        if (socket?.State != WebSocketState.Open)
            return;

        var payload = JsonSerializer.SerializeToUtf8Bytes(new HotkeyMessage(action), JsonOptions);
        await _sendLock.WaitAsync();
        try
        {
            if (socket.State == WebSocketState.Open)
                await socket.SendAsync(new ArraySegment<byte>(payload), WebSocketMessageType.Text, true, CancellationToken.None);
        }
        catch (WebSocketException ex)
        {
            Console.Error.WriteLine($"Could not send hotkey to DEEPS: {ex.Message}");
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private static bool IsAllowedOrigin(string? origin)
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttp)
            return false;

        return uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
               uri.Host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryGetVirtualKey(string key, out uint virtualKey)
    {
        virtualKey = key switch
        {
            " " or "Space" => 0x20,
            "Backspace" => 0x08,
            "Tab" => 0x09,
            "Enter" => 0x0D,
            "Shift" => 0x10,
            "Control" => 0x11,
            "Alt" => 0x12,
            "Escape" => 0x1B,
            "PageUp" => 0x21,
            "PageDown" => 0x22,
            "End" => 0x23,
            "Home" => 0x24,
            "ArrowLeft" => 0x25,
            "ArrowUp" => 0x26,
            "ArrowRight" => 0x27,
            "ArrowDown" => 0x28,
            "Insert" => 0x2D,
            "Delete" => 0x2E,
            _ => 0
        };

        if (virtualKey != 0)
            return true;

        if (key.Length == 1 && char.IsAsciiLetterOrDigit(key[0]))
        {
            virtualKey = char.ToUpperInvariant(key[0]);
            return true;
        }

        if (key.Length >= 2 && key[0] is 'F' or 'f' &&
            int.TryParse(key.AsSpan(1), out var functionKey) &&
            functionKey is >= 1 and <= 24)
        {
            virtualKey = (uint)(0x70 + functionKey - 1);
            return true;
        }

        return false;
    }

    private sealed class BridgeCommand
    {
        [JsonPropertyName("type")]
        public string? Type { get; set; }

        [JsonPropertyName("bindings")]
        public Dictionary<string, string>? Bindings { get; set; }
    }

    private sealed record HotkeyMessage(string Action);
}

internal sealed class GlobalKeyboardHook : IDisposable
{
    private const int WhKeyboardLl = 13;
    private const int WmKeyDown = 0x0100;
    private const int WmKeyUp = 0x0101;
    private const int WmSysKeyDown = 0x0104;
    private const int WmSysKeyUp = 0x0105;
    private readonly NativeMethods.LowLevelKeyboardProc _callback;
    private readonly HashSet<uint> _pressedKeys = new();
    private IntPtr _hook;

    public event Action<uint>? KeyPressed;

    public GlobalKeyboardHook() => _callback = HookCallback;

    public void Install()
    {
        _hook = NativeMethods.SetWindowsHookEx(
            WhKeyboardLl,
            _callback,
            NativeMethods.GetModuleHandle(null),
            0);

        if (_hook == IntPtr.Zero)
            throw new InvalidOperationException($"Could not install the global keyboard hook (Windows error {Marshal.GetLastWin32Error()}).");
    }

    public void RunMessageLoop()
    {
        while (true)
        {
            var result = NativeMethods.GetMessage(out var message, IntPtr.Zero, 0, 0);
            if (result == 0)
                return;
            if (result == -1)
                throw new InvalidOperationException($"Windows message loop failed (error {Marshal.GetLastWin32Error()}).");

            NativeMethods.TranslateMessage(ref message);
            NativeMethods.DispatchMessage(ref message);
        }
    }

    public void Dispose()
    {
        if (_hook != IntPtr.Zero)
        {
            NativeMethods.UnhookWindowsHookEx(_hook);
            _hook = IntPtr.Zero;
        }
    }

    private IntPtr HookCallback(int code, IntPtr message, IntPtr data)
    {
        if (code >= 0)
        {
            var key = Marshal.PtrToStructure<NativeMethods.KeyboardHookData>(data);
            var messageId = message.ToInt32();
            if (messageId is WmKeyDown or WmSysKeyDown && _pressedKeys.Add(key.VirtualKey))
            {
                try
                {
                    KeyPressed?.Invoke(key.VirtualKey);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"Global hotkey handler failed: {ex.Message}");
                }
            }
            else if (messageId is WmKeyUp or WmSysKeyUp)
            {
                _pressedKeys.Remove(key.VirtualKey);
            }
        }

        return NativeMethods.CallNextHookEx(_hook, code, message, data);
    }
}

internal static class NativeMethods
{
    public const uint WM_QUIT = 0x0012;

    [StructLayout(LayoutKind.Sequential)]
    public struct KeyboardHookData
    {
        public uint VirtualKey;
        public uint ScanCode;
        public uint Flags;
        public uint Time;
        public UIntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Message
    {
        public IntPtr Window;
        public uint Id;
        public UIntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public Point Location;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Point
    {
        public int X;
        public int Y;
    }

    public delegate IntPtr LowLevelKeyboardProc(int code, IntPtr message, IntPtr data);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern IntPtr SetWindowsHookEx(
        int hookId,
        LowLevelKeyboardProc callback,
        IntPtr module,
        uint threadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool UnhookWindowsHookEx(IntPtr hook);

    [DllImport("user32.dll")]
    public static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern int GetMessage(out Message message, IntPtr window, uint minimum, uint maximum);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool TranslateMessage(ref Message message);

    [DllImport("user32.dll")]
    public static extern IntPtr DispatchMessage(ref Message message);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool PostThreadMessage(uint threadId, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr GetModuleHandle(string? moduleName);

    [DllImport("kernel32.dll")]
    public static extern uint GetCurrentThreadId();
}
