using System.Diagnostics;
using System.Text.Json;

namespace GodotMcp;

internal sealed record BridgeOptions(string Project, string SessionDir, bool AllowWrites)
{
    public static BridgeOptions Parse(string[] args)
    {
        string? project = null;
        bool writes = false;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--project" when project is null && i + 1 < args.Length:
                    project = args[++i];
                    break;
                case "--allow-writes" when !writes:
                    writes = true;
                    break;
                default:
                    throw new ArgumentException("Unexpected or duplicate argument.");
            }
        }

        if (project is null || !Path.IsPathFullyQualified(project) ||
            !File.Exists(Path.Combine(project, "project.godot")))
            throw new ArgumentException("Choose an absolute directory containing project.godot.");

        string? dir = Environment.GetEnvironmentVariable("GODOT_MCP_SESSION_DIR");
        if (string.IsNullOrEmpty(dir))
            dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "AppData", "Local", "GodotMcp", "sessions");
        if (!Path.IsPathFullyQualified(dir))
            throw new ArgumentException("GODOT_MCP_SESSION_DIR must be absolute.");

        return new(Normalize(project), Path.GetFullPath(dir), writes);
    }

    public static string Normalize(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)).Replace('\\', '/');
}

internal sealed class BridgeException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

internal sealed record Session(string Project, int Pid, int Port, string Token, int Version)
{
    public const int Protocol = 1;

    public static Session? Find(BridgeOptions options)
    {
        Session? found = null;
        if (!Directory.Exists(options.SessionDir)) return null;

        foreach (var file in Directory.EnumerateFiles(options.SessionDir, "*.json"))
        {
            Session? session;
            try
            {
                using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                if (input.Length > 16384) continue;
                session = JsonSerializer.Deserialize<Session>(input, JsonSerializerOptions.Web);
                if (session is null || string.IsNullOrEmpty(session.Project) ||
                    !Path.IsPathFullyQualified(session.Project) ||
                    !StringComparer.OrdinalIgnoreCase.Equals(BridgeOptions.Normalize(session.Project), options.Project) ||
                    session.Pid <= 0 || !IsRunning(session.Pid, File.GetLastWriteTimeUtc(input.SafeFileHandle)))
                    continue;
            }
            catch (Exception ex) when (ex is FileNotFoundException or JsonException or ArgumentException)
            {
                // Session publication and editor shutdown can race with discovery.
                continue;
            }

            if (found != null)
                throw new BridgeException("AMBIGUOUS_SESSION", "Close duplicate editor instances for this project.");
            if (session.Version != Protocol)
                throw new BridgeException("VERSION_MISMATCH", "Install matching versions of the server and addon.");
            if (session.Port is < 1 or > 65535 || session.Token is not { Length: 64 } ||
                !session.Token.All(char.IsAsciiHexDigit))
                throw new BridgeException("INVALID_SESSION", "Invalid session metadata. Restart the editor plugin.");
            found = session;
        }
        return found;
    }

    private static bool IsRunning(int pid, DateTime publishedUtc)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            // After a crash the OS may reassign this PID to an unrelated process.
            return !process.HasExited && process.StartTime.ToUniversalTime() <= publishedUtc;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return false; }
    }
}
