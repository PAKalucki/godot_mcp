using GodotMcp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

const string usage = "Usage: GodotMcp.exe --project <absolute Godot project directory> [--allow-writes]";
if (args is ["--help"] or ["-h"])
{
    Console.Error.WriteLine(usage);
    return 0;
}

BridgeOptions options;
try
{
    options = BridgeOptions.Parse(args);
}
catch (ArgumentException ex)
{
    Console.Error.WriteLine($"{ex.Message}\n{usage}");
    return 2;
}

var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
{
    ContentRootPath = AppContext.BaseDirectory
});
builder.Logging.ClearProviders();
builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.Services.AddSingleton(options);
builder.Services.AddSingleton<EditorBridge>();
builder.Services.AddMcpServer().WithStdioServerTransport().WithTools<GodotTools>();
await builder.Build().RunAsync();
return 0;
