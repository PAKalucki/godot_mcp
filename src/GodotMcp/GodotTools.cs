using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace GodotMcp;

[McpServerToolType]
internal sealed class GodotTools(EditorBridge bridge)
{
    [McpServerTool(Name = "godot_status", ReadOnly = true, OpenWorld = false)]
    [Description("Check the configured Godot editor connection, active scene and effective write permissions.")]
    public Task<CallToolResult> Status(CancellationToken ct) =>
        Call("godot_status", new { }, ct);

    [McpServerTool(Name = "godot_scene_tree", ReadOnly = true, OpenWorld = false)]
    [Description("List nodes in the live edited scene, including unsaved edits. Returns scene_id and revision for writes. Root path is '.'.")]
    public Task<CallToolResult> SceneTree(CancellationToken ct,
        [Description("Depth from the root, 0 to 64.")] int max_depth = 8,
        [Description("Maximum nodes, 1 to 1000.")] int max_nodes = 200) =>
        Call("godot_scene_tree", new { max_depth, max_nodes }, ct);

    [McpServerTool(Name = "godot_selection", ReadOnly = true, OpenWorld = false)]
    [Description("Get the selected node paths relative to the live edited scene root.")]
    public Task<CallToolResult> Selection(CancellationToken ct) =>
        Call("godot_selection", new { }, ct);

    [McpServerTool(Name = "godot_inspect_node", ReadOnly = true, OpenWorld = false)]
    [Description("Inspect class, ownership and supported built-in properties. Use '.' for the root or a path from godot_scene_tree.")]
    public Task<CallToolResult> InspectNode(string path, CancellationToken ct) =>
        Call("godot_inspect_node", new { path }, ct);

    [McpServerTool(Name = "godot_create_node", Destructive = false, OpenWorld = false)]
    [Description("Create an undoable Node, Node2D or Node3D as an unsaved child. Use the current scene_id and revision from godot_scene_tree.")]
    public Task<CallToolResult> CreateNode(string scene_id, string revision, string parent_path,
        string node_type, string name, CancellationToken ct) =>
        Call("godot_create_node", new { scene_id, revision, parent_path, node_type, name }, ct);

    [McpServerTool(Name = "godot_set_property", Destructive = true, OpenWorld = false)]
    [Description("Change a node property in an undoable edit. Use current scene_id and revision. Read the scene again after any stale error.")]
    public Task<CallToolResult> SetProperty(string scene_id, string revision, string path,
        [Description("position or visible")] string property,
        [Description("For position use [x,y] or [x,y,z]. For visible use a boolean.")] JsonElement value,
        CancellationToken ct) =>
        Call("godot_set_property", new { scene_id, revision, path, property, value }, ct);

    [McpServerTool(Name = "godot_save_scene", Destructive = true, OpenWorld = false)]
    [Description("Save the active scene to its existing path, including the user's pending changes. Obtain explicit user confirmation before calling.")]
    public Task<CallToolResult> SaveScene(string scene_id, string revision,
        [Description("True only after the user confirms saving all pending changes.")] bool confirm, CancellationToken ct) =>
        Call("godot_save_scene", new { scene_id, revision, confirm }, ct);

    private async Task<CallToolResult> Call(string method, object args, CancellationToken ct)
    {
        try
        {
            var result = await bridge.CallAsync(method, args, ct);
            string summary = method switch
            {
                "godot_status" => result["online"]!.GetValue<bool>() ? "Godot connected." : "Godot offline.",
                "godot_scene_tree" => $"{result["nodes"]?.AsArray().Count} scene nodes.",
                "godot_selection" => $"{result["paths"]?.AsArray().Count} selected nodes.",
                "godot_inspect_node" => $"{result["class"]} at {result["path"]}.",
                "godot_create_node" => $"Created {result["path"]}.",
                "godot_set_property" => "Property updated.",
                _ => "Scene saved."
            };
            return Result(result, summary, false);
        }
        catch (BridgeException ex)
        {
            return Result(new JsonObject { ["code"] = ex.Code, ["message"] = ex.Message }, ex.Message, true);
        }
    }

    private static CallToolResult Result(JsonObject data, string summary, bool error)
    {
        // Keep the payload accessible to MCP clients that only display text blocks.
        var content = JsonSerializer.SerializeToElement(data);
        return new CallToolResult
        {
            IsError = error,
            StructuredContent = content,
            Content = [new TextContentBlock { Text = summary + "\n" + content.GetRawText() }]
        };
    }
}
