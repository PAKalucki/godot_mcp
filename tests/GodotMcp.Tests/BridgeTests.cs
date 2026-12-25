using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace GodotMcp.Tests;

// Each test owns a local listener and a private discovery directory. No editor or
// process-wide environment changes are needed for transport failure tests.
public sealed class BridgeTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("godot-mcp-bridge-");
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _deadline = new(TimeSpan.FromSeconds(8));
    private readonly BridgeOptions _options;
    private readonly Session _session;
    private readonly EditorBridge _bridge;

    public BridgeTests()
    {
        _listener.Start();
        var project = _root.CreateSubdirectory("Example żółć");
        File.WriteAllText(Path.Combine(project.FullName, "project.godot"), "config_version=5");
        _options = new(BridgeOptions.Normalize(project.FullName),
            _root.CreateSubdirectory("sessions").FullName, AllowWrites: true);
        _session = new(_options.Project, Environment.ProcessId, ((IPEndPoint)_listener.LocalEndpoint).Port,
            new string('a', 64), Session.Protocol);
        Publish(_session);
        _bridge = new(_options);
    }

    private void Publish(Session session, string name = "editor.json") =>
        File.WriteAllText(Path.Combine(_options.SessionDir, name),
            JsonSerializer.Serialize(session, JsonSerializerOptions.Web));

    private async Task<(TcpClient Peer, JsonElement Request)> ReceiveAsync()
    {
        var peer = await _listener.AcceptTcpClientAsync(_deadline.Token);
        using var reader = new StreamReader(peer.GetStream(), leaveOpen: true);
        var line = await reader.ReadLineAsync(_deadline.Token);
        Assert.NotNull(line);
        var request = JsonSerializer.Deserialize<JsonElement>(line);
        Assert.Equal(Session.Protocol, request.GetProperty("version").GetInt32());
        Assert.Equal(_session.Token, request.GetProperty("token").GetString());
        Assert.Equal(_options.Project, request.GetProperty("project").GetString());
        return (peer, request);
    }

    [Fact]
    public async Task SplitUtf8ReplySurvivesMultipleReads()
    {
        var call = _bridge.CallAsync("godot_selection", new { }, _deadline.Token);
        var (peer, request) = await ReceiveAsync();
        using (peer)
        {
            string value = "Świat🌳" + new string('x', 32_000);
            var id = request.GetProperty("id").GetString();
            var data = Encoding.UTF8.GetBytes($$$"""{"version":1,"id":"{{{id}}}","result":{"path":"{{{value}}}"}}""" + "\n");
            int split = Array.IndexOf(data, (byte)0xF0) + 1;
            await peer.GetStream().WriteAsync(data.AsMemory(0, split), _deadline.Token);
            await peer.GetStream().WriteAsync(data.AsMemory(split), _deadline.Token);
            Assert.Equal(value, (await call)["path"]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task CallerCancellationClosesPendingReadWithoutTimeoutError()
    {
        using var cancel = new CancellationTokenSource();
        var call = _bridge.CallAsync("godot_selection", new { }, cancel.Token);
        var (peer, _) = await ReceiveAsync();
        using (peer)
        {
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
            Assert.Equal(0, await peer.GetStream().ReadAsync(new byte[1], _deadline.Token));
        }
    }

    [Fact]
    public async Task SilentPeerHitsDeadlineAndReportsUncertainWrite()
    {
        var call = _bridge.CallAsync("godot_create_node", new { }, _deadline.Token);
        var (peer, request) = await ReceiveAsync();
        using (peer)
        {
            long expires = request.GetProperty("expires_at_ms").GetInt64();
            Assert.True(expires > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            var error = await Assert.ThrowsAsync<BridgeException>(() => call);
            Assert.Equal("TIMEOUT", error.Code);
            Assert.Contains("may have succeeded", error.Message);
            Assert.False(_listener.Pending());
        }
    }

    [Fact]
    public async Task LostWriteReplyIsReportedAsUncertainAndNeverReplayed()
    {
        var call = _bridge.CallAsync("godot_save_scene", new { confirm = true }, _deadline.Token);
        var (peer, request) = await ReceiveAsync();
        peer.Dispose();
        Assert.Equal("godot_save_scene", request.GetProperty("method").GetString());
        Assert.True(request.GetProperty("params").GetProperty("confirm").GetBoolean());
        var error = await Assert.ThrowsAsync<BridgeException>(() => call);
        Assert.Equal("DISCONNECTED", error.Code);
        Assert.Contains("may have succeeded", error.Message);
        Assert.False(_listener.Pending());
    }

    [Theory]
    [InlineData("bad json", "INVALID_RESPONSE")]
    [InlineData("{\"id\":\"wrong\",\"version\":1,\"result\":{}}", "INVALID_RESPONSE")]
    [InlineData("{\"id\":\"$id\",\"version\":1,\"result\":false}", "INVALID_RESPONSE")]
    [InlineData("{\"id\":\"$id\",\"version\":7,\"result\":{}}", "VERSION_MISMATCH")]
    [InlineData("{\"id\":\"$id\",\"version\":1,\"error\":{\"code\":\"NO_SCENE\"}}", "NO_SCENE")]
    public async Task BadRepliesBecomeStructuredErrors(string reply, string code)
    {
        var call = _bridge.CallAsync("godot_scene_tree", new { }, _deadline.Token);
        var (peer, request) = await ReceiveAsync();
        using (peer)
        {
            string frame = reply.Replace("$id", request.GetProperty("id").GetString()) + "\n";
            await peer.GetStream().WriteAsync(Encoding.UTF8.GetBytes(frame), _deadline.Token);
            Assert.Equal(code, (await Assert.ThrowsAsync<BridgeException>(() => call)).Code);
        }
    }

    [Fact]
    public async Task OversizeIsRejectedBeforeParsingEvenWithoutNewline()
    {
        using var stream = new MemoryStream(new byte[EditorBridge.MaxFrame + 1]);
        var error = await Assert.ThrowsAsync<BridgeException>(() =>
            EditorBridge.ReadReplyAsync(stream, "1", _deadline.Token));
        Assert.Equal("FRAME_TOO_LARGE", error.Code);
    }

    [Fact]
    public async Task DiscoveryIgnoresDeadMalformedAndUnrelatedSessions()
    {
        Publish(_session with { Pid = int.MaxValue });
        Publish(_session with { Project = _root.FullName }, "other.json");
        File.WriteAllText(Path.Combine(_options.SessionDir, "broken.json"), "{");
        var status = await _bridge.CallAsync("godot_status", new { }, _deadline.Token);
        Assert.False(status["online"]!.GetValue<bool>());
        var error = await Assert.ThrowsAsync<BridgeException>(() =>
            _bridge.CallAsync("godot_selection", new { }, _deadline.Token));
        Assert.Equal("EDITOR_OFFLINE", error.Code);
        Assert.False(_listener.Pending());
    }

    [Fact]
    public void DiscoveryIgnoresReusedProcessIds()
    {
        File.SetLastWriteTimeUtc(Path.Combine(_options.SessionDir, "editor.json"), DateTime.UtcNow.AddDays(-1));
        Assert.Null(Session.Find(_options));
    }

    [Fact]
    public void DiscoveryRejectsAmbiguousPathsAndIncompatibleMetadata()
    {
        Publish(_session with { Project = _options.Project.ToUpperInvariant() + "/" }, "second.json");
        Assert.Equal("AMBIGUOUS_SESSION", Assert.Throws<BridgeException>(() => Session.Find(_options)).Code);
        File.Delete(Path.Combine(_options.SessionDir, "second.json"));
        Publish(_session with { Version = Session.Protocol + 1 });
        Assert.Equal("VERSION_MISMATCH", Assert.Throws<BridgeException>(() => Session.Find(_options)).Code);
        Publish(_session with { Token = "" });
        Assert.Equal("INVALID_SESSION", Assert.Throws<BridgeException>(() => Session.Find(_options)).Code);
    }

    [Fact]
    public async Task CliRequiresProjectAndExplicitWriteAccess()
    {
        Assert.Throws<ArgumentException>(() => BridgeOptions.Parse([]));
        Assert.Throws<ArgumentException>(() => BridgeOptions.Parse(["--project", "."]));
        Assert.Throws<ArgumentException>(() => BridgeOptions.Parse(["--project", _root.FullName]));
        var options = BridgeOptions.Parse(["--project", _options.Project + "/"]);
        Assert.Equal(_options.Project, options.Project);
        Assert.False(options.AllowWrites);
        Assert.True(BridgeOptions.Parse(["--allow-writes", "--project", _options.Project]).AllowWrites);
        var readOnly = new EditorBridge(options with { SessionDir = _options.SessionDir });
        var error = await Assert.ThrowsAsync<BridgeException>(() =>
            readOnly.CallAsync("godot_create_node", new { }, _deadline.Token));
        Assert.Equal("WRITES_DISABLED", error.Code);
        Assert.False(_listener.Pending());
    }

    public void Dispose()
    {
        _deadline.Dispose();
        _listener.Stop();
        _root.Delete(recursive: true);
    }
}
