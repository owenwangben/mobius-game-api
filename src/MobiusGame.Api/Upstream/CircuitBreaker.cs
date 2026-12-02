using Microsoft.Extensions.Options;

namespace MobiusGame.Api.Upstream;

public sealed class CircuitBreakerOptions
{
    public const string Section = "CircuitBreaker";

    /// <summary>上游連續失敗幾次就熔斷。</summary>
    public int FailureThreshold { get; set; } = 5;

    /// <summary>熔斷後暫停多久才放一個請求去試探。</summary>
    public int BreakSeconds { get; set; } = 30;
}

public enum CircuitState
{
    /// <summary>正常：請求都送往上游。</summary>
    Closed,

    /// <summary>熔斷中：直接拒絕，不送往上游。</summary>
    Open,

    /// <summary>暫停時間已過：只放一個請求去試探，成功就恢復、失敗就再熔斷。</summary>
    HalfOpen,
}

/// <summary>
/// 熔斷器：上游 AI 連續失敗時暫停呼叫，避免持續送出注定失敗的請求（也避免浪費圈存與等待逾時）。
/// 狀態只存在這個執行個體的記憶體中；多個執行個體各自判斷。
/// </summary>
public sealed class CircuitBreaker(IOptions<CircuitBreakerOptions> options, TimeProvider clock)
{
    private readonly Lock _gate = new();
    private int _consecutiveFailures;
    private DateTimeOffset? _openUntil;
    private bool _probeInFlight;

    public CircuitState State
    {
        get
        {
            lock (_gate)
            {
                return StateAt(clock.GetUtcNow());
            }
        }
    }

    /// <summary>
    /// 能不能送出請求。拒絕時 <paramref name="retryAfter"/> 是建議多久後再試。
    /// 回傳 true 的呼叫端，之後一定要呼叫 RecordSuccess、RecordFailure 或 Release 其中之一。
    /// </summary>
    public bool TryAcquire(out TimeSpan retryAfter)
    {
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            switch (StateAt(now))
            {
                case CircuitState.Closed:
                    retryAfter = TimeSpan.Zero;
                    return true;
                case CircuitState.Open:
                    retryAfter = _openUntil!.Value - now;
                    return false;
                default: // HalfOpen：只放一個試探請求
                    if (_probeInFlight)
                    {
                        retryAfter = TimeSpan.FromSeconds(1);
                        return false;
                    }

                    _probeInFlight = true;
                    retryAfter = TimeSpan.Zero;
                    return true;
            }
        }
    }

    /// <summary>上游有正常回應（就算內容不合規則，上游本身是好的）。</summary>
    public void RecordSuccess()
    {
        lock (_gate)
        {
            _consecutiveFailures = 0;
            _openUntil = null;
            _probeInFlight = false;
        }
    }

    /// <summary>上游失敗（逾時、連不上、HTTP 錯誤）。</summary>
    public void RecordFailure()
    {
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            switch (StateAt(now))
            {
                case CircuitState.HalfOpen:
                    // 試探失敗：重新熔斷
                    Open(now);
                    break;
                case CircuitState.Open:
                    // 熔斷前就已送出的請求晚一步失敗，不影響狀態
                    break;
                default:
                    if (++_consecutiveFailures >= options.Value.FailureThreshold)
                    {
                        Open(now);
                    }

                    break;
            }
        }
    }

    /// <summary>取得放行後沒有真的呼叫上游（例如額度不足、請求被取消）：歸還試探名額，不改變狀態。</summary>
    public void Release()
    {
        lock (_gate)
        {
            _probeInFlight = false;
        }
    }

    private void Open(DateTimeOffset now)
    {
        _openUntil = now.AddSeconds(options.Value.BreakSeconds);
        _consecutiveFailures = 0;
        _probeInFlight = false;
    }

    private CircuitState StateAt(DateTimeOffset now) =>
        _openUntil is null ? CircuitState.Closed
        : now < _openUntil ? CircuitState.Open
        : CircuitState.HalfOpen;
}
