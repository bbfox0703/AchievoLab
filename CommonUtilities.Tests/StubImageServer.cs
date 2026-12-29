using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Stands in for both the Steam Store API and the image CDNs, and remembers what was requested.
/// </summary>
internal sealed class StubImageServer : HttpMessageHandler
{
    public static readonly byte[] Png = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

    private readonly ConcurrentQueue<Uri> _requests = new();

    /// <summary>Answers appdetails calls, given the app id and the language.</summary>
    public Func<int, string, HttpResponseMessage> Store { get; set; } = (appId, _) => StoreWithoutHeader(appId);

    /// <summary>Answers image requests. Everything is missing by default.</summary>
    public Func<Uri, CancellationToken, Task<HttpResponseMessage>> Images { get; set; } = (_, _) => Task.FromResult(Status(HttpStatusCode.NotFound));

    public List<Uri> StoreRequests => _requests.Where(IsStore).ToList();

    public List<Uri> ImageRequests => _requests.Where(uri => !IsStore(uri)).ToList();

    public void ForgetRequests() => _requests.Clear();

    /// <summary>Answers image requests with a synchronous function.</summary>
    public void ServeImages(Func<Uri, HttpResponseMessage> respond) => Images = (uri, _) => Task.FromResult(respond(uri));

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri!;
        _requests.Enqueue(uri);
        if (!IsStore(uri))
        {
            return Images(uri, cancellationToken);
        }

        var query = uri.Query.TrimStart('?').Split('&').Select(part => part.Split('=')).ToDictionary(part => part[0], part => part[1]);
        return Task.FromResult(Store(int.Parse(query["appids"]), query["l"]));
    }

    public static HttpResponseMessage Status(HttpStatusCode status) => new(status);

    public static HttpResponseMessage Image() => Bytes(Png);

    public static HttpResponseMessage Bytes(byte[] bytes) => new(HttpStatusCode.OK)
    {
        Content = new ByteArrayContent(bytes) { Headers = { ContentType = new MediaTypeHeaderValue("image/png") } }
    };

    public static HttpResponseMessage StoreWithHeader(int appId, string headerUrl) =>
        Json($"{{\"{appId}\":{{\"success\":true,\"data\":{{\"header_image\":\"{headerUrl}\"}}}}}}");

    public static HttpResponseMessage StoreWithoutHeader(int appId) => Json($"{{\"{appId}\":{{\"success\":false}}}}");

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private static bool IsStore(Uri uri) => uri.Host == "store.steampowered.com";
}
