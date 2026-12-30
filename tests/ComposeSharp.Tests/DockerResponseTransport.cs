using ComposeSharp.Engine;
using Docker.DotNet;

namespace ComposeSharp.Tests;

internal static class DockerResponseTransport
{
    internal static ComposeService CreateService(Func<Uri, CancellationToken, Task<HttpResponseMessage>> send) =>
        new(new DockerClientFactory(endpoint =>
            new DockerClientConfiguration(endpoint, new ResponseCredentials(send)).CreateClient()));

    private sealed class ResponseCredentials(Func<Uri, CancellationToken, Task<HttpResponseMessage>> send) : Credentials
    {
        public override bool IsTlsCredentials() => false;
        public override HttpMessageHandler GetHandler(HttpMessageHandler innerHandler)
        {
            innerHandler.Dispose();
            return new ResponseHandler(send);
        }
    }

    private sealed class ResponseHandler(Func<Uri, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            return send(request.RequestUri!, cancellationToken);
        }
    }
}
