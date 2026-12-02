using Microsoft.Extensions.Options;
using MobiusGame.Api.Tests.Infrastructure;
using MobiusGame.Api.Upstream;

namespace MobiusGame.Api.Tests;

public class CircuitBreakerTests
{
    private readonly ManualTimeProvider _clock = new(new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero));

    private CircuitBreaker Breaker(int threshold = 3, int breakSeconds = 30) =>
        new(Options.Create(new CircuitBreakerOptions { FailureThreshold = threshold, BreakSeconds = breakSeconds }), _clock);

    private static void Fail(CircuitBreaker b, int times)
    {
        for (var i = 0; i < times; i++)
        {
            Assert.True(b.TryAcquire(out _));
            b.RecordFailure();
        }
    }

    [Fact]
    public void Opens_after_threshold_consecutive_failures()
    {
        var b = Breaker(threshold: 3);

        Fail(b, 2);
        Assert.Equal(CircuitState.Closed, b.State);

        Fail(b, 1);
        Assert.Equal(CircuitState.Open, b.State);
        Assert.False(b.TryAcquire(out var retryAfter));
        Assert.Equal(TimeSpan.FromSeconds(30), retryAfter);
    }

    [Fact]
    public void Success_resets_the_failure_count()
    {
        var b = Breaker(threshold: 3);

        Fail(b, 2);
        Assert.True(b.TryAcquire(out _));
        b.RecordSuccess();
        Fail(b, 2);

        Assert.Equal(CircuitState.Closed, b.State);
    }

    [Fact]
    public void After_break_only_one_probe_is_allowed()
    {
        var b = Breaker(threshold: 1, breakSeconds: 30);
        Fail(b, 1);

        _clock.Advance(TimeSpan.FromSeconds(30));

        Assert.Equal(CircuitState.HalfOpen, b.State);
        Assert.True(b.TryAcquire(out _));
        Assert.False(b.TryAcquire(out _));
    }

    [Fact]
    public void Successful_probe_closes_the_circuit()
    {
        var b = Breaker(threshold: 1);
        Fail(b, 1);
        _clock.Advance(TimeSpan.FromSeconds(30));

        Assert.True(b.TryAcquire(out _));
        b.RecordSuccess();

        Assert.Equal(CircuitState.Closed, b.State);
        Assert.True(b.TryAcquire(out _));
    }

    [Fact]
    public void Failed_probe_opens_the_circuit_again()
    {
        var b = Breaker(threshold: 1, breakSeconds: 30);
        Fail(b, 1);
        _clock.Advance(TimeSpan.FromSeconds(30));

        Assert.True(b.TryAcquire(out _));
        b.RecordFailure();

        Assert.Equal(CircuitState.Open, b.State);
        Assert.False(b.TryAcquire(out var retryAfter));
        Assert.Equal(TimeSpan.FromSeconds(30), retryAfter);
    }

    [Fact]
    public void Released_probe_lets_the_next_request_probe()
    {
        var b = Breaker(threshold: 1);
        Fail(b, 1);
        _clock.Advance(TimeSpan.FromSeconds(30));

        Assert.True(b.TryAcquire(out _));
        b.Release(); // 例如額度不足，沒有真的呼叫上游

        Assert.Equal(CircuitState.HalfOpen, b.State);
        Assert.True(b.TryAcquire(out _));
    }

    [Fact]
    public void Late_failure_while_open_does_not_extend_the_break()
    {
        var b = Breaker(threshold: 1, breakSeconds: 30);
        Assert.True(b.TryAcquire(out _)); // 熔斷前就送出的請求
        Fail(b, 1);
        _clock.Advance(TimeSpan.FromSeconds(10));

        b.RecordFailure(); // 晚一步失敗

        Assert.False(b.TryAcquire(out var retryAfter));
        Assert.Equal(TimeSpan.FromSeconds(20), retryAfter);
    }
}
