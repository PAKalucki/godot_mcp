using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace GodotMcp;

internal sealed class EditorBridge(BridgeOptions options)
{
    internal const int MaxFrame = 1024 * 1024;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    public async Task<JsonObject> CallAsync(string method, object parameters, CancellationToken cancellation)
    {
        bool write = method is "godot_create_node" or "godot_set_property" or "godot_save_scene";
        if (write && !options.AllowWrites)
            throw new BridgeException("WRITES_DISABLED", "Start the server with --allow-writes and enable MCP writes in Godot.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        long expiresAt = DateTimeOffset.UtcNow.Add(Timeout).ToUnixTimeMilliseconds();
        deadline.CancelAfter(Timeout);
        var ct = deadline.Token;
        bool sent = false;
        try
        {
            var session = Session.Find(options);
            if (session is null) return Offline(method);

            string id = Guid.NewGuid().ToString("N");
            byte[] request = JsonSerializer.SerializeToUtf8Bytes(new
            {
                version = Session.Protocol, id, token = session.Token, project = options.Project,
                method, @params = parameters, expires_at_ms = expiresAt
            });
            if (request.Length > MaxFrame)
                throw new BridgeException("FRAME_TOO_LARGE", "Reduce the tool input size.");

            using var connection = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
            await connection.ConnectAsync(IPAddress.Loopback, session.Port, ct);
            using var stream = connection.GetStream();
            sent = true;
            await stream.WriteAsync(request, ct);
            await stream.WriteAsync("\n"u8.ToArray(), ct);
            var result = await ReadReplyAsync(stream, id, ct);
            if (method == "godot_status")
            {
                result["online"] = true;
                result["editor_writes_enabled"] = result["writes_enabled"]?.GetValue<bool>() == true;
                result["server_writes_enabled"] = options.AllowWrites;
                result["writes_enabled"] = options.AllowWrites && result["editor_writes_enabled"]!.GetValue<bool>();
            }
            return result;
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new BridgeException("TIMEOUT", "The editor did not respond within 5 seconds." + Uncertain());
        }
        catch (BridgeException ex) when (sent && write &&
            ex.Code is "INVALID_RESPONSE" or "VERSION_MISMATCH" or "FRAME_TOO_LARGE")
        {
            throw new BridgeException(ex.Code, ex.Message + Uncertain());
        }
        catch (SocketException) when (!sent) { return Offline(method); }
        catch (Exception ex) when (ex is IOException or SocketException)
        {
            throw new BridgeException("DISCONNECTED", "Editor communication failed." + Uncertain());
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            throw new BridgeException("SESSION_ACCESS", "Check access to the editor session directory and process.");
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or ArgumentException)
        {
            throw new BridgeException("INVALID_RESPONSE", "Invalid editor response." + Uncertain());
        }

        string Uncertain() => write && sent ? " Check the scene before retrying. The write may have succeeded." : "";
    }

    private JsonObject Offline(string method) => method == "godot_status"
        ? new JsonObject { ["online"] = false, ["writes_enabled"] = false, ["server_writes_enabled"] = options.AllowWrites }
        : throw new BridgeException("EDITOR_OFFLINE", "Open the configured project in Godot and enable the MCP plugin.");

    // A socket carries exactly one request. A lost reply must never trigger a replay.
    internal static async Task<JsonObject> ReadReplyAsync(Stream stream, string id, CancellationToken ct)
    {
        using var frame = new MemoryStream();
        byte[] chunk = new byte[8192];
        while (true)
        {
            int read = await stream.ReadAsync(chunk, ct);
            if (read == 0) throw new EndOfStreamException();
            int lf = Array.IndexOf(chunk, (byte)'\n', 0, read);
            int length = lf < 0 ? read : lf;
            if (frame.Length + length > MaxFrame)
                throw new BridgeException("FRAME_TOO_LARGE", "Reduce the requested scene size.");
            frame.Write(chunk, 0, length);
            if (lf >= 0) break;
        }

        var reply = JsonNode.Parse(frame.GetBuffer().AsSpan(0, (int)frame.Length)) as JsonObject;
        if (reply is null || reply["id"]?.GetValue<string>() != id)
            throw new BridgeException("INVALID_RESPONSE", "Editor response ID mismatch.");
        if (reply["version"]?.GetValue<int>() != Session.Protocol)
            throw new BridgeException("VERSION_MISMATCH", "Install matching versions of the server and addon.");
        if (reply["error"] is JsonObject error)
            throw new BridgeException(error["code"]?.GetValue<string>() ?? "EDITOR_ERROR",
                error["message"]?.GetValue<string>() ?? "Editor command failed.");
        return reply["result"] as JsonObject ??
            throw new BridgeException("INVALID_RESPONSE", "Missing editor result.");
    }
}
