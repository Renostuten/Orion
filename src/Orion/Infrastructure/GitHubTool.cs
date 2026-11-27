using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Orion.Domain;

namespace Orion.Infrastructure;

public sealed class GitHubTicket(IConfiguration config)
{
    private string? Key => config["Orion:ToolKey"];
    private string? Receipts => config["Orion:ToolReceipts"];
    public bool Configured => Key is { Length: >= 32 } && Receipts is { Length: > 0 } && Path.IsPathFullyQualified(Receipts);

    public string Issue(DateOnly month)
    {
        var body = $"{Guid.NewGuid():N}.{month:yyyy-MM-dd}.{DateTimeOffset.UtcNow.AddHours(2).ToUnixTimeSeconds()}";
        return body + "." + Sign(body);
    }

    public DateOnly? Validate(string ticket)
    {
        if (!Configured || ticket.Length > 160)
            return null;
        var parts = ticket.Split('.');
        if (parts.Length != 4 || !Guid.TryParseExact(parts[0], "N", out _) ||
            !DateOnly.TryParseExact(parts[1], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var month) ||
            month.Day != 1 || month.Year is < 2008 or > 2100 ||
            !long.TryParse(parts[2], out var expiry) || DateTimeOffset.UtcNow.ToUnixTimeSeconds() > expiry)
            return null;
        var expected = Encoding.ASCII.GetBytes(Sign(string.Join('.', parts.AsSpan(0, 3).ToArray())));
        return CryptographicOperations.FixedTimeEquals(expected, Encoding.ASCII.GetBytes(parts[3])) ? month : null;
    }

    public bool HasReceipt(string ticket) => File.Exists(Receipt(ticket));

    public void Record(string ticket)
    {
        Directory.CreateDirectory(Receipts!);
        File.WriteAllText(Receipt(ticket), "GitHub CLI lookup completed." + Environment.NewLine);
    }

    private string Receipt(string ticket) =>
        Path.Combine(Receipts!, Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(ticket))) + ".txt");

    private string Sign(string body) =>
        Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(Key!), Encoding.ASCII.GetBytes(body)));
}

public sealed class GitHubTool(GitHubTicket tickets, string executable)
{
    public async Task Serve()
    {
        var ticket = await Console.In.ReadLineAsync();
        var month = ticket is null ? null : tickets.Validate(ticket);
        var result = ticket is null || month is null
            ? Result("A valid ORION report ticket is required.", true)
            : await Run(ticket, month.Value);
        await Console.Out.WriteLineAsync(result);
    }

    private async Task<string> Run(string ticket, DateOnly month)
    {

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        try
        {
            var login = (await Gh(deadline.Token, "user", "--jq", ".login")).Trim();
            if (login.Length is < 1 or > 39 || !login.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
                return Result("GitHub CLI did not return a valid authenticated user.", true);
            var end = month.AddMonths(1).AddDays(-1);
            var firstSecond = TimeZoneInfo.ConvertTimeToUtc(month.ToDateTime(TimeOnly.MinValue), OrionTime.Sydney);
            var lastSecond = TimeZoneInfo.ConvertTimeToUtc(month.AddMonths(1).ToDateTime(TimeOnly.MinValue), OrionTime.Sydney).AddSeconds(-1);
            using var matches = JsonDocument.Parse(await Search(
                $"author:{login} author-date:{firstSecond:yyyy-MM-ddTHH:mm:ssZ}..{lastSecond:yyyy-MM-ddTHH:mm:ssZ}"));
            var count = matches.RootElement.GetProperty("total_count").GetInt32();
            var incomplete = matches.RootElement.GetProperty("incomplete_results").GetBoolean();
            string? latest = null;
            if (count == 0)
            {
                using var recent = JsonDocument.Parse(await Search($"author:{login}"));
                incomplete |= recent.RootElement.GetProperty("incomplete_results").GetBoolean();
                var items = recent.RootElement.GetProperty("items");
                if (items.GetArrayLength() > 0)
                    latest = items[0].GetProperty("commit").GetProperty("author").GetProperty("date").GetString();
            }
            tickets.Record(ticket);
            return Result(JsonSerializer.Serialize(new
            {
                login, from = month, through = end, indexedCommitCount = count, latestIndexedAuthorDate = latest,
                incomplete, limitations = "GitHub commit search covers indexed commits on default branches visible to the authenticated account. It can omit commits on other branches, unindexed commits, and commits GitHub cannot associate with the account. The search uses commit author timestamps within the Australia/Sydney calendar month."
            }), false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException or
            System.ComponentModel.Win32Exception or JsonException or IOException or KeyNotFoundException)
        {
            return Result("The read-only GitHub CLI lookup failed. Check gh authentication and GitHub service availability.", true);
        }

        Task<string> Search(string query) => Gh(deadline.Token, "search/commits", "-f", $"q={query}",
            "-f", "sort=author-date", "-f", "order=desc", "-f", "per_page=1");
    }

    private async Task<string> Gh(CancellationToken ct, string endpoint, params string[] arguments)
    {
        if (!Path.IsPathFullyQualified(executable))
            throw new InvalidOperationException("GitHub CLI must use an absolute path.");
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, RedirectStandardOutput = true,
            RedirectStandardError = true, CreateNoWindow = true };
        foreach (var arg in new[] { "api", "--hostname", "github.com", "--method", "GET", endpoint }.Concat(arguments))
            start.ArgumentList.Add(arg);
        start.Environment["GH_PROMPT_DISABLED"] = "1";
        using var child = Process.Start(start) ?? throw new InvalidOperationException("GitHub CLI failed to start.");
        try
        {
            var output = child.StandardOutput.ReadToEndAsync(ct);
            var errors = child.StandardError.ReadToEndAsync(ct);
            await child.WaitForExitAsync(ct);
            await errors;
            if (child.ExitCode != 0)
                throw new InvalidOperationException("GitHub CLI exited with an error.");
            return await output;
        }
        catch (OperationCanceledException)
        {
            if (!child.HasExited)
                child.Kill();
            throw;
        }
    }

    private static string Result(string text, bool isError) => isError ? JsonSerializer.Serialize(new { error = text }) : text;
}
