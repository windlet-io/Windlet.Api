using System.Net;
using System.Text;
using Windlet.Contracts;
using Windlet.Contracts.Model;
using Windlet.Services.Storage;

namespace Windlet.Tests;

public class S3ObjectStoreTests
{
    private static readonly DateTime Moment = new(2013, 5, 24, 0, 0, 0, DateTimeKind.Utc);

    [Test]
    public void The_presigned_query_matches_the_signature_AWS_documents_for_its_example()
    {
        var signed = SigV4.Presign("GET", "examplebucket.s3.amazonaws.com", "/test.txt", new Dictionary<string, string>(), "AKIAIOSFODNN7EXAMPLE", "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY", "us-east-1", Moment, 86400);
        Assert.That(signed, Does.EndWith("X-Amz-Signature=aeeed9bbccd4d02ee5c0109b86d86835f995330da4c265957d157751f604d404"));
        Assert.That(signed, Does.StartWith("X-Amz-Algorithm=AWS4-HMAC-SHA256&X-Amz-Credential=AKIAIOSFODNN7EXAMPLE%2F20130524%2Fus-east-1%2Fs3%2Faws4_request&X-Amz-Date=20130524T000000Z&X-Amz-Expires=86400&X-Amz-SignedHeaders=host"));
    }

    private sealed class Stub : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];
        public List<string> Bodies { get; } = [];
        public Func<HttpRequestMessage, HttpResponseMessage> Answer { get; set; } = _ => new HttpResponseMessage(HttpStatusCode.OK);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            Bodies.Add(request.Content is null ? string.Empty : request.Content.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult());
            return Task.FromResult(Answer(request));
        }
    }

    private static (S3ObjectStore Store, Stub Stub) Make()
    {
        var stub = new Stub();
        var settings = new StorageSettings { Endpoint = "http://127.0.0.1:5189", Bucket = "windlet", AccessKey = "key", SecretKey = "secret", PathStyle = true };
        return (new S3ObjectStore(settings, new HttpClient(stub), new FixedClock(Moment)), stub);
    }

    private sealed class FixedClock(DateTime now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(now, TimeSpan.Zero);
    }

    private static HttpResponseMessage Xml(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/xml") };

    [Test]
    public void A_presigned_URL_is_path_style_on_the_endpoint_expires_and_carries_no_credential_but_its_signature()
    {
        var (store, _) = Make();
        var url = store.PresignPut("acct/data/a b.csv", TimeSpan.FromSeconds(900));
        Assert.That(url, Does.StartWith("http://127.0.0.1:5189/windlet/acct/data/a%20b.csv?X-Amz-Algorithm=AWS4-HMAC-SHA256"));
        Assert.That(url, Does.Contain("X-Amz-Expires=900").And.Contain("X-Amz-Signature="));
        Assert.That(url, Does.Not.Contain("secret"));
        var part = store.PresignPart("acct/x", "up 1", 3, TimeSpan.FromSeconds(60));
        Assert.That(part, Does.Contain("partNumber=3&uploadId=up%201"));
        Assert.That(store.PresignGet("acct/x", TimeSpan.FromSeconds(60)), Is.Not.EqualTo(store.PresignPut("acct/x", TimeSpan.FromSeconds(60))), "the method is signed");
    }

    [Test]
    public async Task A_multipart_upload_is_created_completed_from_its_parts_and_aborted_by_signed_requests()
    {
        var (store, stub) = Make();
        stub.Answer = r => r.Method == HttpMethod.Post && r.RequestUri!.Query == "?uploads="
            ? Xml("<InitiateMultipartUploadResult xmlns=\"http://s3.amazonaws.com/doc/2006-03-01/\"><UploadId>abc123</UploadId></InitiateMultipartUploadResult>")
            : Xml("<CompleteMultipartUploadResult/>");
        Assert.That(await store.CreateMultipartAsync("acct/x"), Is.EqualTo("abc123"));
        Assert.That(await store.CompleteMultipartAsync("acct/x", "abc123", [new UploadedPart(2, "\"b\""), new UploadedPart(1, "\"a\"")]), Is.True);
        await store.AbortMultipartAsync("acct/x", "abc123");

        var complete = stub.Requests[1];
        var body = stub.Bodies[1];
        Assert.That(body.IndexOf("<PartNumber>1", StringComparison.Ordinal), Is.LessThan(body.IndexOf("<PartNumber>2", StringComparison.Ordinal)), "parts in order");
        Assert.That(complete.RequestUri!.Query, Is.EqualTo("?uploadId=abc123"));
        Assert.That(complete.Headers.GetValues("Authorization").Single(), Does.StartWith("AWS4-HMAC-SHA256 Credential=key/20130524/us-east-1/s3/aws4_request, SignedHeaders=host;x-amz-content-sha256;x-amz-date, Signature="));
        Assert.That(stub.Requests[2].Method, Is.EqualTo(HttpMethod.Delete));
    }

    [Test]
    public async Task A_completion_of_an_upload_the_store_no_longer_holds_is_false_not_a_fault()
    {
        var (store, stub) = Make();
        stub.Answer = _ => Xml("<Error><Code>NoSuchUpload</Code></Error>");
        Assert.That(await store.CompleteMultipartAsync("acct/x", "gone", [new UploadedPart(1, "a")]), Is.False);
        stub.Answer = _ => new HttpResponseMessage(HttpStatusCode.InternalServerError);
        await Task.Run(() => Assert.ThrowsAsync<ObjectStoreException>(() => store.CreateMultipartAsync("acct/x")));
    }

    [Test]
    public async Task A_ranged_read_asks_the_signed_range_and_an_absent_object_is_null()
    {
        var (store, stub) = Make();
        stub.Answer = _ => new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent("# Found"u8.ToArray()) };
        Assert.That(await store.GetRangeAsync("acct/orders/o/output.tar", 512, 518), Is.EqualTo("# Found"u8.ToArray()));
        var asked = stub.Requests.Single();
        Assert.That(asked.Headers.GetValues("range").Single(), Is.EqualTo("bytes=512-518"));
        Assert.That(asked.Headers.GetValues("Authorization").Single(), Does.Contain("range"), "the range is signed");
        stub.Answer = _ => new HttpResponseMessage(HttpStatusCode.NotFound);
        Assert.That(await store.GetRangeAsync("acct/x", 0, 9), Is.Null);
    }

    [Test]
    public async Task The_size_of_an_object_is_its_content_length_and_an_absent_one_is_null()
    {
        var (store, stub) = Make();
        stub.Answer = r => r.Method == HttpMethod.Head ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) { Headers = { ContentLength = 4096 } } } : new HttpResponseMessage(HttpStatusCode.OK);
        Assert.That(await store.SizeAsync("acct/x"), Is.EqualTo(4096));
        stub.Answer = _ => new HttpResponseMessage(HttpStatusCode.NotFound);
        Assert.That(await store.SizeAsync("acct/x"), Is.Null);
    }

    [Test]
    public async Task A_listing_follows_its_continuation_and_a_prefix_delete_removes_each_object()
    {
        var (store, stub) = Make();
        var page = 0;
        stub.Answer = r => r.Method == HttpMethod.Get
            ? Xml(++page == 1
                ? "<ListBucketResult xmlns=\"http://s3.amazonaws.com/doc/2006-03-01/\"><Contents><Key>a/1</Key><Size>5</Size><LastModified>2026-10-29T10:00:00.000Z</LastModified></Contents><NextContinuationToken>t1</NextContinuationToken></ListBucketResult>"
                : "<ListBucketResult xmlns=\"http://s3.amazonaws.com/doc/2006-03-01/\"><Contents><Key>a/2</Key><Size>7</Size><LastModified>2026-10-29T10:00:00.000Z</LastModified></Contents></ListBucketResult>")
            : new HttpResponseMessage(HttpStatusCode.NoContent);
        var listed = await store.ListAsync("a/");
        Assert.That(listed.Select(o => (o.Key, o.Bytes)), Is.EqualTo(new[] { ("a/1", 5L), ("a/2", 7L) }));
        Assert.That(stub.Requests[1].RequestUri!.Query, Does.Contain("continuation-token=t1").And.Contain("prefix=a%2F"));

        page = 0;
        Assert.That(await store.DeletePrefixAsync("a/"), Is.EqualTo(2));
        Assert.That(stub.Requests.Count(r => r.Method == HttpMethod.Delete), Is.EqualTo(2));
    }

    [Test]
    public void A_presigned_PUT_signs_its_content_length_so_no_other_size_is_accepted()
    {
        var (store, _) = Make();
        var bounded = store.PresignPut("acct/x", TimeSpan.FromSeconds(60), 1000);
        Assert.That(bounded, Does.Contain("X-Amz-SignedHeaders=content-length%3Bhost"));
        Assert.That(bounded, Is.Not.EqualTo(store.PresignPut("acct/x", TimeSpan.FromSeconds(60), 1001)));
        Assert.That(store.PresignPut("acct/x", TimeSpan.FromSeconds(60), 1000), Is.EqualTo(bounded));
        Assert.That(store.PresignPart("acct/x", "u", 1, TimeSpan.FromSeconds(60), 5), Does.Contain("content-length%3Bhost"));
    }

    [Test]
    public async Task A_copy_is_a_server_side_put_with_a_copy_source_and_a_large_one_copies_in_ranges()
    {
        var (store, stub) = Make();
        stub.Answer = _ => Xml("<CopyObjectResult/>");
        await store.CopyAsync("_uploads/stage/u", "acct/x", 10);
        Assert.That(stub.Requests[0].Method, Is.EqualTo(HttpMethod.Put));
        Assert.That(stub.Requests[0].Headers.GetValues("x-amz-copy-source").Single(), Is.EqualTo("/windlet/_uploads/stage/u"));
        Assert.That(stub.Requests[0].Headers.GetValues("Authorization").Single(), Does.Contain("x-amz-copy-source"));

        stub.Requests.Clear();
        stub.Answer = r => r.Method == HttpMethod.Post && r.RequestUri!.Query == "?uploads=" ? Xml("<R><UploadId>u1</UploadId></R>") : Xml("<R><ETag>\"e\"</ETag></R>");
        await store.CopyAsync("a", "b", 6L * 1024 * 1024 * 1024);
        Assert.That(stub.Requests.Count(r => r.Headers.Contains("x-amz-copy-source-range")), Is.EqualTo(1 + 6 * 1024 / 5120 + 0).Or.GreaterThan(1));
    }
}
