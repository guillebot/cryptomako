using System.Net;
using System.Net.Http.Headers;
using CryptoMako.App;
using CryptoMako.S3;
using CryptoMako.Vault;
using Xunit;

namespace CryptoMako.Vault.Tests;

/// <summary>
/// ui5 (6:21 PM): "sync error: error while copying content to a stream". .NET reports a failed
/// request-body write with that message; the real cause (connection reset, closed pooled
/// connection) is the inner exception. Streamed file PUTs now retry from byte 0 with backoff.
/// </summary>
[Collection("stall-timing")]
public class S3UploadRetryTests
{
    /// <summary>Fails the first <see cref="FailFirst"/> PUTs after reading part of the body, like a reset mid-upload.</summary>
    private sealed class FlakyHandler : HttpMessageHandler
    {
        public int FailFirst { get; init; } = 1;
        public bool FailAlways { get; init; }
        public bool StoreOnFailedAttempt { get; init; }
        public readonly List<byte[]> Bodies = new();
        public readonly List<bool?> ExpectContinue = new();
        public readonly List<bool?> ConnectionClose = new();
        public int Heads;
        private byte[]? _stored;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Head)
            {
                Heads++;
                if (_stored is null) return new HttpResponseMessage(HttpStatusCode.NotFound);
                var h = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Array.Empty<byte>()) };
                h.Content.Headers.ContentLength = _stored.Length;
                h.Headers.ETag = new EntityTagHeaderValue("\"abc\"");
                return h;
            }

            var body = request.Content is null ? Array.Empty<byte>() : await request.Content.ReadAsByteArrayAsync(ct);
            Bodies.Add(body);
            ExpectContinue.Add(request.Headers.ExpectContinue);
            ConnectionClose.Add(request.Headers.ConnectionClose);
            var n = Bodies.Count;
            if (FailAlways || n <= FailFirst)
            {
                if (StoreOnFailedAttempt) _stored = body; // server stored it, then the connection dropped before the response
                // Read only part of the body, then fail the way a reset connection does.
                throw new HttpRequestException("Error while copying content to a stream.",
                    new IOException("Unable to write data to the transport connection: An existing connection was forcibly closed by the remote host."));
            }
            if (request.Headers.IfNoneMatch.Count > 0 && _stored is not null)
                return new HttpResponseMessage(HttpStatusCode.PreconditionFailed);
            _stored = body;
            var ok = new HttpResponseMessage(HttpStatusCode.OK);
            ok.Headers.ETag = new EntityTagHeaderValue("\"abc\"");
            return ok;
        }
    }

    private static S3ObjectStore NewStore(HttpMessageHandler handler) =>
        new(S3Settings.From("https://s3.example/", "us-east-1", "bucket", "ak", "sk", pathStyle: true), new HttpClient(handler));

    private static string WriteTemp(int size, out byte[] data)
    {
        data = new byte[size];
        new Random(11).NextBytes(data);
        var path = Path.Combine(Path.GetTempPath(), "cm-retry-" + Guid.NewGuid().ToString("N") + ".c9r");
        File.WriteAllBytes(path, data);
        return path;
    }

    private static async Task WithFastRetry(Func<Task> body)
    {
        var delay = S3ObjectStore.FilePutRetryBaseDelay;
        S3ObjectStore.FilePutRetryBaseDelay = TimeSpan.Zero;
        try { await body(); }
        finally { S3ObjectStore.FilePutRetryBaseDelay = delay; }
    }

    [Fact]
    public async Task Mid_upload_stream_copy_failure_retries_from_byte_0_and_succeeds()
    {
        await WithFastRetry(async () =>
        {
            var path = WriteTemp(3 * 1024 * 1024, out var data);
            try
            {
                var h = new FlakyHandler { FailFirst = 1 };
                using var store = NewStore(h);
                var etag = await store.PutObjectConditionalFromFileAsync("d/AA/x.c9r", path, PutCondition.CreateOnly);
                Assert.Equal(2, h.Bodies.Count);
                Assert.Equal(data, h.Bodies[0]); // whole body offered on the first attempt
                Assert.Equal(data, h.Bodies[1]); // retry resent the whole file from byte 0
                Assert.Equal("abc", etag);
                Assert.All(h.ExpectContinue, e => Assert.False(e ?? false));
                Assert.All(h.ConnectionClose, c => Assert.True(c ?? false));
            }
            finally { File.Delete(path); }
        });
    }

    [Fact]
    public async Task Plain_file_put_also_retries_after_stream_copy_failure()
    {
        await WithFastRetry(async () =>
        {
            var path = WriteTemp(1024 * 1024, out var data);
            try
            {
                var h = new FlakyHandler { FailFirst = 2 };
                using var store = NewStore(h);
                await store.PutObjectAsync("d/AA/y.c9r", path);
                Assert.Equal(3, h.Bodies.Count);
                Assert.All(h.Bodies, b => Assert.Equal(data, b));
            }
            finally { File.Delete(path); }
        });
    }

    [Fact]
    public async Task Retry_that_finds_its_own_earlier_create_is_not_a_conflict()
    {
        await WithFastRetry(async () =>
        {
            var path = WriteTemp(512 * 1024, out var data);
            try
            {
                var h = new FlakyHandler { FailFirst = 1, StoreOnFailedAttempt = true };
                using var store = NewStore(h);
                var etag = await store.PutObjectConditionalFromFileAsync("d/AA/z.c9r", path, PutCondition.CreateOnly);
                Assert.Equal(2, h.Bodies.Count);
                Assert.Equal("abc", etag);
                Assert.True(h.Heads >= 1);
            }
            finally { File.Delete(path); }
        });
    }

    [Fact]
    public async Task Persistent_failure_reports_the_inner_cause_after_all_attempts()
    {
        await WithFastRetry(async () =>
        {
            var path = WriteTemp(64 * 1024, out _);
            try
            {
                var h = new FlakyHandler { FailAlways = true };
                using var store = NewStore(h);
                var ex = await Assert.ThrowsAsync<HttpRequestException>(() => store.PutObjectAsync("d/AA/w.c9r", path));
                Assert.Equal(S3ObjectStore.FilePutMaxAttempts, h.Bodies.Count);
                Assert.Contains("Error while copying content to a stream", ex.Message);
                Assert.Contains("forcibly closed", ex.Message);
                var shown = MainViewModel.DescribeError(ex);
                Assert.Contains("forcibly closed", shown);
            }
            finally { File.Delete(path); }
        });
    }

    [Fact]
    public void DescribeError_unwraps_copy_to_stream_wrapper()
    {
        var ex = new HttpRequestException("Error while copying content to a stream.",
            new IOException("Unable to read data from the transport connection: connection reset."));
        Assert.Equal("Error while copying content to a stream. -> Unable to read data from the transport connection: connection reset.", MainViewModel.DescribeError(ex));
        Assert.Equal("plain", MainViewModel.DescribeError(new InvalidOperationException("plain")));
    }
}
