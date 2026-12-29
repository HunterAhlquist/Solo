using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Solo.AI.Assistant;

/// <summary>What a model server said went wrong, after it had already answered 200.</summary>
public sealed class ModelStreamException(string message) : Exception(message);

/// <summary>
/// Reads a reply as it goes by, and stops at an error inside it.
/// </summary>
/// <remarks>
/// A server of one's own begins its answer before it knows it can finish, and says so in the stream: a
/// question too long for the model is a 200 with an <c>error</c> in it. The OpenAI library passes over
/// that line, and the answer comes out empty and successful.
/// </remarks>
public sealed class StreamErrors(HttpMessageHandler inner) : DelegatingHandler(inner)
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var response = await base.SendAsync(request, ct);
        if (response.Content.Headers.ContentType?.MediaType != "text/event-stream")
        {
            return response;
        }

        var watched = new StreamContent(new Watch(await response.Content.ReadAsStreamAsync(ct)));
        foreach (var header in response.Content.Headers)
        {
            watched.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        response.Content = watched;
        return response;
    }

    private sealed class Watch(Stream inner) : Stream
    {
        // Only the start of a line says what it is, and an error isn't long.
        private const int Longest = 16 * 1024;
        private readonly List<byte> _line = [];

        private void Look(ReadOnlySpan<byte> read)
        {
            foreach (var b in read)
            {
                if (b != '\n')
                {
                    if (_line.Count < Longest)
                    {
                        _line.Add(b);
                    }

                    continue;
                }

                var line = Encoding.UTF8.GetString(_line.ToArray());
                _line.Clear();
                if (line.StartsWith("data:", StringComparison.Ordinal) && line.Contains("\"error\"", StringComparison.Ordinal) &&
                    Error(line[5..]) is { } error)
                {
                    throw new ModelStreamException(error);
                }
            }
        }

        private static string? Error(string data)
        {
            try
            {
                // Only as the whole event: an answer may well be about the word.
                return JsonNode.Parse(data) is JsonObject reply && reply["error"] is { } error
                    ? (error is JsonObject { } detail ? detail["message"]?.ToString() : error.ToString()) ?? "Unknown error"
                    : null;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var count = await inner.ReadAsync(buffer, ct);
            Look(buffer.Span[..count]);
            return count;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = inner.Read(buffer, offset, count);
            Look(buffer.AsSpan(offset, read));
            return read;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
