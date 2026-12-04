using Deeps;
using Deeps.Services;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;

var builder = WebAssemblyHostBuilder.CreateDefault(args);
builder.RootComponents.Add<App>("#app");
builder.RootComponents.Add<HeadOutlet>("head::after");

builder.Services.AddSingleton(new HttpClient());
builder.Services.AddSingleton<SupabaseAuthService>();
builder.Services.AddSingleton<SupabaseDataService>();
builder.Services.AddSingleton<PracticeStore>();
builder.Services.AddSingleton<HotkeyService>();

var host = builder.Build();

// Initialise the store (loads from localStorage) before rendering
var store = host.Services.GetRequiredService<PracticeStore>();
await store.InitAsync();

var auth = host.Services.GetRequiredService<SupabaseAuthService>();
await auth.InitializeAsync();
if (auth.IsAuthenticated)
    await store.InitializeCloudSyncAsync();

await host.RunAsync();
