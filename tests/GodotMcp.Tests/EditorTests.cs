using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace GodotMcp.Tests;

[Trait("Category", "Editor")]
public sealed class EditorTests
{
    private static async Task<JsonElement> Call(McpClient client, string name, object? args = null, string? error = null)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var input = JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(args ?? new { }));
        var result = await client.CallToolAsync("godot_" + name, input, cancellationToken: timeout.Token);
        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        Assert.True((result.IsError == true) == (error != null), $"{name} expected {error ?? "success"}, received {text}");
        var data = result.StructuredContent!.Value;
        if (error != null) Assert.Equal(error, data.GetProperty("code").GetString());
        return data;
    }

    private static object Version(JsonElement snapshot, object parameters)
    {
        var request = JsonSerializer.SerializeToNode(parameters)!.AsObject();
        request["scene_id"] = snapshot.GetProperty("scene_id").GetString();
        request["revision"] = snapshot.GetProperty("revision").GetString();
        return request;
    }

    private static bool HasPath(JsonElement tree, string path) =>
        tree.GetProperty("nodes").EnumerateArray().Any(n => n.GetProperty("path").GetString() == path);

    private static void Position(JsonElement data, params double[] expected) =>
        Assert.Equal(expected, data.GetProperty("properties").GetProperty("position").Deserialize<double[]>());

    [Fact]
    public async Task IsolatesTwoEditorsAndRejectsBadFrames()
    {
        await using var a = new EditorFixture();
        await using var b = new EditorFixture(a.Sessions);
        await a.StartAsync();
        await b.StartAsync();
        await using var first = await a.ClientAsync(writes: true);
        await using var second = await b.ClientAsync(writes: true);
        await a.CommandAsync("enable_writes");
        var current = await Call(first, "scene_tree");
        var created = await Call(first, "create_node", Version(current,
            new { parent_path = ".", node_type = "Node3D", name = "OnlyInA" }));
        var moved = await Call(first, "set_property", Version(created,
            new { path = "OnlyInA", property = "position", value = new[] { 1, 2, 3 } }));
        Position(moved, 1, 2, 3);
        var hidden = await Call(first, "set_property", Version(moved,
            new { path = "OnlyInA", property = "visible", value = false }));
        Assert.False(hidden.GetProperty("properties").GetProperty("visible").GetBoolean());
        Assert.False(HasPath(await Call(second, "scene_tree"), "OnlyInA"));
        Assert.False((await Call(second, "status")).GetProperty("writes_enabled").GetBoolean());

        var session = JsonSerializer.Deserialize<Session>(await File.ReadAllTextAsync(a.SessionFile!), JsonSerializerOptions.Web)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        async Task<string?> Send(string line)
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, session.Port, timeout.Token);
            var stream = tcp.GetStream();
            await stream.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"), timeout.Token);
            using var reader = new StreamReader(stream);
            return await reader.ReadLineAsync(timeout.Token);
        }

        Assert.Null(await Send("bad json"));
        async Task<string?> Probe(string token, string project, int version, string method = "godot_status")
        {
            var response = await Send(JsonSerializer.Serialize(new
            {
                id = "probe", token, project, version, method, @params = new { }
            }));
            return JsonNode.Parse(response!)!["error"]?["code"]?.GetValue<string>();
        }

        Assert.Equal("AUTH_FAILED", await Probe(new string('0', 64), session.Project, 1));
        Assert.Equal("PROJECT_MISMATCH", await Probe(session.Token, b.Project, 1));
        Assert.Equal("VERSION_MISMATCH", await Probe(session.Token, session.Project, 2));
        Assert.Equal("UNKNOWN_METHOD", await Probe(session.Token, session.Project, 1, "unsupported"));
        var expired = await Send(JsonSerializer.Serialize(new
        {
            id = "expired", token = session.Token, project = session.Project, version = 1, expires_at_ms = 1,
            method = "godot_create_node", @params = Version(hidden, new { parent_path = ".", node_type = "Node", name = "Expired" })
        }));
        Assert.Equal("TIMEOUT", JsonNode.Parse(expired!)!["error"]!["code"]!.GetValue<string>());
        Assert.False(HasPath(await Call(first, "scene_tree"), "Expired"));
        Assert.True(HasPath(await Call(first, "scene_tree"), "OnlyInA"));
        await a.CommandAsync("disable_writes");
        await Call(first, "save_scene", Version(hidden, new { confirm = true }), "WRITES_DISABLED");
        await a.StopAsync();
        Assert.False((await Call(first, "status")).GetProperty("online").GetBoolean());
        Assert.True((await Call(second, "status")).GetProperty("online").GetBoolean());
        await b.CommandAsync("populate");
        var large = await Call(second, "scene_tree", new { max_nodes = 1000 });
        Assert.True(large.GetProperty("truncated").GetBoolean());
        Assert.Equal(1000, large.GetProperty("nodes").GetArrayLength());
        Assert.True(HasPath(large, "Bulk_0900_abcdefghijklmnopqrstuvwxyz"));
        await b.StopAsync();
    }

    [Fact]
    public async Task PublishedToolsInspectEditUndoSaveAndReconnect()
    {
        await using var editor = new EditorFixture();
        await using var client = await editor.ClientAsync(writes: true);
        var tools = await client.ListToolsAsync();
        Assert.Equal(new[] { "godot_create_node", "godot_inspect_node", "godot_save_scene", "godot_scene_tree",
            "godot_selection", "godot_set_property", "godot_status" }, tools.Select(t => t.Name).Order());
        Assert.False((await Call(client, "status")).GetProperty("online").GetBoolean());
        await Call(client, "scene_tree", error: "EDITOR_OFFLINE");

        await editor.StartAsync();
        var status = await Call(client, "status");
        Assert.True(status.GetProperty("online").GetBoolean());
        Assert.False(status.GetProperty("writes_enabled").GetBoolean());
        Assert.Equal("res://main.tscn", status.GetProperty("active_scene").GetString());
        var original = await File.ReadAllBytesAsync(editor.SceneFile);
        var snapshot = await Call(client, "scene_tree");
        Assert.True(HasPath(snapshot, "."));
        Assert.True(HasPath(snapshot, "Player"));
        Position(await Call(client, "inspect_node", new { path = "Player" }), 10, 20);
        Assert.True((await Call(client, "scene_tree", new { max_depth = 0 })).GetProperty("truncated").GetBoolean());
        Assert.Equal(2, (await Call(client, "scene_tree", new { max_nodes = 2 })).GetProperty("nodes").GetArrayLength());
        await Call(client, "scene_tree", new { max_nodes = 1001 }, "INVALID_ARGUMENT");
        await Call(client, "inspect_node", new { path = "../Other" }, "INVALID_PATH");
        await Call(client, "inspect_node", new { path = "/root" }, "INVALID_PATH");
        await Call(client, "inspect_node", new { path = "Absent" }, "NODE_NOT_FOUND");

        await editor.CommandAsync("select");
        Assert.Equal("Unsaved", (await Call(client, "selection")).GetProperty("paths")[0].GetString());
        Assert.True(HasPath(await Call(client, "scene_tree"), "Unsaved"));
        await editor.CommandAsync("clear_selection");
        Assert.Equal(0, (await Call(client, "selection")).GetProperty("paths").GetArrayLength());
        Assert.Equal(original, await File.ReadAllBytesAsync(editor.SceneFile));

        const string name = "Wieża雪";
        var create = new { parent_path = ".", node_type = "Node2D", name };
        var current = await Call(client, "scene_tree");
        await Call(client, "create_node", Version(current, create), "WRITES_DISABLED");
        await editor.CommandAsync("enable_writes");
        Assert.True((await Call(client, "status")).GetProperty("writes_enabled").GetBoolean());
        await using (var readOnly = await editor.ClientAsync(writes: false))
        {
            Assert.False((await Call(readOnly, "status")).GetProperty("writes_enabled").GetBoolean());
            await Call(readOnly, "create_node", Version(current, create), "WRITES_DISABLED");
        }
        await Call(client, "create_node", Version(snapshot, create), "STALE_SCENE");
        await Call(client, "create_node", Version(current, new { parent_path = "Nested/Inner", node_type = "Node", name }), "TARGET_RESTRICTED");
        await Call(client, "set_property", Version(current, new { path = "Scripted", property = "visible", value = false }), "TARGET_RESTRICTED");
        await Call(client, "create_node", Version(current, new { parent_path = ".", node_type = "Window", name }), "INVALID_ARGUMENT");
        var created = await Call(client, "create_node", Version(current, create));
        Assert.Equal(name, created.GetProperty("path").GetString());
        await Call(client, "create_node", Version(current, create), "STALE_SCENE");

        var move = new { path = name, property = "position", value = new[] { -5.5, 120 } };
        await Call(client, "set_property", Version(created, new { path = name, property = "visible", value = 1 }), "INVALID_ARGUMENT");
        var moved = await Call(client, "set_property", Version(created, move));
        Position(moved, -5.5, 120);
        await editor.CommandAsync("undo");
        Position(await Call(client, "inspect_node", new { path = name }), 0, 0);
        await Call(client, "set_property", Version(moved, move), "STALE_SCENE");
        await editor.CommandAsync("undo");
        Assert.False(HasPath(await Call(client, "scene_tree"), name));
        await editor.CommandAsync("redo");
        await editor.CommandAsync("redo");
        var restored = await Call(client, "inspect_node", new { path = name });
        Position(restored, -5.5, 120);
        Assert.Equal(".", restored.GetProperty("owner").GetString());

        await editor.CommandAsync("switch");
        await Call(client, "set_property", Version(restored, move), "STALE_SCENE");
        await editor.CommandAsync("main");
        await Call(client, "set_property", Version(restored, move), "STALE_SCENE");
        var latest = await Call(client, "scene_tree");
        await Call(client, "save_scene", Version(latest, new { confirm = false }), "CONFIRMATION_REQUIRED");
        Assert.Equal(original, await File.ReadAllBytesAsync(editor.SceneFile));
        await Call(client, "save_scene", Version(latest, new { confirm = true }));
        Assert.Contains(name, await File.ReadAllTextAsync(editor.SceneFile));

        await editor.StopAsync();
        Assert.False((await Call(client, "status")).GetProperty("online").GetBoolean());
        await editor.StartAsync(import: false);
        var persisted = await Call(client, "inspect_node", new { path = name });
        Position(persisted, -5.5, 120);
        Assert.Equal(".", persisted.GetProperty("owner").GetString());
        Assert.NotEqual(latest.GetProperty("scene_id").GetString(), persisted.GetProperty("scene_id").GetString());
        Assert.False((await Call(client, "status")).GetProperty("writes_enabled").GetBoolean());
        await editor.CommandAsync("close_scene");
        await Call(client, "scene_tree", error: "NO_SCENE");
        await editor.CommandAsync("disable_plugin");
        Assert.False((await Call(client, "status")).GetProperty("online").GetBoolean());
        await editor.CommandAsync("enable_plugin");
        Assert.True((await Call(client, "status")).GetProperty("online").GetBoolean());
        await editor.StopAsync();
    }
}
