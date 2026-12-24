namespace AtcTrainer.Core.Net;

/// <summary>
/// 登录排队。can-fsd 限制每 IP 同时 8 个待登录、每分钟 60 次认证（突发 12），重连也算在内。
/// 第一架单独登录，确认账号密码可用之前其他机不会发出密码，所以密码错了只会撞一次。
/// </summary>
internal sealed class LoginGate(TimeSpan spacing, int maxPending = 4)
{
    private readonly SemaphoreSlim _probe = new(1, 1);
    private readonly SemaphoreSlim _slots = new(maxPending, maxPending);
    private readonly Lock _lock = new();
    private DateTime _next = DateTime.MinValue;
    private volatile bool _verified;

    /// <summary>服务器已经认可这组账号密码。</summary>
    public bool IsVerified => _verified;
    public void Verified() => _verified = true;

    private volatile bool _closed;
    /// <summary>整批要停。必须在放开许可之前调用，否则下一架会在收尾期间抢先发出密码。</summary>
    public void Close() => _closed = true;

    public async Task<IDisposable> EnterAsync(CancellationToken token)
    {
        var probing = false;
        if (!_verified)
        {
            await _probe.WaitAsync(token).ConfigureAwait(false);
            if (_verified) _probe.Release();
            else probing = true;
        }
        var slot = false;
        try
        {
            await _slots.WaitAsync(token).ConfigureAwait(false);
            slot = true;
            TimeSpan wait;
            lock (_lock)
            {
                var now = DateTime.UtcNow;
                var at = _next > now ? _next : now;
                _next = at + spacing;
                wait = at - now;
            }
            if (wait > TimeSpan.Zero) await Task.Delay(wait, token).ConfigureAwait(false);
            // 已经关闭：等整批停止时的取消，不再放行
            if (_closed) await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return new Lease(this, probing);
        }
        catch
        {
            if (slot) _slots.Release();
            if (probing) _probe.Release();
            throw;
        }
    }

    private sealed class Lease(LoginGate gate, bool probing) : IDisposable
    {
        private int _released;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0) return;
            gate._slots.Release();
            if (probing) gate._probe.Release();
        }
    }
}
