using System.Text.Json;

namespace Orion.Infrastructure;

internal sealed record DevelopmentToolCall(string Name, JsonElement Arguments, string? Id);
internal sealed record DevelopmentToolBatch(int Count, DevelopmentToolCall[] Calls, string? Rejection = null);

internal static class DevelopmentTools
{
    private const int MaxCalls = 4;
    private static readonly Argument Path = new("path", "string", "Repository-relative file path", 400);
    private static readonly Argument Scope = Path with
    {
        Description = "Repository-relative file or directory. Omit or use an empty string for the whole repository.",
        Optional = true,
        AllowEmpty = true
    };
    private static readonly HashSet<string> GeneratedDirectories = new(StringComparer.Ordinal)
        { "node_modules", "bin", "obj", "dist", "TestResults" };

    private static readonly Tool[] Tools =
    [
        new("list_files", "List tracked files, optionally under a path.", [Scope]),
        new("read_file", "Read numbered UTF-8 lines, at most 200.", [Path,
            new("start_line", "integer", "First line, inclusive", 1_000_000),
            new("end_line", "integer", "Last line, inclusive", 1_000_000)]),
        new("search", "Find literal text in tracked and new source files.", [
            new("text", "string", "Literal text on one line", 300), Scope]),
        new("replace_text", "Replace exactly one occurrence in an existing UTF-8 file. Include line breaks and indentation exactly.", [Path,
            new("old_text", "string", "Exact text to replace", 10000),
            new("new_text", "string", "Replacement text, empty to delete", 10000, AllowEmpty: true)]),
        new("git_diff", "Inspect changes against HEAD and list untracked files.", [Scope]),
        new("shell", "Run POSIX /bin/sh in the offline Linux repository for builds, tests, new files or other work.",
            [new("command", "string", "POSIX shell command using repository-relative paths", 10000)])
    ];

    public static object[] Definitions { get; } = Tools.Select(tool => new
    {
        type = "function",
        function = new
        {
            name = tool.Name, description = tool.Description,
            parameters = Parameters(tool)
        }
    }).Cast<object>().ToArray();

    public static object[] CodexDefinitions { get; } = Tools.Select(tool => (object)new
    {
        type = "function", name = tool.Name, description = tool.Description, inputSchema = Parameters(tool), deferLoading = false
    }).ToArray();

    private static object Parameters(Tool tool) => new
    {
        type = "object", properties = tool.Arguments.ToDictionary(p => p.Name, Schema),
        required = tool.Arguments.Where(p => !p.Optional).Select(p => p.Name).ToArray(),
        additionalProperties = false
    };

    public static Task<ProcessOutput> Execute(IDevelopmentSandbox sandbox, Guid id, DevelopmentToolCall call, CancellationToken ct) =>
        call.Name == "shell"
            ? sandbox.Shell(id, call.Arguments.GetProperty("command").GetString()!, ct)
            : sandbox.EditTool(id, call.Name, call.Arguments, ct);

    public static bool HasWorkspaceOutputLimit(string tool, string stdout) => tool switch
    {
        "read_file" => stdout.Contains(" [Line truncated]", StringComparison.Ordinal),
        "list_files" or "git_diff" => stdout.Contains("[File list limited.", StringComparison.Ordinal),
        "search" => stdout.Contains("[Search scan limited.", StringComparison.Ordinal) ||
            stdout.Contains("[Match limit reached.", StringComparison.Ordinal),
        _ => false
    };

    private static object Schema(Argument argument) => argument.Type == "integer"
        ? new { type = argument.Type, description = argument.Description, minimum = 1, maximum = argument.Limit }
        : new { type = argument.Type, description = argument.Description, minLength = argument.AllowEmpty ? 0 : 1, maxLength = argument.Limit };

    public static DevelopmentToolBatch Parse(JsonElement message)
    {
        if (message.ValueKind != JsonValueKind.Object)
            return new(0, [], "The assistant message must be an object.");
        if (!message.TryGetProperty("tool_calls", out var calls))
            return new(0, []);
        if (calls.ValueKind != JsonValueKind.Array)
            return new(0, [], $"tool_calls must be an array. Received {Kind(calls)}.");
        var count = calls.GetArrayLength();
        if (count > MaxCalls)
            return new(count, [], $"Send at most {MaxCalls} tool calls per turn. Received {count}.");

        var result = new DevelopmentToolCall[count];
        var identifiers = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < count; i++)
        {
            Tool? tool = null;
            JsonElement arguments = default;
            DevelopmentToolBatch Reject(string reason) =>
                new(count, [], $"Call {i + 1} ({tool?.Name ?? "unknown tool"}), arguments {Shape(tool, arguments)}. {reason}");

            try
            {
                var call = calls[i];
                if (call.ValueKind != JsonValueKind.Object || !call.TryGetProperty("function", out var function) ||
                    function.ValueKind != JsonValueKind.Object)
                    return Reject("Each call requires a function object.");
                function.TryGetProperty("arguments", out arguments);
                var name = OllamaDevelopment.Field(function, "name");
                tool = Tools.FirstOrDefault(t => t.Name == name);
                if (tool is null)
                    return Reject($"Choose one of the advertised tools ({string.Join(", ", Tools.Select(t => t.Name))}).");
                if (arguments.ValueKind != JsonValueKind.Object)
                    return Reject("Send arguments as a JSON object. Use {} when no arguments are required.");
                if (Validate(tool, arguments) is { } problem)
                    return Reject(problem);
                if (call.TryGetProperty("id", out var rawId) && rawId.ValueKind is not (JsonValueKind.Null or JsonValueKind.String))
                    return Reject("The optional call ID must be a string.");
                var id = OllamaDevelopment.Field(call, "id");
                if (id is { Length: > 0 } && (id.Length > 128 || id.Any(char.IsControl)))
                    return Reject("The optional call ID must fit within 128 characters and contain no control characters.");
                if (!string.IsNullOrEmpty(id) && !identifiers.Add(id))
                    return Reject("Each call in the batch requires a distinct ID when IDs are supplied.");

                // Validation only allows an empty path on the repository-wide tools. Dispatch their canonical form.
                if (OllamaDevelopment.Field(arguments, "path") == "")
                    arguments = JsonSerializer.SerializeToElement(arguments.EnumerateObject()
                        .Where(p => p.Name != "path").ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal));
                result[i] = new(tool.Name, arguments, id);
            }
            catch (InvalidOperationException)
            {
                return Reject("Use valid Unicode in tool names, call IDs and argument fields.");
            }
        }
        return new(count, result);
    }

    private static string? Validate(Tool tool, JsonElement arguments)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in arguments.EnumerateObject())
        {
            if (tool.Arguments.FirstOrDefault(p => p.Name == property.Name) is not { } argument)
                return $"Remove the unexpected field. Allowed fields are {string.Join(", ", tool.Arguments.Select(p => p.Name))}.";
            if (!seen.Add(property.Name))
                return $"Supply '{argument.Name}' exactly once.";
            if (argument.Type == "integer")
            {
                if (property.Value.ValueKind != JsonValueKind.Number || !property.Value.TryGetInt32(out var number) ||
                    number < 1 || number > argument.Limit)
                    return $"'{argument.Name}' must be a JSON integer between 1 and {argument.Limit}.";
                continue;
            }
            if (property.Value.ValueKind != JsonValueKind.String)
                return $"'{argument.Name}' must be a JSON string.";
            if (ValidateString(argument, property.Value) is { } problem)
                return problem;
        }
        if (tool.Arguments.FirstOrDefault(p => !p.Optional && !seen.Contains(p.Name)) is { } missing)
            return $"Supply the required '{missing.Name}' field.";
        if (tool.Name == "read_file" &&
            arguments.GetProperty("end_line").GetInt32() - arguments.GetProperty("start_line").GetInt32() is < 0 or >= 200)
            return "Choose an inclusive range of at most 200 lines with 'end_line' at or after 'start_line'.";
        return null;
    }

    private static string? ValidateString(Argument argument, JsonElement property)
    {
        string value;
        try { value = property.GetString()!; }
        catch (InvalidOperationException) { return $"'{argument.Name}' must contain valid Unicode text."; }
        if (value.Length == 0)
            return argument.AllowEmpty ? null : $"'{argument.Name}' must be a nonempty string.";
        if (value.Length > argument.Limit)
            return $"'{argument.Name}' must contain at most {argument.Limit} characters.";
        if (value.Contains('\0'))
            return $"'{argument.Name}' must contain no NUL characters.";
        return argument.Name switch
        {
            "path" when !DockerDevelopmentSandbox.SafePath(value) || value.EndsWith('/') ||
                value.Split('/').Any(GeneratedDirectories.Contains) =>
                "Use a repository-relative source path without dot segments, private paths, or generated directories." +
                (argument.Optional ? " Omit 'path' or use an empty string for the whole repository." : ""),
            "command" when string.IsNullOrWhiteSpace(value) => "Supply a nonblank POSIX shell 'command'.",
            "text" when value.Any(char.IsControl) => "'text' must contain one line of literal text without control characters.",
            _ => null
        };
    }

    private static string Shape(Tool? tool, JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object)
            return Kind(arguments);
        try
        {
            var fields = arguments.EnumerateObject().Take(5).Select(p =>
                $"{(tool?.Arguments.Any(a => a.Name == p.Name) == true ? p.Name : "<unexpected>")}:{Kind(p.Value)}").ToArray();
            return $"object [{string.Join(", ", fields.Take(4))}{(fields.Length > 4 ? ", …" : "")}]";
        }
        catch (InvalidOperationException)
        {
            return "object [invalid field name]";
        }
    }

    private static string Kind(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Undefined => "missing",
        JsonValueKind.True or JsonValueKind.False => "boolean",
        _ => value.ValueKind.ToString().ToLowerInvariant()
    };

    private sealed record Argument(string Name, string Type, string Description, int Limit, bool Optional = false, bool AllowEmpty = false);
    private sealed record Tool(string Name, string Description, Argument[] Arguments);
}
