using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;

namespace CryptoMako.Vault;

/// <summary>The <c>&lt;Error&gt;</c> document S3 and MinIO return with a 4xx/5xx (macOS S3ErrorBody parity).</summary>
public sealed record S3ErrorBody(string? Code, string? Message, string? BucketName)
{
    /// <summary>null when the text is not an S3 error document. External entities / DTDs are refused.</summary>
    public static S3ErrorBody? Parse(string? xml)
    {
        if (string.IsNullOrWhiteSpace(xml)) return null;
        var start = xml.IndexOf("<Error>", StringComparison.Ordinal);
        if (start < 0) start = xml.IndexOf("<Error ", StringComparison.Ordinal);
        if (start < 0) return null;
        var doc = xml[start..];
        var end = doc.IndexOf("</Error>", StringComparison.Ordinal);
        doc = end >= 0 ? doc[..(end + "</Error>".Length)] : doc + "</Error>";
        string? code = null, message = null, bucket = null;
        try
        {
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
            using var reader = XmlReader.Create(new StringReader(doc), settings);
            var depth = 0;
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.Element)
                {
                    if (reader.Depth == 0 && reader.LocalName != "Error") return null;
                    if (reader.Depth == 1 && !reader.IsEmptyElement)
                    {
                        var name = reader.LocalName;
                        var value = reader.ReadElementContentAsString().Trim();
                        if (value.Length > 0)
                        {
                            if (name == "Code") code = value;
                            else if (name == "Message") message = value;
                            else if (name == "BucketName") bucket = value;
                        }
                        continue;
                    }
                    depth = reader.Depth;
                }
            }
            _ = depth;
        }
        catch (XmlException)
        {
            // Truncated body: keep whatever fields survived.
        }
        return code is null && message is null ? null : new S3ErrorBody(code, message, bucket);
    }

    /// <summary>"Code: Message" for logs and the transport error text.</summary>
    public string Summary => (Code, Message) switch
    {
        ({ } c, { } m) => c + ": " + m,
        ({ } c, null) => c,
        (null, { } m) => m,
        _ => "",
    };
}

/// <summary>An S3 request that returned a non-2xx status. Message keeps "HTTP nnn" for classification.</summary>
public sealed class S3HttpException : ObjectStoreException
{
    public int Status { get; }
    public string Method { get; }
    public string Key { get; }
    public string? Code { get; }
    public string? S3Message { get; }

    public S3HttpException(int status, string method, string key, S3ErrorBody? body)
        : base(BuildMessage(status, method, key, body))
    {
        Status = status;
        Method = method;
        Key = key;
        Code = body?.Code;
        S3Message = body?.Message;
    }

    /// <summary>e.g. <c>access denied for masterkey.cryptomator (HTTP 403, PUT) AccessDenied: Access Denied.</c></summary>
    public static string BuildMessage(int status, string method, string key, S3ErrorBody? body)
    {
        var head = status == 403 ? "access denied for " : $"HTTP {status} for ";
        var text = $"{head}{key} (HTTP {status}, {method})";
        var summary = body?.Summary ?? "";
        return summary.Length > 0 ? text + " " + summary : text;
    }

    public S3FailureDetail Detail => new(Status, Method, Key, Code, S3Message);
}

/// <summary>What went wrong on one S3 request.</summary>
public sealed record S3FailureDetail(int? Status, string? Method, string? Key, string? Code, string? Message)
{
    public bool IsWrite => Method is "PUT" or "DELETE" or "POST";
}

/// <summary>Turns S3 failures into sentences (macOS S3ErrorExplainer parity, 1.2.2).</summary>
public static class S3ErrorExplainer
{
    /// <summary>Parses the transport text (current form or the older raw-XML form). null when not an HTTP failure.</summary>
    public static S3FailureDetail? DetailFromTransportMessage(string text)
    {
        var status = Match(@"HTTP (\d{3})", text);
        if (status is null) return null;
        var method = Match(@"\b(GET|HEAD|PUT|DELETE|POST)\)", text);
        var key = Match(@"^(?:access denied for|HTTP \d{3} for) (.+?)(?: \(| <|$)", text);
        string? code = null, message = null;
        var body = S3ErrorBody.Parse(text);
        if (body is not null)
        {
            code = body.Code;
            message = body.Message;
        }
        else
        {
            var close = text.IndexOf(") ", StringComparison.Ordinal);
            if (close >= 0)
            {
                var tail = text[(close + 2)..].Trim();
                var colon = tail.IndexOf(": ", StringComparison.Ordinal);
                if (colon > 0 && !tail[..colon].Contains(' '))
                {
                    code = tail[..colon];
                    message = tail[(colon + 2)..];
                }
                else if (tail.Length > 0 && !tail.Contains(' '))
                    code = tail;
            }
        }
        return new S3FailureDetail(int.Parse(status, CultureInfo.InvariantCulture), method, key?.Trim(), code, message);
    }

    /// <summary>Plain-language text for any error; non-S3 errors keep their own message.</summary>
    public static string HumanReadable(Exception error, string? bucket)
    {
        for (var e = error; e is not null; e = e.InnerException!)
        {
            if (e is S3WebPageException) return S3ResponseCheck.WebPageMessage;
            if (e is S3HttpException http) return Explain(http.Detail, bucket);
            if (e.InnerException is null) break;
        }
        var detail = DetailFromTransportMessage(error.Message);
        return detail is null ? error.Message : Explain(detail, bucket);
    }

    public static string Explain(S3FailureDetail d, string? bucket)
    {
        var name = bucket is null ? "this bucket" : "\u201c" + bucket + "\u201d";
        var what = string.Join(" ", new[] { d.Method, d.Key }.Where(x => !string.IsNullOrEmpty(x)));
        var reference = $" (S3 {d.Code ?? $"HTTP {d.Status ?? 0}"}{(what.Length == 0 ? "" : " on " + what)})";
        var code = d.Code ?? (d.Status == 403 ? "AccessDenied" : null);
        switch (code)
        {
            case "AccessDenied":
                if (d.Method == "DELETE")
                    return $"This access key can write to bucket {name} but isn't allowed to delete from it{reference}. "
                        + "A vault needs s3:DeleteObject as well as s3:PutObject (renames and moves delete the old copy). "
                        + "On MinIO (TrueNAS), give the key the readwrite policy.";
                if (d.IsWrite)
                    return $"This access key can read bucket {name} but isn't allowed to write to it{reference}. "
                        + "Creating and using a vault needs s3:PutObject and s3:DeleteObject on the bucket. "
                        + $"On MinIO (TrueNAS), give the key the readwrite policy, or a policy that allows those actions on arn:aws:s3:::{bucket ?? "BUCKET"}/*.";
                return $"This access key isn't allowed to read bucket {name}{reference}. "
                    + "It needs s3:ListBucket and s3:GetObject (and s3:PutObject / s3:DeleteObject to write). "
                    + "On MinIO (TrueNAS), give the key the readwrite policy. If the key should have access, re-check the secret key.";
            case "SignatureDoesNotMatch":
                return $"The secret key doesn't match this access key ID{reference}. Paste the secret key again (watch for spaces at either end) and check the region.";
            case "InvalidAccessKeyId":
                return $"The server doesn't recognize this access key ID{reference}. Check it for typos, make sure it still exists and is enabled, and that the endpoint points at the right server.";
            case "NoSuchBucket":
                return $"Bucket {name} doesn't exist on this server{reference}. Bucket names are case-sensitive; check the name or create the bucket first.";
            case "RequestTimeTooSkewed":
                return $"The server rejected the request because this PC's clock and the server's clock differ too much{reference}. Fix the date and time on either side.";
            case "InvalidBucketName":
                return $"{char.ToUpperInvariant(name[0])}{name[1..]} isn't a valid bucket name{reference}.";
            default:
                var summary = string.Join(": ", new[] { d.Code, d.Message }.Where(x => !string.IsNullOrEmpty(x))).TrimEnd('.');
                var status = d.Status is { } s ? $"HTTP {s}" : "error";
                return $"The S3 server returned {status}{(what.Length == 0 ? "" : " for " + what)}{(summary.Length == 0 ? "" : ": " + summary)}.";
        }
    }

    private static string? Match(string pattern, string text)
    {
        var m = Regex.Match(text, pattern);
        return m.Success && m.Groups.Count > 1 ? m.Groups[1].Value : null;
    }
}
