using GSBC.ElvantoDisplay.Web;
using GSBC.ElvantoDisplay.Web.Services;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
using MudBlazor.Services;

var builder = WebAssemblyHostBuilder.CreateDefault(args);
builder.RootComponents.Add<App>("#app");
builder.RootComponents.Add<HeadOutlet>("head::after");

// Same origin as the API: the session cookie rides along on every call, and no token ever sits in the browser.
builder.Services.AddScoped(_ => new HttpClient { BaseAddress = new Uri(builder.HostEnvironment.BaseAddress) });
builder.Services.AddScoped<Api>();
builder.Services.AddScoped<Session>();
builder.Services.AddMudServices();

var host = builder.Build();
// Any 401 means the session ended: forget it, so the next page asks for a sign-in.
var session = host.Services.GetRequiredService<Session>();
host.Services.GetRequiredService<Api>().SignedOut += session.Lost;
await host.RunAsync();
