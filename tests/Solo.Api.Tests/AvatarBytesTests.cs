using System.IO.Pipelines;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Solo.Api.Auth;
using Xunit;

namespace Solo.Api.Tests;

public sealed class AvatarBytesTests
{
    [Fact]
    public async Task Oversized_streaming_error_does_not_supply_a_code()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = JsonContent.Create(new { error = "bad_request", detail = new string('a', 16 * 1024) }),
        };

        Assert.Null(response.Content.Headers.ContentLength);
        Assert.Empty(await AvatarBytes.ErrorCodeAsync(response, CancellationToken.None));
    }

    [Fact]
    public async Task Picture_timeout_includes_the_body_after_headers()
    {
        var pipe = new Pipe();
        using var client = new HttpClient(new StalledPicture(pipe)) { Timeout = TimeSpan.FromMilliseconds(250) };
        try
        {
            var picture = await AvatarBytes.FetchAsync(client, new Uri("https://pictures.example/photo"),
                null, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Null(picture);
        }
        finally
        {
            await pipe.Writer.CompleteAsync();
        }
    }

    private sealed class StalledPicture(Pipe pipe) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var content = new StreamContent(pipe.Reader.AsStream());
            content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }
}
