using Microsoft.Extensions.Diagnostics.HealthChecks;
using MobiusGame.Api.Upstream;

namespace MobiusGame.Api.Health;

/// <summary>熔斷中回報 Degraded：服務還活著（遊戲會改用離線對話），但 AI 暫時不可用。</summary>
public sealed class UpstreamCircuitHealthCheck(CircuitBreaker breaker) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default) =>
        Task.FromResult(breaker.State == CircuitState.Closed
            ? HealthCheckResult.Healthy()
            : HealthCheckResult.Degraded($"upstream circuit is {breaker.State}"));
}
