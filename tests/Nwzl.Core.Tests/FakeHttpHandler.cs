using System.Net;
using System.Text;

namespace Nwzl.Core.Tests;

/// <summary>Programmable HTTP fake handler recording requests and message instances.</summary>
public sealed class FakeHttpHandler : HttpMessageHandler
{
    public List<(string Method, string Url, string? Body, Dictionary<string, string> Headers)> Requests { get; } = new();
    public List<HttpRequestMessage> RequestMessages { get; } = new();
    private readonly Queue<Func<HttpRequestMessage, HttpResponseMessage>> _queue = new();
    public List<Func<HttpRequestMessage, HttpResponseMessage>> Responders { get; } = new();

    public void Enqueue(int status, string json) =>
        _queue.Enqueue(_ => new HttpResponseMessage((HttpStatusCode)status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        });

    public void Enqueue(Func<HttpRequestMessage, HttpResponseMessage> f) => _queue.Enqueue(f);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        string? body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
        var headers = new Dictionary<string, string>();
        foreach (var h in request.Headers) headers[h.Key] = string.Join(",", h.Value);
        lock (Requests)
        {
            Requests.Add((request.Method.Method, request.RequestUri!.ToString(), body, headers));
            RequestMessages.Add(request);
        }
        lock (_queue)
        {
            if (_queue.Count > 0) return _queue.Dequeue()(request);
            if (Responders.Count > 0) return Responders[0](request);
        }
        throw new InvalidOperationException("no fake response queued for " + request.RequestUri);
    }
}
