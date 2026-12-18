using System.Net;
using System.Net.Http;
using System.Text;
using SCPBrowser.Services;

namespace SCPBrowser.Tests.State;

/// <summary>
/// A UniProt lookup tells a protein UniProt does not have apart from a lookup that failed: a failure of the network, the
/// service or its answer is a failure, never "zero proteins found". Every response is disposed, a cancellation stops the
/// lookup, and the id is encoded in the address. The network is replaced by a handler; nothing is sent anywhere.
/// </summary>
public sealed class UniProtLookupTests
{
    private const string Entry = """{"primaryAccession":"P11111","uniProtkbId":"ONE_HUMAN"}""";

    /// <summary>Answers each request with what <paramref name="answer"/> gives, and records the requests and the contents it handed out.</summary>
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];
        public List<TrackedContent> Contents { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (Requests)
                Requests.Add(request.RequestUri!);
            var response = answer(request);
            if (response.Content is TrackedContent tracked)
                lock (Contents)
                    Contents.Add(tracked);
            return Task.FromResult(response);
        }
    }

    /// <summary>A text body that says whether it was disposed (a response disposes its content).</summary>
    private sealed class TrackedContent(string text) : StringContent(text, Encoding.UTF8, "application/json")
    {
        public bool Disposed { get; private set; }
        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    private static HttpResponseMessage Answer(HttpStatusCode status, string body = "{}") =>
        new(status) { Content = new TrackedContent(body) };

    [Fact]
    public async Task AFailingNetworkIsAFailureNotZeroProteinsFound()
    {
        var service = new UniProtService(new Handler(_ => throw new HttpRequestException("No such host is known.")));

        var batch = await service.GetProteinInfoBatchAsync(["P11111", "P22222"]);
        var single = await Record.ExceptionAsync(() => service.GetProteinInfoAsync("P33333"));

        Assert.Empty(batch.Found);
        Assert.Empty(batch.NotFound);
        Assert.Equal(["P11111", "P22222"], batch.Failed.Keys.Order());
        Assert.Contains("could not be fetched", batch.Describe());
        Assert.Contains("No such host is known.", batch.Describe());
        Assert.IsType<UniProtLookupException>(single);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, "{}")]
    [InlineData(HttpStatusCode.OK, "<html>maintenance</html>")]
    [InlineData(HttpStatusCode.OK, "[]")]
    public async Task AnErrorStatusOrAnUnreadableAnswerIsAFailure(HttpStatusCode status, string body)
    {
        var handler = new Handler(_ => Answer(status, body));
        var service = new UniProtService(handler);

        var batch = await service.GetProteinInfoBatchAsync(["P11111"]);

        Assert.Equal(["P11111"], batch.Failed.Keys);
        Assert.Empty(batch.NotFound);
        Assert.All(handler.Contents, content => Assert.True(content.Disposed));
    }

    [Fact]
    public async Task AMalformedSearchResultIsAFailureNotNotFound()
    {
        var handler = new Handler(request => request.RequestUri!.AbsolutePath.EndsWith("/search")
            ? Answer(HttpStatusCode.OK, """{"results":{}}""")
            : Answer(HttpStatusCode.NotFound));
        var service = new UniProtService(handler);

        var batch = await service.GetProteinInfoBatchAsync(["NOPE_HUMAN"]);

        Assert.Equal(["NOPE_HUMAN"], batch.Failed.Keys);
        Assert.Empty(batch.NotFound);
        Assert.All(handler.Contents, content => Assert.True(content.Disposed));
    }

    [Fact]
    public async Task AProteinUniProtDoesNotHaveIsNotFoundAndAFoundOneIsRead()
    {
        var handler = new Handler(request => request.RequestUri!.AbsolutePath.EndsWith("/P11111")
            ? Answer(HttpStatusCode.OK, Entry)
            : request.RequestUri.AbsolutePath.EndsWith("/search")
                ? Answer(HttpStatusCode.OK, """{"results":[]}""")
                : Answer(HttpStatusCode.NotFound));
        var service = new UniProtService(handler);

        var batch = await service.GetProteinInfoBatchAsync(["P11111", "NOPE_HUMAN"]);

        Assert.Equal("P11111", batch.Found["P11111"].AccessionId);
        Assert.Equal(["NOPE_HUMAN"], batch.NotFound);
        Assert.Empty(batch.Failed);
        Assert.Equal("Loaded info for 1 protein; 1 not in UniProt", batch.Describe());
        Assert.Equal(3, handler.Contents.Count);   // P11111; NOPE_HUMAN, then its search
        Assert.All(handler.Contents, content => Assert.True(content.Disposed));
    }

    [Fact]
    public async Task TheIdIsEncodedInTheAddress()
    {
        var handler = new Handler(_ => Answer(HttpStatusCode.NotFound));
        var service = new UniProtService(handler);

        Assert.Null(await service.GetProteinInfoAsync("A&B C#1"));

        Assert.Equal(2, handler.Requests.Count);
        Assert.EndsWith("/uniprotkb/A%26B%20C%231", handler.Requests[0].AbsoluteUri);
        Assert.Contains("query=%28id%3AA%26B%20C%231%20OR%20mnemonic%3AA%26B%20C%231%29&size=1", handler.Requests[1].AbsoluteUri);
    }

    [Fact]
    public async Task ACancelledLookupStopsAndIsNotAFailure()
    {
        var service = new UniProtService(new Handler(_ => Answer(HttpStatusCode.OK, Entry)));
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.GetProteinInfoAsync("P11111", cancel.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.GetProteinInfoBatchAsync(["P11111"], null, cancel.Token));
    }
}
