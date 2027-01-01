namespace Divoom;

/// <summary>Owns playback and recovery beyond individual HTTP requests.</summary>
public sealed class DivoomAudioPlayer : IDivoomAudioPlayer
{
    private const string OutputUnavailable = "output_unavailable";
    private const string Failed = "failed";

    private readonly IAudioPlaybackBackend backend;
    private readonly SemaphoreSlim commands = new(1, 1);
    private readonly object stateLock = new();
    private readonly TimeSpan timeout;
    private readonly bool recover;
    private readonly TimeSpan[] delays;
    private readonly Action<AudioPlaybackStatus>? reportRecovery;
    private AudioPlaybackStatus status = new("stopped", 0.25, Error: null, RetryAttempts: 0, LastError: null);
    private AudioPlaybackRun? current;
    private AudioPlaybackIntent? intent;
    private bool disposed;

    public DivoomAudioPlayer(IAudioPlaybackBackend backend, TimeSpan startupTimeout, AudioRecoveryOptions recovery,
        Action<AudioPlaybackStatus>? reportRecovery)
    {
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentNullException.ThrowIfNull(recovery);
        this.backend = backend;
        this.reportRecovery = reportRecovery;
        timeout = startupTimeout;
        recover = recovery.Enabled;
        delays = recovery.RetryDelays.ToArray();
        if (timeout <= TimeSpan.Zero || delays.Length == 0 || delays.Any(d => d <= TimeSpan.Zero || d.TotalMilliseconds > int.MaxValue))
            throw new ArgumentOutOfRangeException(nameof(recovery), "Timeout and retry delays must be positive, bounded durations.");
    }

    public AudioPlaybackStatus Status { get { lock (stateLock) return status; } }

    public async Task StartAsync(Uri source, double volume, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!source.IsAbsoluteUri || source.Scheme != Uri.UriSchemeHttps && source.Scheme != Uri.UriSchemeHttp)
            throw new ArgumentException("An absolute HTTP or HTTPS stream URL is required.", nameof(source));
        ValidateVolume(volume);
        await commands.WaitAsync(cancellationToken);
        AudioPlaybackIntent? previous = null;
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (intent?.Source == source)
            {
                if (current is not null && !current.Ended.Task.IsCompleted) current.Session.Volume = volume;
                lock (stateLock) status = status with { Volume = volume };
                return;
            }
            IAudioPlaybackSession? session = null;
            // A failed replacement preserves an existing healthy stream.
            try { session = await backend.OpenAsync(source, volume, cancellationToken); }
            catch (AudioUnavailableException) when (recover && current is null && !cancellationToken.IsCancellationRequested)
            {
                // Recovery is managed by the monitor; leave the session null so it reports reconnecting.
            }
            if (cancellationToken.IsCancellationRequested) { session?.Dispose(); cancellationToken.ThrowIfCancellationRequested(); }
            previous = intent;
            if (previous is not null) await previous.Cancellation.CancelAsync();
            var oldRun = current;
            var next = new AudioPlaybackIntent(source);
            lock (stateLock)
            {
                intent = next;
                current = null;
                status = session is null ? new("reconnecting", volume, OutputUnavailable, LastError: OutputUnavailable, RetryAttempts: 0) : new("starting", volume, Error: null, RetryAttempts: 0, LastError: null);
            }
            Release(oldRun);
            var run = session is null ? null : Install(session, next);
            next.Worker = MonitorAsync(next, run);
            if (session is null) ReportRecovery();
        }
        finally
        {
            commands.Release();
            if (previous is not null) await FinishAsync(previous);
        }
    }

    public async Task SetVolumeAsync(double volume, CancellationToken cancellationToken)
    {
        ValidateVolume(volume);
        await commands.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (current is not null && !current.Ended.Task.IsCompleted) current.Session.Volume = volume;
            lock (stateLock) status = status with { Volume = volume };
        }
        finally { commands.Release(); }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await commands.WaitAsync(cancellationToken);
        AudioPlaybackIntent? previous;
        try { ObjectDisposedException.ThrowIf(disposed, this); previous = Clear(); }
        finally { commands.Release(); }
        if (previous is not null) await FinishAsync(previous);
    }

    public async ValueTask DisposeAsync()
    {
        await commands.WaitAsync();
        AudioPlaybackIntent? previous;
        try
        {
            if (disposed) return;
            disposed = true;
            previous = Clear();
        }
        finally { commands.Release(); }
        if (previous is not null) await FinishAsync(previous);
    }

    // Called only while commands is held. Session callbacks never acquire commands.
    private AudioPlaybackIntent? Clear()
    {
        var previous = intent;
        previous?.Cancellation.Cancel();
        var run = current;
        lock (stateLock) { intent = null; current = null; status = new("stopped", status.Volume, Error: null, RetryAttempts: 0, LastError: null); }
        Release(run);
        return previous;
    }

    private AudioPlaybackRun Install(IAudioPlaybackSession session, AudioPlaybackIntent owner)
    {
        var run = new AudioPlaybackRun(session, owner.Source);
        run.Handler = state => OnStateChanged(run, state);
        session.StateChanged += run.Handler;
        lock (stateLock) { current = run; status = status with { State = "starting", Error = null }; }
        try { session.Play(); OnStateChanged(run, session.State); }
        catch { OnStateChanged(run, Failed); }
        return run;
    }

    private void OnStateChanged(AudioPlaybackRun run, string state)
    {
        lock (stateLock)
        {
            if (current != run || run.Ended.Task.IsCompleted) return;
            status = status with { State = state, Error = state == Failed ? "stream_failed" : null };
            if (state == "playing") run.Ready.TrySetResult();
            if (state is Failed or "stopped") { run.Ready.TrySetResult(); run.Ended.TrySetResult(); }
        }
    }

    private async Task MonitorAsync(AudioPlaybackIntent owner, AudioPlaybackRun? run)
    {
        var token = owner.Cancellation.Token;
        var consecutive = 0;
        try
        {
            while (true)
            {
                if (run is not null)
                {
                    var observed = await ObserveRunAsync(run, token);
                    if (observed.Recovered) consecutive = 0;
                    var failure = observed.Failure;
                    if (!await HandleRunEndAsync(owner, run, failure)) return;
                    run = null;
                }

                await Task.Delay(delays[Math.Min(consecutive, delays.Length - 1)], token);
                consecutive = Math.Min(consecutive + 1, delays.Length - 1);
                var volume = IncrementRetryAndGetVolume(owner);
                if (volume is null) return;
                ReportRecovery();
                var prepared = await PrepareRecoveryAsync(owner, token, volume.Value);
                if (!prepared.Continue) return;
                run = prepared.Run;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private async Task<(string Failure, bool Recovered)> ObserveRunAsync(AudioPlaybackRun run, CancellationToken token)
    {
        try
        {
            await run.Ready.Task.WaitAsync(timeout, token);
            var recovered = run.Session.State == "playing";
            if (recovered && Status.RetryAttempts > 0) ReportRecovery();
            await run.Ended.Task.WaitAsync(token);
            return ("stream_failed", recovered);
        }
        catch (TimeoutException)
        {
            return ("startup_timeout", false);
        }
    }

    private async Task<bool> HandleRunEndAsync(AudioPlaybackIntent owner, AudioPlaybackRun run, string failure)
    {
        await commands.WaitAsync(owner.Cancellation.Token);
        try
        {
            if (intent != owner) return false;
            MarkRunEnded(failure);
            Release(run);
            if (recover)
            {
                ReportRecovery();
                return true;
            }
            owner.Cancellation.Dispose();
            return false;
        }
        finally
        {
            commands.Release();
        }
    }

    private void MarkRunEnded(string failure)
    {
        lock (stateLock)
        {
            current = null;
            if (recover)
            {
                status = status with { State = "reconnecting", Error = failure, LastError = failure };
                return;
            }
            status = status with
            {
                State = failure == "startup_timeout" ? Failed : status.State,
                Error = failure == "startup_timeout" ? failure : status.Error,
                LastError = null
            };
            intent = null;
        }
    }

    private double? IncrementRetryAndGetVolume(AudioPlaybackIntent owner)
    {
        lock (stateLock)
        {
            if (intent != owner) return null;
            var volume = status.Volume;
            status = status with
            {
                RetryAttempts = status.RetryAttempts == int.MaxValue
                    ? int.MaxValue
                    : status.RetryAttempts + 1
            };
            return volume;
        }
    }

    private async Task<(bool Continue, AudioPlaybackRun? Run)> PrepareRecoveryAsync(
        AudioPlaybackIntent owner, CancellationToken token, double volume)
    {
        IAudioPlaybackSession? prepared = null;
        try
        {
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
            attempt.CancelAfter(timeout);
            await backend.PrepareRecoveryAsync(attempt.Token);
            prepared = await backend.OpenAsync(owner.Source, volume, attempt.Token);
            await commands.WaitAsync(token);
            try
            {
                if (intent != owner) return (false, null);
                prepared.Volume = Status.Volume;
                var run = Install(prepared, owner);
                prepared = null;
                return (true, run);
            }
            finally
            {
                commands.Release();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            lock (stateLock)
            {
                if (intent == owner)
                    status = status with { State = "reconnecting", Error = OutputUnavailable, LastError = OutputUnavailable };
            }
            ReportRecovery();
            return (true, null);
        }
        finally
        {
            prepared?.Dispose();
        }
    }

    private static void Release(AudioPlaybackRun? run)
    {
        if (run is null) return;
        run.Session.StateChanged -= run.Handler;
        run.Session.Dispose();
    }

    private static async Task FinishAsync(AudioPlaybackIntent owner)
    {
        await owner.Worker;
        owner.Cancellation.Dispose();
    }

    private void ReportRecovery()
    {
        // Diagnostics must not interfere with playback ownership or cleanup.
        try { reportRecovery?.Invoke(Status); }
        catch
        {
            // Recovery reporting is best-effort and intentionally does not change playback state.
        }
    }

    private static void ValidateVolume(double volume)
    {
        if (!double.IsFinite(volume) || volume is < 0 or > 1)
            throw new ArgumentOutOfRangeException(nameof(volume), "Volume must be between 0 and 1.");
    }
}
