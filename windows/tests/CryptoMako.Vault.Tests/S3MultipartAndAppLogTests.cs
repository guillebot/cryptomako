using System.Net;
using System.Text;
using System.Xml.Linq;
using CryptoMako.S3;
using CryptoMako.Vault;
using Xunit;

namespace CryptoMako.Vault.Tests;

/// <summary>
/// 20:23 on 16/12/2026: large (7-12 GB) backup files sent as one PUT failed with
/// "upload failed after 4 attempts ... connection was forcibly closed by the remote host".
/// Large files now use multipart upload, and a reset re-sends only the failed part.
/// </summary>
[Collection("stall-timing")]
public class S3MultipartUploadTests : IDisposable
{
    private readonly long _threshold = S3ObjectStore.MultipartThresholdBytes;
    private readonly long _part = S3ObjectStore.MultipartPartSizeBytes;
    private readonly TimeSpan _delay = S3ObjectStore.FilePutRetryBaseDelay;

    public S3MultipartUploadTests()
    {
        S3ObjectStore.MultipartThresholdBytes = 1024;
        S3ObjectStore.MultipartPartSizeBytes = 5L * 1024 * 1024; // minimum part size; tests use small files via lowered threshold only
        S3ObjectStore.FilePutRetryBaseDelay = TimeSpan.Zero;
    }

    public void Dispose()
    {
        S3ObjectStore.MultipartThresholdBytes = _threshold;
        S3ObjectStore.MultipartPartSizeBytes = _part;
        S3ObjectStore.FilePutRetryBaseDelay = _delay;
    }

    private sealed class FakeS3 : HttpMessageHandler
    {
        public int FailPart;
        public int FailPartTimes;
        public bool FailPartAlways;
        public bool ObjectExists;
        public readonly List<string> Calls = new();
        public readonly Dictionary<int, byte[]> Parts = new();
        public readonly List<int> PartAttempts = new();
        public byte[]? Completed;
        public bool Aborted;
        public bool SinglePut;
        public string? CompleteHashHeader;
        public string? CompleteBodyHash;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var q = request.RequestUri!.Query;
            if (request.Method == HttpMethod.Head)
            {
                Calls.Add("HEAD");
                return new HttpResponseMessage(ObjectExists ? HttpStatusCode.OK : HttpStatusCode.NotFound) { Content = new ByteArrayContent(Array.Empty<byte>()) };
            }
            if (request.Method == HttpMethod.Post && q.Contains("uploads"))
            {
                Calls.Add("CREATE");
                return Xml("<InitiateMultipartUploadResult><UploadId>u1</UploadId></InitiateMultipartUploadResult>");
            }
            if (request.Method == HttpMethod.Put && q.Contains("partNumber="))
            {
                var n = int.Parse(System.Web.HttpUtility.ParseQueryString(q)["partNumber"]!);
                PartAttempts.Add(n);
                var body = await request.Content!.ReadAsByteArrayAsync(ct);
                if (n == FailPart && (FailPartAlways || FailPartTimes > 0))
                {
                    if (FailPartTimes > 0) FailPartTimes--;
                    Calls.Add("PART-FAIL " + n);
                    throw new HttpRequestException("Error while copying content to a stream.",
                        new IOException("Unable to write data to the transport connection: An existing connection was forcibly closed by the remote host."));
                }
                Parts[n] = body;
                Calls.Add("PART " + n + " " + body.Length);
                var ok = new HttpResponseMessage(HttpStatusCode.OK);
                ok.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"etag" + n + "\"");
                return ok;
            }
            if (request.Method == HttpMethod.Post && q.Contains("uploadId="))
            {
                var xml = XDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                var nums = xml.Descendants().Where(e => e.Name.LocalName == "PartNumber").Select(e => int.Parse(e.Value)).ToList();
                CompleteHashHeader = request.Headers.TryGetValues("x-amz-content-sha256", out var hv) ? hv.First() : null;
                var sent = await request.Content.ReadAsByteArrayAsync(ct);
                CompleteBodyHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(sent)).ToLowerInvariant();
                Calls.Add("COMPLETE " + string.Join(",", nums));
                Completed = nums.SelectMany(n => Parts[n]).ToArray();
                return Xml("<CompleteMultipartUploadResult><ETag>\"final-2\"</ETag></CompleteMultipartUploadResult>");
            }
            if (request.Method == HttpMethod.Delete && q.Contains("uploadId="))
            {
                Aborted = true;
                Calls.Add("ABORT");
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            if (request.Method == HttpMethod.Put)
            {
                SinglePut = true;
                Calls.Add("SINGLE");
                return new HttpResponseMessage(HttpStatusCode.OK);
            }
            return new HttpResponseMessage(HttpStatusCode.BadRequest);
        }

        private static HttpResponseMessage Xml(string s) =>
            new(HttpStatusCode.OK) { Content = new StringContent(s, Encoding.UTF8, "application/xml") };
    }

    private static S3ObjectStore NewStore(HttpMessageHandler h) =>
        new(S3Settings.From("https://s3.example/", "us-east-1", "bucket", "ak", "sk", pathStyle: true), new HttpClient(h));

    private static string WriteTemp(int size, out byte[] data)
    {
        data = new byte[size];
        new Random(7).NextBytes(data);
        var path = Path.Combine(Path.GetTempPath(), "cm-mpu-" + Guid.NewGuid().ToString("N") + ".c9r");
        File.WriteAllBytes(path, data);
        return path;
    }

    [Fact]
    public async Task Large_file_uploads_in_parts_and_completes_in_order()
    {
        S3ObjectStore.MultipartPartSizeBytes = 5L * 1024 * 1024;
        var size = 12 * 1024 * 1024 + 123;
        var path = WriteTemp(size, out var data);
        try
        {
            var fake = new FakeS3();
            await NewStore(fake).PutObjectAsync("d/x.c9r", path);
            Assert.False(fake.SinglePut);
            Assert.Equal(data, fake.Completed);
            Assert.Contains("COMPLETE 1,2,3", fake.Calls);
            // Complete has an XML body: it must be signed with that body hash, not the empty-payload hash (TrueNAS: HTTP 400 XAmzContentSHA256Mismatch).
            Assert.Equal(fake.CompleteBodyHash, fake.CompleteHashHeader);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Reset_mid_part_retries_only_that_part()
    {
        var size = 11 * 1024 * 1024;
        var path = WriteTemp(size, out var data);
        try
        {
            var fake = new FakeS3 { FailPart = 2, FailPartTimes = 2 };
            await NewStore(fake).PutObjectAsync("d/y.c9r", path);
            Assert.Equal(data, fake.Completed);
            Assert.Equal(1, fake.PartAttempts.Count(n => n == 1));
            Assert.Equal(3, fake.PartAttempts.Count(n => n == 2));
            Assert.Equal(1, fake.Calls.Count(c => c == "CREATE"));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Part_failing_every_attempt_aborts_upload_and_reports_cause()
    {
        var path = WriteTemp(6 * 1024 * 1024, out _);
        try
        {
            var fake = new FakeS3 { FailPart = 1, FailPartAlways = true };
            var ex = await Assert.ThrowsAsync<HttpRequestException>(() => NewStore(fake).PutObjectAsync("d/z.c9r", path));
            Assert.Contains("forcibly closed", ex.Message);
            Assert.True(fake.Aborted);
            Assert.Null(fake.Completed);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Small_file_still_uses_single_put()
    {
        var path = WriteTemp(100, out _);
        try
        {
            var fake = new FakeS3();
            await NewStore(fake).PutObjectAsync("d/s.c9r", path);
            Assert.True(fake.SinglePut);
            Assert.DoesNotContain("CREATE", fake.Calls);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Create_only_large_file_refuses_to_overwrite_existing_object()
    {
        var path = WriteTemp(6 * 1024 * 1024, out _);
        try
        {
            var fake = new FakeS3 { ObjectExists = true };
            await Assert.ThrowsAsync<PreconditionFailedException>(() =>
                NewStore(fake).PutObjectConditionalFromFileAsync("d/c.c9r", path, PutCondition.CreateOnly));
            Assert.DoesNotContain("CREATE", fake.Calls);
            Assert.Null(fake.Completed);
        }
        finally { File.Delete(path); }
    }
}

public class AppLogTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cm-applog-" + Guid.NewGuid().ToString("N"));

    public AppLogTests() => Directory.CreateDirectory(_dir);
    public void Dispose()
    {
        AppLog.ConfigureForTests(null);
        try { Directory.Delete(_dir, true); } catch { }
    }

    [Fact]
    public void Writes_timestamped_lines_and_rotates_keeping_three()
    {
        AppLog.ConfigureForTests(_dir, maxBytes: 2000);
        for (var i = 0; i < 400; i++)
            AppLog.Info("line " + i + " " + new string('x', 40));
        var log = Path.Combine(_dir, "app.log");
        Assert.True(File.Exists(log));
        Assert.True(File.Exists(log + ".1"));
        Assert.True(File.Exists(log + ".3"));
        Assert.False(File.Exists(log + ".4"));
        var last = File.ReadAllLines(log).Last();
        Assert.Matches(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3} \[INFO\]", last);
    }

    [Fact]
    public void Debug_lines_only_when_debug_enabled()
    {
        AppLog.ConfigureForTests(_dir);
        var before = AppLog.DebugEnabled;
        try
        {
            AppLog.DebugEnabled = false;
            AppLog.Debug("verbose-off-marker");
            AppLog.DebugEnabled = true;
            AppLog.Debug("verbose-on-marker");
        }
        finally { AppLog.DebugEnabled = before; }
        var text = File.ReadAllText(Path.Combine(_dir, "app.log"));
        Assert.DoesNotContain("verbose-off-marker", text);
        Assert.Contains("[DEBUG]", text);
        Assert.Contains("verbose-on-marker", text);
    }

    [Fact]
    public void Errors_include_exception_chain_and_ui_errors_are_marked()
    {
        AppLog.ConfigureForTests(_dir);
        AppLog.Error("upload", new HttpRequestException("outer", new IOException("inner reset")));
        AppLog.UiLine("sync error: upload failed after 4 attempts");
        var text = File.ReadAllText(Path.Combine(_dir, "app.log"));
        Assert.Contains("HttpRequestException: outer -> IOException: inner reset", text);
        Assert.Contains("[ERROR]", text);
    }

    [Fact]
    public void Test_isolation_never_points_at_the_real_local_app_data()
    {
        var real = Path.GetFullPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CryptoMako"));
        var dir = AppLog.LogDirectory;
        Assert.NotNull(dir);
        Assert.False(string.Equals(Path.GetFullPath(dir!).TrimEnd('\\'), real.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Debug_logs_preference_defaults_off_and_round_trips()
    {
        Assert.False(new AppPreferences().DebugLogsEnabled);
        var p = AppPreferences.Deserialize("{\"proxyMode\":\"direct\",\"limitSyncUploadBandwidth\":false}");
        Assert.False(p.DebugLogsEnabled);
        p.DebugLogsEnabled = true;
        var back = AppPreferences.Deserialize(p.Serialize());
        Assert.True(back.DebugLogsEnabled);
        Assert.Equal("direct", back.ProxyMode);
    }
}
