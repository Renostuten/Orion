using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Orion.Application;

namespace Orion.Infrastructure;

internal sealed class DevelopmentContext(JsonElement[] required)
{
    private static readonly JsonSerializerOptions PromptJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly int ToolBytes = JsonSerializer.SerializeToUtf8Bytes(DevelopmentTools.Definitions, PromptJson).Length;
    private const int TemplateAllowance = 256;
    private int observations;
    private double highestRatio;
    private PromptPlan? previous;
    private long? previousTokens;
    private JsonElement? checkpoint;
    private readonly List<JsonElement[]> rounds = [];
    public int RoundCount => rounds.Count;

    public void Add(JsonElement[] round) => rounds.Add(round);

    public PromptPlan Plan(InferenceOptions options, JsonElement? next, JsonElement? newCheckpoint = null, int minimumOmitted = 0)
    {
        var available = options.ContextLength - options.OutputTokens - Math.Max(256, options.ContextLength / 32);
        var saved = newCheckpoint ?? checkpoint;
        var omit = Math.Min(minimumOmitted, rounds.Count);
        while (true)
        {
            JsonElement[] messages = [.. required, .. Optional(saved), .. rounds.Skip(omit).SelectMany(r => r), .. Optional(next)];
            var estimate = Estimate(messages);
            if (estimate <= available || omit == rounds.Count && saved is null)
            {
                // A small window can fit the actual template even when its initial full byte estimate does not.
                // Probe only the required first prompt, with Ollama truncation and shifting disabled.
                var initialProbe = rounds.Count == 0 && observations == 0 && next is null && minimumOmitted == 0 &&
                    available > 0 && estimate <= 2L * available;
                return new(messages, estimate, omit, estimate <= available || initialProbe, saved);
            }
            if (omit < rounds.Count)
                omit++;
            else
                saved = null;
        }
    }

    public void Commit(PromptPlan plan, JsonElement? next)
    {
        rounds.RemoveRange(0, plan.OmittedRounds);
        checkpoint = plan.Checkpoint;
        if (next is { } reminder)
            rounds.Add([reminder]);
    }

    public void Observe(PromptPlan plan, long? tokens, InferenceOptions options)
    {
        // Near-full and missing measurements may reflect a context-limited response.
        if (tokens is not > 0 || tokens > options.ContextLength - options.OutputTokens)
            return;
        if (ExtendsPrevious(plan.Messages) && tokens + 128 < previousTokens)
            return; // A shorter count for an extended prompt may omit cached or truncated tokens.
        var (ascii, _) = MessageCost(plan.Messages);
        highestRatio = Math.Max(highestRatio, (double)tokens.Value / (ascii + ToolBytes));
        observations++;
        previous = plan;
        previousTokens = tokens;
    }

    public void ResetCalibration()
    {
        observations = 0;
        highestRatio = 0;
        previous = null;
        previousTokens = null;
    }

    private long Estimate(JsonElement[] messages)
    {
        // The previous rendered prompt is a measured anchor when only complete messages were appended.
        // Budget new text at its byte size until the runtime has measured it.
        if (previous is { } prior && previousTokens is { } tokens && ExtendsPrevious(messages))
        {
            var (addedAscii, addedOther) = MessageCost(messages.Skip(prior.Messages.Length));
            return tokens + addedAscii + addedOther + TemplateAllowance;
        }

        var (ascii, other) = MessageCost(messages);
        // Compaction changes the rendered prefix. Use the high-water mark for this model and template in this run,
        // with extra headroom. Non-ASCII bytes keep the full conservative cost.
        var ratio = observations < 3 ? 1d : Math.Clamp(highestRatio * 1.35, 0.25, 1.0);
        return (long)Math.Ceiling((ToolBytes + ascii) * ratio) + other + TemplateAllowance;
    }

    private bool ExtendsPrevious(JsonElement[] messages) => previous is { } prior &&
        messages.Take(prior.Messages.Length).SequenceEqual(prior.Messages);

    private static (long Ascii, long Other) MessageCost(IEnumerable<JsonElement> messages)
    {
        long ascii = 0;
        long other = 0;
        foreach (var message in messages)
        {
            ascii += 32;
            Count(OllamaDevelopment.Field(message, "content"));
            Count(OllamaDevelopment.Field(message, "tool_name"));
            Count(OllamaDevelopment.Field(message, "tool_call_id"));
            if (message.TryGetProperty("tool_calls", out var calls))
                Count(JsonSerializer.Serialize(calls, PromptJson));
        }
        return (ascii, other);

        void Count(string? value)
        {
            if (value is null)
                return;
            var asciiChars = value.Count(char.IsAscii);
            ascii += asciiChars;
            other += Encoding.UTF8.GetByteCount(value) - asciiChars;
        }
    }

    private static JsonElement[] Optional(JsonElement? message) => message is { } value ? [value] : [];
}

internal sealed record PromptPlan(JsonElement[] Messages, long EstimatedTokens, int OmittedRounds, bool Fits, JsonElement? Checkpoint);
