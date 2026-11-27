using System.Net;
using Microsoft.Extensions.Configuration;
using Orion.Application;
using Orion.Infrastructure;

namespace Orion.Tests;

public class HermesTests
{
    private const string Inventory = """
        {"data":[{"name":"orion-github","enabled":true,"tools":["orion_github_activity"]}]}
        """;

    [Fact]
    public async Task ReadsRunProgressRuntimeAndUsage()
    {
        var progress = new List<HermesProgress>();
        var handler = new ReplyHandler((method, path) => path switch
        {
            "/v1/capabilities" => Json("{}"),
            "/v1/toolsets" => Json(Inventory),
            "/v1/runs" when method == HttpMethod.Post => Json("""{"run_id":"run_123"}"""),
            "/v1/runs/run_123/events" => Json("data: {\"event\":\"tool.started\",\"tool\":\"orion_github_activity\"}\n\ndata: {\"event\":\"run.completed\"}\n\n"),
            "/v1/runs/run_123" => Json("""{"status":"completed","output":"Report text","runtime":{"served":{"model":"qwen3.5:9b"}},"usage":{"total_tokens":90}}"""),
            _ => throw new InvalidOperationException(path)
        });
        var hermes = Client(handler);
        var admitted = false;
        var result = await hermes.Run(new("Write a report.", null), () => { admitted = true; return Task.CompletedTask; },
            update => { progress.Add(update); return Task.CompletedTask; }, CancellationToken.None);
        Assert.True(admitted);
        Assert.Equal("Report text", result.Output);
        Assert.Equal("qwen3.5:9b", result.Model);
        Assert.Contains("90", result.Usage);
        Assert.Equal("run_123", progress[0].RunId);
        Assert.Contains(progress, p => p.Message!.Contains("started the GitHub"));
    }

    [Fact]
    public async Task RejectsBroadToolProfilesBeforeAdmission()
    {
        var hermes = Client(new ReplyHandler((_, path) => Json(path == "/v1/toolsets"
            ? """{"data":[{"name":"terminal","enabled":true,"tools":["terminal"]}]}""" : "{}")));
        var failure = await Assert.ThrowsAsync<HermesFailure>(() => hermes.Run(new("report", null),
            () => throw new InvalidOperationException("unexpected admission"), _ => Task.CompletedTask, CancellationToken.None));
        Assert.False(failure.Retryable);
        Assert.True(failure.Settled);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, true, true)]
    [InlineData(HttpStatusCode.BadGateway, false, false)]
    [InlineData(HttpStatusCode.Unauthorized, false, true)]
    public async Task AdmissionErrorsUseExplicitRetryPolicy(HttpStatusCode status, bool retry, bool settled)
    {
        var hermes = Client(new ReplyHandler((method, path) => method == HttpMethod.Post
            ? new(status) : Json(path == "/v1/toolsets" ? Inventory : "{}")));
        var failure = await Assert.ThrowsAsync<HermesFailure>(() => hermes.Run(new("report", null),
            () => Task.CompletedTask, _ => Task.CompletedTask, CancellationToken.None));
        Assert.Equal(retry, failure.Retryable);
        Assert.Equal(settled, failure.Settled);
    }

    [Fact]
    public async Task GitHubRunRequiresReceiptForItsExactTicket()
    {
        var hermes = Client(new ReplyHandler((_, path) => path switch
        {
            "/v1/capabilities" => Json("{}"),
            "/v1/toolsets" => Json(Inventory),
            "/v1/runs" => Json("""{"run_id":"run_1"}"""),
            "/v1/runs/run_1" => Json("""{"status":"completed","output":"An unsupported claim."}"""),
            _ => Json("")
        }));
        var failure = await Assert.ThrowsAsync<HermesFailure>(() => hermes.Run(new("github", new DateOnly(2026, 11, 1)),
            () => Task.CompletedTask, _ => Task.CompletedTask, CancellationToken.None));
        Assert.Contains("without a successful GitHub CLI lookup", failure.Message);
        Assert.True(failure.Settled);
    }

    private static HermesClient Client(HttpMessageHandler handler)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Orion:ToolKey"] = new string('k', 64), ["Orion:ToolReceipts"] = Path.GetTempPath()
        }).Build();
        return new(new HttpClient(handler) { BaseAddress = new Uri("http://localhost:8643") }, new GitHubTicket(config), config);
    }

    private static HttpResponseMessage Json(string value) => new(HttpStatusCode.OK) { Content = new StringContent(value) };

    private sealed class ReplyHandler(Func<HttpMethod, string, HttpResponseMessage> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(reply(request.Method, request.RequestUri!.AbsolutePath));
    }
}
