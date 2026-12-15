using UeAssetMcp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Serilog;

// Usage: ue-asset-mcp [--config path\to\config.json]
// stdout is the MCP channel: nothing else may be written there.
var configPath = Environment.GetEnvironmentVariable("UE_ASSET_MCP_CONFIG");
for (var i = 0; i < args.Length - 1; i++)
    if (args[i] is "--config" or "-c") configPath = args[i + 1];
configPath ??= FindDefaultConfig();

var config = McpConfig.Load(configPath);

var logDir = config.Resolve(config.LogDirectory)!;
Directory.CreateDirectory(logDir);
Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Warning()
    .WriteTo.File(Path.Combine(logDir, "ue-asset-mcp-.log"), rollingInterval: RollingInterval.Day, retainedFileCountLimit: 7)
    .CreateLogger();

AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Fatal(e.ExceptionObject as Exception, "Unhandled");

var builder = Host.CreateApplicationBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
builder.Logging.SetMinimumLevel(LogLevel.Warning);

var service = new ProviderService(config);
builder.Services.AddSingleton(config);
builder.Services.AddSingleton(service);
builder.Services
    .AddMcpServer(o => o.ServerInfo = new() { Name = "ue-asset-mcp", Version = "2.0.0" })
    .WithStdioServerTransport()
    .WithToolsFromAssembly();

service.StartWarmup(); // mount archives in the background while the client connects

await builder.Build().RunAsync();
Log.CloseAndFlush();

static string FindDefaultConfig()
{
    // walk up from the exe folder (bin/Release/net10.0/...) looking for config.json
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir is not null)
    {
        var candidate = Path.Combine(dir.FullName, "config.json");
        if (File.Exists(candidate)) return candidate;
        dir = dir.Parent;
    }
    throw new FileNotFoundException("config.json not found; pass --config <path> or set UE_ASSET_MCP_CONFIG.");
}
