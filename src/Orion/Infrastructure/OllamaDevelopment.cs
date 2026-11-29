using System.Net.Http.Json;
using System.Net;
using System.Text.Json;
using Orion.Application;

namespace Orion.Infrastructure;

public sealed record InferenceTurn(JsonElement Message, long? InputTokens, long? OutputTokens, long? GenerationNs,
    string? DoneReason = null, bool? Done = null);

internal sealed class DevelopmentModelFailure(string diagnostic) : Exception(diagnostic);
internal sealed class DevelopmentContextLimit : Exception;

public interface IDevelopmentInference : ILocalModels
{
    Task<string?> Version(CancellationToken ct);
    Task<int?> LoadedContext(string model, CancellationToken ct);
    Task<InferenceTurn> Chat(DevelopmentSpec spec, IReadOnlyList<JsonElement> messages, CancellationToken ct);
}

public sealed class OllamaDevelopment(IHttpClientFactory clients) : IDevelopmentInference
{
    public async Task<IReadOnlyList<LocalModel>> List(CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            using var client = clients.CreateClient("ollama-developer");
            var tags = await client.GetFromJsonAsync<JsonElement>("api/tags", deadline.Token);
            return tags.GetProperty("models").EnumerateArray().Where(model =>
                Number(model, "size") > 0 && Field(model, "remote_host") is null && Field(model, "remote_model") is null &&
                Field(model, "name") is { Length: > 0 } name && !name.EndsWith("-cloud", StringComparison.OrdinalIgnoreCase) &&
                !name.EndsWith(":cloud", StringComparison.OrdinalIgnoreCase) &&
                Field(model, "digest") is { Length: 64 })
                .Select(model => new LocalModel(Field(model, "name")!, Field(model, "digest")!,
                    model.TryGetProperty("details", out var details) ? Field(details, "quantization_level") : null))
                .OrderBy(model => model.Name, StringComparer.Ordinal).ToArray();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or JsonException or
            OperationCanceledException or InvalidOperationException or KeyNotFoundException)
        {
            return [];
        }
    }

    public async Task<string?> Version(CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            using var client = clients.CreateClient("ollama-developer");
            return Field(await client.GetFromJsonAsync<JsonElement>("api/version", deadline.Token), "version");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or JsonException or OperationCanceledException)
        {
            return null;
        }
    }

    public async Task<bool> SupportsTools(string model, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            using var client = clients.CreateClient("ollama-developer");
            using var reply = await client.PostAsJsonAsync("api/show", new { model }, deadline.Token);
            if (!reply.IsSuccessStatusCode)
                return false;
            var details = await reply.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: deadline.Token);
            return details.ValueKind == JsonValueKind.Object && details.TryGetProperty("capabilities", out var caps) &&
                caps.ValueKind == JsonValueKind.Array && caps.EnumerateArray().Any(cap =>
                    cap.ValueKind == JsonValueKind.String && cap.GetString() == "tools");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or JsonException or OperationCanceledException)
        {
            return false;
        }
    }

    public async Task<int?> LoadedContext(string model, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            using var client = clients.CreateClient("ollama-developer");
            var list = await client.GetFromJsonAsync<JsonElement>("api/ps", deadline.Token);
            return (int?)list.GetProperty("models").EnumerateArray().Where(m => Field(m, "name") == model)
                .Select(m => Number(m, "context_length")).FirstOrDefault();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or JsonException or
            OperationCanceledException or InvalidOperationException or KeyNotFoundException)
        {
            return null;
        }
    }

    public async Task<InferenceTurn> Chat(DevelopmentSpec spec, IReadOnlyList<JsonElement> messages, CancellationToken ct)
    {
        try
        {
            using var client = clients.CreateClient("ollama-developer");
            var options = spec.Inference ?? throw new DevelopmentFailure("Native inference settings are missing.");
            using var request = new HttpRequestMessage(HttpMethod.Post, "api/chat");
            request.Content = JsonContent.Create(new
            {
                model = spec.Model.Name, messages, tools = DevelopmentTools.Definitions, stream = false, think = options.Think,
                truncate = options.Truncate ?? false, shift = options.Shift ?? false,
                options = new { num_ctx = options.ContextLength, num_predict = options.OutputTokens,
                    temperature = options.Temperature, seed = options.Seed, top_k = options.TopK, top_p = options.TopP,
                    presence_penalty = options.PresencePenalty }
            });
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
            {
                if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.RequestEntityTooLarge)
                {
                    using var body = new StreamReader(await response.Content.ReadAsStreamAsync(ct));
                    var bounded = new char[2048];
                    var count = await body.ReadBlockAsync(bounded.AsMemory(), ct);
                    var diagnostic = new string(bounded, 0, count);
                    if (diagnostic.Contains("prompt is longer than the context length", StringComparison.OrdinalIgnoreCase) ||
                        diagnostic.Contains("prompt exceeds the available context", StringComparison.OrdinalIgnoreCase))
                        throw new DevelopmentContextLimit();
                }
                throw new DevelopmentModelFailure($"model error (HTTP {(int)response.StatusCode})");
            }
            var data = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: ct);
            if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("message", out var message) ||
                Field(message, "role") != "assistant")
                throw new DevelopmentModelFailure("model error (invalid chat response)");
            bool? done = data.TryGetProperty("done", out var value) ? value.ValueKind == JsonValueKind.True : null;
            return new(message, Number(data, "prompt_eval_count"), Number(data, "eval_count"), Number(data, "eval_duration"),
                Field(data, "done_reason"), done);
        }
        catch (JsonException)
        {
            throw new DevelopmentModelFailure("model error (invalid response JSON)");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            throw new DevelopmentFailure("The local Ollama service could not be reached.");
        }
    }

    public static string? Field(JsonElement value, string key) => value.ValueKind == JsonValueKind.Object &&
        value.TryGetProperty(key, out var property) && property.ValueKind == JsonValueKind.String ? property.GetString() : null;

    private static long? Number(JsonElement value, string key) => value.ValueKind == JsonValueKind.Object &&
        value.TryGetProperty(key, out var property) && property.ValueKind == JsonValueKind.Number &&
        property.TryGetInt64(out var number) && number >= 0 ? number : null;
}
