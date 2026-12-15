using System.Net;
using System.Net.Security;
using System.Security.Authentication;
using CryptoMako.App;
using CryptoMako.Vault;
using Xunit;

namespace CryptoMako.Vault.Tests;

public class S3ConnectionClarityTests
{
    [Theory]
    [InlineData("05K29OF2HZ4RIVS7QQUH", true)]
    [InlineData("/05K29OF2HZ4RIVS7QQUH/", true)]
    [InlineData("AKIAIOSFODNN7EXAMPLE", true)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("photos", false)]
    [InlineData("05k29of2hz4rivs7qquh", false)]
    [InlineData("SHORT1", false)]
    [InlineData("folder/05K29OF2HZ4RIVS7QQUH", false)]
    public void Prefix_that_looks_like_an_access_key_id_is_flagged(string? prefix, bool expected)
    {
        Assert.Equal(expected, S3FieldChecks.PrefixLooksLikeAccessKeyId(prefix));
        Assert.Equal(expected, S3FieldChecks.PrefixWarning(prefix) is not null);
    }

    [Fact]
    public void Access_key_equal_to_bucket_is_flagged()
    {
        Assert.NotNull(S3FieldChecks.AccessKeyWarning("vault", "vault"));
        Assert.NotNull(S3FieldChecks.AccessKeyWarning(" Vault ", "vault"));
        Assert.Null(S3FieldChecks.AccessKeyWarning("AKIAIOSFODNN7EXAMPLE", "vault"));
        Assert.Null(S3FieldChecks.AccessKeyWarning("", "vault"));
        Assert.Null(S3FieldChecks.AccessKeyWarning("vault", ""));
    }

    [Theory]
    [InlineData("<!doctype html><html>", true)]
    [InlineData("<!DOCTYPE html>", true)]
    [InlineData("\n  <html lang=\"en\">", true)]
    [InlineData("<?xml version=\"1.0\"?><Error><Code>AccessDenied</Code></Error>", false)]
    [InlineData("{\"version\":7}", false)]
    [InlineData("", false)]
    public void Html_bodies_are_detected(string body, bool expected)
    {
        Assert.Equal(expected, S3ResponseCheck.LooksLikeHtmlBody(System.Text.Encoding.UTF8.GetBytes(body)));
    }

    [Fact]
    public void Redirects_and_html_content_type_are_web_pages()
    {
        Assert.True(S3ResponseCheck.IsWebPage(302, null, ReadOnlySpan<byte>.Empty));
        Assert.True(S3ResponseCheck.IsWebPage(200, "text/html", System.Text.Encoding.UTF8.GetBytes("hello")));
        Assert.False(S3ResponseCheck.IsWebPage(200, "application/json", System.Text.Encoding.UTF8.GetBytes("{\"a\":1}")));
        Assert.False(S3ResponseCheck.IsWebPage(403, "application/xml", System.Text.Encoding.UTF8.GetBytes("<?xml version=\"1.0\"?><Error/>")));
    }

    [Fact]
    public void Web_page_error_is_explained_in_plain_language()
    {
        var text = S3ErrorExplainer.HumanReadable(new S3WebPageException(302), "vault");
        Assert.Equal(S3ResponseCheck.WebPageMessage, text);
        Assert.Contains(":9000", text);
    }

    [Fact]
    public void Tls_failure_reasons_are_specific()
    {
        var mismatch = S3Probe.DescribeTlsFailure(new AuthenticationException("x"), SslPolicyErrors.RemoteCertificateNameMismatch, null, "s3.example.com", false);
        Assert.Contains("name mismatch", mismatch);
        Assert.Contains("s3.example.com", mismatch);

        var untrusted = S3Probe.DescribeTlsFailure(new AuthenticationException("x"), SslPolicyErrors.RemoteCertificateChainErrors, null, "s3.example.com", false);
        Assert.Contains("not trusted", untrusted);

        var timeout = S3Probe.DescribeTlsFailure(new OperationCanceledException(), SslPolicyErrors.None, null, "s3.example.com", true);
        Assert.Contains("timed out", timeout);

        var plainHttp = S3Probe.DescribeTlsFailure(new AuthenticationException("corrupt"), SslPolicyErrors.None, null, "s3.example.com", false);
        Assert.Contains("plain HTTP", plainHttp);
    }

    [Fact]
    public async Task Tls_check_fails_against_a_plain_http_listener()
    {
        var listener = new HttpListener();
        var port = 18443 + Random.Shared.Next(1000);
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        var serve = Task.Run(async () =>
        {
            try
            {
                var ctx = await listener.GetContextAsync();
                var bytes = System.Text.Encoding.ASCII.GetBytes("HTTP/1.1 400 Bad Request\r\nContent-Length: 0\r\n\r\n");
                await ctx.Response.OutputStream.WriteAsync(bytes);
                ctx.Response.Close();
            }
            catch { /* listener stopped */ }
        });
        try
        {
            var result = await S3Probe.CheckTlsAsync(new Uri($"https://127.0.0.1:{port}/"));
            Assert.False(result.Ok);
            Assert.False(string.IsNullOrWhiteSpace(result.Detail));
        }
        finally
        {
            listener.Stop();
            await serve;
        }
    }
}
