using System.Text;
using Astra.Api.Endpoints;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Astra.Api.Tests;

/// <summary>A long silent model call keeps its event stream alive with comment lines that never split an event.</summary>
public class SseKeepAliveTests
{
    [Fact]
    public async Task A_silent_stream_gets_comment_beats_between_whole_events_and_stops_beating_when_done()
    {
        var ctx = new DefaultHttpContext();
        var body = new MemoryStream();
        ctx.Response.Body = body;

        await using (var stream = new SseKeepAlive(ctx.Response, CancellationToken.None, TimeSpan.FromMilliseconds(40)))
        {
            await stream.WriteAsync("event: stage\ndata: {\"step\":1}\n\n", CancellationToken.None);
            await Task.Delay(220);                                   // the "model call": nothing to send
            await stream.WriteAsync("event: done\ndata: {\"ok\":true}\n\n", CancellationToken.None);
        }
        var afterDispose = body.Length;
        await Task.Delay(120);
        Assert.Equal(afterDispose, body.Length);                     // no beat after the stream ended

        var text = Encoding.UTF8.GetString(body.ToArray());
        Assert.Contains(SseKeepAlive.Comment, text);
        Assert.Contains("event: stage\ndata: {\"step\":1}\n\n", text);  // a beat may come first on a slow machine
        Assert.Contains("event: done\ndata: {\"ok\":true}\n\n", text);   // a beat may still land before the stream closes
        // Every frame is whole: split on the blank line, each is an event or the comment.
        foreach (var frame in text.Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
            Assert.True(frame == ": keep-alive" || frame.StartsWith("event: "), frame);
    }

    [Fact]
    public async Task A_cancelled_request_stops_the_beats_without_throwing()
    {
        var ctx = new DefaultHttpContext();
        ctx.Response.Body = new MemoryStream();
        using var cts = new CancellationTokenSource();
        var stream = new SseKeepAlive(ctx.Response, cts.Token, TimeSpan.FromMilliseconds(20));
        await Task.Delay(60);
        cts.Cancel();
        await stream.DisposeAsync();
    }
}
