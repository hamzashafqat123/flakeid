using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FlakeId.Leasing;
using FlakeId.Service;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace FlakeId.Tests;

public sealed class ServiceTests : IAsyncLifetime
{
    private readonly TempFolder _folder = new();
    private readonly WebApplicationFactory<Program> _app;
    private readonly HttpClient _client;

    public ServiceTests()
    {
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host
            .UseSetting("Flake:SqlitePath", _folder.File("leases.db"))
            .UseSetting("Flake:Lab", "true"));
        _client = _app.CreateClient();
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        var node = _app.Services.GetRequiredService<FlakeNode>();
        await _app.DisposeAsync();
        Assert.Equal(0, node.TryFill(new long[1], out _)); // Shut down with the server, not some time later.
        _folder.Dispose();
    }

    [Fact]
    public async Task A_new_id_is_a_string_and_can_be_taken_apart_again()
    {
        var made = await _client.PostAsync("/ids", null);
        var body = JsonNode.Parse(await made.Content.ReadAsStringAsync())!;

        Assert.Equal(HttpStatusCode.OK, made.StatusCode);
        Assert.Equal(JsonValueKind.String, body["id"]!.GetValueKind());
        var id = body["id"]!.GetValue<string>();
        var byNumber = await _client.GetStringAsync($"/ids/{id}");
        var byText = await _client.GetStringAsync($"/ids/text/{body["text"]}");
        Assert.Equal(body.ToJsonString(), JsonNode.Parse(byNumber)!.ToJsonString());
        Assert.Equal(byNumber, byText);
    }

    [Fact]
    public async Task Parallel_batches_never_overlap()
    {
        var batches = await Task.WhenAll(Enumerable.Range(0, 40).Select(async _ =>
        {
            var answer = await _client.PostAsync("/ids/batch?count=1000", null);
            return (await answer.Content.ReadFromJsonAsync<IdBatch>())!.Ids;
        }));

        Assert.All(batches, batch => Assert.Equal(batch.OrderBy(long.Parse), batch));
        Assert.Equal(40_000, batches.SelectMany(b => b).Distinct().Count());
    }

    [Theory]
    [InlineData("/ids/batch?count=0")]
    [InlineData("/ids/batch?count=1001")]
    [InlineData("/ids/batch")]
    [InlineData("/ids/batch?count=many")]
    public async Task A_batch_outside_the_limit_is_a_400(string path)
    {
        var answer = await _client.PostAsync(path, null);

        Assert.Equal(HttpStatusCode.BadRequest, answer.StatusCode);
        Assert.Equal("application/problem+json", answer.Content.Headers.ContentType?.MediaType);
    }

    [Theory]
    [InlineData("/ids/-1")]
    [InlineData("/ids/9223372036854775808")]
    [InlineData("/ids/1e5")]
    [InlineData("/ids/text/short")]
    [InlineData("/ids/text/zzzzzzzzzzz")]
    public async Task Something_that_is_not_an_id_is_a_400(string path)
    {
        var answer = await _client.GetAsync(path);

        Assert.Equal(HttpStatusCode.BadRequest, answer.StatusCode);
        Assert.Equal("application/problem+json", answer.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task A_node_that_cannot_issue_answers_503_with_the_reason()
    {
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync("/health")).StatusCode);

        await _app.Services.GetRequiredService<FlakeNode>().DisposeAsync();

        var answer = await _client.PostAsync("/ids", null);
        var body = JsonNode.Parse(await answer.Content.ReadAsStringAsync())!;
        Assert.Equal(HttpStatusCode.ServiceUnavailable, answer.StatusCode);
        Assert.Equal("application/problem+json", answer.Content.Headers.ContentType?.MediaType);
        Assert.Equal("Closed", body["reason"]!.GetValue<string>());
        Assert.NotNull(answer.Headers.RetryAfter);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await _client.GetAsync("/health")).StatusCode);
    }

    [Fact]
    public async Task Status_shows_the_lease_and_the_layout()
    {
        var status = JsonNode.Parse(await _client.GetStringAsync("/status"))!;

        Assert.True(status["issuing"]!.GetValue<bool>());
        Assert.Equal(0, status["node"]!.GetValue<int>());
        Assert.Equal(41, status["layout"]!["timeBits"]!.GetValue<int>());
    }

    [Fact]
    public async Task Page_and_api_docs_are_served()
    {
        Assert.Contains("FlakeID", (await _client.GetStringAsync("/")).Replace("<em>", "").Replace("</em>", ""));
        Assert.Contains("/ids/batch", await _client.GetStringAsync("/swagger/v1/swagger.json"));
    }

    [Fact]
    public async Task In_the_lab_a_frozen_process_loses_its_number_to_the_one_that_waits()
    {
        var full = await LabUntil(s => s.Processes.Count(p => p.State == "issuing") == 3);
        var victim = full.Processes.First(p => p.State == "issuing");
        var standby = full.Processes.Single(p => p.State == "waiting");

        await _client.PostAsync($"/lab/{victim.Name}/freeze", null);
        await LabUntil(s => s.Tenures.Any(t => t.Process == standby.Name && t.Node == victim.Node));
        await _client.PostAsync($"/lab/{victim.Name}/thaw", null);
        var after = await LabUntil(s => s.Processes.Any(p => p.Name == victim.Name && p.State == "waiting"));

        var tenures = after.Tenures.Where(t => t.Node == victim.Node).OrderBy(t => t.Fence).ToList();
        Assert.True(tenures[0].Last < tenures[1].First);
        Assert.Equal(0, after.Duplicates);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.PostAsync("/lab/Z/freeze", null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PostAsync("/lab/A/clock?offsetMs=-9223372036854775808", null)).StatusCode);
    }

    private async Task<LabState> LabUntil(Func<LabState, bool> condition)
    {
        for (var tries = 0; tries < 600; tries++)
        {
            var state = (await _client.GetFromJsonAsync<LabState>("/lab"))!;
            if (condition(state))
            {
                return state;
            }

            await Task.Delay(100);
        }

        throw new TimeoutException("The lab did not get there within a minute.");
    }
}
