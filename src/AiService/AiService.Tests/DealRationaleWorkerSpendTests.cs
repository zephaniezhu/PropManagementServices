using System.Net;
using System.Text;
using AiService.Business;
using AiService.Business.Spend;
using AiService.Business.Workers;
using AiService.DataAccess;
using AiService.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Opts = Microsoft.Extensions.Options.Options;

namespace AiService.Tests;

/// <summary>
/// The worker half of the monthly limit: at the OpenAI limit a deal that needs a rationale
/// is skipped without a model call, and left unrecorded so it is written next month.
/// </summary>
public class DealRationaleWorkerSpendTests
{
    private static readonly DateTimeOffset MidMonth = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);

    private sealed class StubPrompts : IPromptTemplateRepository
    {
        public Task<PromptTemplate?> GetActiveAsync(string feature, CancellationToken ct = default) =>
            Task.FromResult<PromptTemplate?>(new PromptTemplate
            {
                Id = "p1", Feature = feature, Version = 1, IsActive = true,
                SystemPrompt = "Explain the score.", CreatedAt = "2026-09-01T00:00:00Z",
            });
    }

    private sealed class NullQuestionLog : IAiQuestionLogRepository
    {
        public Task AddAsync(AiQuestionLog entry, CancellationToken ct = default) => Task.CompletedTask;
    }

    /// <summary>Answers like LiteLLM's chat completions endpoint and counts the calls.</summary>
    private sealed class StubLiteLlm : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            const string body = """
                {"choices":[{"message":{"role":"assistant","content":"Strong cap rate spread."}}],
                 "usage":{"prompt_tokens":200,"completion_tokens":20}}
                """;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }

    private static (DealRationaleWorker Worker, StubLiteLlm Model, FakeWorkRecordRepository Records,
        FakeEventPublisher Publisher, FakeAiRequestLogRepository Ledger) Build(double openAiSpent)
    {
        var options = new WorkerOptions
        {
            Enabled = true,
            RationaleEnabled = true,
            MaxConcurrentModelCalls = 1,
            MinCallIntervalMs = 0,
        };
        var model = new StubLiteLlm();
        var records = new FakeWorkRecordRepository();
        var publisher = new FakeEventPublisher();
        var ledger = new FakeAiRequestLogRepository { CostByModel = { ["rationale-default"] = openAiSpent } };
        var time = new MutableTimeProvider(MidMonth);

        var worker = new DealRationaleWorker(
            records,
            new StubPrompts(),
            new RationaleClient(new HttpClient(model) { BaseAddress = new Uri("http://litellm") },
                NullLogger<RationaleClient>.Instance),
            new ModelCallPolicy(NullLogger<ModelCallPolicy>.Instance, (_, _) => Task.CompletedTask),
            new ModelCallThrottle(Opts.Create(options), time),
            new RequestLedger(ledger, new NullQuestionLog(), NullLogger<RequestLedger>.Instance),
            SpendGuards.Create(ledger, SpendGuards.Options(openAi: 10), time),
            publisher,
            Opts.Create(options),
            NullLogger<DealRationaleWorker>.Instance);

        return (worker, model, records, publisher, ledger);
    }

    [Fact]
    public async Task Under_the_limit_the_rationale_is_written()
    {
        var (worker, model, records, publisher, _) = Build(openAiSpent: 1.0);

        await worker.HandleAsync(DealSnapshots.Complete(aiScore: 61.0));

        Assert.Equal(1, model.Calls);
        Assert.Single(publisher.Published);
        Assert.NotNull(records.Row(PromptFeatures.DealScore, "deal-1"));
    }

    [Fact]
    public async Task At_the_limit_no_model_call_is_made_and_the_deal_is_left_for_later()
    {
        var (worker, model, records, publisher, ledger) = Build(openAiSpent: 10.0);

        await worker.HandleAsync(DealSnapshots.Complete(aiScore: 61.0));

        Assert.Equal(0, model.Calls);
        Assert.Empty(publisher.Published);
        Assert.Empty(ledger.Added);
        // Unrecorded, so the gate still sees the deal as needing prose next time.
        Assert.Null(records.Row(PromptFeatures.DealScore, "deal-1"));
    }
}
