using System.IO.Pipelines;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Solo.Client.Api;
using Solo.Shared.Extensibility;

namespace Solo.Client.Tests;

/// <summary><see cref="ISoloClientApi.StreamAsync"/>: events as they arrive, and an end to them when the page stops.</summary>
public class ApiStreamTests
{
    [Fact]
    public async Task Events_are_yielded_as_they_arrive_rather_than_when_the_response_ends()
    {
        var http = new StreamHandler();
        await using var events = Api(http).StreamAsync(HttpMethod.Post, "api/ext/ai/ask", new { question = "Next?" }).GetAsyncEnumerator();

        await http.Write("event: text\ndata: Do \n\n");
        Assert.True(await Soon(events.MoveNextAsync()));
        Assert.Equal(new SoloServerEvent("text", "Do "), events.Current);

        // Split where a network would split it: inside a line, and inside a character.
        var bytes = Encoding.UTF8.GetBytes("data: 🐉 first\ndata: then this\n\n");
        await http.Write(bytes[..8]);
        await http.Write(bytes[8..]);
        Assert.True(await Soon(events.MoveNextAsync()));
        Assert.Equal(new SoloServerEvent("message", "🐉 first\nthen this"), events.Current);

        await http.End();
        Assert.False(await Soon(events.MoveNextAsync()));
        Assert.Equal("""{"question":"Next?"}""", http.Body);
        Assert.Equal("text/event-stream", http.Accept);
    }

    [Fact]
    public void A_wrapper_written_before_streaming_still_works_and_says_it_cannot_stream()
    {
        ISoloClientApi api = new OlderWrapper();

        var thrown = Assert.Throws<NotSupportedException>(() => api.StreamAsync(HttpMethod.Get, "api/ext/ai/ask"));
        Assert.Contains(nameof(OlderWrapper), thrown.Message);
    }

    [Fact]
    public async Task An_error_status_throws_the_problem_before_any_event()
    {
        var http = new StreamHandler
        {
            Reply = () => new(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent("""{"title":"Daily limit reached","detail":"It resets at midnight UTC."}""",
                    Encoding.UTF8, "application/problem+json"),
            },
        };

        var error = await Assert.ThrowsAsync<ApiException>(() => Drain(Api(http)));

        Assert.Equal((HttpStatusCode.TooManyRequests, "It resets at midnight UTC."), (error.StatusCode, error.Detail));
    }

    [Fact]
    public async Task A_page_in_place_of_the_stream_is_an_error_and_not_an_empty_answer()
    {
        var http = new StreamHandler
        {
            Reply = () => new(HttpStatusCode.OK) { Content = new StringContent("<!doctype html>", Encoding.UTF8, "text/html") },
        };

        Assert.IsAssignableFrom<SoloApiException>(await Assert.ThrowsAsync<ApiException>(() => Drain(Api(http))));
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task Stopping_closes_the_response(bool cancel)
    {
        var http = new StreamHandler();
        using var stop = new CancellationTokenSource();
        await http.Write("data: one\n\n");

        async Task Read()
        {
            await foreach (var _ in Api(http).StreamAsync(HttpMethod.Get, "api/ext/ai/ask", ct: stop.Token))
            {
                if (!cancel)
                {
                    break;
                }

                stop.Cancel();
            }
        }

        if (cancel)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Read().WaitAsync(TimeSpan.FromSeconds(5)));
        }
        else
        {
            await Read().WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.True(http.Closed);
    }

    private static ISoloClientApi Api(HttpMessageHandler handler)
    {
        var instance = new InstanceConnection("https://solo.test/");
        return new ApiClient(new HttpClient(handler) { BaseAddress = instance.BaseAddress }, instance);
    }

    private static async Task Drain(ISoloClientApi api)
    {
        await foreach (var _ in api.StreamAsync(HttpMethod.Get, "api/ext/ai/ask"))
        {
        }
    }

    private static Task<bool> Soon(ValueTask<bool> next) => next.AsTask().WaitAsync(TimeSpan.FromSeconds(5));

    /// <summary>A response whose body the test writes while it is being read.</summary>
    private sealed class StreamHandler : HttpMessageHandler
    {
        private readonly Pipe _pipe = new();

        public Func<HttpResponseMessage>? Reply { get; init; }
        public string? Body { get; private set; }
        public string? Accept { get; private set; }
        public bool Closed { get; private set; }

        public Task Write(string text) => Write(Encoding.UTF8.GetBytes(text));
        public Task Write(byte[] bytes) => _pipe.Writer.WriteAsync(bytes).AsTask();
        public Task End() => _pipe.Writer.CompleteAsync().AsTask();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            Accept = request.Headers.Accept.ToString();
            if (Reply is not null)
            {
                return Reply();
            }

            var content = new StreamContent(new Watched(_pipe.Reader.AsStream(), () => Closed = true));
            content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
            return new(HttpStatusCode.OK) { Content = content };
        }
    }

    /// <summary>
    /// An extension's own <see cref="ISoloClientApi"/>, as one built before 1.19
    /// has it. That this compiles is most of the test: a member without a default
    /// would stop the type loading on a newer host.
    /// </summary>
    private sealed class OlderWrapper : ISoloClientApi
    {
        public Uri Resolve(string relativePath) => new("https://solo.test/" + relativePath);
        public Uri ResolveExternal(string relativePath) => Resolve(relativePath);
        public Task<T> GetAsync<T>(string path, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<T> SendAsync<T>(HttpMethod method, string path, object? body = null, CancellationToken ct = default) => throw new NotImplementedException();
        public Task SendAsync(HttpMethod method, string path, object? body = null, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<SoloBinary> GetBytesAsync(string path, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<T> SendBytesAsync<T>(HttpMethod method, string path, byte[] content, string contentType, CancellationToken ct = default) => throw new NotImplementedException();
    }

    private sealed class Watched(Stream inner, Action closed) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => inner.ReadAsync(buffer, ct);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            closed();
            inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
