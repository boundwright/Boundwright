using Boundwright.Shared;
using Boundwright.Telegram;
using Microsoft.Extensions.Hosting;

// The Telegram transport host. It long-polls Bot API updates, hands each one to the Control Plane's
// idempotent intake endpoint, and replies only when intake reports a creation. It holds no database
// connection and no allowlist: those belong to the Control Plane (ADR-0051, ADR-0054).
var builder = Host.CreateApplicationBuilder(args);
builder.Configuration.AddLocalSettingsFile();
await builder.AddTelegramAdapterAsync();

var host = builder.Build();
await host.RunAsync();
return 0;
