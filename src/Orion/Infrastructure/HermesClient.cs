using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Orion.Application;

namespace Orion.Infrastructure;

public sealed class HermesClient(HttpClient http, GitHubTicket tickets, IConfiguration config) : IHermes
{
    public const string GitHubToolName = "orion_github_activity";
    private const string Toolset = "orion-github";

    public async Task<HermesHealth> Probe(CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            using var capabilities = await Read("v1/capabilities", deadline.Token);
            using var inventory = await Read("v1/toolsets", deadline.Token);
            var data = inventory.RootElement.ValueKind == JsonValueKind.Array ? inventory.RootElement
                : Find(inventory.RootElement, "data");
            var enabled = data.ValueKind == JsonValueKind.Array
                ? data.EnumerateArray().Where(x => Find(x, "enabled").ValueKind == JsonValueKind.True).ToArray()
                : [];
            var tools = enabled.Length == 1 ? Find(enabled[0], "tools") : default;
            var safe = enabled.Length == 1 && Get(enabled[0], "name") == Toolset &&
                tools.ValueKind == JsonValueKind.Array && tools.GetArrayLength() == 1 &&
                tools[0].GetString() == GitHubToolName && tickets.Configured;
            return new(true, safe, safe ? "Read-only tool profile verified." :
                "Connected. ORION could not verify the read-only GitHub toolset.");
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            return new(false, false, "Hermes rejected API authentication.");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            ex is HttpRequestException or JsonException or OperationCanceledException)
        {
            return new(false, false, "Hermes API or tool inventory is unavailable.");
        }
    }

    public async Task<HermesResult> Run(HermesTask task, Func<Task> admitting,
        Func<HermesProgress, Task> progress, CancellationToken ct)
    {
        var health = await Probe(ct);
        if (!health.Restricted)
            throw new HermesFailure(health.Detail, retryable: !health.Connected, settled: true);

        var ticket = task.ReportMonth is { } month ? tickets.Issue(month) : null;
        var input = task.Input;
        if (ticket is not null)
            input += $"\nCall {GitHubToolName} once with period_ticket set exactly to this value: {ticket}\nUse its data, and omit the ticket from your response.";

        await admitting();
        var model = config["Hermes:Model"];
        using var response = string.IsNullOrWhiteSpace(model)
            ? await http.PostAsJsonAsync("v1/runs", new { input }, ct)
            : await http.PostAsJsonAsync("v1/runs", new { input, model, provider = "custom" }, ct);
        if (!response.IsSuccessStatusCode)
        {
            var code = (int)response.StatusCode;
            var retryable = code is 429 or 503;
            throw new HermesFailure($"Hermes rejected run admission (HTTP {code}).", retryable,
                settled: retryable || code is 400 or 401 or 403 or 404 or 409 or 422);
        }
        using var receipt = await Parse(response, ct);
        var id = Get(receipt.RootElement, "run_id");
        if (string.IsNullOrEmpty(id) || id.Length > 160 || !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            throw new HermesFailure("Hermes returned an invalid run identifier.");
        await progress(new(id, "Hermes accepted the task."));

        try
        {
            await Stream(id, progress, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException)
        {
            await progress(new(null, "The Hermes progress stream closed. Polling for the result."));
        }
        while (true)
        {
            using var result = await Read($"v1/runs/{id}", ct);
            var root = result.RootElement;
            switch (Get(root, "status"))
            {
                case "completed":
                    var output = Get(root, "output");
                    if (string.IsNullOrWhiteSpace(output))
                        throw new HermesFailure("Hermes completed without a text response.", settled: true);
                    if (ticket is not null && !tickets.HasReceipt(ticket))
                        throw new HermesFailure("Hermes returned without a successful GitHub CLI lookup for the requested month.", settled: true);
                    if (ticket is not null)
                        await progress(new(null, "Verified GitHub CLI lookup for the requested month."));
                    var runtime = Find(root, "runtime");
                    var served = new[] { Get(Find(runtime, "served"), "model"), Get(runtime, "model"), Get(root, "model") }
                        .FirstOrDefault(name => !string.IsNullOrWhiteSpace(name) && name != "hermes-agent");
                    var usage = Find(root, "usage");
                    var safeOutput = ticket is null ? output : output.Replace(ticket, "[redacted tool ticket]", StringComparison.Ordinal);
                    return new(safeOutput[..Math.Min(safeOutput.Length, 100_000)], served,
                        usage.ValueKind == JsonValueKind.Object ? usage.GetRawText() : null);
                case "failed":
                    throw new HermesFailure("Hermes reported a failed run. See the isolated gateway log for details.", settled: true);
                case "cancelled":
                case "interrupted":
                    throw new HermesFailure("Hermes ended the run before completion.", settled: true);
                case "unknown":
                    throw new HermesFailure("Hermes could not confirm the outcome of the run.");
            }
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
        }
    }

    public async Task<bool> Stop(string? id, DateTimeOffset admissionAt, CancellationToken ct)
    {
        if (id is null)
            return false;
        try
        {
            using var stop = await http.PostAsJsonAsync($"v1/runs/{id}/stop", new { }, ct);
            while (true)
            {
                using var status = await Read($"v1/runs/{id}", ct);
                switch (Get(status.RootElement, "status"))
                {
                    case "completed" or "failed" or "cancelled" or "interrupted":
                        return true;
                    case "unknown":
                        return false;
                }
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or OperationCanceledException)
        {
            return false;
        }
    }

    private async Task Stream(string id, Func<HermesProgress, Task> progress, CancellationToken ct)
    {
        using var response = await http.GetAsync($"v1/runs/{id}/events", HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct));
        var count = 0;
        var writing = false;
        var eventName = "";
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (line.StartsWith("event:", StringComparison.Ordinal))
                eventName = line[6..].Trim();
            if (!line.StartsWith("data:", StringComparison.Ordinal))
                continue;
            using var json = JsonDocument.Parse(line[5..]);
            var message = json.RootElement;
            var kind = Get(message, "type") ?? Get(message, "event") ?? eventName;
            if (kind is "run.completed" or "run.failed" or "run.cancelled" or "run.interrupted")
                return;
            if (kind == "message.delta" && !writing)
            {
                writing = true;
                await progress(new(null, "Hermes is generating its response."));
            }
            if (kind is "tool.started" or "tool.completed" or "tool.failed" &&
                Get(message, "tool") == GitHubToolName && count++ < 50)
            {
                var outcome = Find(message, "is_error").ValueKind == JsonValueKind.True ? "tool.failed" : kind;
                await progress(new(null, outcome switch
                {
                    "tool.started" => "Hermes started the GitHub activity tool.",
                    "tool.completed" => "Hermes finished the GitHub activity tool.",
                    _ => "The GitHub activity tool reported an error."
                }));
            }
        }
    }

    private async Task<JsonDocument> Read(string path, CancellationToken ct)
    {
        using var response = await http.GetAsync(path, ct);
        response.EnsureSuccessStatusCode();
        return await Parse(response, ct);
    }

    private static async Task<JsonDocument> Parse(HttpResponseMessage response, CancellationToken ct) =>
        await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);

    private static JsonElement Find(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) ? value : default;

    private static string? Get(JsonElement item, string name) =>
        Find(item, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    public static void Configure(HttpClient http, IConfiguration config)
    {
        var endpoint = new Uri(config["Hermes:BaseUrl"] ?? "http://127.0.0.1:8643/");
        if (!endpoint.IsLoopback || endpoint.Scheme is not ("http" or "https") || endpoint.AbsolutePath != "/")
            throw new InvalidOperationException("Hermes:BaseUrl must be a loopback HTTP(S) origin.");
        http.BaseAddress = endpoint;
        http.Timeout = Timeout.InfiniteTimeSpan;
        if (config["Hermes:ApiKey"] is { Length: > 0 } key)
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
    }
}
