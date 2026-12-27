namespace Terraria_Wiki.Services;

/// <summary>
/// 触发 HTTP 429（Too Many Requests）时的全局退避报告。
/// </summary>
public readonly record struct RateLimitReport(
    bool AlreadyCoolingDown,
    TimeSpan CooldownDuration,
    int CurrentRpm);

/// <summary>
/// 面向多协程下载任务的自适应限流器（匀速发车 + 429 全局冷却 + AIMD 动态调速）。
/// <para>
/// - 正常阶段按 <c>60 / CurrentRpm</c> 秒匀速为各 worker 分配发车时间槽，避免多协程并发突发；<br/>
/// - 任意 worker 收到 429 时，所有 worker 共享同一段全局冷却窗口，并将有效速率乘以 0.7（同一冷却窗内去重，不重复扣减）；<br/>
/// - 连续稳定成功后缓慢回升速率，最高不超过该 Wiki 的配置上限。
/// </para>
/// </summary>
public sealed class AdaptiveRateLimiter
{
    private const int RampUpSuccessThreshold = 30;
    private const int RampUpStepRpm = 5;
    private const int UnlimitedFallbackRpm = 60;
    private const int AbsoluteMinRpm = 10;
    private const int DefaultMinRpm = 20;
    private const int MinCooldownSeconds = 5;
    private const int MaxCooldownSeconds = 180;

    private readonly object _gate = new();
    private int _maxRpm;
    private int _minRpm;
    private int _currentRpm;
    private int _consecutive429s;
    private int _consecutiveSuccesses;
    private DateTime _cooldownUntilUtc = DateTime.MinValue;
    private DateTime _nextSlotUtc = DateTime.MinValue;

    public AdaptiveRateLimiter(int maxRequestsPerMinute)
    {
        ApplyMaxRpmCore(maxRequestsPerMinute);
    }

    /// <summary>
    /// 运行期间动态更新该 Wiki 的每分钟抓取上限（0 表示不限速）。
    /// </summary>
    public void UpdateMaxRequestsPerMinute(int maxRequestsPerMinute)
    {
        lock (_gate)
        {
            ApplyMaxRpmCore(maxRequestsPerMinute);
            _nextSlotUtc = DateTime.UtcNow;
        }
    }

    /// <summary>
    /// 在真正发起网络请求前调用：等待全局 429 冷却结束并领取下一个匀速发车时间槽。
    /// </summary>
    public async Task WaitAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            TimeSpan delay;
            bool waitingForCooldown;

            lock (_gate)
            {
                var now = DateTime.UtcNow;

                if (now < _cooldownUntilUtc)
                {
                    delay = _cooldownUntilUtc - now;
                    waitingForCooldown = true;
                }
                else if (_currentRpm <= 0)
                {
                    return;
                }
                else
                {
                    var interval = TimeSpan.FromSeconds(60.0 / _currentRpm);
                    var scheduled = _nextSlotUtc > now ? _nextSlotUtc : now;
                    _nextSlotUtc = scheduled + interval;
                    delay = scheduled - now;
                    waitingForCooldown = false;
                }
            }

            if (delay <= TimeSpan.Zero)
                return;

            await Task.Delay(delay, cancellationToken);

            // 若刚才在等冷却，醒来后重新领槽；若已领到槽，醒来前需再确认期间没触发新冷却
            if (waitingForCooldown)
                continue;

            lock (_gate)
            {
                if (DateTime.UtcNow >= _cooldownUntilUtc)
                    return;
            }
        }
    }

    /// <summary>
    /// 上报一次 429 限流响应：开启（或复用）全局冷却窗口，并按 AIMD 下调有效速率。
    /// </summary>
    public RateLimitReport ReportRateLimit(TimeSpan? retryAfter = null)
    {
        lock (_gate)
        {
            var now = DateTime.UtcNow;
            if (now < _cooldownUntilUtc)
            {
                return new RateLimitReport(
                    AlreadyCoolingDown: true,
                    CooldownDuration: _cooldownUntilUtc - now,
                    CurrentRpm: _currentRpm);
            }

            _consecutive429s++;
            _consecutiveSuccesses = 0;

            var cooldown = ComputeCooldown(retryAfter, _consecutive429s);
            _cooldownUntilUtc = now + cooldown;
            _nextSlotUtc = _cooldownUntilUtc;

            if (_currentRpm > 0)
            {
                _currentRpm = Math.Max(_minRpm, (int)Math.Floor(_currentRpm * 0.7));
            }
            else
            {
                // 用户设为 0（不限速）但服务端触发 429：自动切入保护速率，防止死循环撞墙
                _currentRpm = UnlimitedFallbackRpm;
            }

            return new RateLimitReport(
                AlreadyCoolingDown: false,
                CooldownDuration: cooldown,
                CurrentRpm: _currentRpm);
        }
    }

    /// <summary>
    /// 上报一次网络请求成功：重置连续 429 计数，并在持续稳定后温和回升速率至设定上限。
    /// </summary>
    public void ReportSuccess()
    {
        lock (_gate)
        {
            _consecutive429s = 0;
            _consecutiveSuccesses++;

            if (_maxRpm > 0 && _currentRpm > 0 && _currentRpm < _maxRpm &&
                _consecutiveSuccesses >= RampUpSuccessThreshold)
            {
                _currentRpm = Math.Min(_maxRpm, _currentRpm + RampUpStepRpm);
                _consecutiveSuccesses = 0;
            }
        }
    }

    private void ApplyMaxRpmCore(int maxRequestsPerMinute)
    {
        var clamped = Math.Max(0, maxRequestsPerMinute);
        _maxRpm = clamped;
        _minRpm = clamped == 0
            ? DefaultMinRpm
            : Math.Max(AbsoluteMinRpm, Math.Min(DefaultMinRpm, clamped));
        _currentRpm = clamped;
        _consecutive429s = 0;
        _consecutiveSuccesses = 0;
    }

    private static TimeSpan ComputeCooldown(TimeSpan? retryAfter, int consecutive429s)
    {
        if (retryAfter.HasValue && retryAfter.Value > TimeSpan.Zero)
        {
            var seconds = Math.Clamp(retryAfter.Value.TotalSeconds, MinCooldownSeconds, MaxCooldownSeconds);
            return TimeSpan.FromSeconds(seconds);
        }

        // 15s -> 30s -> 60s -> 120s
        var expSeconds = Math.Min(120, 15 * (1 << Math.Min(3, consecutive429s - 1)));
        return TimeSpan.FromSeconds(expSeconds);
    }
}
