namespace Astra.Api.Endpoints;

/// <summary>
/// Writes server-sent events to one response and, between them, a comment line (<c>: keep-alive</c>) every
/// <see cref="DefaultEvery"/>. App Service's front end drops a request that sends nothing for about 230 s, and a single
/// model call (code generation for a large routine) can stay silent longer than that; the comment keeps the stream
/// alive and every SSE reader ignores it. Writes are serialised, so a beat never interleaves with an event.
/// </summary>
public sealed class SseKeepAlive : IAsyncDisposable
{
    public static readonly TimeSpan DefaultEvery = TimeSpan.FromSeconds(20);
    public const string Comment = ": keep-alive\n\n";

    private readonly HttpResponse _response;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _stop;
    private readonly Task _beats;

    public SseKeepAlive(HttpResponse response, CancellationToken requestAborted, TimeSpan? every = null)
    {
        _response = response;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        _beats = BeatAsync(every ?? DefaultEvery, _stop.Token);
    }

    /// <summary>Writes one whole frame (<c>event: …\ndata: …\n\n</c>) and flushes it.</summary>
    public async Task WriteAsync(string frame, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await _response.WriteAsync(frame, ct);
            await _response.Body.FlushAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task BeatAsync(TimeSpan every, CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(every);
            while (await timer.WaitForNextTickAsync(ct))
                await WriteAsync(Comment, ct);
        }
        catch (OperationCanceledException) { /* the stream ended */ }
        catch (Exception) { /* the client went away; the event loop sees that on its next write */ }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        try { await _beats; } catch { /* already reported */ }
        _stop.Dispose();
        _gate.Dispose();
    }
}
