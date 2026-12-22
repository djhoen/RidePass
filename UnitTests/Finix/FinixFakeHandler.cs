using System.Net;
using System.Text;

namespace UnitTests.Finix
{
    /// <summary>One request the fake handler saw: method, full URI, body text and every header.</summary>
    public sealed class FinixRecordedRequest
    {
        public HttpMethod Method { get; init; } = HttpMethod.Get;
        public Uri Uri { get; init; } = null!;
        public string? Body { get; init; }
        public string? ContentType { get; init; }
        public Dictionary<string, string> Headers { get; init; } = new(StringComparer.OrdinalIgnoreCase);

        public string PathAndQuery => Uri.PathAndQuery;
        public string Path => Uri.AbsolutePath;
    }

    /// <summary>
    /// HttpMessageHandler that never touches the network. Records each request and answers from a
    /// queue of scripted responses (status + body, or an exception to throw, or a delay).
    /// </summary>
    public sealed class FakeFinixHandler : HttpMessageHandler
    {
        private readonly Queue<Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>> _responses = new();
        public List<FinixRecordedRequest> Requests { get; } = new();

        public FakeFinixHandler Respond(int status, string body)
        {
            _responses.Enqueue((_, _) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/hal+json"),
            }));
            return this;
        }

        public FakeFinixHandler Throw(Exception ex)
        {
            _responses.Enqueue((_, _) => Task.FromException<HttpResponseMessage>(ex));
            return this;
        }

        /// <summary>Waits until the request is canceled (by the client timeout or the caller).</summary>
        public FakeFinixHandler Hang()
        {
            _responses.Enqueue(async (_, ct) =>
            {
                await Task.Delay(Timeout.Infinite, ct);
                throw new InvalidOperationException("unreachable");
            });
            return this;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var h in request.Headers) headers[h.Key] = string.Join(",", h.Value);
            string? body = null;
            string? contentType = null;
            if (request.Content != null)
            {
                body = await request.Content.ReadAsStringAsync(cancellationToken);
                contentType = request.Content.Headers.ContentType?.MediaType;
            }
            Requests.Add(new FinixRecordedRequest
            {
                Method = request.Method,
                Uri = request.RequestUri!,
                Body = body,
                ContentType = contentType,
                Headers = headers,
            });
            if (_responses.Count == 0)
            {
                throw new InvalidOperationException("FakeFinixHandler: no scripted response for " + request.Method + " " + request.RequestUri);
            }
            return await _responses.Dequeue()(request, cancellationToken);
        }
    }
}
