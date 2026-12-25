using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using ModelContextProtocol.Client;

namespace GodotMcp.Tests;

// Every editor gets a separate project, user profile and driver mailbox. Only session
// discovery is shared, so the routing test exercises the same conditions as two open games.
internal sealed class EditorFixture : IAsyncDisposable
{
    private static readonly string Repo = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));
    private static readonly string? Packages = Environment.GetEnvironmentVariable("GODOT_MCP_PACKAGES");
    private static readonly bool Gui = Environment.GetEnvironmentVariable("GODOT_MCP_TEST_GUI") == "1";
    private readonly string _root = Path.Combine(Repo, ".scratch", $"editor-{Guid.NewGuid():N}");
    private readonly string _server;
    private Process? _process;
    private readonly StringBuilder _log = new();

    public string Sessions { get; }
    public string Project => Path.Combine(_root, "Gra próbna");
    public string SceneFile => Path.Combine(Project, "main.tscn");
    // Godot's console launcher spawns an editor with a different process ID.
    public string? SessionFile => Directory.EnumerateFiles(Sessions, "*.json").SingleOrDefault(file =>
        JsonSerializer.Deserialize<Session>(File.ReadAllText(file), JsonSerializerOptions.Web)?.Project ==
            BridgeOptions.Normalize(Project));

    public EditorFixture(string? sessions = null)
    {
        Sessions = sessions ?? Path.Combine(_root, "sessions");
        Directory.CreateDirectory(Sessions);
        Copy(Path.Combine(Repo, "tests", "fixture"), Project);
        if (!string.IsNullOrEmpty(Packages))
        {
            ZipFile.ExtractToDirectory(Path.Combine(Packages, "godot_mcp.zip"), Project);
            ZipFile.ExtractToDirectory(Path.Combine(Packages, "GodotMcp-win-x64.zip"), Path.Combine(_root, "server"));
            _server = Path.Combine(_root, "server", "GodotMcp.exe");
        }
        else
        {
            Copy(Path.Combine(Repo, "addons", "godot_mcp"), Path.Combine(Project, "addons", "godot_mcp"));
            _server = Path.Combine(AppContext.BaseDirectory, "GodotMcp.exe");
        }
    }

    private static void Copy(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source))
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
        foreach (var folder in Directory.EnumerateDirectories(source))
            if (Path.GetFileName(folder) != ".godot")
                Copy(folder, Path.Combine(destination, Path.GetFileName(folder)));
    }

    public async Task<McpClient> ClientAsync(bool writes)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var transport = new StdioClientTransport(new()
        {
            Command = _server,
            WorkingDirectory = _root,
            Arguments = writes ? ["--project", Project, "--allow-writes"] : ["--project", Project],
            EnvironmentVariables = new Dictionary<string, string?> { ["GODOT_MCP_SESSION_DIR"] = Sessions },
            StandardErrorLines = line => AppendLog(line)
        });
        return await McpClient.CreateAsync(transport, cancellationToken: timeout.Token);
    }

    private void AppendLog(string? line)
    {
        if (line != null) lock (_log) _log.AppendLine(line);
    }

    private string Log()
    {
        lock (_log) return _log.ToString();
    }

    private Process Launch(bool import)
    {
        string binary = Environment.GetEnvironmentVariable("GODOT_EXE") ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "AppData", "Local", "Programs", "Godot", "Godot_v4.8-stable_mono_win64_console.exe");
        var start = new ProcessStartInfo(binary)
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = Project, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        start.ArgumentList.Add("--path");
        start.ArgumentList.Add(Project);
        if (import || !Gui) start.ArgumentList.Add("--headless");
        else start.ArgumentList.Add("--single-window");
        start.ArgumentList.Add(import ? "--import" : "--editor");
        foreach (string key in new[] { "APPDATA", "LOCALAPPDATA" })
            start.Environment[key] = Directory.CreateDirectory(Path.Combine(_root, key)).FullName;
        start.Environment["GODOT_MCP_FIXTURE_DIR"] = _root;
        start.Environment["GODOT_MCP_SESSION_DIR"] = Sessions;
        start.Environment["GODOT_MCP_TEST_HEADLESS"] = import || Gui ? "0" : "1";
        var process = new Process { StartInfo = start };
        process.OutputDataReceived += (_, e) => AppendLog(e.Data);
        process.ErrorDataReceived += (_, e) => AppendLog(e.Data);
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;
    }

    public async Task StartAsync(bool import = true)
    {
        if (import)
        {
            _process = Launch(true);
            await WaitForExitAsync();
        }
        _process = Launch(false);
        await CommandAsync("ready");
        Assert.True(SessionFile != null, Log());
    }

    public async Task CommandAsync(string command)
    {
        var temp = Path.Combine(_root, "request.tmp");
        var response = Path.Combine(_root, "response.json");
        await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(new { command }));
        File.Move(temp, Path.Combine(_root, "request.json"));
        var timer = Stopwatch.StartNew();
        while (!File.Exists(response))
        {
            if (_process!.HasExited || timer.Elapsed > TimeSpan.FromSeconds(30))
                throw new InvalidOperationException($"Godot failed to process {command}.\n{Log()}");
            await Task.Delay(25);
        }
        using var reply = JsonDocument.Parse(await File.ReadAllTextAsync(response));
        File.Delete(response);
        Assert.True(reply.RootElement.GetProperty("ok").GetBoolean(),
            $"{command} failed. {reply.RootElement.GetProperty("message")}\n{Log()}");
        if (command == "ready")
            Assert.Equal(Gui ? "Windows" : "headless", reply.RootElement.GetProperty("display").GetString());
    }

    public async Task StopAsync()
    {
        await CommandAsync("quit");
        await WaitForExitAsync();
    }

    private async Task WaitForExitAsync()
    {
        await _process!.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(40));
        Assert.True(_process.ExitCode == 0, Log());
        Assert.Null(SessionFile);
        Assert.DoesNotContain("SCRIPT ERROR:", Log());
        Assert.DoesNotContain("ERROR:", Log());
        _process.Dispose();
        _process = null;
    }

    public async ValueTask DisposeAsync()
    {
        if (_process != null)
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
                await _process.WaitForExitAsync();
            }
            _process.Dispose();
        }
        for (int attempt = 0; ; attempt++)
        {
            try { Directory.Delete(_root, recursive: true); return; }
            catch (IOException) when (attempt < 5) { await Task.Delay(100); }
        }
    }
}
