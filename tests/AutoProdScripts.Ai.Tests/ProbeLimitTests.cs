using System.Diagnostics;
using AutoProdScripts.Ai.Chat;
using AutoProdScripts.Ai.Providers;

namespace AutoProdScripts.Ai.Tests;

/// <summary>Лимиты сервиса во время проверки модели.</summary>
public sealed partial class ProbeTests
{
    private const string PerMinute = "Rate limit reached for model `m` on tokens per minute (TPM): Limit 8000, Used 7000, Requested 2000. Please try again in 7s.";
    private const string PerDay = "Rate limit reached for model `m` on requests per day (RPD): Limit 100, Used 100, Requested 1. Please try again in 14m24s.";
    private const string TooLarge = "Request too large for model `m` on tokens per minute (TPM): Limit 8000, Requested 9500, please reduce your message size and try again.";

    private readonly InstantTime _time = new();

    private sealed class Waits : IProgress<ChatWaiting>
    {
        public List<int> Seconds { get; } = [];
        public void Report(ChatWaiting value) => Seconds.Add(value.Seconds);
    }

    private static FakeReply Refuse(string message, params (string Name, string Value)[] headers) =>
        With(FakeReply.Error(429, "rate_limit_exceeded", message), headers);

    private static FakeReply With(FakeReply reply, params (string Name, string Value)[] headers)
    {
        foreach (var (name, value) in headers)
            reply.Headers[name] = value;
        return reply;
    }

    private ChatProviderProbe Probe(TimeProvider? time = null) => new(ChatProviderRegistry.CreateDefault(time ?? _time), _store, time ?? _time);

    private Task<ProbeResult> LimitedAsync(IProgress<ChatWaiting>? waits = null) => Probe().RunAsync(_profile.Id, "m", ProbeScope.Full, waiting: waits);

    private ProbeEstimate Estimate() => Probe().Estimate(_store.Find(_profile.Id)!, "m", ProbeScope.Full);

    [Fact]
    public async Task LimitIsWaitedOutAndSameRequestIsRepeated()
    {
        var count = 0;
        _server.Reply = r => ++count % 2 == 1 ? Refuse(PerMinute, ("Retry-After", "7")) : Honest(r);
        var waits = new Waits();

        var result = await LimitedAsync(waits);

        Assert.Null(result.Stopped);
        Assert.All(result.Check.Items, i => Assert.True(i.State == CapabilityState.Verified, $"{i.Capability}: {i.Reason}"));
        Assert.True(Allowed);
        Assert.Equal(TimeSpan.FromSeconds(7 * 17), _time.Waited);
        Assert.Equal([7, 6, 5, 4, 3, 2, 1, 0], waits.Seconds.Take(8));
        Assert.All(_server.Requests.Chunk(2), pair => Assert.Equal(pair[0].Body, pair[1].Body));
    }

    [Fact]
    public async Task EstimateMatchesHonestModel()
    {
        _server.Reply = r => Honest(r);
        var estimate = Estimate();
        await LimitedAsync();
        Assert.Equal((17, false), (estimate.Requests, estimate.Resumed));
        Assert.Equal(17, _server.Requests.Count);
        Assert.InRange(estimate.Tokens, 5_000, 30_000);
    }

    [Theory]
    // Время не названо: паузы растут.
    [InlineData(3, 5 + 10 + 20, null, null, null, null)]
    // Исчерпаны запросы: ждём их, а не токены.
    [InlineData(1, 30, "0", "30s", "5000", "1m")]
    [InlineData(1, 60, "80", "2m", "0", "1m0s")]
    // Ни один не на нуле: запросу не хватило токенов.
    [InlineData(1, 8, "80", "50s", "900", "7.66s")]
    public async Task WithoutRetryAfterOtherSignsAreUsed(int refusals, int seconds, string? requests, string? requestsReset, string? tokens, string? tokensReset)
    {
        var headers = new[]
        {
            ("x-ratelimit-remaining-requests", requests), ("x-ratelimit-reset-requests", requestsReset),
            ("x-ratelimit-remaining-tokens", tokens), ("x-ratelimit-reset-tokens", tokensReset)
        }.Where(h => h.Item2 is not null).Select(h => (h.Item1, h.Item2!)).ToArray();
        var count = 0;
        _server.Reply = r => ++count <= refusals ? Refuse("подождите", headers) : Honest(r);

        Assert.Null((await LimitedAsync()).Stopped);
        Assert.Equal(TimeSpan.FromSeconds(seconds), _time.Waited);
    }

    [Fact]
    public async Task DailyLimitStopsAndNextRunContinues()
    {
        var count = 0;
        // Главная цепочка и ответ пройдены, следующая оборвана посередине.
        _server.Reply = r => ++count > 7 ? Refuse(PerDay, ("Retry-After", "864")) : Honest(r);
        var result = await LimitedAsync();

        Assert.Equal(TimeSpan.Zero, _time.Waited);
        Assert.Equal(8, count);
        Assert.Contains("дневной лимит запросов", result.Stopped);
        Assert.Contains("15 мин", result.Stopped);
        Assert.Contains("30.12 в 06:14", result.Stopped);
        Assert.DoesNotContain("Rate limit", result.Stopped);
        var saved = _store.Find(_profile.Id)!.CheckOf("m", "1")!;
        Assert.True(saved.IsUnfinished);
        Assert.Equal([ChatCapability.Answer, ChatCapability.SystemRules, ChatCapability.ToolChainLongContext],
            saved.Items.Where(i => i.State == CapabilityState.Verified).Select(i => i.Capability));
        Assert.All(saved.Items.Where(i => i.State != CapabilityState.Verified), i => Assert.Equal((CapabilityState.NotChecked, result.Stopped), (i.State, i.Reason)));
        // Базу открывает главная цепочка, остальное ей не мешает.
        Assert.True(Allowed);
        Assert.Equal(new ProbeEstimate(12, Estimate().Tokens, true), Estimate());

        // После перезапуска приложения — только оставшееся.
        _server.Reply = r => Honest(r);
        var shown = new List<ChatCapability>();
        var again = new ChatProviderProbe(_registry, new ChatProviderStore(Path.Combine(_directory, "ai-providers.json"), new MemorySecrets()));
        var finished = await again.RunAsync(_profile.Id, "m", ProbeScope.Full, new Direct(i => shown.Add(i.Capability)));
        Assert.Equal(8 + 12, _server.Requests.Count);
        Assert.Equal(Enum.GetValues<ChatCapability>(), shown.Order());
        Assert.False(finished.Check.IsUnfinished);
        Assert.All(finished.Check.Items, i => Assert.Equal(CapabilityState.Verified, i.State));
    }

    [Fact]
    public async Task ShortCheckTakesFourRequestsAndOpensDatabase()
    {
        _server.Reply = r => Honest(r);
        var estimate = Probe().Estimate(_store.Find(_profile.Id)!, "m");
        var result = await Probe().RunAsync(_profile.Id, "m");

        Assert.Equal((4, false), (estimate.Requests, estimate.Resumed));
        Assert.Equal(4, _server.Requests.Count);
        Assert.All(_server.Requests, r => Assert.True(r.Streams));
        Assert.Equal(ChatCapability.ToolChainLongContext, Assert.Single(result.Check.Items).Capability);
        Assert.False(result.Check.IsUnfinished);
        Assert.True(Allowed);

        // Полная проверка главную цепочку не повторяет.
        Assert.Equal((13, true), (Estimate().Requests, Estimate().Resumed));
        await LimitedAsync();
        Assert.Equal(17, _server.Requests.Count);
        // Повтор короткой не теряет остального.
        await Probe().RunAsync(_profile.Id, "m");
        Assert.Equal(21, _server.Requests.Count);
        Assert.Equal(Enum.GetValues<ChatCapability>().Length, _store.Find(_profile.Id)!.CheckOf("m", "1")!.Items.Count);
    }

    [Fact]
    public async Task FailedShortCheckClosesDatabase()
    {
        _server.Reply = r => Honest(r);
        await Probe().RunAsync(_profile.Id, "m");
        Assert.True(Allowed);
        _server.Reply = r => Honest(r, (_, results) => results.Count == 1 ? FakeAnswers.For(r, "Готово") : null);
        await Probe().RunAsync(_profile.Id, "m");
        Assert.False(Allowed);
        Assert.Equal(CapabilityState.Failed, ChatProviderProbe.ToolSupport(_store.Find(_profile.Id)!, "m", "1", null));
    }

    [Fact]
    public async Task LimitedShortCheckDecidesNothing()
    {
        _server.Reply = _ => Refuse(PerDay, ("Retry-After", "864"));
        var result = await Probe().RunAsync(_profile.Id, "m");
        Assert.NotNull(result.Stopped);
        Assert.Equal(CapabilityState.NotChecked, Assert.Single(result.Check.Items).State);
        Assert.False(Allowed);
        Assert.Null(ChatProviderProbe.ToolSupport(_store.Find(_profile.Id)!, "m", "1", null));
    }

    [Fact]
    public async Task OptionalFailureDoesNotCloseDatabase()
    {
        // Всё короткое сломано, настоящая работа — нет.
        _server.Reply = r => Read(r.Json).Rules.Length > 3000 ? Honest(r) : FakeAnswers.For(r, "?");
        var result = await LimitedAsync();
        Assert.All(result.Check.Items.Where(i => i.Capability is ChatCapability.ToolChain or ChatCapability.ToolChainStreaming or ChatCapability.ParallelCalls),
            i => Assert.Equal(CapabilityState.Failed, i.State));
        Assert.True(Allowed);
    }

    [Theory]
    [InlineData(CapabilityState.Verified, true)]
    [InlineData(CapabilityState.Failed, false)]
    public void SavedResultOfPreviousVersionCounts(CapabilityState longChain, bool allowed)
    {
        // Прежняя версия требовала все три цепочки; здесь короткая не пройдена.
        CapabilityCheck Item(ChatCapability c, CapabilityState s) => new(c, s, DateTimeOffset.UtcNow);
        _store.SaveCheck(_profile.Id, new ModelCheck("m", _profile.Fingerprint("m", "1"),
            [Item(ChatCapability.ToolChain, CapabilityState.Failed), Item(ChatCapability.ToolChainLongContext, longChain)]));
        Assert.Equal(allowed, Allowed);
        Assert.False(_store.Find(_profile.Id)!.AllowsDatabase("m", "2"));
    }

    [Fact]
    public async Task LongRulesAreNotShorterThanReal()
    {
        _server.Reply = r => Honest(r);
        await Probe().RunAsync(_profile.Id, "m");
        var sent = _server.Requests[0].Json;
        var size = Read(sent).Rules.Length + ChatJson.ToText(sent["tools"]).Length;

        // Так же, как в чате: правила и описания инструментов в записи протокола.
        var real = DatabaseChatTools.Catalog(null!, null!, new Core.Ai.AiCallContext(Core.Ai.AiCallSource.Chat, Guid.Empty));
        Assert.Equal(5, real.Count);
        var tools = new System.Text.Json.Nodes.JsonArray(real.Select(f => (System.Text.Json.Nodes.JsonNode)new System.Text.Json.Nodes.JsonObject
        {
            ["type"] = "function",
            ["function"] = new System.Text.Json.Nodes.JsonObject
                { ["name"] = f.Name, ["description"] = f.Description, ["parameters"] = ChatJson.ToNode(f.JsonSchema) }
        }).ToArray());
        Assert.InRange(size, ChatRules.Database("Пример", "Пример").Length + ChatJson.ToText(tools).Length, int.MaxValue);
    }

    private sealed class Direct(Action<CapabilityCheck> action) : IProgress<CapabilityCheck>
    {
        public void Report(CapabilityCheck value) => action(value);
    }

    [Fact]
    public async Task OtherSettingsStartFromBeginning()
    {
        var count = 0;
        _server.Reply = r => ++count > 7 ? Refuse(PerDay, ("Retry-After", "864")) : Honest(r);
        await LimitedAsync();
        Assert.True(Estimate().Resumed);
        _profile.Parameters["temperature"] = 0.2;
        _store.Save(_profile, null);
        Assert.Equal((17, false), (Estimate().Requests, Estimate().Resumed));
    }

    [Fact]
    public async Task EndlessRefusalsStop()
    {
        _server.Reply = _ => Refuse(PerMinute, ("Retry-After", "3"));
        var result = await LimitedAsync();
        Assert.Contains("минутный лимит токенов", result.Stopped);
        Assert.Equal(6, _server.Requests.Count);
        Assert.All(result.Check.Items, i => Assert.Equal(CapabilityState.NotChecked, i.State));
    }

    [Fact]
    public async Task SpentQuotaIsNotWaited()
    {
        _server.Reply = _ => FakeReply.Error(429, "insufficient_quota");
        Assert.Contains("квота", (await LimitedAsync()).Stopped);
        Assert.Single(_server.Requests);
    }

    [Fact]
    public async Task LimitDuringCancellationCheckIsNotModelFailure()
    {
        var refused = false;
        _server.Reply = r => Honest(r, (question, _) =>
        {
            if (refused || !question.Contains("1 до 1000"))
                return null;
            refused = true;
            return Refuse(PerMinute, ("Retry-After", "7"));
        });
        var result = await LimitedAsync();
        Assert.True(refused);
        Assert.Equal(CapabilityState.Verified, result.Check.Items.Single(i => i.Capability == ChatCapability.Cancellation).State);
    }

    [Fact]
    public async Task InterruptedRepeatKeepsAccess()
    {
        _server.Reply = r => Honest(r);
        await LimitedAsync();
        var count = 0;
        _server.Reply = r => ++count > 1 ? Refuse(PerDay, ("Retry-After", "864")) : Honest(r);
        var result = await LimitedAsync();
        Assert.NotNull(result.Stopped);
        Assert.False(result.Check.IsUnfinished);
        Assert.True(Allowed);
    }

    [Theory]
    [InlineData(413)]
    [InlineData(429)]
    public async Task RequestOverLimitIsNotWaited(int status)
    {
        _server.Reply = r => Read(r.Json).Rules.Length > 3000
            ? With(FakeReply.Error(status, "rate_limit_exceeded", TooLarge), ("Retry-After", "9")) : Honest(r);
        var result = await LimitedAsync();

        Assert.Null(result.Stopped);
        Assert.Equal(TimeSpan.Zero, _time.Waited);
        var chain = result.Check.Items.Single(i => i.Capability == ChatCapability.ToolChainLongContext);
        Assert.Equal(CapabilityState.Failed, chain.State);
        Assert.Contains("На этом тарифе режим с доступом к базе работать не будет", chain.Reason);
        Assert.Contains("лимит 8000, в запросе 9500", chain.Reason);
        Assert.All(result.Check.Items.Where(i => i != chain), i => Assert.Equal(CapabilityState.Verified, i.State));
        Assert.False(Allowed);
        Assert.Single(_server.Requests, r => Read(r.Json).Rules.Length > 3000);
    }

    [Theory]
    // Осталось меньше, чем нужно запросу.
    [InlineData("5", "20s", "90", "10m", 16 * 20)]
    [InlineData("8000", "0s", "0", "30s", 16 * 30)]
    // Хватает.
    [InlineData("7900", "20s", "90", "10m", null)]
    // Полное восстановление через сутки: точный срок назовёт сам сервер.
    [InlineData("7900", "1s", "0", "23h50m", 0)]
    public async Task KnownRemainderIsRespectedBeforeRefusal(string tokens, string tokensReset, string requests, string requestsReset, int? seconds)
    {
        _server.Reply = r => With(Honest(r), ("x-ratelimit-limit-tokens", "8000"), ("x-ratelimit-remaining-tokens", tokens),
            ("x-ratelimit-reset-tokens", tokensReset), ("x-ratelimit-remaining-requests", requests), ("x-ratelimit-reset-requests", requestsReset));
        Assert.Null((await LimitedAsync()).Stopped);
        Assert.Equal(17, _server.Requests.Count);
        Assert.Equal(TimeSpan.FromSeconds(seconds ?? 0), _time.Waited);
    }

    [Fact]
    public async Task CancelDuringWaitIsImmediateAndKeepsProgress()
    {
        var count = 0;
        _server.Reply = r => ++count > 5 ? Refuse(PerMinute, ("Retry-After", "60")) : Honest(r);
        using var stop = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = Probe(TimeProvider.System).RunAsync(_profile.Id, "m", ProbeScope.Full, waiting: new Signal(started), cancellationToken: stop.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(20));

        var clock = Stopwatch.StartNew();
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), clock.Elapsed.ToString());
        Assert.Equal(6, count);
        Assert.Equal(12, Estimate().Requests);
    }

    private sealed class Signal(TaskCompletionSource started) : IProgress<ChatWaiting>
    {
        public void Report(ChatWaiting value) => started.TrySetResult();
    }

    [Theory]
    [InlineData("2m59.56s", 179.56)]
    [InlineData("7.66s", 7.66)]
    [InlineData("120ms", 0.12)]
    [InlineData("23h50m", 85800.0)]
    [InlineData("1d", 86400.0)]
    [InlineData("15", 15.0)]
    [InlineData("1798000000", null)]
    [InlineData("скоро", null)]
    [InlineData("", null)]
    public void ResetTimeIsParsed(string text, double? seconds) => Assert.Equal(seconds, ProviderLimits.ParseDuration(text)?.TotalSeconds);
}
